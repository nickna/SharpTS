using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

internal sealed record PrivateNumericAwait(
    TypeBuilder Type, TypeBuilder Source, MethodBuilder Prepare, MethodBuilder TryStart, NumericReactionFields Fields);

public partial class ILCompiler
{
    private sealed record NumericForwarder(TypeBuilder Display, MethodBuilder Invoke, FieldBuilder? Owner, FieldBuilder Bound,
        FieldBuilder? Live, FieldBuilder? Original);

    private readonly Dictionary<MethodBuilder, List<NumericForwarder>> _numericForwarders = [];
    private PrivateNumericAwait? _privateNumericAwait;

    // A synchronous forwarding arrow cannot observe the returned task. Record
    // candidates here, but only implement the interface once the *callee's*
    // module and numeric loop have passed the public stub's complete proof.
    private void RegisterNumericForwarder(CompilationContext ctx, Expr.ArrowFunction arrow,
        MethodBuilder invoke, TypeBuilder display)
    {
        if (EmitDebugSymbols || _hosted || _nativeAotProjectOutput || !ctx.StablePromiseIntrinsics ||
            ctx.Runtime?.Promise is null || ctx.Runtime.Vm != null || ctx.RuntimeFeatures?.UsesWithEnvironment == true ||
            arrow is not { Parameters.Count: 0, HasOwnThis: false, IsAsync: false, IsGenerator: false, Name: null,
                ExpressionBody: Expr.Call { Optional: false, Callee: Expr.Variable callee,
                    PreparedEvalStatements: null, IsCapturedIntrinsicEval: false, Arguments: [Expr.Variable argument] } } ||
            invoke.GetParameters().Length != 0 || invoke.ReturnType != _types.Object ||
            ctx.CapturedFields is not { } fields ||
            !UsesPlainStorage(argument.Name.Lexeme) || !UsesPlainStorage(callee.Name.Lexeme) ||
            ctx.TypeMap is not { } types || types.GetValueBinding(callee.Name) is not { } binding)
            return;

        MethodBuilder stub;
        FieldBuilder? original = null;
        string name = callee.Name.Lexeme;
        if (ctx.CapturedFunctionLocals?.Contains(ctx.ResolveFunctionDCFieldName(name)) == true)
            return;

        // Mirror LocalVariableResolver's precedence. A display can have a
        // stale fallback copy as well as the enclosing function's live slot.
        FieldBuilder? owner = null;
        string boundName = argument.Name.Lexeme;
        string storage = ctx.ResolveFunctionDCFieldName(boundName);
        FieldBuilder? bound;
        if (ctx.CapturedFunctionLocals?.Contains(storage) == true)
        {
            owner = ctx.CurrentArrowFunctionDCField;
            if (owner == null) return;
            bound = ctx.FunctionDisplayClassFields?.GetValueOrDefault(storage);
        }
        else
            bound = fields.GetValueOrDefault(boundName);
        if (bound?.FieldType != _types.Object)
            return;

        if (ctx.TopLevelStaticVars?.GetValueOrDefault(name) is { } live)
        {
            if (fields.ContainsKey(name) || ctx.CapturedTopLevelVars?.Contains(name) == true ||
                ctx.ResolveNamespaceVariableField(name) != null ||
                _closures.Analyzer.IsTopLevelBlockScopedCapture(arrow, name) ||
                !_unaryAsyncExports.TryGetValue(live, out var export) ||
                _closures.Analyzer.GetCaptureSource(arrow, name) != null)
                return;
            stub = export.Method;
            original = export.Original;
        }
        else
        {
            if (!ctx.Functions.TryGetValue(ctx.ResolveFunctionName(name), out var local) ||
                !_async.Functions.TryGetValue(local.Name, out var declaration) ||
                !_stableSelfCallFunctions.Contains(declaration) || types.GetValueBinding(declaration.Name) != binding)
                return;
            stub = local;
        }
        if (!_async.Functions.TryGetValue(stub.Name, out var function) ||
            function.Body is not [Stmt.Var, Stmt.For, Stmt.Return { Value: Expr.Await }])
            return;

        _privateNumericAwait ??= DefinePrivateNumericAwait();
        if (!_numericForwarders.TryGetValue(stub, out var list))
            _numericForwarders.Add(stub, list = []);
        list.Add(new(display, invoke, owner, bound, ctx.TopLevelStaticVars?.GetValueOrDefault(name), original));

        bool UsesPlainStorage(string variable) =>
            !ctx.HasLoopBodyBindingAccess(variable) &&
            ctx.CellCapturedFieldNames?.Contains(variable) != true &&
            ctx.ParentArrowCapturedLocals?.Contains(variable) != true &&
            ctx.ExtraArrowScopeBindings?.ContainsKey(variable) != true;
    }

