using System.Reflection.Emit;
using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    private const long MaxSafeInteger = 9_007_199_254_740_991L;

    private abstract record StableReduction(string Accumulator, Expr? Addition);

    private sealed record StableLocalReduction(string Accumulator, LocalBuilder[] Terms)
        : StableReduction(Accumulator, null);

    private sealed record StableObjectDestructureReduction(
        Expr.Variable Source,
        string Accumulator,
        Expr? Addition,
        NumericRecordReadPlan Reads,
        RecordCounterStore? Store,
        AlternatingRecordPair? Pair = null,
        int? ArrayParameter = null) : StableReduction(Accumulator, Addition);

    private sealed record RecordCounterStore(LocalBuilder Alias, int Index);
    private sealed record AlternatingRecordPair(LocalBuilder First, LocalBuilder Second);

    /// <summary>
    /// Versions a side-effect-free stable-record reduction such as
    /// <c>const { x, y } = point; sum = sum + x + y</c> or the equivalent
    /// <c>sum = sum + point.x + point.y</c>, including when the destructure
    /// already ran before the loop. V8 speculates this
    /// common integer case; retaining two dependent floating-point additions
    /// otherwise leaves the object-destructure benchmark behind Node even after
    /// its property loads are fully typed.
    /// </summary>
    /// <remarks>
    /// The fast path accepts only non-negative safe integers and proves the
    /// complete result remains a safe integer before entering the loop. It can
    /// therefore combine the invariant destructured terms once and use one
    /// native integer addition per iteration without changing Number rounding.
    /// Other numeric values retain the original addition tree in a double loop.
    /// Receivers without proven own numeric data properties use the ordinary loop.
    /// </remarks>
    private bool TryEmitStableObjectDestructureReduction(Stmt.For loop, string counterName)
    {
        if (_ctx.ExceptionBlockDepth != 0
            || _ctx.RuntimeFeatures?.UsesDynamicPropertyDescriptors == true
            || _ctx.RuntimeFeatures is not { } features
            || _ctx.Runtime is not { } runtime
            || loop.Initializer is not Stmt.Var counterDeclaration
            || counterDeclaration.Name.Lexeme != counterName
            || !ForLoopAnalyzer.TryGetExactIntegerLiteral(counterDeclaration.Initializer, out long initialCounter)
            || initialCounter != 0
            || loop.Increment is not Expr.PostfixIncrement
            {
                Operator.Type: TokenType.PLUS_PLUS,
                Operand: Expr.Variable incrementCounter
            }
            || incrementCounter.Name.Lexeme != counterName
            || loop.Condition is not Expr.Binary
            {
                Operator.Type: TokenType.LESS,
                Left: Expr.Variable conditionCounter,
                Right: Expr.Variable bound
            }
            || conditionCounter.Name.Lexeme != counterName
            || !_ctx.TryGetParameterType(bound.Name.Lexeme, out var boundType)
            || boundType != _ctx.Types.Double
            || !TryAnalyzeStableReduction(loop.Body, bound, out var plan)
            || plan.Accumulator == counterName
            || plan.Accumulator == bound.Name.Lexeme
            || _ctx.Locals.GetLocal(plan.Accumulator) is not { } accumulator
            || (accumulator.LocalType != _ctx.Types.Double &&
                (plan is not StableObjectDestructureReduction { ArrayParameter: not null } ||
                    accumulator.LocalType != _ctx.Types.Object)))
        {
            return false;
        }

        LocalBuilder? receiver = null;
        if (plan is StableObjectDestructureReduction record)
        {
            if (record.Accumulator == record.Source.Name.Lexeme) return false;
            receiver = _ctx.Locals.GetLocal(record.Source.Name.Lexeme);
            if (receiver == null && !record.ArrayParameter.HasValue) return false;
            receiver ??= IL.DeclareLocal(_ctx.Types.Object);
        }
        bool boxed = accumulator.LocalType == _ctx.Types.Object;
        var accumulatorDouble = boxed ? IL.DeclareLocal(_ctx.Types.Double) : accumulator;
        _ctx.Locals.EnterScope();
        EmitStatement(loop.Initializer);
        var counter = _ctx.Locals.GetLocal(counterName)!;
        var boundDouble = IL.DeclareLocal(_ctx.Types.Double);
        var boundInteger = IL.DeclareLocal(_ctx.Types.Int64);

        var slowStart = IL.DefineLabel();
        var fastContinue = IL.DefineLabel();
        var end = IL.DefineLabel();

        _ctx.EnterLoop(end, fastContinue);

        EmitCancellationCheck();
        EmitExpressionAsDouble(bound);
        IL.Emit(OpCodes.Stloc, boundDouble);
        EmitExactIntegerGuard(boundDouble, 0d, MaxSafeInteger, slowStart);
        IL.Emit(OpCodes.Ldloc, boundDouble);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Stloc, boundInteger);
        IL.Emit(OpCodes.Ldloc, boundInteger);
        IL.Emit(OpCodes.Brfalse, end);
        LocalBuilder[][] snapshots;
        if (plan is StableLocalReduction locals)
        {
            // The original destructure, including any observable reads, has
            // already executed. These immutable locals are the snapshot.
            snapshots = [locals.Terms];
        }
        else
        {
            var reduction = (StableObjectDestructureReduction)plan;
            var sourceLocal = receiver!;
            var values = reduction.Reads.Properties.Select(_ => IL.DeclareLocal(_ctx.Types.Double)).ToArray();
            if (reduction.Store is { } store)
            {
                EmitRecordCounterReduction(reduction, sourceLocal, values, store);
                EmitSlowLoopAndExit();
                return true;
            }
            if (reduction.ArrayParameter is { } slot)
            {
                // A one-trip loop must not probe the second element. Leave it to
                // the original body and use the current argument on every call.
                IL.Emit(OpCodes.Ldloc, boundInteger);
                IL.Emit(OpCodes.Ldc_I8, 1L);
                IL.Emit(OpCodes.Beq, slowStart);
                IL.Emit(OpCodes.Ldarg, slot);
                IL.Emit(OpCodes.Stloc, sourceLocal);
                if (boxed)
                {
                    IL.Emit(OpCodes.Ldloc, accumulator);
                    IL.Emit(OpCodes.Isinst, _ctx.Types.Double);
                    IL.Emit(OpCodes.Brfalse, slowStart);
                    IL.Emit(OpCodes.Ldloc, accumulator);
                    IL.Emit(OpCodes.Unbox_Any, _ctx.Types.Double);
                    IL.Emit(OpCodes.Stloc, accumulatorDouble);
                }
            }
            if (reduction.Pair != null || reduction.ArrayParameter.HasValue)
            {
                // Probe storage only. A hole, replacement or indexed descriptor must
                // fall back before either element can invoke guest code.
                var array = IL.DeclareLocal(runtime.ArrayStorage.Type);
                IL.Emit(OpCodes.Ldloc, sourceLocal);
                IL.Emit(OpCodes.Isinst, array.LocalType);
                IL.Emit(OpCodes.Stloc, array);
                IL.Emit(OpCodes.Ldloc, array);
                IL.Emit(OpCodes.Brfalse, slowStart);
                IL.Emit(OpCodes.Ldloc, array);
                IL.Emit(OpCodes.Call, runtime.DescriptorStorage.HasPropertyDescriptors);
                IL.Emit(OpCodes.Brtrue, slowStart);
                snapshots = [values, reduction.Reads.Properties.Select(_ => IL.DeclareLocal(_ctx.Types.Double)).ToArray()];
                for (int i = 0; i < snapshots.Length; i++)
                {
                    IL.Emit(OpCodes.Ldloc, array);
                    IL.Emit(OpCodes.Ldc_I8, (long)i);
                    IL.Emit(OpCodes.Callvirt, runtime.ArrayStorage.GetLong);
                    LocalBuilder element;
                    if (reduction.Pair is { } pair)
                    {
                        element = i == 0 ? pair.First : pair.Second;
                        IL.Emit(OpCodes.Ldloc, element);
                        IL.Emit(OpCodes.Bne_Un, slowStart);
                    }
                    else
                    {
                        element = IL.DeclareLocal(_ctx.Types.Object);
                        IL.Emit(OpCodes.Stloc, element);
                    }
                    EmitNumericRecordSnapshot(element, reduction.Reads, snapshots[i], slowStart,
                        checkParameterElement: reduction.ArrayParameter.HasValue);
                }
            }
            else
            {
                EmitNumericRecordSnapshot(sourceLocal, reduction.Reads, values, slowStart);
                snapshots = [values];
            }
        }

        var accumulatorInteger = IL.DeclareLocal(_ctx.Types.Int64);
        var fastStart = IL.DefineLabel();
        var fastEnd = IL.DefineLabel();
        var doubleStart = IL.DefineLabel();

        EmitExactIntegerGuard(accumulatorDouble, 0d, MaxSafeInteger, doubleStart);
        var accumulatorNotZero = IL.DefineLabel();
        IL.Emit(OpCodes.Ldloc, accumulatorDouble);
        IL.Emit(OpCodes.Ldc_R8, 0d);
        IL.Emit(OpCodes.Bne_Un, accumulatorNotZero);
        IL.Emit(OpCodes.Ldloc, accumulatorDouble);
        IL.Emit(OpCodes.Call, typeof(BitConverter).GetMethod(
            nameof(BitConverter.DoubleToInt64Bits), [_ctx.Types.Double])!);
        IL.Emit(OpCodes.Ldc_I8, 0L);
        IL.Emit(OpCodes.Blt, doubleStart);
        IL.MarkLabel(accumulatorNotZero);
        IL.Emit(OpCodes.Ldloc, accumulatorDouble);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Stloc, accumulatorInteger);

        var increments = snapshots.Select(EmitGuardedIncrement).ToArray();
        var publish = boxed ? IL.DefineLabel() : end;
        EmitIterations(fastStart, fastEnd, integer: true);
        IL.MarkLabel(fastEnd);
        EmitInt64AccumulatorStore(accumulatorDouble, accumulatorInteger);
        IL.Emit(OpCodes.Br, publish);
        EmitIterations(doubleStart, publish, integer: false);
        if (boxed)
        {
            IL.MarkLabel(publish);
            IL.Emit(OpCodes.Ldloc, accumulatorDouble);
            IL.Emit(OpCodes.Box, _ctx.Types.Double);
            IL.Emit(OpCodes.Stloc, accumulator);
            IL.Emit(OpCodes.Br, end);
        }

        EmitSlowLoopAndExit();
        return true;

        LocalBuilder EmitGuardedIncrement(LocalBuilder[] snapshot)
        {
            var incrementInteger = IL.DeclareLocal(_ctx.Types.Int64);
            var incrementReady = IL.DefineLabel();
            IL.Emit(OpCodes.Ldc_I4_0);
            IL.Emit(OpCodes.Conv_I8);
            IL.Emit(OpCodes.Stloc, incrementInteger);
            foreach (var termDouble in snapshot)
            {
                EmitExactIntegerGuard(termDouble, 0d, MaxSafeInteger, doubleStart);
                IL.Emit(OpCodes.Ldloc, incrementInteger);
                IL.Emit(OpCodes.Ldloc, termDouble);
                IL.Emit(OpCodes.Conv_I8);
                IL.Emit(OpCodes.Add);
                IL.Emit(OpCodes.Stloc, incrementInteger);
                IL.Emit(OpCodes.Ldloc, incrementInteger);
                IL.Emit(OpCodes.Ldc_I8, MaxSafeInteger);
                IL.Emit(OpCodes.Bgt, doubleStart);
            }

            // Bound each possible increment as if used on every iteration.
            // All are nonnegative, so this also bounds any alternating sum.
            IL.Emit(OpCodes.Ldloc, incrementInteger);
            IL.Emit(OpCodes.Brfalse, incrementReady);
            IL.Emit(OpCodes.Ldc_I8, MaxSafeInteger);
            IL.Emit(OpCodes.Ldloc, accumulatorInteger);
            IL.Emit(OpCodes.Sub);
            IL.Emit(OpCodes.Ldloc, incrementInteger);
            IL.Emit(OpCodes.Div);
            IL.Emit(OpCodes.Ldloc, boundInteger);
            IL.Emit(OpCodes.Blt, doubleStart);
            IL.MarkLabel(incrementReady);
            return incrementInteger;
        }

        void EmitIterations(Label start, Label finish, bool integer)
        {
            IL.MarkLabel(start);
            // Starting at zero with unit stride, i % 2 always visits 0 then 1.
            // Test the bound and cancellation separately even for the odd tail.
            for (int i = 0; i < snapshots.Length; i++)
            {
                if (integer)
                    EmitCancellationCheckWithInt64AccumulatorFlush(accumulatorDouble, accumulatorInteger);
                else
                    EmitCancellationCheck();
                IL.Emit(OpCodes.Ldloc, counter);
                IL.Emit(OpCodes.Ldloc, boundInteger);
                IL.Emit(OpCodes.Bge, finish);
                if (integer)
                {
                    IL.Emit(OpCodes.Ldloc, accumulatorInteger);
                    IL.Emit(OpCodes.Ldloc, increments[i]);
                    IL.Emit(OpCodes.Add);
                    IL.Emit(OpCodes.Stloc, accumulatorInteger);
                    if (i == 0) IL.MarkLabel(fastContinue);
                }
                else
                {
                    EmitSnapshotAddition(plan.Addition, snapshots[i]);
                    IL.Emit(OpCodes.Stloc, accumulatorDouble);
                }
                IL.Emit(OpCodes.Ldloc, counter);
                IL.Emit(OpCodes.Ldc_I8, 1L);
                IL.Emit(OpCodes.Add);
                IL.Emit(OpCodes.Stloc, counter);
            }
            IL.Emit(OpCodes.Br, start);
        }

        // A plain own field assigned the induction variable is live, unlike the
        // other fields in the snapshot. Keep that store in a local until the loop
        // exits. The guarded loop cannot invoke guest code or change the key set.
        void EmitRecordCounterReduction(
            StableObjectDestructureReduction reduction, LocalBuilder sourceLocal, LocalBuilder[] values, RecordCounterStore store)
        {
            var dictionary = _ctx.Types.DictionaryStringObject;
            IL.Emit(OpCodes.Ldloc, sourceLocal);
            IL.Emit(OpCodes.Ldloc, store.Alias);
            IL.Emit(OpCodes.Bne_Un, slowStart);
            IL.Emit(OpCodes.Ldloc, sourceLocal);
            IL.Emit(OpCodes.Brfalse, slowStart);
            IL.Emit(OpCodes.Ldloc, sourceLocal);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(_ctx.Types.Object, "GetType"));
            IL.Emit(OpCodes.Ldtoken, dictionary);
            IL.Emit(OpCodes.Call, _ctx.Types.TypeGetTypeFromHandle);
            IL.Emit(OpCodes.Bne_Un, slowStart);
            IL.Emit(OpCodes.Ldloc, sourceLocal);
            IL.Emit(OpCodes.Call, runtime.DescriptorStorage.IsFrozen);
            IL.Emit(OpCodes.Brtrue, slowStart);
            EmitNumericRecordSnapshot(sourceLocal, reduction.Reads with { Fields = null }, values, slowStart);

            var start = IL.DefineLabel();
            var finish = IL.DefineLabel();
            var cancelled = IL.DeclareLocal(_ctx.Types.Boolean);
            EmitCancellationCheck();
            IL.MarkLabel(start);
            IL.Emit(OpCodes.Ldloc, counter);
            IL.Emit(OpCodes.Conv_R8);
            IL.Emit(OpCodes.Stloc, values[store.Index]);
            EmitSnapshotAddition(reduction.Addition, values);
            IL.Emit(OpCodes.Stloc, accumulatorDouble);
            IL.Emit(OpCodes.Ldloc, counter);
            IL.Emit(OpCodes.Ldc_I8, 1L);
            IL.Emit(OpCodes.Add);
            IL.Emit(OpCodes.Stloc, counter);
            IL.Emit(OpCodes.Volatile);
            IL.Emit(OpCodes.Ldsfld, runtime.Cancellation.Requested);
            IL.Emit(OpCodes.Stloc, cancelled);
            IL.Emit(OpCodes.Ldloc, cancelled);
            IL.Emit(OpCodes.Brtrue, finish);
            IL.Emit(OpCodes.Ldloc, counter);
            IL.Emit(OpCodes.Ldloc, boundInteger);
            IL.Emit(OpCodes.Blt, start);

            // Publish the last completed iteration before cancellation can unwind.
            IL.MarkLabel(finish);
            IL.Emit(OpCodes.Ldloc, sourceLocal);
            IL.Emit(OpCodes.Castclass, dictionary);
            IL.Emit(OpCodes.Ldstr, reduction.Reads.Properties[store.Index]);
            IL.Emit(OpCodes.Ldloc, values[store.Index]);
            IL.Emit(OpCodes.Box, _ctx.Types.Double);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(dictionary, "set_Item"));
            IL.Emit(OpCodes.Ldloc, cancelled);
            IL.Emit(OpCodes.Brfalse, end);
            IL.Emit(OpCodes.Call, runtime.Cancellation.BuildException);
            IL.Emit(OpCodes.Throw);
        }

        void EmitSlowLoopAndExit()
        {
            IL.MarkLabel(slowStart);
            EmitCancellationCheck();
            EmitConditionCheck(loop.Condition);
            IL.Emit(OpCodes.Brfalse, end);
            EmitStatement(loop.Body);
            EmitForIncrement(loop.Increment, slowStart, counter);
            IL.Emit(OpCodes.Br, slowStart);

            IL.MarkLabel(end);
            _ctx.ExitLoop();
            _ctx.Locals.ExitScope();
            SetStackUnknown();
        }

        void EmitSnapshotAddition(Expr? expression, LocalBuilder[] snapshot)
        {
            // Adjacent updates and the proven local reduction are left folds.
            // Round after each addition even when the partial sums cancel.
            if (expression == null)
            {
                IL.Emit(OpCodes.Ldloc, accumulatorDouble);
                foreach (var value in snapshot)
                {
                    IL.Emit(OpCodes.Ldloc, value);
                    IL.Emit(OpCodes.Add);
                }
                return;
            }

            // The remaining analyses put the reads in leaf order after the accumulator.
            // Replay the original tree so fractional additions keep their grouping.
            int leaf = 0;
            EmitTerm(expression);

            void EmitTerm(Expr term)
            {
                if (term is Expr.Binary binary)
                {
                    EmitTerm(binary.Left);
                    EmitTerm(binary.Right);
                    IL.Emit(OpCodes.Add);
                    return;
                }
                IL.Emit(OpCodes.Ldloc, leaf == 0 ? accumulatorDouble : snapshot[leaf - 1]);
                leaf++;
            }
        }

        bool TryAnalyzeStableReduction(
            Stmt body,
            Expr.Variable loopBound,
            out StableReduction result)
        {
            result = null!;
            List<Stmt> statements = body is Stmt.Block block ? block.Statements : [body];
            bool split = statements.Count >= 3 && statements[0] is Stmt.Sequence;
            if (statements.Count < 1 || (!split && statements.Count > 3)
                || statements[^1] is not Stmt.Expression
                    { Expr: Expr.Assign { Name: var accumulator, Value: var addition } }
                || !TryFlattenAddition(addition, out var terms)
                || terms.Count < 2 || terms[0] is not Expr.Variable previous
                || previous.Name.Lexeme != accumulator.Lexeme)
                return false;

            bool HasPlainBindings(Expr.Variable? index = null) =>
                !features.UsesWithEnvironment && _ctx.Locals.SymbolSink == null &&
                _staticEvalCompletionCapture is null && _ctx.TypeMap is { } map &&
                !counterDeclaration.IsVar && IsPlainLoopNumberParameter(loopBound, out _) &&
                map.GetValueBinding(counterDeclaration.Name) is { } induction &&
                map.GetValueBinding(conditionCounter.Name) == induction &&
                map.GetValueBinding(incrementCounter.Name) == induction &&
                (index is null || map.GetValueBinding(index.Name) == induction) &&
                map.GetValueBinding(accumulator) is { } sum &&
                map.GetValueBinding(previous.Name) == sum && !map.IsConstBinding(accumulator) &&
                GetPrivateLoopLocal(previous) is not null;

            LocalBuilder? GetPlainLocal(Expr.Variable variable) =>
                GetPrivateLoopLocal(variable) is { } local && local.LocalType == _ctx.Types.Object
                    ? local : null;

            bool TryAlternatingSource(Expr expression, out Expr.Variable array, out int? parameter)
            {
                array = null!;
                parameter = null;
                if (statements.Count != 2 || features.UsesArrayPrototypeMutation ||
                    expression is not Expr.GetIndex
                    {
                        Object: Expr.Variable receiver, Optional: false,
                        Index: Expr.Binary { Operator.Type: TokenType.PERCENT, Left: Expr.Variable index,
                            Right: Expr.Literal { Value: 2d } }
                    } || !HasPlainBindings(index) || _ctx.TypeMap?.Get(receiver) is not TypeInfo.Array)
                    return false;

                array = receiver;
                if (IsPlainLoopParameter(array, _ctx.Types.Object, out int slot))
                    parameter = slot;
                return true;
            }

            bool TryGetDirectReads(Expr record, BindingSymbol binding, out NumericRecordReadPlan directReads)
            {
                directReads = null!;
                var names = new List<string>(terms.Count - 1);
                foreach (var term in terms.Skip(1))
                {
                    if (term is not Expr.Get { Object: Expr.Variable target, Optional: false, Defaulted: false } get ||
                        _ctx.TypeMap!.GetValueBinding(target.Name) != binding)
                        return false;
                    names.Add(get.Name.Lexeme);
                }
                return TryCreateNumericRecordReadPlan(record, names, out directReads);
            }

            if (statements.Count == 1)
            {
                if (terms[1] is Expr.Variable)
                {
                    if (terms.Count < 3 || _ctx.TypeMap is not { } types || !HasPlainBindings() ||
                        !IsPrimitiveNumericStorage(accumulator.Lexeme) || HasRawNumericValue(previous) ||
                        types.GetValueBinding(accumulator) is not { } destination || types.IsConstCaptureBinding(destination) ||
                        statements[0] is not Stmt.Expression { Expr: Expr.Assign
                            { IsVarRedeclaration: false, IsLexicalInitialization: false } })
                        return false;

                    // Only accept a left fold with invariant native Numbers.
                    // A repeated binding is a separate addition at each use.
                    var locals = new LocalBuilder[terms.Count - 1];
                    var current = addition;
                    for (int i = locals.Length - 1; i >= 0; i--)
                    {
                        if (current is not Expr.Binary { Right: Expr.Variable term } binary ||
                            term.Name.Lexeme == counterName || !IsPrimitiveNumericStorage(term.Name.Lexeme) ||
                            HasRawNumericValue(term) ||
                            types.GetValueBinding(term.Name) is not { } binding ||
                            !types.IsConstCaptureBinding(binding) ||
                            GetPrivateLoopLocal(term) is not { } slot || slot.LocalType != _ctx.Types.Double)
                            return false;
                        locals[i] = slot;
                        current = binary.Left;
                    }
                    result = new StableLocalReduction(accumulator.Lexeme, locals);
                    return true;
                }

                // A single assignment cannot mutate the receiver once all reads
                // are proven own numeric data. Reject captured or shadowed slots
                // and leave observable reads to the original loop on a guard miss.
                if (_ctx.TypeMap is not { } map || !HasPlainBindings() ||
                    terms[1] is not Expr.Get { Object: Expr.Variable record } ||
                    map.GetConstInitializer(record.Name) is not Expr.ObjectLiteral ||
                    map.GetValueBinding(record.Name) is not { } local || GetPlainLocal(record) is null ||
                    !TryGetDirectReads(record, local, out var directReads))
                    return false;

                result = new StableObjectDestructureReduction(record, accumulator.Lexeme, addition, directReads, null);
                return true;
            }

            if (statements[0] is Stmt.Const { Initializer: Expr.GetIndex read } point)
            {
                if (_ctx.TypeMap is not { } map || !TryAlternatingSource(read, out var array, out var argument) ||
                    argument == null || map.GetValueBinding(point.Name) is not { } binding ||
                    !TryGetDirectReads(read, binding, out var directReads))
                    return false;

                result = new StableObjectDestructureReduction(array, accumulator.Lexeme, addition, directReads, null, ArrayParameter: argument);
                return true;
            }

            if ((split ? statements[0] : statements[^2]) is not Stmt.Sequence { Statements: var destructure }
                || (split ? statements.Count : terms.Count) != destructure.Count
                || destructure[0] is not Stmt.Var
                {
                    Initializer: { } initializer,
                    DestructuringSource: DestructuringSourceKind.Object
                } sourceDeclaration)
            {
                return false;
            }

            if (split)
            {
                // Only a local literal followed by uninterrupted updates to
                // the same private Number can elide intermediate stores.
                if (_ctx.TypeMap is not { } map || !HasPlainBindings() ||
                    initializer is not Expr.Variable record || GetPlainLocal(record) == null ||
                    map.GetConstInitializer(record.Name) is not Expr.ObjectLiteral ||
                    map.GetValueBinding(accumulator) is not { } sum)
                    return false;

                terms = new List<Expr>(statements.Count) { previous };
                for (int i = 1; i < statements.Count; i++)
                {
                    if (destructure[i] is not Stmt.Var { IsSourceConst: true } ||
                        statements[i] is not Stmt.Expression { Expr: Expr.Assign {
                            IsVarRedeclaration: false, IsLexicalInitialization: false, Name: var target,
                            Value: Expr.Binary { Operator.Type: TokenType.PLUS,
                                Left: Expr.Variable prior, Right: Expr.Variable term } } } ||
                        map.GetValueBinding(target) != sum || map.GetValueBinding(prior.Name) != sum ||
                        GetPrivateLoopLocal(prior)?.LocalType != _ctx.Types.Double)
                        return false;
                    terms.Add(term);
                }
            }

            AlternatingRecordPair? pair = null;
            int? parameter = null;
            if (initializer is not Expr.Variable source)
            {
                if (_ctx.TypeMap is not { } map ||
                    !TryAlternatingSource(initializer, out var array, out parameter) ||
                    destructure.Skip(1).Any(s => s is not Stmt.Var { IsSourceConst: true }))
                    return false;

                source = array;
                if (parameter == null)
                {
                    if (map.GetConstInitializer(array.Name) is not Expr.ArrayLiteral
                            { Elements: [Expr.Variable first, Expr.Variable second] } ||
                        GetPlainLocal(array) is null ||
                        map.GetConstInitializer(first.Name) is not Expr.ObjectLiteral ||
                        map.GetConstInitializer(second.Name) is not Expr.ObjectLiteral ||
                        GetPlainLocal(first) is not { } firstLocal || GetPlainLocal(second) is not { } secondLocal)
                        return false;
                    pair = new(firstLocal, secondLocal);
                }
            }

            var reserved = new HashSet<string>(StringComparer.Ordinal)
            {
                counterName, loopBound.Name.Lexeme, source.Name.Lexeme,
                accumulator.Lexeme, sourceDeclaration.Name.Lexeme
            };
            var properties = new Dictionary<string, (Token Binding, string Key)>(StringComparer.Ordinal);
            for (int index = 1; index < destructure.Count; index++)
            {
                if (destructure[index] is not Stmt.Var
                    {
                        Name: var binding,
                        Initializer: Expr.Get
                        {
                            Object: Expr.Variable receiver,
                            Name: var property,
                            Optional: false,
                            Defaulted: false
                        }
                    }
                    || receiver.Name.Lexeme != sourceDeclaration.Name.Lexeme
                    || reserved.Contains(binding.Lexeme)
                    || !properties.TryAdd(binding.Lexeme, (binding, property.Lexeme)))
                {
                    return false;
                }
            }

            var keys = new List<string>(terms.Count - 1);
            var usedBindings = new HashSet<string>(StringComparer.Ordinal);
            for (int termIndex = 1; termIndex < terms.Count; termIndex++)
            {
                if (terms[termIndex] is not Expr.Variable variable
                    || !properties.TryGetValue(variable.Name.Lexeme, out var property)
                    || (split && (_ctx.TypeMap!.GetValueBinding(property.Binding) is not { } field ||
                                  _ctx.TypeMap.GetValueBinding(variable.Name) != field))
                    || !usedBindings.Add(variable.Name.Lexeme))
                {
                    return false;
                }

                keys.Add(property.Key);
            }

            if (usedBindings.Count != properties.Count ||
                !TryCreateNumericRecordReadPlan(initializer, keys, out var reads))
                return false;

            RecordCounterStore? store = null;
            if (!split && statements.Count == 3)
            {
                if (features.UsesWithEnvironment || _ctx.Locals.SymbolSink != null || _ctx.TypeMap is not { } types ||
                    _ctx.ClosureAnalyzer is not { } closures || counterDeclaration.IsVar ||
                    !IsPlainParameter(loopBound, _ctx.Types.Double, out _) ||
                    statements[0] is not Stmt.Expression { Expr: Expr.Set
                        { Object: Expr.Variable alias, Name: var key, Value: Expr.Variable value } } ||
                    types.GetValueBinding(counterDeclaration.Name) is not { } indexBinding ||
                    types.GetValueBinding(value.Name) != indexBinding ||
                    types.GetValueBinding(incrementCounter.Name) != indexBinding ||
                    types.GetValueBinding(conditionCounter.Name) != indexBinding)
                    return false;

                if (types.GetValueBinding(accumulator) is not { } sumBinding ||
                    types.GetValueBinding(previous.Name) != sumBinding || types.IsConstBinding(accumulator) ||
                    !closures.IsUncapturedFunctionBinding(previous, sumBinding, types) ||
                    destructure.Skip(1).Any(s => s is not Stmt.Var { IsSourceConst: true }) ||
                    properties.ContainsKey(alias.Name.Lexeme) ||
                    keys.Distinct(StringComparer.Ordinal).Count() != keys.Count ||
                    !keys.Contains(key.Lexeme))
                    return false;

                // Only two plain local references to the same fresh literal
                // qualify. No dispatch or coercion can occur in the fast loop.
                if (types.GetConstInitializer(source.Name) is not Expr.ObjectLiteral ||
                    types.GetValueBinding(source.Name) is not { } sourceBinding ||
                    !closures.IsUncapturedFunctionBinding(source, sourceBinding, types) ||
                    types.GetConstInitializer(alias.Name) is not Expr.Variable original ||
                    types.GetValueBinding(original.Name) != sourceBinding ||
                    types.GetValueBinding(alias.Name) is not { } aliasBinding ||
                    !closures.IsUncapturedFunctionBinding(alias, aliasBinding, types) ||
                    _ctx.Locals.GetLocal(alias.Name.Lexeme) is not { } aliasLocal ||
                    aliasLocal.LocalType != _ctx.Types.Object ||
                    _ctx.Locals.GetLocal(source.Name.Lexeme)?.LocalType != _ctx.Types.Object)
                    return false;

                store = new RecordCounterStore(aliasLocal, keys.IndexOf(key.Lexeme));
            }

            result = new StableObjectDestructureReduction(
                source,
                accumulator.Lexeme,
                split ? null : addition,
                reads,
                store,
                pair,
                parameter);
            return true;
        }
    }

    private static bool TryFlattenAddition(
        Expr expression,
        out List<Expr> terms)
    {
        var flattened = new List<Expr>();
        bool success = Visit(expression);
        terms = flattened;
        return success;

        bool Visit(Expr current)
        {
            if (current is Expr.Binary
                {
                    Operator.Type: TokenType.PLUS,
                    Left: var left,
                    Right: var right
                })
            {
                return Visit(left) && Visit(right);
            }

            if (current is not (Expr.Variable or Expr.Get))
                return false;
            flattened.Add(current);
            return true;
        }
    }
}
