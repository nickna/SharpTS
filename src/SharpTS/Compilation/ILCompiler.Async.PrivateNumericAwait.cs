using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

internal sealed record PrivateNumericAwait(
    TypeBuilder Type, TypeBuilder Source, MethodBuilder Prepare, MethodBuilder TryStart, MethodBuilder GetResult,
    MethodBuilder GetBoxedResult, NumericReactionFields Fields, FieldBuilder IsAwait, FieldBuilder Limit, FieldBuilder ExtraTurns,
    ConstructorBuilder Constructor);

public partial class ILCompiler
{
    private enum NumericForwarderKind { ThenChain, AwaitSum, Immediate }

    private sealed record NumericForwarder(TypeBuilder Display, MethodBuilder Invoke, FieldBuilder? Owner, FieldBuilder Bound,
        FieldBuilder? Live, FieldBuilder? Original);

    private readonly Dictionary<MethodBuilder, List<NumericForwarder>> _numericForwarders = [];
    private PrivateNumericAwait? _privateNumericAwait;

    private bool CanUsePrivateAwait(CompilationContext ctx) =>
        !EmitDebugSymbols && !_hosted && !_nativeAotProjectOutput && ctx.StablePromiseIntrinsics &&
        ctx.Runtime is { Promise: not null, Vm: null, EventLoop.Hosted: null } &&
        ctx.RuntimeFeatures?.UsesWithEnvironment != true;

    // A synchronous forwarding arrow cannot observe the returned task. Record
    // candidates here, but only implement the interface once the callee's
    // module and body have passed the ordinary emitter's proof.
    private void RegisterNumericForwarder(CompilationContext ctx, Expr.ArrowFunction arrow,
        MethodBuilder invoke, TypeBuilder display)
    {
        if (!CanUsePrivateAwait(ctx) ||
            arrow is not { Parameters.Count: 0, HasOwnThis: false, IsAsync: false, IsGenerator: false, Name: null,
                ExpressionBody: Expr.Call { Optional: false, Callee: Expr.Variable callee,
                    PreparedEvalStatements: null, IsCapturedIntrinsicEval: false, Arguments: [Expr.Variable argument] } } ||
            invoke.GetParameters().Length != 0 || invoke.ReturnType != _types.Object ||
            ctx.CapturedFields is not { } fields ||
            !UsesPlainStorage(argument.Name.Lexeme) || !UsesPlainStorage(callee.Name.Lexeme) ||
            ctx.TypeMap is not { } types || types.GetValueBinding(callee.Name) is not { } binding)
            return;

        MethodBuilder stub;
        bool identity = false;
        MethodBuilder? immediate = null;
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
            if (!ctx.Functions.TryGetValue(ctx.ResolveFunctionName(name), out var local))
                return;
            identity = _async.StableNumericAsyncIdentities.TryGetValue(binding, out var exact) &&
                ReferenceEquals(exact, local);
            // Only a proven numeric expression can bypass the async stub's
            // exception handling and task construction. Use the real compiled
            // core, and only for an actual Double at the point of invocation.
            if (_async.StableSuspensionFreePrimitiveCores.TryGetValue(local.Name, out var core) &&
                core.ReturnType == _types.Double && core.GetParameters() is [var input] &&
                input.ParameterType == _types.Double &&
                _async.SuspensionFreePrimitiveFunctions.TryGetValue(local.Name, out var leaf) &&
                leaf.Body is [Stmt.Return] && types.GetValueBinding(leaf.Name) == binding &&
                PlanStraightAwait(leaf, ctx) is { Turns: 0 })
                immediate = core;
            if (!identity && immediate == null && (!_async.Functions.TryGetValue(local.Name, out var declaration) ||
                !_stableSelfCallFunctions.Contains(declaration) || types.GetValueBinding(declaration.Name) != binding))
                return;
            stub = local;
        }
        var forwarder = new NumericForwarder(display, invoke, owner, bound, ctx.TopLevelStaticVars?.GetValueOrDefault(name), original);
        if (identity || immediate != null)
        {
            // These stubs have no state-machine body to visit later.
            _privateNumericAwait ??= DefinePrivateNumericAwait();
            EmitNumericForwarder(forwarder, kind: NumericForwarderKind.Immediate, immediate: immediate);
            return;
        }
        if (!_async.Functions.TryGetValue(stub.Name, out var function) ||
            function.Decorators is { Count: > 0 } ||
            function.Parameters is not [{ IsRest: false, IsOptional: false, DefaultValue: null,
                HasBindingExpressions: false, DestructuredProperties: null }] ||
            function.Body is not [.., Stmt.Return { Value: not null }] ||
            // The final state is reserved for async return adoption.
            _async.Analyses[stub.Name].AwaitPointCount <= 1)
            return;

