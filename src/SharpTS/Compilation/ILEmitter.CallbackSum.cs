using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

internal static class CallbackSum
{
    internal static (Token Target, Expr.Variable Prior, Expr.Variable Callback)? Match(Stmt.For loop)
    {
        var body = loop.Body is Stmt.Block { Statements: [var only] } ? only : loop.Body;
        return body is Stmt.Expression { Expr: Expr.Assign
            { IsVarRedeclaration: false, IsLexicalInitialization: false, Name: var target, Value: Expr.Binary
            { Left: Expr.Variable prior, Operator.Type: TokenType.PLUS, Right: Expr.Call
            { Optional: false, Callee: Expr.Variable callback, Arguments.Count: 0,
                PreparedEvalStatements: null, IsCapturedIntrinsicEval: false } } } }
            ? (target, prior, callback) : null;
    }

    // The display class owns the loop so the emitter can reuse the arrow's
    // capture resolution. A null result means no callback has been invoked.
    internal static MethodBuilder Define(ModuleBuilder module, TypeProvider types)
    {
        var source = EmitTypeDefinitions.DefineType(module, "$ICallbackSum",
            TypeAttributes.Interface | TypeAttributes.Abstract);
        var method = source.DefineMethod("TrySum",
            MethodAttributes.Public | MethodAttributes.Abstract | MethodAttributes.Virtual | MethodAttributes.NewSlot,
            types.Object, [types.MethodInfo, types.Double, types.Double]);
        source.CreateType();
        return method;
    }

    internal static (MethodBuilder Sum, FieldBuilder Expected) Implement(
        TypeBuilder display, MethodBuilder contract, MethodBuilder invoke, TypeProvider types)
    {
        EmitTypeDefinitions.AddInterfaceImplementation(display, contract.DeclaringType!);
        // GetMethodFromHandle can allocate even after warmup. All instances
        // of this sealed display class use the same original Invoke method.
        var expected = display.DefineField("$sumInvoke", types.MethodInfo,
            FieldAttributes.Static | FieldAttributes.Private | FieldAttributes.InitOnly);
        var init = display.DefineTypeInitializer().GetILGenerator();
        types.EmitLoadMethodInfoViaHandle(init, invoke);
        init.Emit(OpCodes.Stsfld, expected);
        init.Emit(OpCodes.Ret);
        var sum = display.DefineMethod("TrySum",
            MethodAttributes.Private | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot,
            types.Object, [types.MethodInfo, types.Double, types.Double]);
        sum.SetCustomAttribute(types.GetDefaultConstructor(typeof(System.Diagnostics.StackTraceHiddenAttribute)),
            CustomAttributeEncoder.EmptyBlob);
        display.DefineMethodOverride(sum, contract);
        return (sum, expected);
    }
}

public partial class ILEmitter
{
    // Only an uncaptured accumulator and bound can be kept across guest calls.
    // A catch or finally in this function could observe a partial sum on throw.
    private Label? EmitGuardedCallbackSum(Stmt.For loop, AscendingIntegerLoop? ascending)
    {
        if (ascending is not { From: 0, Bound: Expr.Variable bound } ||
            _ctx.Locals.SymbolSink != null || _staticEvalCompletionCapture != null ||
            _ctx.ExceptionBlockDepth != 0 || _ctx.TypeMap is not { } types || _ctx.Runtime is not { } runtime ||
            CallbackSum.Match(loop) is not { } plan ||
            _ctx.ArrowBoxedAdapters.CallbackSum is not { } contract ||
            types.GetValueBinding(plan.Target) != types.GetValueBinding(plan.Prior.Name) || types.IsConstBinding(plan.Target) ||
            GetPrivateLoopLocal(plan.Prior) is not { } accumulator || accumulator.LocalType != _ctx.Types.Object ||
            GetPrivateLoopLocal(bound) is not { } limit || limit.LocalType != _ctx.Types.Double ||
            !IsPlainLoopParameter(plan.Callback, _ctx.Types.Object, out int parameter))
            return null;

        var fallback = IL.DefineLabel();
        var complete = _ctx.ILBuilder.DefineLabel("callback_sum_complete");
        var wrapper = IL.DeclareLocal(runtime.FunctionValues.Type);
        var closure = IL.DeclareLocal(contract.DeclaringType!);
        var result = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Ldloc, limit);
        IL.Emit(OpCodes.Ldc_R8, 0d);
        IL.Emit(OpCodes.Ble_Un, fallback);
        IL.Emit(OpCodes.Ldloc, limit);
        IL.Emit(OpCodes.Ldc_R8, (double)MaxSafeInteger);
        IL.Emit(OpCodes.Bgt, fallback);
        IL.Emit(OpCodes.Ldloc, accumulator);
        IL.Emit(OpCodes.Isinst, _ctx.Types.Double);
        IL.Emit(OpCodes.Brfalse, fallback);
        IL.Emit(OpCodes.Ldarg, parameter);
        IL.Emit(OpCodes.Isinst, wrapper.LocalType);
        IL.Emit(OpCodes.Stloc, wrapper);
        IL.Emit(OpCodes.Ldloc, wrapper);
        IL.Emit(OpCodes.Brfalse, fallback);
        IL.Emit(OpCodes.Ldloc, wrapper);
        IL.Emit(OpCodes.Call, runtime.FunctionValues.GetTarget);
        IL.Emit(OpCodes.Isinst, closure.LocalType);
        IL.Emit(OpCodes.Stloc, closure);
        IL.Emit(OpCodes.Ldloc, closure);
        IL.Emit(OpCodes.Brfalse, fallback);

