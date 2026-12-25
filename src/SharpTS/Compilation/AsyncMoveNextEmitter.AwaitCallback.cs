using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public partial class AsyncMoveNextEmitter
{
    private FieldBuilder? _awaitCallback;
    private MethodBuilder? _invokeAwaitCallback;
    private MethodBuilder? _bindAwaitCallback;

    // Cache only the call target. Invoke it on every trip, then let the ordinary
    // await coerce the actual value and schedule the continuation.
    private protected override Label? EmitAwaitCallback(Expr.Await awaited, FieldBuilder parameter)
    {
        if (Ctx.ResolveDirectAwait == null || Ctx.RuntimeFeatures is not { UsesArguments: false } ||
            _awaitSum is not { } sum || !ReferenceEquals(sum.Operand, awaited) ||
            sum.Loop.Initializer is not Stmt.Var counter ||
            !_builder.HoistedLocals.TryGetValue(counter.Name.Lexeme, out var index) || index.FieldType != Types.Double)
            return null;

        _awaitCallback ??= DefineStateMachineField("<>awaitCallback", typeof(Func<object>));
        _bindAwaitCallback ??= DefineAwaitCallbackBinder();
        _invokeAwaitCallback ??= DefineAwaitCallbackInvoke();
        var fallback = IL.DefineLabel();
        var call = IL.DefineLabel();
        var invoked = IL.DefineLabel();
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldfld, _awaitCallback);
        IL.Emit(OpCodes.Brtrue, call);
        // Avoid allocating a delegate for short loops. The parameter cannot
        // be reassigned inside this single-expression loop. Clear it on exit.
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldfld, index);
        IL.Emit(OpCodes.Ldc_R8, 16d);
        IL.Emit(OpCodes.Bne_Un, fallback);
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldfld, parameter);
        IL.Emit(OpCodes.Call, _bindAwaitCallback);
        IL.Emit(OpCodes.Stfld, _awaitCallback);
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldfld, _awaitCallback);
        IL.Emit(OpCodes.Brfalse, fallback);
        IL.MarkLabel(call);
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldfld, _awaitCallback);
        IL.Emit(OpCodes.Call, _invokeAwaitCallback);
        IL.Emit(OpCodes.Br, invoked);
        IL.MarkLabel(fallback);
        return invoked;
    }

    private MethodBuilder DefineAwaitCallbackBinder()
    {
        var helper = _builder.StateMachineType.DefineMethod("<>tryBindCallback",
            MethodAttributes.Private | MethodAttributes.Static, typeof(Func<object>), [Types.Object]);
        var il = helper.GetILGenerator();
        var miss = il.DefineLabel();
        var values = Ctx.Runtime!.FunctionValues;
        var fn = il.DeclareLocal(values.Type);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, values.Type);
        il.Emit(OpCodes.Stloc, fn);
        il.Emit(OpCodes.Ldloc, fn);
        il.Emit(OpCodes.Brfalse, miss);
        foreach (var field in new[] { values.ParamCountField, values.ExpectsThisField, values.CapturesArgumentsField })
        {
            il.Emit(OpCodes.Ldloc, fn);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Brtrue, miss);
        }
        var target = il.DeclareLocal(Types.Object);
        var method = il.DeclareLocal(Types.MethodInfo);
        il.Emit(OpCodes.Ldloc, fn);
        il.Emit(OpCodes.Call, values.GetTarget);
        il.Emit(OpCodes.Stloc, target);
        if (Ctx.PrivateNumericAwait is { } loop)
        {
            // Leave private numeric forwarders on their existing await path.
            il.Emit(OpCodes.Ldloc, target);
            il.Emit(OpCodes.Isinst, loop.Source);
            il.Emit(OpCodes.Brtrue, miss);
        }
        il.Emit(OpCodes.Ldloc, fn);
        il.Emit(OpCodes.Call, values.GetMethodInfo);
        il.Emit(OpCodes.Stloc, method);

        // Generic functions keep the open method as their JS identity. Only
        // the ordinary invoker knows which closed implementation to call.
        il.Emit(OpCodes.Ldloc, method);
        il.Emit(OpCodes.Callvirt, typeof(MethodBase).GetProperty(nameof(MethodBase.ContainsGenericParameters))!.GetMethod!);
        il.Emit(OpCodes.Brtrue, miss);

        // Only bind a generated static function or its exact display class.
        var getModule = typeof(MemberInfo).GetProperty(nameof(MemberInfo.Module))!.GetMethod!;
        il.Emit(OpCodes.Ldloc, method);
        il.Emit(OpCodes.Callvirt, getModule);
        il.Emit(OpCodes.Ldtoken, values.Type);
        il.Emit(OpCodes.Call, Types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Callvirt, getModule);
        il.Emit(OpCodes.Bne_Un, miss);
        il.Emit(OpCodes.Ldloc, method);
        il.Emit(OpCodes.Callvirt, typeof(MethodBase).GetProperty(nameof(MethodBase.IsStatic))!.GetMethod!);
        il.Emit(OpCodes.Ldloc, target);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Bne_Un, miss);
        var bind = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, target);
        il.Emit(OpCodes.Brfalse, bind);
        il.Emit(OpCodes.Ldloc, target);
        il.Emit(OpCodes.Callvirt, typeof(object).GetMethod(nameof(GetType))!);
        il.Emit(OpCodes.Ldloc, method);
        il.Emit(OpCodes.Callvirt, typeof(MemberInfo).GetProperty(nameof(MemberInfo.DeclaringType))!.GetMethod!);
        il.Emit(OpCodes.Bne_Un, miss);
        il.MarkLabel(bind);
        il.Emit(OpCodes.Ldtoken, typeof(Func<object>));
        il.Emit(OpCodes.Call, Types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Ldloc, target);
        il.Emit(OpCodes.Ldloc, method);
        il.Emit(OpCodes.Ldc_I4_0);
        // Select the MethodInfo overload statically so the trimmer does not
        // root the unrelated string-based CreateDelegate overloads.
        Func<Type, object?, MethodInfo, bool, Delegate?> create = Delegate.CreateDelegate;
        il.Emit(OpCodes.Call, create.Method);
        il.Emit(OpCodes.Castclass, typeof(Func<object>));
        il.Emit(OpCodes.Ret);
        il.MarkLabel(miss);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);
        return helper;
    }

    private MethodBuilder DefineAwaitCallbackInvoke()
    {
        var helper = _builder.StateMachineType.DefineMethod("<>invokeCallback",
            MethodAttributes.Private | MethodAttributes.Static, Types.Object, [typeof(Func<object>)]);
        helper.SetCustomAttribute(Types.GetDefaultConstructor(typeof(System.Diagnostics.StackTraceHiddenAttribute)),
            CustomAttributeEncoder.EmptyBlob);
        var il = helper.GetILGenerator();
        var runtime = Ctx.Runtime!;
        RuntimeEmitter.EmitStackGuard(il, new(runtime.Cancellation.Check, runtime.Errors));
        var previous = il.DeclareLocal(Types.Object);
        var result = il.DeclareLocal(Types.Object);
        var receiver = runtime.FunctionValues.CurrentThisField;
        il.Emit(OpCodes.Ldsfld, receiver);
        il.Emit(OpCodes.Stloc, previous);
        il.Emit(OpCodes.Ldsfld, runtime.Sentinels.UndefinedInstance);
        il.Emit(OpCodes.Stsfld, receiver);
        il.BeginExceptionBlock();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, typeof(Func<object>).GetMethod("Invoke")!);
        il.Emit(OpCodes.Stloc, result);
        il.BeginFinallyBlock();
        il.Emit(OpCodes.Ldloc, previous);
        il.Emit(OpCodes.Stsfld, receiver);
        il.EndExceptionBlock();
        var done = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Isinst, Types.TaskOfObject);
        il.Emit(OpCodes.Brtrue, done);
        ClrNumericInteropEmitter.EmitNormalizeBoxed(il, Types);
        il.MarkLabel(done);
        il.Emit(OpCodes.Ret);
        return helper;
    }
}
