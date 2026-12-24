using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

public partial class ILCompiler
{
    // A straight-line body can compute its private numeric result up front
    // only when nothing between awaits can run guest code or read mutable
    // state. Keep the arithmetic in source order and every suspension in the FIFO.
    private sealed record StraightAwait(int Turns, bool CanUnwrapInput,
        Action<ILGenerator, LocalBuilder> EmitResult);

    // Direct awaits and forwarding callbacks share the same proof and emitted
    // helper. Resolve direct calls lazily so declaration order is immaterial.
    private readonly Dictionary<MethodBuilder, MethodBuilder?> _straightAwaitMethods = [];

    private (MethodBuilder Stub, Stmt.Function Function)? ResolveStableAwaitTarget(
        CompilationContext ctx, Expr.Variable callee)
    {
        var name = callee.Name.Lexeme;
        if (ctx.TypeMap is not { } types || types.GetValueBinding(callee.Name) is not { } binding ||
            ctx.TopLevelStaticVars?.ContainsKey(name) == true || ctx.CapturedTopLevelVars?.Contains(name) == true ||
            ctx.BuiltInModuleMethodBindings?.ContainsKey(name) == true ||
            !ctx.Functions.TryGetValue(ctx.GetQualifiedFunctionName(name), out var stub) ||
            ctx.ResolveFunctionName(name) != stub.Name ||
            stub.ReturnType != _types.TaskOfObject ||
            !_async.Functions.TryGetValue(stub.Name, out var function) ||
            !_stableSelfCallFunctions.Contains(function) || types.GetValueBinding(function.Name) != binding)
            return null;
        return (stub, function);
    }

    // No parameters, effects, thenable assimilation or jobs. Each invocation
    // still produces a fresh identity whenever the result can escape.
    private Expr.Literal? ResolvePureAsyncLiteral(CompilationContext ctx, Expr.Variable callee) =>
        ResolveStableAwaitTarget(ctx, callee) is { } target &&
        target.Stub.GetParameters().Length == 0 ? PureAsyncLiteral(target.Function) : null;

    private static Expr.Literal? PureAsyncLiteral(Stmt.Function function) =>
        function.Parameters.Count == 0 && function.Decorators is not { Count: > 0 } &&
        function.TypeParams is not { Count: > 0 } &&
        function.Body is [Stmt.Return { Value: Expr.Literal { Value: null or bool or double or string } literal }]
            ? literal : null;

    private (MethodBuilder Stub, MethodBuilder Prepare)? ResolveDirectAwait(
        CompilationContext ctx, Expr.Variable callee)
    {
        if (ResolveStableAwaitTarget(ctx, callee) is not { } target ||
            target.Stub.GetParameters() is not [var argument] || argument.ParameterType != _types.Object ||
            GetStraightAwaitMethod(target.Stub, target.Function, ctx) is not { } prepare)
            return null;
        ctx.PrivateNumericAwait = _privateNumericAwait;
        return (target.Stub, prepare);
    }

    private MethodBuilder? GetStraightAwaitMethod(MethodBuilder stub, Stmt.Function function, CompilationContext ctx)
    {
        if (_straightAwaitMethods.TryGetValue(stub, out var existing)) return existing;
        var plan = PlanStraightAwait(function, ctx);
        return _straightAwaitMethods[stub] = plan == null ? null : EmitStraightAwaitMethod(stub, plan);
    }