        _privateNumericAwait ??= DefinePrivateNumericAwait();
        if (!_numericForwarders.TryGetValue(stub, out var list))
            _numericForwarders.Add(stub, list = []);
        list.Add(forwarder);

        bool UsesPlainStorage(string variable) =>
            !ctx.HasLoopBodyBindingAccess(variable) &&
            ctx.CellCapturedFieldNames?.Contains(variable) != true &&
            ctx.ParentArrowCapturedLocals?.Contains(variable) != true &&
            ctx.ExtraArrowScopeBindings?.ContainsKey(variable) != true;
    }

    private void EmitNumericForwarder(NumericForwarder arrow, double seed = 0, double literal = 0, bool useIndex = false,
        NumericForwarderKind kind = NumericForwarderKind.ThenChain, MethodBuilder? straight = null,
        MethodBuilder? immediate = null)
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
        // This proven helper can only prepare numbers. It cannot recurse into
        // guest code. The ordinary invocation on a miss retains its stack guard.
        il.Emit(OpCodes.Call, _runtime.Cancellation.Check);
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
        if (straight != null)
        {
            // TryStart has already initialized the caller's private slot.
            il.Emit(OpCodes.Ldarga_S, (byte)2);
            il.Emit(OpCodes.Call, straight);
            il.Emit(OpCodes.Ret);
            EmitFallback();
            return;
        }
        if (kind == NumericForwarderKind.ThenChain)
        {
            EmitNumericLinkCount(il, _runtime, fallback);
            var count = il.DeclareLocal(_types.Int32);
            il.Emit(OpCodes.Stloc, count);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldloc, count);
            il.Emit(OpCodes.Stfld, loop.Fields.Count);
        }
        else
        {
            // A ready loop tests its bound again after each suspension. Do
            // not count trips up front or coerce a potentially effectful value.
            var argument = il.DeclareLocal(_types.Object);
            il.Emit(OpCodes.Stloc, argument);
            il.Emit(OpCodes.Ldloc, argument);
            il.Emit(OpCodes.Isinst, _types.Double);
            il.Emit(OpCodes.Brfalse, fallback);
            if (kind == NumericForwarderKind.AwaitSum)
            {
                il.Emit(OpCodes.Ldloc, argument);
                il.Emit(OpCodes.Unbox_Any, _types.Double);
                il.Emit(OpCodes.Ldc_R8, (double)int.MaxValue);
                il.Emit(OpCodes.Bgt, fallback);
            }
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldloc, argument);
            il.Emit(OpCodes.Unbox_Any, _types.Double);
            if (immediate != null) il.Emit(OpCodes.Call, immediate);
            il.Emit(OpCodes.Stfld, kind == NumericForwarderKind.Immediate ? loop.Fields.Value : loop.Limit);
            if (kind == NumericForwarderKind.Immediate)
            {
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Ldc_R8, 0d);
                il.Emit(OpCodes.Stfld, loop.Limit);
            }
        }
        if (kind != NumericForwarderKind.Immediate)
        {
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
        }
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(kind == NumericForwarderKind.ThenChain ? OpCodes.Ldc_I4_0 : OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stfld, loop.IsAwait);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
        EmitFallback();

        void EmitFallback()
        {
            il.MarkLabel(fallback);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);
        }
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
        var isAwait = type.DefineField("_isAwait", _types.Boolean, FieldAttributes.Assembly);
        var limit = type.DefineField("_limit", _types.Double, FieldAttributes.Assembly);
        var extraTurns = type.DefineField("_extraTurns", _types.Int32, FieldAttributes.Assembly);
        var cancelled = type.DefineField("_cancelled", _types.Boolean, FieldAttributes.Private);
        var readyJob = type.DefineField("_readyJob", typeof(Action), FieldAttributes.Private);
        var resume = type.DefineField("_resume", typeof(Action), FieldAttributes.Private);
        var run = type.DefineMethod("RunOne", MethodAttributes.Private, typeof(void), Type.EmptyTypes);
        var add = type.DefineMethod("ResumeAddition", MethodAttributes.Private, typeof(void), Type.EmptyTypes);
        var ctor = type.DefineDefaultConstructor(MethodAttributes.Assembly);

        var start = type.DefineMethod("TryStart", MethodAttributes.Assembly | MethodAttributes.Static,
            _types.Boolean, [_types.Object, type.MakeByRefType()]);
        var il = start.GetILGenerator();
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
        var then = il.DefineLabel();
        var positive = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, isAwait);
        il.Emit(OpCodes.Brfalse, then);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, limit);
        il.Emit(OpCodes.Ldc_R8, 0d);
        il.Emit(OpCodes.Bgt, positive);
        // Zero trips (including NaN) and a numeric identity have no callee
        // suspension. The caller still gets its own turn in the Promise FIFO.
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, _runtime.Microtasks.QueuePromiseJob);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(positive);
        StartLoop(readyJob, add);
        il.MarkLabel(then);
        StartLoop(fields.Run, run);

        il = run.GetILGenerator();
        fields.EmitStep(il, _runtime);
        var terminal = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, extraTurns);
        il.Emit(OpCodes.Brfalse, terminal);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldfld, extraTurns);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stfld, extraTurns);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fields.Run);
        il.Emit(OpCodes.Call, _runtime.Microtasks.QueuePromiseJob);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(terminal);
        // The callee's return await job publishes by queuing the caller's
        // await job. Neither job can run synchronously, even with zero links.
        Publish(il);

        // A plain return publishes from the last addition itself. Re-test
        // cancellation and the original double bound on each loop backedge.
        il = add.GetILGenerator();
        fields.EmitAddition(il);
        var check = il.DefineLabel();
        var publish = il.DefineLabel();
        il.Emit(OpCodes.Volatile);
        il.Emit(OpCodes.Ldsfld, _runtime.Cancellation.Requested);
        il.Emit(OpCodes.Brfalse, check);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stfld, cancelled);
        il.Emit(OpCodes.Br, publish);
        il.MarkLabel(check);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fields.Index);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, limit);
        il.Emit(OpCodes.Bge_Un, publish);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, readyJob);
        il.Emit(OpCodes.Call, _runtime.Microtasks.QueuePromiseJob);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(publish);
        Publish(il);

        // Throw at the caller's await site, never in the scheduler callback.
        var result = type.DefineMethod("GetResult", MethodAttributes.Assembly, _types.Double, Type.EmptyTypes);
        il = result.GetILGenerator();
        var success = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, cancelled);
        il.Emit(OpCodes.Brfalse, success);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stfld, cancelled);
        il.Emit(OpCodes.Call, _runtime.Cancellation.BuildException);
        il.Emit(OpCodes.Throw);
        il.MarkLabel(success);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fields.Value);
        il.Emit(OpCodes.Ret);

        // The ordinary await path returns an object. Reuse the last immutable
        // number box in this caller, never the task or its identity. Compare
        // bits so that a change of sign at zero cannot return a stale result.
        var boxed = type.DefineField("_boxedValue", _types.Object, FieldAttributes.Private);
        var bits = typeof(BitConverter).GetMethod(nameof(BitConverter.DoubleToInt64Bits))!;
        var boxedResult = type.DefineMethod("GetBoxedResult", MethodAttributes.Assembly, _types.Object, Type.EmptyTypes);
        il = boxedResult.GetILGenerator();
        var value = il.DeclareLocal(_types.Double);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, result);
        il.Emit(OpCodes.Stloc, value);
        var refresh = il.DefineLabel();
        var done = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, boxed);
        il.Emit(OpCodes.Brfalse_S, refresh);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, boxed);
        il.Emit(OpCodes.Unbox_Any, _types.Double);
        il.Emit(OpCodes.Call, bits);
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Call, bits);
        il.Emit(OpCodes.Beq_S, done);
        il.MarkLabel(refresh);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Box, _types.Double);
        il.Emit(OpCodes.Stfld, boxed);
        il.MarkLabel(done);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, boxed);
        il.Emit(OpCodes.Ret);
        source.CreateType();
        type.CreateType();
        return new(type, source, prepare, start, result, boxedResult, fields, isAwait, limit, extraTurns, ctor);

        // Only allocate the delegates this caller actually uses. The first
        // job and every subsequent iteration reuse the same Action.
        void StartLoop(FieldBuilder job, MethodBuilder step)
        {
            var cached = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, resume);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, job);
            il.Emit(OpCodes.Brtrue_S, cached);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldftn, step);
            il.Emit(OpCodes.Newobj, typeof(Action).GetConstructor([typeof(object), typeof(IntPtr)])!);
            il.Emit(OpCodes.Stfld, job);
            il.MarkLabel(cached);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, job);
            il.Emit(OpCodes.Call, _runtime.Microtasks.QueuePromiseJob);
            il.Emit(OpCodes.Ret);
        }

        void Publish(ILGenerator body)
        {
            body.Emit(OpCodes.Ldarg_0);
            body.Emit(OpCodes.Ldfld, resume);
            body.Emit(OpCodes.Ldarg_0);
            body.Emit(OpCodes.Ldnull);
            body.Emit(OpCodes.Stfld, resume);
            body.Emit(OpCodes.Call, _runtime.Microtasks.QueuePromiseJob);
            body.Emit(OpCodes.Ret);
        }
    }
}