        // A bare call supplies undefined even when the caller itself has a
        // receiver. Preserve the same thread-local scope as InvokeWithThis.
        var receiver = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Ldsfld, runtime.FunctionValues.CurrentThisField);
        IL.Emit(OpCodes.Stloc, receiver);
        IL.Emit(OpCodes.Ldsfld, runtime.Sentinels.UndefinedInstance);
        IL.Emit(OpCodes.Stsfld, runtime.FunctionValues.CurrentThisField);
        IL.BeginExceptionBlock();
        IL.Emit(OpCodes.Ldloc, closure);
        IL.Emit(OpCodes.Ldloc, wrapper);
        IL.Emit(OpCodes.Call, runtime.FunctionValues.GetMethodInfo);
        IL.Emit(OpCodes.Ldloc, accumulator);
        IL.Emit(OpCodes.Unbox_Any, _ctx.Types.Double);
        IL.Emit(OpCodes.Ldloc, limit);
        IL.Emit(OpCodes.Callvirt, contract);
        IL.Emit(OpCodes.Stloc, result);
        IL.BeginFinallyBlock();
        IL.Emit(OpCodes.Ldloc, receiver);
        IL.Emit(OpCodes.Stsfld, runtime.FunctionValues.CurrentThisField);
        IL.EndExceptionBlock();
        IL.Emit(OpCodes.Ldloc, result);
        IL.Emit(OpCodes.Brfalse, fallback);
        IL.Emit(OpCodes.Ldloc, result);
        IL.Emit(OpCodes.Stloc, accumulator);
        IL.Emit(OpCodes.Br, complete);
        IL.MarkLabel(fallback);
        SetStackUnknown();
        return complete;
    }

    internal void EmitCallbackSumBody(FieldBuilder expected, Expr expression)
    {
        // A managed wrapper can pair the same target with a different method.
        var ready = IL.DefineLabel();
        IL.Emit(OpCodes.Ldarg_1);
        IL.Emit(OpCodes.Ldsfld, expected);
        IL.Emit(OpCodes.Beq, ready);
        IL.Emit(OpCodes.Ldnull);
        IL.Emit(OpCodes.Ret);
        IL.MarkLabel(ready);
        var runtime = _ctx.Runtime!;
        RuntimeEmitter.EmitStackGuard(IL, new(runtime.Cancellation.Check, runtime.Errors));
        var index = IL.DeclareLocal(_ctx.Types.Int64);
        var total = IL.DeclareLocal(_ctx.Types.Double);
        var term = IL.DeclareLocal(_ctx.Types.Double);
        var start = IL.DefineLabel();
        var finish = IL.DefineLabel();
        IL.Emit(OpCodes.Ldarg_2);
        IL.Emit(OpCodes.Stloc, total);
        IL.Emit(OpCodes.Ldc_I8, 0L);
        IL.Emit(OpCodes.Stloc, index);
        IL.MarkLabel(start);
        EmitCancellationCheck();
        IL.Emit(OpCodes.Ldloc, index);
        IL.Emit(OpCodes.Conv_R8);
        IL.Emit(OpCodes.Ldarg_3);
        IL.Emit(OpCodes.Bge_Un, finish);
        // Evaluate every call with the current captures, in source order.
        EmitExpression(expression);
        IL.Emit(OpCodes.Stloc, term);
        IL.Emit(OpCodes.Ldloc, total);
        IL.Emit(OpCodes.Ldloc, term);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, total);
        IL.Emit(OpCodes.Ldloc, index);
        IL.Emit(OpCodes.Ldc_I8, 1L);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, index);
        IL.Emit(OpCodes.Br, start);
        IL.MarkLabel(finish);
        IL.Emit(OpCodes.Ldloc, total);
        IL.Emit(OpCodes.Box, _ctx.Types.Double);
        IL.Emit(OpCodes.Ret);
    }
}
