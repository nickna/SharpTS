using System.Reflection.Emit;
using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    private const long MaxSafeInteger = 9_007_199_254_740_991L;

    private sealed record StableObjectDestructureReduction(
        Expr.Variable Source,
        Expr.Variable Bound,
        string Accumulator,
        Expr Addition,
        IReadOnlyList<string> Bindings,
        NumericRecordReadPlan Reads,
        RecordCounterStore? Store);

    private sealed record RecordCounterStore(LocalBuilder Alias, int Index);

    /// <summary>
    /// Versions a side-effect-free stable-record reduction such as
    /// <c>const { x, y } = point; sum = sum + x + y</c>. V8 speculates this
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
            || !TryAnalyzeStableObjectDestructureReduction(
                loop.Body, bound, out var reduction)
            || reduction.Accumulator == counterName
            || reduction.Accumulator == bound.Name.Lexeme
            || reduction.Accumulator == reduction.Source.Name.Lexeme
            || _ctx.Locals.GetLocal(reduction.Source.Name.Lexeme) is not { } sourceLocal
            || _ctx.Locals.GetLocal(reduction.Accumulator) is not { } accumulatorDouble
            || accumulatorDouble.LocalType != _ctx.Types.Double)
        {
            return false;
        }

        _ctx.Locals.EnterScope();
        EmitStatement(loop.Initializer);
        var counter = _ctx.Locals.GetLocal(counterName)!;
        var boundDouble = IL.DeclareLocal(_ctx.Types.Double);
        var boundInteger = IL.DeclareLocal(_ctx.Types.Int64);
        var values = reduction.Bindings.Select(_ => IL.DeclareLocal(_ctx.Types.Double)).ToArray();

        var slowStart = IL.DefineLabel();
        var fastContinue = IL.DefineLabel();
        var end = IL.DefineLabel();

        _ctx.EnterLoop(end, fastContinue);

        EmitCancellationCheck();
        EmitExpressionAsDouble(reduction.Bound);
        IL.Emit(OpCodes.Stloc, boundDouble);
        EmitExactIntegerGuard(boundDouble, 0d, MaxSafeInteger, slowStart);
        IL.Emit(OpCodes.Ldloc, boundDouble);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Stloc, boundInteger);
        IL.Emit(OpCodes.Ldloc, boundInteger);
        IL.Emit(OpCodes.Brfalse, end);
        if (reduction.Store is { } store)
        {
            EmitRecordCounterReduction(store);
            EmitSlowLoopAndExit();
            return true;
        }

        var accumulatorInteger = IL.DeclareLocal(_ctx.Types.Int64);
        var incrementInteger = IL.DeclareLocal(_ctx.Types.Int64);
        var fastStart = IL.DefineLabel();
        var fastEnd = IL.DefineLabel();
        var doubleStart = IL.DefineLabel();
        var incrementReady = IL.DefineLabel();
        EmitNumericRecordSnapshot(sourceLocal, reduction.Reads, values, slowStart);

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

        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Stloc, incrementInteger);
        foreach (var termDouble in values)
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

        // Prove every integer addition in the loop remains exactly representable.
        // A zero increment needs no division and leaves the accumulator unchanged.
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

        IL.Emit(OpCodes.Br, fastStart);
        IL.MarkLabel(fastStart);
        EmitCancellationCheckWithInt64AccumulatorFlush(
            accumulatorDouble, accumulatorInteger);
        IL.Emit(OpCodes.Ldloc, counter);
        IL.Emit(OpCodes.Ldloc, boundInteger);
        IL.Emit(OpCodes.Bge, fastEnd);
        IL.Emit(OpCodes.Ldloc, accumulatorInteger);
        IL.Emit(OpCodes.Ldloc, incrementInteger);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, accumulatorInteger);

        IL.MarkLabel(fastContinue);
        IL.Emit(OpCodes.Ldloc, counter);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, counter);
        IL.Emit(OpCodes.Br, fastStart);

        IL.MarkLabel(fastEnd);
        EmitInt64AccumulatorStore(accumulatorDouble, accumulatorInteger);
        IL.Emit(OpCodes.Br, end);

        IL.MarkLabel(doubleStart);
        EmitCancellationCheck();
        IL.Emit(OpCodes.Ldloc, counter);
        IL.Emit(OpCodes.Ldloc, boundInteger);
        IL.Emit(OpCodes.Bge, end);
        EmitSnapshotAddition(reduction.Addition);
        IL.Emit(OpCodes.Stloc, accumulatorDouble);
        IL.Emit(OpCodes.Ldloc, counter);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, counter);
        IL.Emit(OpCodes.Br, doubleStart);

        EmitSlowLoopAndExit();
        return true;

        // A plain own field assigned the induction variable is live, unlike the
        // other fields in the snapshot. Keep that store in a local until the loop
        // exits. The guarded loop cannot invoke guest code or change the key set.
        void EmitRecordCounterReduction(RecordCounterStore store)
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
            EmitSnapshotAddition(reduction.Addition);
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

        void EmitSnapshotAddition(Expr expression)
        {
            if (expression is Expr.Binary binary)
            {
                EmitSnapshotAddition(binary.Left);
                EmitSnapshotAddition(binary.Right);
                IL.Emit(OpCodes.Add);
            }
            else
            {
                string name = ((Expr.Variable)expression).Name.Lexeme;
                IL.Emit(OpCodes.Ldloc, name == reduction.Accumulator
                    ? accumulatorDouble : values[reduction.Bindings.ToList().IndexOf(name)]);
            }
        }

        bool TryAnalyzeStableObjectDestructureReduction(
            Stmt body,
            Expr.Variable loopBound,
            out StableObjectDestructureReduction result)
        {
            result = null!;
            if (body is not Stmt.Block { Statements: var statements }
                || statements.Count is not (2 or 3)
                || statements[^2] is not Stmt.Sequence { Statements: var destructure }
                || statements[^1] is not Stmt.Expression
                    { Expr: Expr.Assign { Name: var accumulator, Value: var addition } }
                || destructure.Count < 2
                || destructure[0] is not Stmt.Var
                {
                    Initializer: Expr.Variable source,
                    DestructuringSource: DestructuringSourceKind.Object
                } sourceDeclaration
                || !TryFlattenAddition(addition, out var terms)
                || terms.Count != destructure.Count
                || terms[0].Name.Lexeme != accumulator.Lexeme)
            {
                return false;
            }

            var reserved = new HashSet<string>(StringComparer.Ordinal)
            {
                counterName, loopBound.Name.Lexeme, source.Name.Lexeme,
                accumulator.Lexeme, sourceDeclaration.Name.Lexeme
            };
            var properties = new Dictionary<string, string>(StringComparer.Ordinal);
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
                    || !properties.TryAdd(binding.Lexeme, property.Lexeme))
                {
                    return false;
                }
            }

            var keys = new List<string>(terms.Count - 1);
            var bindings = new List<string>(terms.Count - 1);
            var usedBindings = new HashSet<string>(StringComparer.Ordinal);
            for (int termIndex = 1; termIndex < terms.Count; termIndex++)
            {
                string binding = terms[termIndex].Name.Lexeme;
                if (!properties.TryGetValue(binding, out string? property)
                    || !usedBindings.Add(binding))
                {
                    return false;
                }

                keys.Add(property);
                bindings.Add(binding);
            }

            if (usedBindings.Count != properties.Count ||
                !TryCreateNumericRecordReadPlan(sourceDeclaration.Initializer!, keys, out var reads))
                return false;

            RecordCounterStore? store = null;
            if (statements.Count == 3)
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
                    types.GetValueBinding(terms[0].Name) != sumBinding || types.IsConstBinding(accumulator) ||
                    !closures.IsUncapturedFunctionBinding(terms[0], sumBinding, types) ||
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
                loopBound,
                accumulator.Lexeme,
                addition,
                bindings,
                reads,
                store);
            return true;
        }
    }

    private static bool TryFlattenAddition(
        Expr expression,
        out List<Expr.Variable> terms)
    {
        var flattened = new List<Expr.Variable>();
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

            if (current is not Expr.Variable variable)
                return false;
            flattened.Add(variable);
            return true;
        }
    }
}