    private StraightAwait? PlanStraightAwait(Stmt.Function function, CompilationContext ctx)
    {
        if (function.Body is not [.., Stmt.Return { Value: { } result }] body ||
            function.Decorators is { Count: > 0 } || function.TypeParams is { Count: > 0 } ||
            function.Parameters is not [{ IsRest: false, IsOptional: false, DefaultValue: null,
                HasBindingExpressions: false, DestructuredProperties: null } parameter] ||
            parameter.Name.Lexeme == "arguments" ||
            parameter.Decorators is { Count: > 0 } || ctx.TypeMap is not { } types ||
            ctx.ClosureAnalyzer is not { } closures ||
            types.GetValueBinding(parameter.Name) is not { } input)
            return null;

        // Record operations only until the entire body checks out. Each slot
        // holds a double, never a reference to a Promise or a guest object.
        Dictionary<BindingSymbol, (int Index, bool Writable)> slots = new() { [input] = (0, true) };
        List<Action<ILGenerator, LocalBuilder[]>> steps = [];
        int turns = 0, inputReads = 0, budget = 64;
        bool firstAwaitUsesInput = false;
        for (int i = 0; i < body.Count - 1; ++i)
        {
            switch (body[i])
            {
                case Stmt.Const constant when Declare(constant.Name, constant.Initializer, false):
                case Stmt.Var { IsVar: false, IsSourceConst: false, IsDeclare: false, Initializer: { } init } local
                    when Declare(local.Name, init, true):
                    break;
                case Stmt.Expression { Expr: Expr.Assign { IsVarRedeclaration: false,
                    IsLexicalInitialization: false } assign } when
                    types.GetValueBinding(assign.Name) is { } target &&
                    slots.TryGetValue(target, out var dest) && dest.Writable && Visit(assign.Value):
                    Store(dest.Index);
                    break;
                case Stmt.Expression { Expr: Expr.Await awaited } when Visit(awaited):
                    steps.Add((il, _) => il.Emit(OpCodes.Pop));
                    break;
                default:
                    return null;
            }
        }
        if (!Visit(result) || turns == 0) return null;
        return new(turns, firstAwaitUsesInput && inputReads == 1, (il, value) =>
        {
            var locals = new LocalBuilder[slots.Count];
            locals[0] = value;
            for (int i = 1; i < locals.Length; ++i)
                locals[i] = il.DeclareLocal(_types.Double);
            foreach (var emit in steps) emit(il, locals);
        });

        bool Declare(Token name, Expr initializer, bool mutable)
        {
            if (name.Lexeme == "arguments" || types.GetValueBinding(name) is not { } binding ||
                !Visit(initializer) || !slots.TryAdd(binding, (slots.Count, mutable)))
                return false;
            Store(slots[binding].Index);
            return true;
        }

        void Store(int index) => steps.Add((il, locals) => il.Emit(OpCodes.Stloc, locals[index]));

        bool Visit(Expr expression)
        {
            if (--budget < 0) return false;
            switch (expression)
            {
                case Expr.Grouping group:
                    return Visit(group.Expression);
                case Expr.Literal { Value: double number }:
                    steps.Add((il, _) => il.Emit(OpCodes.Ldc_R8, number));
                    return true;
                case Expr.Variable variable when types.GetValueBinding(variable.Name) is { } binding &&
                    slots.TryGetValue(binding, out var slot) &&
                    closures.IsUncapturedFunctionBinding(variable, binding, types, requireParameter: binding == input):
                    if (binding == input) ++inputReads;
                    steps.Add((il, locals) => il.Emit(OpCodes.Ldloc, locals[slot.Index]));
                    return true;
                case Expr.Binary { Operator.Type: TokenType.PLUS or TokenType.MINUS or TokenType.STAR } binary:
                    if (!Visit(binary.Left) || !Visit(binary.Right)) return false;
                    var op = binary.Operator.Type switch
                    {
                        TokenType.PLUS => OpCodes.Add,
                        TokenType.MINUS => OpCodes.Sub,
                        _ => OpCodes.Mul
                    };
                    steps.Add((il, _) => il.Emit(op));
                    return true;
                case Expr.Await awaited:
                    var operand = awaited.Expression;
                    if (operand is Expr.Call { Optional: false, PreparedEvalStatements: null,
                        IsCapturedIntrinsicEval: false, Arguments: [var argument],
                        Callee: Expr.Get { Optional: false, Name.Lexeme: "resolve", Object: Expr.Variable promise } } &&
                        StablePrimitivePromiseThenAnalyzer.IsGlobalPromise(promise, types) &&
                        !ctx.HasVisibleValueBinding("Promise"))
                        operand = argument;
                    if (turns == 0 && operand is Expr.Variable read && types.GetValueBinding(read.Name) == input)
                        firstAwaitUsesInput = true;
                    if (!Visit(operand)) return false;
                    ++turns;
                    return true;
                default:
                    return false;
            }
        }
    }

