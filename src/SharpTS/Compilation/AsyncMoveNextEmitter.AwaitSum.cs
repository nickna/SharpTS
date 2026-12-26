using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public partial class AsyncMoveNextEmitter
{
    private List<Stmt>? _functionBody;
    private AwaitSum? _preparedSum;
    private AwaitSum? _awaitSum;
    internal (double Seed, Expr Addend)? PrivateAwaitSum { get; private set; }

    private sealed record AwaitSum(Stmt.For Loop, double Seed, Expr Update, Expr.Await Operand,
        FieldBuilder Boxed, FieldBuilder Number, FieldBuilder? UseBoxed, Expr? FulfilledNumber,
        Stmt.Const? PrivateSource);

    private void PrepareAwaitSum(List<Stmt> body)
    {
        _functionBody = body;
        if (_builder.DeferredAwaitSource is not { } source) return;

        // Run the same sole-use and intrinsic checks before emitting even a
        // zero-trip loop's initializer. Keep the exact plan for loop emission.
        if (body.Find(s => s is Stmt.For) is Stmt.For loop)
            _preparedSum = TryPlanAwaitSum(loop);
        if (_preparedSum?.PrivateSource is null)
            _builder.MaterializeAwaitSource(source);
    }

    protected override void EmitConstDeclaration(Stmt.Const declaration)
    {
        if (!ReferenceEquals(declaration, _preparedSum?.PrivateSource))
            base.EmitConstDeclaration(declaration);
    }

    protected override void EmitFor(Stmt.For loop)
    {
        if (TryEmitAwaitCounter(loop)) return;

        // The ordinary loop still owns cancellation, conditions, increments and resume labels.
        var sum = ReferenceEquals(loop, _preparedSum?.Loop) ? _preparedSum : TryPlanAwaitSum(loop);
        if (sum != null)
        {
            // The native counter proof establishes a private i = 0; i < parameter; i++.
            // The sum proof below establishes the exact addend and any private
            // initializer. Only forward the whole call if nothing else can run.
            if (_builder.NativeLocalTypes != null && sum.FulfilledNumber is { } addend &&
                _functionBody is [.., Stmt.Var declaration, Stmt.For, Stmt.Return { Value: Expr.Variable result }] body &&
                (sum.PrivateSource == null ? body.Count == 3 :
                    body.Count == 4 && ReferenceEquals(body[0], sum.PrivateSource)) &&
                ReferenceEquals(body[^2], loop) &&
                Ctx.TypeMap!.GetValueBinding(result.Name) == Ctx.TypeMap.GetValueBinding(declaration.Name))
                PrivateAwaitSum = (sum.Seed, addend);

            IL.Emit(OpCodes.Ldarg_0);
            IL.Emit(OpCodes.Ldc_R8, sum.Seed);
            IL.Emit(OpCodes.Stfld, sum.Number);
        }
        _awaitSum = sum;
        base.EmitFor(loop);
        _awaitSum = null;
        if (sum != null) PublishAwaitSum(sum);
    }

    private void PublishAwaitSum(AwaitSum sum)
    {
        if (_awaitCallback != null)
        {
            IL.Emit(OpCodes.Ldarg_0);
            IL.Emit(OpCodes.Ldnull);
            IL.Emit(OpCodes.Stfld, _awaitCallback);
        }
        if (sum.UseBoxed is null)
        {
            EmitBoxedSum(sum);
            return;
        }

        // A non-number already restored the ordinary binding. Otherwise publish just once.
        var done = IL.DefineLabel();
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldfld, sum.UseBoxed);
        IL.Emit(OpCodes.Brtrue, done);
        EmitBoxedSum(sum);
        IL.MarkLabel(done);
    }

    // Both forms read the left operand before evaluating the await. Keep the
    // original node so the checker and the capture analysis agree on its identity.
    internal static (Token Target, Expr Read, Expr.Await Operand)? MatchAwaitSumUpdate(Expr update) => update switch
    {
        Expr.Assign { IsLexicalInitialization: false, IsVarRedeclaration: false, Name: var target,
            Value: Expr.Binary { Operator.Type: TokenType.PLUS, Left: Expr.Variable left, Right: Expr.Await operand } }
            when left.Name.Lexeme == target.Lexeme => (target, left, operand),
        Expr.CompoundAssign { Operator.Type: TokenType.PLUS_EQUAL, Value: Expr.Await operand } compound =>
            (compound.Name, compound, operand),
        _ => null
    };

    private bool TryMatchAwaitSum(Expr update, out Token target, out Expr.Await operand, out FieldBuilder boxed)
    {
        target = null!;
        operand = null!;
        boxed = null!;
        if (MatchAwaitSumUpdate(update) is not { } sum || Ctx.TypeMap is not { } types ||
            Ctx.ClosureAnalyzer is not { } closures || types.IsConstBinding(sum.Target) ||
            types.GetValueBinding(sum.Target) is not { } binding ||
            sum.Read is Expr.Variable left && types.GetValueBinding(left.Name) != binding ||
            !closures.IsUncapturedFunctionBinding(sum.Read, binding, types) ||
            BlockScopeRenames.ContainsKey(update) || BlockScopeRenames.ContainsKey(sum.Read))
            return false;

        string name = sum.Target.Lexeme;
        if (Ctx.HasLoopBodyBindingAccess(name) || TryGetFunctionDCField(name, out _) ||
            !_builder.HoistedLocals.TryGetValue(name, out var field) || field.FieldType != Types.Object ||
            _builder.GetVariableField(name) != field)
            return false;
        target = sum.Target;
        operand = sum.Operand;
        boxed = field;
        return true;
    }

    private AwaitSum? TryPlanAwaitSum(Stmt.For loop)
    {
        // Only a private local immediately preceding a top-level loop can have its
        // writes deferred to loop exit. No handler, debugger or closure can see a
        // stale binding if an await rejects or guest code throws during coercion.
        var statement = loop.Body is Stmt.Block { Statements: [var only] } ? only : loop.Body;
        if (statement is not Stmt.Expression { Expr: var update } ||
            _functionBody is null || Ctx.TypeMap is not { } types || Ctx.ClosureAnalyzer is not { } closures ||
            Ctx.RuntimeFeatures is not { UsesWithEnvironment: false } || Ctx.StaticDirectEvalStatements is { Count: > 0 } ||
            Ctx.DebugScope != null || Ctx.HoistedDebugSymbols != null || _analysis.HasTryCatch ||
            !TryMatchAwaitSum(update, out var target, out var operand, out var boxed))
            return null;

        int position = _functionBody.FindIndex(s => ReferenceEquals(s, loop));
        string name = target.Lexeme;
        if (position <= 0 || _functionBody[position - 1] is not Stmt.Var
            { IsVar: false, IsDeclare: false, IsSourceConst: false, Initializer: Expr.Literal { Value: double seed } } declaration ||
            declaration.Name.Lexeme != name || types.GetValueBinding(declaration.Name) != types.GetValueBinding(target) ||
            BlockScopeRenames.ContainsKey(declaration))
            return null;

        // Exclude any other reference to the accumulator (including in call arguments).
        // The bound and the resumed value may still be fully dynamic.
        int remaining = 64; // Bound the proof even for deeply nested access chains.
        if (loop.Initializer is not Stmt.Var { IsVar: false, Initializer: Expr.Literal { Value: double } } counter ||
            counter.Name.Lexeme == name ||
            loop.Condition is not Expr.Binary { Left: Expr.Variable index, Right: var bound } ||
            index.Name.Lexeme != counter.Name.Lexeme || !Independent(bound, name) ||
            loop.Increment is not Expr.PostfixIncrement { Operand: Expr.Variable step } ||
            step.Name.Lexeme != counter.Name.Lexeme || !Independent(operand.Expression, name))
            return null;

        var number = DefineStateMachineField($"<>awaitSum{position}", Types.Double);
        var source = operand.Expression is Expr.Variable read ? PrivateResolve(read) : null;
        var fulfilled = GetFulfilledNumber(source?.Initializer ?? operand.Expression, counter);
        var useBoxed = fulfilled is null ? DefineStateMachineField($"<>awaitSumBoxed{position}", Types.Boolean) : null;
        return new(loop, seed, update, operand, boxed, number, useBoxed, fulfilled, fulfilled is null ? null : source);

        // A const only protects the binding. An alias could install a constructor
        // getter on the Promise between jobs. Prove the await is its only use in
        // this function, including the loop bound and any surrounding expressions.
        Stmt.Const? PrivateResolve(Expr.Variable read)
        {
            string local = read.Name.Lexeme;
            if (local == "arguments" || local == counter.Name.Lexeme ||
                types.GetConstInitializer(read.Name) is not Expr.Call
                    { Callee: Expr.Get, Arguments: [Expr.Literal { Value: double }] } resolve ||
                types.GetValueBinding(read.Name) is not { } symbol ||
                !closures.IsUncapturedFunctionBinding(read, symbol, types) ||
                BlockScopeRenames.ContainsKey(read) || Ctx.HasLoopBodyBindingAccess(local) ||
                TryGetFunctionDCField(local, out _) || !Independent(bound, local))
                return null;

            Stmt.Const? initialized = null;
            foreach (var other in _functionBody)
            {
                if (ReferenceEquals(other, loop))
                {
                    if (initialized is null) return null;
                    continue;
                }
                if (other is Stmt.Const constant && ReferenceEquals(constant.Initializer, resolve) &&
                    types.GetValueBinding(constant.Name) == symbol && !BlockScopeRenames.ContainsKey(constant))
                {
                    initialized = constant;
                    continue;
                }
                if (!(other switch
                {
                    Stmt.Var v => v.Name.Lexeme != local && (v.Initializer is null || Independent(v.Initializer, local)),
                    Stmt.Const c => c.Name.Lexeme != local && Independent(c.Initializer, local),
                    Stmt.Return r => r.Value is null || Independent(r.Value, local),
                    _ => false
                })) return null;
            }
            return initialized;
        }

        bool Independent(Expr expr, string excluded) => remaining-- > 0 && expr switch
        {
            Expr.Literal or Expr.This => true,
            Expr.Variable variable => variable.Name.Lexeme != excluded && variable.Name.Lexeme != "eval",
            Expr.Get property => Independent(property.Object, excluded),
            Expr.GetIndex access => Independent(access.Object, excluded) && Independent(access.Index, excluded),
            Expr.Call { PreparedEvalStatements: null, IsCapturedIntrinsicEval: false } call =>
                Independent(call.Callee, excluded) && call.Arguments.TrueForAll(arg => Independent(arg, excluded)),
            _ => false
        };
    }

    // The Promise is either consumed immediately or proven private. Reload only
    // literals and private native counters unchanged until the loop's increment.
    private Expr? GetFulfilledNumber(Expr? producer, Stmt.Var counter)
    {
        if (!Ctx.StablePromiseIntrinsics || Ctx.Runtime!.EventLoop.Hosted is not null ||
            Ctx.TypeMap is not { } types)
            return null;

        // Await also accepts a bare number. The same literal or private index
        // can be reloaded after its job without materializing an intermediate task.
        var argument = producer is Expr.Call { Optional: false, PreparedEvalStatements: null,
            IsCapturedIntrinsicEval: false, Arguments: [var input] } ? input : producer;
        if (argument is not Expr.Literal { Value: double } &&
            (argument is not Expr.Variable variable || variable.Name.Lexeme != counter.Name.Lexeme ||
             types.GetValueBinding(counter.Name) is not { } binding || types.GetValueBinding(variable.Name) != binding ||
             BlockScopeRenames.ContainsKey(variable) || !_builder.HoistedLocals.TryGetValue(variable.Name.Lexeme, out var field) ||
             field.FieldType != Types.Double || _builder.GetVariableField(variable.Name.Lexeme) != field))
            return null;

        if (producer is not Expr.Call call) return argument;
        return call.Callee switch
        {
            Expr.Get { Optional: false, Object: Expr.Variable promise, Name.Lexeme: "resolve" }
                when StablePrimitivePromiseThenAnalyzer.IsGlobalPromise(promise, types)
                     && !Resolver.HasVariable("Promise") && !Ctx.HasVisibleValueBinding("Promise") => argument,
            Expr.Variable callee when types.GetValueBinding(callee.Name) is { } target
                && Ctx.StableNumericAsyncIdentities?.TryGetValue(target, out var stub) == true
                && !Resolver.HasVariable(callee.Name.Lexeme)
                && Ctx.Functions.TryGetValue(Ctx.ResolveFunctionName(callee.Name.Lexeme), out var method)
                && ReferenceEquals(method, stub) => argument,
            _ => null
        };
    }

    protected override bool TryEmitDiscardedExpression(Expr expression)
    {
        if (_awaitSum is not { } sum || !ReferenceEquals(expression, sum.Update))
            return base.TryEmitDiscardedExpression(expression);

        if (sum.UseBoxed is null)
        {
            EmitFulfilledAwait();
            IL.Emit(OpCodes.Ldarg_0);
            IL.Emit(OpCodes.Ldarg_0);
            IL.Emit(OpCodes.Ldfld, sum.Number);
            EmitExpressionAsDouble(sum.FulfilledNumber!);
            IL.Emit(OpCodes.Add);
            IL.Emit(OpCodes.Stfld, sum.Number);
            SetStackUnknown();
            return true;
        }

        // The private field itself holds the pre-await left operand across suspension.
        // Resume exactly once, and branch on the actual result, never its annotation.
        EmitAwait(sum.Operand);
        var right = IL.DeclareLocal(Types.Object);
        IL.Emit(OpCodes.Stloc, right);
        var generic = IL.DefineLabel();
        var firstMiss = IL.DefineLabel();
        var done = IL.DefineLabel();
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldfld, sum.UseBoxed);
        IL.Emit(OpCodes.Brtrue, generic);
        IL.Emit(OpCodes.Ldloc, right);
        IL.Emit(OpCodes.Isinst, Types.Double);
        IL.Emit(OpCodes.Brfalse, firstMiss);
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldfld, sum.Number);
        IL.Emit(OpCodes.Ldloc, right);
        IL.Emit(OpCodes.Unbox_Any, Types.Double);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stfld, sum.Number);
        IL.Emit(OpCodes.Br, done);

        IL.MarkLabel(firstMiss);
        EmitBoxedSum(sum);
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Stfld, sum.UseBoxed);
        IL.MarkLabel(generic);
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldfld, sum.Boxed);
        IL.Emit(OpCodes.Ldloc, right);
        IL.Emit(OpCodes.Call, Ctx.Runtime!.Operators.Add);
        SetStackUnknown();
        EmitObservePublishedPromiseValue();
        IL.Emit(OpCodes.Stfld, sum.Boxed);
        IL.MarkLabel(done);
        return true;
    }

    private void EmitBoxedSum(AwaitSum sum)
    {
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldfld, sum.Number);
        IL.Emit(OpCodes.Box, Types.Double);
        IL.Emit(OpCodes.Stfld, sum.Boxed);
    }
}
