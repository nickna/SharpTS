using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public partial class ILCompiler
{
    // A complete, private chain ending in return await needs one public task.
    // Keep the ordinary state machine for any observable work or dynamic bound.
    private void EmitNumericPromiseLoopEntry(MethodBuilder stub, Stmt.Function function, CompilationContext ctx)
    {
        if (EmitDebugSymbols || !ctx.StablePromiseIntrinsics || ctx.Runtime?.Promise is null ||
            ctx.Runtime.EventLoop.Hosted is not null || ctx.Runtime.Vm is not null ||
            ctx.RuntimeFeatures?.UsesWithEnvironment == true ||
            ctx.HasVisibleValueBinding("Promise") || ctx.TypeMap is not { } types ||
            stub.GetParameters() is not [var arg] || arg.ParameterType != _types.Object ||
            function.Decorators is { Count: > 0 } ||
            function.Parameters is not [{ IsRest: false, IsOptional: false, DefaultValue: null,
                HasBindingExpressions: false, DestructuredProperties: null } parameter] ||
            function.Body is not [
                Stmt.Var { IsVar: false, IsSourceConst: false, IsDeclare: false, Initializer: Expr.Call
                {
                    Optional: false, Callee: Expr.Get { Optional: false, Name.Lexeme: "resolve",
                        Object: Expr.Variable constructor },
                    Arguments: [Expr.Literal { Value: double seed }]
                }} chain,
                Stmt.For
                {
                    Initializer: Stmt.Var { IsVar: false, IsSourceConst: false, IsDeclare: false,
                        Initializer: Expr.Literal { Value: 0d } } counter,
                    Condition: Expr.Binary { Operator.Type: TokenType.LESS, Left: Expr.Variable index,
                        Right: Expr.Variable bound },
                    Increment: Expr.PostfixIncrement { Operator.Type: TokenType.PLUS_PLUS, Operand: Expr.Variable next }
                } loop,
                Stmt.Return { Value: Expr.Await { Expression: Expr.Variable final } awaited }
            ] ||
            !StablePrimitivePromiseThenAnalyzer.IsGlobalPromise(constructor, types) ||
            !types.IsStableNumericStateMachineLocal(counter) ||
            !types.TryGetStablePrimitivePromiseAwait(awaited, out var handlers) ||
            handlers is not [var handler] ||
            types.GetValueBinding(parameter.Name) is not { } parameterBinding ||
            types.GetValueBinding(bound.Name) != parameterBinding ||
            types.GetValueBinding(counter.Name) is not { } counterBinding ||
            types.GetValueBinding(index.Name) != counterBinding || types.GetValueBinding(next.Name) != counterBinding ||
            types.GetValueBinding(chain.Name) != types.GetValueBinding(final.Name))
            return;

        var body = loop.Body is Stmt.Block { Statements: [var only] } ? only : loop.Body;
        if (body is not Stmt.Expression { Expr: Expr.Assign
            {
                IsVarRedeclaration: false, IsLexicalInitialization: false,
                Value: Expr.Call { Callee: Expr.Get method, Arguments: [Expr.ArrowFunction arrow] }
            }} ||
            !types.IsStablePrimitivePromiseThen(method) || !ReferenceEquals(arrow, handler) ||
            !ctx.ArrowMethods.TryGetValue(handler, out var callback) ||
            callback.ReturnType != _types.Double || callback.GetParameters() is not [var input] ||
            input.ParameterType != _types.Double ||
            StablePrimitivePromiseThenAnalyzer.GetNumericAddend(handler, types) is not { } operand)
            return;

        double literal = 0;
        bool useIndex = operand is Expr.Variable;
        if (operand is Expr.Literal { Value: double addend })
            literal = addend;
        else if (operand is not Expr.Variable capture || types.GetValueBinding(capture.Name) != counterBinding)
            return;

        var il = stub.GetILGenerator();
        var fallback = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        EmitNumericLinkCount(il, ctx.Runtime, fallback);
        il.Emit(OpCodes.Ldc_R8, seed);
        il.Emit(OpCodes.Ldc_R8, literal);
        il.Emit(useIndex ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, ctx.Runtime.RequirePromise().StartNumericChain);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(fallback);

        if (_numericForwarders.TryGetValue(stub, out var forwarders))
            foreach (var forwarder in forwarders)
                EmitNumericForwarder(forwarder, seed, literal, useIndex);
    }

    // Consume a boxed bound. On success leave the exact link count on the stack.
    private void EmitNumericLinkCount(ILGenerator il, EmittedRuntime runtime, Label fallback)
    {
        var limit = il.DeclareLocal(_types.Double);
        var boxed = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Stloc, boxed);
        il.Emit(OpCodes.Ldloc, boxed);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brfalse, fallback);
        il.Emit(OpCodes.Ldloc, boxed);
        il.Emit(OpCodes.Unbox_Any, _types.Double);
        il.Emit(OpCodes.Stloc, limit);
        il.Emit(OpCodes.Ldloc, limit);
        il.Emit(OpCodes.Ldc_R8, (double)int.MaxValue);
        il.Emit(OpCodes.Bgt, fallback);

        // Count the links synchronously, retaining every loop cancellation
        // poll. No guest code or job is published before the fast path commits,
        // so cancellation can take the normal async exception path.
        var count = il.DeclareLocal(_types.Int32);
        var check = il.DefineLabel();
        var start = il.DefineLabel();
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, count);
        il.MarkLabel(check);
        il.Emit(OpCodes.Volatile);
        il.Emit(OpCodes.Ldsfld, runtime.Cancellation.Requested);
        il.Emit(OpCodes.Brtrue, fallback);
        il.Emit(OpCodes.Ldloc, count);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Ldloc, limit);
        il.Emit(OpCodes.Bge_Un, start);
        il.Emit(OpCodes.Ldloc, count);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, count);
        il.Emit(OpCodes.Br, check);
        il.MarkLabel(start);
        il.Emit(OpCodes.Ldloc, count);
    }
}