    private MethodBuilder EmitStraightAwaitMethod(MethodBuilder stub, StraightAwait plan)
    {
        var loop = _privateNumericAwait ??= DefinePrivateNumericAwait();
        var prepare = _programType.DefineMethod($"<{stub.Name}>__PrepareAwait",
            MethodAttributes.Assembly | MethodAttributes.Static, _types.Boolean,
            [_types.Object, loop.Type.MakeByRefType()]);
        var il = prepare.GetILGenerator();
        var fallback = il.DefineLabel();
        var argument = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Stloc, argument);
        if (plan.CanUnwrapInput)
            EmitStraightAwaitInput(il, argument, fallback);
        il.Emit(OpCodes.Ldloc, argument);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brfalse, fallback);
        var value = il.DeclareLocal(_types.Double);
        il.Emit(OpCodes.Ldloc, argument);
        il.Emit(OpCodes.Unbox_Any, _types.Double);
        il.Emit(OpCodes.Stloc, value);

        var ready = il.DefineLabel();
        var state = il.DeclareLocal(loop.Type);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldind_Ref);
        il.Emit(OpCodes.Stloc, state);
        il.Emit(OpCodes.Ldloc, state);
        il.Emit(OpCodes.Brtrue, ready);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Newobj, loop.Constructor);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stloc, state);
        il.Emit(OpCodes.Stind_Ref);
        il.MarkLabel(ready);
        il.Emit(OpCodes.Ldloc, state);
        plan.EmitResult(il, value);
        il.Emit(OpCodes.Stfld, loop.Fields.Value);

        // Use the terminal job of a zero-link chain for the first await.
        // Each additional await enqueues that same job once more.
        foreach (var field in new[] { loop.IsAwait, loop.Fields.Index, loop.Fields.Count })
        {
            il.Emit(OpCodes.Ldloc, state);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stfld, field);
        }
        il.Emit(OpCodes.Ldloc, state);
        il.Emit(OpCodes.Ldc_I4, plan.Turns - 1);
        il.Emit(OpCodes.Stfld, loop.ExtraTurns);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(fallback);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        return prepare;
    }

    // The only observable input read must be the first await. A later await
    // of the same task could see a newly installed constructor getter.
    private void EmitStraightAwaitInput(ILGenerator il, LocalBuilder argument, Label fallback)
    {
        var promise = _runtime.RequirePromise();
        var primitive = il.DefineLabel();
        var task = il.DeclareLocal(_types.TaskOfObject);
        il.Emit(OpCodes.Ldloc, argument);
        il.Emit(OpCodes.Isinst, _types.TaskOfObject);
        il.Emit(OpCodes.Stloc, task);
        il.Emit(OpCodes.Ldloc, task);
        il.Emit(OpCodes.Brfalse, primitive);
        il.Emit(OpCodes.Volatile);
        il.Emit(OpCodes.Ldsfld, promise.MayHaveTaskMetadata);
        il.Emit(OpCodes.Brtrue, fallback);
        il.Emit(OpCodes.Ldloc, task);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.TaskOfObject, "IsCompletedSuccessfully"));
        il.Emit(OpCodes.Brfalse, fallback);
        // Preserve the pending batch if a worker settlement has not reached
        // the guest loop yet, even if the CLR task is already complete.
        il.Emit(OpCodes.Ldloc, task);
        il.Emit(OpCodes.Call, promise.CanEnqueueReaction);
        il.Emit(OpCodes.Brfalse, fallback);
        il.Emit(OpCodes.Ldloc, task);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.TaskOfObject, "Result"));
        il.Emit(OpCodes.Stloc, argument);
        il.MarkLabel(primitive);
    }
}