    private void EmitNumericForwarder(NumericForwarder arrow, double seed, double literal, bool useIndex)
    {
        var loop = _privateNumericAwait!;
        var display = arrow.Display;
        EmitTypeDefinitions.AddInterfaceImplementation(display, loop.Source);
        // A managed caller can wrap another method with this same target.
        var expected = display.DefineField("$numericInvoke", _types.MethodInfo,
            FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.InitOnly);
        var init = display.DefineTypeInitializer().GetILGenerator();
        init.Emit(OpCodes.Ldtoken, arrow.Invoke);
        init.Emit(OpCodes.Call, _types.MethodBaseGetMethodFromHandle);
        init.Emit(OpCodes.Castclass, _types.MethodInfo);
        init.Emit(OpCodes.Stsfld, expected);
        init.Emit(OpCodes.Ret);

        var prepare = display.DefineMethod("TryPrepareNumericAwait",
            MethodAttributes.Private | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot,
            _types.Boolean, [_types.MethodInfo, loop.Type]);
        display.DefineMethodOverride(prepare, loop.Prepare);
        var il = prepare.GetILGenerator();
        var fallback = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldsfld, expected);
        il.Emit(OpCodes.Bne_Un, fallback);
        if (arrow.Live != null)
        {
            il.Emit(OpCodes.Ldsfld, arrow.Original!);
            il.Emit(OpCodes.Brfalse, fallback);
            il.Emit(OpCodes.Ldsfld, arrow.Live);
            il.Emit(OpCodes.Ldsfld, arrow.Original!);
            il.Emit(OpCodes.Bne_Un, fallback);
        }
        RuntimeEmitter.EmitStackGuard(il, new(_runtime.Cancellation.Check, _runtime.Errors));
        if (arrow.Owner != null)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, arrow.Owner);
            il.Emit(OpCodes.Brfalse, fallback);
        }
        il.Emit(OpCodes.Ldarg_0);
        if (arrow.Owner != null)
            il.Emit(OpCodes.Ldfld, arrow.Owner);
        il.Emit(OpCodes.Ldfld, arrow.Bound);
        EmitNumericLinkCount(il, _runtime, fallback);
        var count = il.DeclareLocal(_types.Int32);
        il.Emit(OpCodes.Stloc, count);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldloc, count);
        il.Emit(OpCodes.Stfld, loop.Fields.Count);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stfld, loop.Fields.Index);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_R8, seed);
        il.Emit(OpCodes.Stfld, loop.Fields.Value);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_R8, literal);
        il.Emit(OpCodes.Stfld, loop.Fields.Literal);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(useIndex ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stfld, loop.Fields.UseIndex);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(fallback);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
    }

    // Owned by one awaiting state machine, never a public Promise. One await
    // at a time can use the storage, including across different call sites.
    private PrivateNumericAwait DefinePrivateNumericAwait()
    {
        var type = EmitTypeDefinitions.DefineType(_moduleBuilder, "$PrivateNumericAwaiter",
            TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit, typeof(object), [typeof(ICriticalNotifyCompletion)]);
        var source = EmitTypeDefinitions.DefineType(_moduleBuilder, "$INumericAwaitSource",
            TypeAttributes.Interface | TypeAttributes.Abstract);
        var prepare = source.DefineMethod("TryPrepareNumericAwait",
            MethodAttributes.Public | MethodAttributes.Abstract | MethodAttributes.Virtual | MethodAttributes.NewSlot,
            _types.Boolean, [_types.MethodInfo, type]);
        var fields = new NumericReactionFields(type);
        var resume = type.DefineField("_resume", typeof(Action), FieldAttributes.Private);
        var run = type.DefineMethod("RunOne", MethodAttributes.Private, typeof(void), Type.EmptyTypes);
        var ctor = type.DefineConstructor(MethodAttributes.Private, CallingConventions.Standard, Type.EmptyTypes);
        var il = ctor.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, _types.GetDefaultConstructor(typeof(object)));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldftn, run);
        il.Emit(OpCodes.Newobj, typeof(Action).GetConstructor([typeof(object), typeof(IntPtr)])!);
        il.Emit(OpCodes.Stfld, fields.Run);
        il.Emit(OpCodes.Ret);

        var start = type.DefineMethod("TryStart", MethodAttributes.Assembly | MethodAttributes.Static,
            _types.Boolean, [_types.Object, type.MakeByRefType()]);
        il = start.GetILGenerator();
        var fail = il.DefineLabel();
        var ready = il.DefineLabel();
        var fn = il.DeclareLocal(_runtime.FunctionValues.Type);
        var target = il.DeclareLocal(source);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, fn.LocalType);
        il.Emit(OpCodes.Stloc, fn);
        il.Emit(OpCodes.Ldloc, fn);
        il.Emit(OpCodes.Brfalse, fail);
        il.Emit(OpCodes.Ldloc, fn);
        il.Emit(OpCodes.Callvirt, _runtime.FunctionValues.GetTarget);
        il.Emit(OpCodes.Isinst, source);
        il.Emit(OpCodes.Stloc, target);
        il.Emit(OpCodes.Ldloc, target);
        il.Emit(OpCodes.Brfalse, fail);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldind_Ref);
        il.Emit(OpCodes.Brtrue, ready);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Newobj, ctor);
        il.Emit(OpCodes.Stind_Ref);
        il.MarkLabel(ready);
        il.Emit(OpCodes.Ldloc, target);
        il.Emit(OpCodes.Ldloc, fn);
        il.Emit(OpCodes.Callvirt, _runtime.FunctionValues.GetMethodInfo);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldind_Ref);
        il.Emit(OpCodes.Callvirt, prepare);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(fail);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);

        var schedule = type.DefineMethod("UnsafeOnCompleted",
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot,
            typeof(void), [typeof(Action)]);
        type.DefineMethodOverride(schedule, typeof(ICriticalNotifyCompletion).GetMethod("UnsafeOnCompleted")!);
        type.DefineMethodOverride(schedule, typeof(INotifyCompletion).GetMethod("OnCompleted")!);
        il = schedule.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld, resume);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fields.Run);
        il.Emit(OpCodes.Call, _runtime.Microtasks.QueuePromiseJob);
        il.Emit(OpCodes.Ret);

        il = run.GetILGenerator();
        fields.EmitStep(il, _runtime);
        // The callee's return await job publishes by queuing the caller's
        // await job. Neither job can run synchronously, even with zero links.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, resume);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stfld, resume);
        il.Emit(OpCodes.Call, _runtime.Microtasks.QueuePromiseJob);
        il.Emit(OpCodes.Ret);
        source.CreateType();
        type.CreateType();
        return new(type, source, prepare, start, fields);
    }
}
