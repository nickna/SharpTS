using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Diagnostics.Exceptions;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public abstract partial class AsyncFunctionMoveNextEmitter
{
    // Only one await can be active per state machine. Each caller can reuse
    // its private numeric awaiter across suspensions.
    private FieldBuilder? _numericAwaiter;
    private FieldBuilder? _awaitingNumber;

    // ---- The await suspension IL dance, shared by both async-function emitters (#1122) ----------
    //
    // The ~90-line sequence below — Promise/Task coercion → GetAwaiter → store awaiter field →
    // IsCompleted → persist spills / suspend / Leave → resume / rehydrate → GetResult — was copied
    // near-byte-identically into AsyncMoveNextEmitter and AsyncArrowMoveNextEmitter. The two had already
    // drifted (the exit label was `_endLabel` in one and `_exitLabel` in the other); pull the single copy
    // up here and expose the handful of genuinely emitter-specific seams as hooks. The async generator
    // keeps its own third copy (it suspends by returning a ValueTask<bool> from AsyncGeneratorAwaitContinue
    // rather than calling the builder's AwaitUnsafeOnCompleted, so only the coercion prologue is common).

    /// <summary>The builder for this async-function state machine, exposing the shared awaiter accessors.</summary>
    protected abstract AsyncBuilderBase AsyncBuilder { get; }

    /// <summary>The label a not-yet-completed await <c>Leave</c>s to (the MoveNext exit).</summary>
    protected abstract Label AwaitExitLabel { get; }

    /// <summary>Allocates the next await suspension-state number for this emitter.</summary>
    protected abstract int NextAwaitState();

    /// <summary>Marks the resume label for <paramref name="stateNumber"/> (the state-switch jumps here).</summary>
    protected abstract void MarkAwaitResumeLabelCore(int stateNumber);

    protected void MarkAwaitResumeLabel(int stateNumber)
    {
        if (_awaitCatchRegion == null)
        {
            MarkAwaitResumeLabelCore(stateNumber);
            return;
        }

        var target = IL.DefineLabel();
        _awaitCatchRegion.Resumes.Add((stateNumber, target));
        IL.MarkLabel(target);
    }

    /// <summary>The awaiter field reserved for <paramref name="stateNumber"/>.</summary>
    protected abstract FieldBuilder AwaiterFieldForState(int stateNumber);

    /// <summary>The state-machine <c>&lt;&gt;1__state</c> field.</summary>
    protected abstract FieldBuilder AsyncStateField { get; }

    /// <summary>The state-machine <c>&lt;&gt;t__builder</c> field.</summary>
    protected abstract FieldBuilder AsyncBuilderField { get; }

    /// <summary>The builder's <c>AwaitUnsafeOnCompleted&lt;TAwaiter, TStateMachine&gt;</c>, specialized for this machine.</summary>
    protected abstract MethodInfo BuilderAwaitUnsafeOnCompletedMethod();

    /// <summary>
    /// Legacy extension flag retained for compatibility with derived emitters. It no longer
    /// controls await lowering; every syntactic await uses the ordinary suspension path.
    /// </summary>
    protected virtual bool AllowSuspensionFreePrimitiveAsyncCoreAwait => false;

    private protected virtual Label? EmitAwaitCallback(Expr.Await awaited, FieldBuilder parameter) => null;

    protected override void EmitAwait(Expr.Await a)
    {
        if (a.Expression is Expr.Call { Callee: Expr.Variable empty } &&
            !BlockScopeRenames.ContainsKey(empty) && ResolvePureAsyncCall(a.Expression) is { Value: null })
        {
            // Only the caller's await can observe this fully resolved call.
            // Keep its FIFO turn. An escaping call still creates its own task.
            EmitFulfilledAwait();
            IL.Emit(OpCodes.Ldnull);
            SetStackUnknown();
            return;
        }

        if (a.Expression is Expr.Call { Optional: false, PreparedEvalStatements: null,
                IsCapturedIntrinsicEval: false, Callee: Expr.Variable target, Arguments: [var argument] } &&
            argument is not Expr.Spread && Ctx.ResolveDirectAwait != null &&
            !Resolver.HasVariable(target.Name.Lexeme) && !BlockScopeRenames.ContainsKey(target) &&
            Ctx.ResolveDirectAwait(target) is { } direct)
        {
            // The exact stable stub accepts one raw argument. Evaluate it
            // once, including any side effects, even on the ordinary path.
            EmitExpression(argument);
            EnsureBoxed();
            var input = IL.DeclareLocal(Types.Object);
            IL.Emit(OpCodes.Stloc, input);
            _numericAwaiter ??= DefineStateMachineField("<>numericAwaiter", Ctx.PrivateNumericAwait!.Type);
            _awaitingNumber ??= DefineStateMachineField("<>awaitingNumber", Types.Boolean);
            var ready = IL.DefineLabel();
            IL.Emit(OpCodes.Ldloc, input);
            IL.Emit(OpCodes.Ldarg_0);
            IL.Emit(OpCodes.Ldflda, _numericAwaiter);
            IL.Emit(OpCodes.Call, direct.Prepare);
            IL.Emit(OpCodes.Brtrue, ready);
            IL.Emit(OpCodes.Ldloc, input);
            IL.Emit(OpCodes.Call, direct.Stub);
            // A changing argument (e.g. the loop index) usually produces a
            // different result each time. Avoid updating a box on every miss.
            EmitAwaitFromValueOnStack(NextAwaitState(), (ready, argument is Expr.Literal { Value: double }));
            return;
        }

        // Read only an ordinary parameter slot. On a miss the normal call
        // may read it again, so never probe getters, cells or shadow bindings.
        var parameter = GetAwaitCallbackParameter(a);
        var invoked = parameter == null ? null : EmitAwaitCallback(a, parameter);
        (Label Entry, bool ReuseBox)? prepared = null;
        if (parameter != null && Ctx.PrivateNumericAwait is { } loop && Ctx.StablePromiseIntrinsics &&
            Ctx.Runtime?.EventLoop.Hosted is null)
        {
            _numericAwaiter ??= DefineStateMachineField("<>numericAwaiter", loop.Type);
            _awaitingNumber ??= DefineStateMachineField("<>awaitingNumber", Types.Boolean);
            prepared = (IL.DefineLabel(), true);
            IL.Emit(OpCodes.Ldarg_0);
            IL.Emit(OpCodes.Ldfld, parameter);
            IL.Emit(OpCodes.Ldarg_0);
            IL.Emit(OpCodes.Ldflda, _numericAwaiter);
            IL.Emit(OpCodes.Call, loop.TryStart);
            IL.Emit(OpCodes.Brtrue, prepared.Value.Entry);
        }

        // 1. Emit the awaited expression (should produce Task<object> or $Promise or any value)
        EmitExpression(a.Expression);
        EnsureBoxed();
        if (invoked is { } readyTask) IL.MarkLabel(readyTask);

        // 2+. Coerce to Task<object>, suspend/resume, and leave the awaited result on the stack.
        EmitAwaitFromValueOnStack(NextAwaitState(), prepared);
    }

    private FieldBuilder? GetAwaitCallbackParameter(Expr.Await awaited) =>
        AsyncBuilder is AsyncStateMachineBuilder machine &&
        awaited.Expression is Expr.Call { Optional: false, Arguments.Count: 0,
            PreparedEvalStatements: null, IsCapturedIntrinsicEval: false, Callee: Expr.Variable variable } &&
        Ctx.TypeMap is { } types && types.GetValueBinding(variable.Name) is { } binding &&
        Ctx.ClosureAnalyzer?.IsUncapturedFunctionBinding(variable, binding, types, requireParameter: true) == true &&
        !BlockScopeRenames.ContainsKey(variable) && !LexicalEnvironmentCellAccess.HasOwnAccess(Ctx, variable.Name.Lexeme) &&
        machine.HoistedParameters.TryGetValue(variable.Name.Lexeme, out var parameter) &&
        parameter.FieldType == Types.Object && machine.GetVariableField(variable.Name.Lexeme) == parameter &&
        Ctx.CapturedFunctionLocals?.Contains(variable.Name.Lexeme) != true ? parameter : null;

    /// <summary>
    /// Emits the await of a value already on the evaluation stack (boxed): coerces it to
    /// <c>Task&lt;object&gt;</c> using Await's intrinsic PromiseResolve policy,
    /// suspends the state machine until it settles, and leaves the awaited result on the stack. Shared by
    /// <see cref="EmitAwait"/> and the <c>for await…of</c> loop's implicit next()/return() awaits (#631);
    /// <paramref name="stateNumber"/> is the reserved suspension state for this await.
    /// </summary>
    internal void EmitAwaitFromValueOnStack(int stateNumber, (Label Entry, bool ReuseBox)? prepared = null)
    {
        var promise = Ctx.Runtime!.RequirePromise();
        if (Ctx.Runtime.EventLoop.Hosted is not null)
        {
            IL.Emit(OpCodes.Call, promise.AwaitValueToTaskMethod);
            EmitAwaitTaskOnStack(stateNumber);
            return;
        }
        var enqueue = IL.DeclareLocal(Types.Boolean);
        IL.Emit(OpCodes.Ldloca, enqueue);
        IL.Emit(OpCodes.Call, promise.PrepareAwait);
        EmitAwaitTaskOnStack(stateNumber, enqueue: enqueue, prepared: prepared);
    }

    /// <summary>
    /// Resolves the final return after all guest handlers have completed. Primitive values
    /// have no then lookup; objects capture their live then synchronously and invoke it as a job.
    /// </summary>
    protected void EmitAdoptCompletionValue(LocalBuilder value, int stateNumber)
    {
        if (NextAwaitState() != stateNumber)
            throw new CompileException("Async return completion state does not follow the body await states.");

        if (!_returnMayNeedAdoption)
        {
            // Bare/fallthrough returns are undefined; canonical primitive-chain awaits also
            // cannot expose a then property. Keep the reserved dispatch target valid.
            MarkAwaitResumeLabel(stateNumber);
            return;
        }

        var completed = IL.DefineLabel();
        var nullResult = IL.DefineLabel();
        var objectValue = IL.DefineLabel();
        IL.Emit(OpCodes.Ldloc, value);
        IL.Emit(OpCodes.Brfalse, nullResult);
        var kind = IL.DeclareLocal(Types.String);
        IL.Emit(OpCodes.Ldloc, value);
        IL.Emit(OpCodes.Call, Ctx.Runtime!.Operators.TypeOf);
        IL.Emit(OpCodes.Stloc, kind);
        foreach (string name in new[] { "object", "function" })
        {
            IL.Emit(OpCodes.Ldloc, kind);
            IL.Emit(OpCodes.Ldstr, name);
            IL.Emit(OpCodes.Call, Types.StringOpEquality);
            IL.Emit(OpCodes.Brtrue, objectValue);
        }
        IL.Emit(OpCodes.Br, completed);

        // SetResult(null) can reuse a cached Task if this invocation never
        // suspended. Materialize its own Promise first (#4294). If an await
        // already published the task, the getter simply returns that same task.
        IL.MarkLabel(nullResult);
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldflda, AsyncBuilderField);
        IL.Emit(OpCodes.Call, AsyncBuilder.GetBuilderTaskGetter());
        IL.Emit(OpCodes.Pop);
        IL.Emit(OpCodes.Br, completed);

        IL.MarkLabel(objectValue);

        // Check the public promise before an intermediate resolving task can hide its identity.
        var distinct = IL.DefineLabel();
        IL.Emit(OpCodes.Ldloc, value);
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldflda, AsyncBuilderField);
        IL.Emit(OpCodes.Call, AsyncBuilder.GetBuilderTaskGetter());
        IL.Emit(OpCodes.Bne_Un, distinct);
        GuestErrorEmitter.ThrowTypeError(IL, Ctx.Runtime, "Chaining cycle detected for promise");
        IL.MarkLabel(distinct);

        // The builder can replace its initial Task while boxing at the first await.
        // Queued thenable jobs share this cell, published after that boxing below.
        var rootType = EmitGenerics.MakeGenericType(Types.StrongBoxOpen, Types.TaskOfObject);
        var publicRoot = IL.DeclareLocal(rootType);
        IL.Emit(OpCodes.Newobj, Types.GetConstructor(rootType, Type.EmptyTypes));
        IL.Emit(OpCodes.Stloc, publicRoot);
        IL.Emit(OpCodes.Ldloc, value);
        IL.Emit(OpCodes.Ldloc, publicRoot);
        IL.Emit(OpCodes.Call, Ctx.Runtime.RequirePromise().ResolveValueWithRootMethod);
        EmitAwaitTaskOnStack(stateNumber, publicRoot);
        IL.Emit(OpCodes.Stloc, value);
        IL.MarkLabel(completed);
    }

    // Hosted awaits and async return adoption already own their scheduling.
    // Ordinary explicit awaits must queue a job before consuming the result.
    private void EmitAwaitTaskOnStack(int stateNumber, LocalBuilder? publicRoot = null, LocalBuilder? enqueue = null,
        (Label Entry, bool ReuseBox)? prepared = null)
    {
        var continueLabel = IL.DefineLabel();
        var awaiterField = AwaiterFieldForState(stateNumber);

        if (Ctx.Runtime!.EventLoop.Hosted is { } hostedEventLoop)
            IL.Emit(OpCodes.Call, hostedEventLoop.PrepareAwait);

        // Only an ordinary pending await needs a source for job registration.
        // Keep the task awaiter field for GetResult on the single resumption.
        LocalBuilder? job = null;
        if (enqueue is not null)
        {
            job = IL.DeclareLocal(Ctx.Runtime.RequirePromise().JobAwaiterType);
            var ready = IL.DefineLabel();
            IL.Emit(OpCodes.Ldloca, job);
            IL.Emit(OpCodes.Initobj, job.LocalType);
            IL.Emit(OpCodes.Ldloc, enqueue);
            IL.Emit(OpCodes.Brtrue, ready);
            var source = IL.DeclareLocal(Types.TaskOfObject);
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Stloc, source);
            IL.Emit(OpCodes.Ldloca, job);
            IL.Emit(OpCodes.Ldloc, source);
            IL.Emit(OpCodes.Stfld, Types.GetField(job.LocalType, "Source"));
            IL.MarkLabel(ready);
        }

        // 3. Get awaiter: task.GetAwaiter()
        IL.Emit(OpCodes.Call, AsyncBuilder.GetTaskGetAwaiterMethod());

        // 4. Store awaiter to field
        var awaiterLocal = IL.DeclareLocal(AsyncBuilder.AwaiterType);
        IL.Emit(OpCodes.Stloc, awaiterLocal);
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldloc, awaiterLocal);
        IL.Emit(OpCodes.Stfld, awaiterField);

        if (enqueue is null)
        {
            IL.Emit(OpCodes.Ldarg_0);
            IL.Emit(OpCodes.Ldflda, awaiterField);
            IL.Emit(OpCodes.Call, AsyncBuilder.GetAwaiterIsCompletedGetter());
            IL.Emit(OpCodes.Brtrue, continueLabel);
        }
        if (prepared is { } numeric)
        {
            var suspend = IL.DefineLabel();
            IL.Emit(OpCodes.Br, suspend);
            IL.MarkLabel(numeric.Entry);
            IL.Emit(OpCodes.Ldarg_0);
            IL.Emit(OpCodes.Ldc_I4_1);
            IL.Emit(OpCodes.Stfld, _awaitingNumber!);
            IL.MarkLabel(suspend);
        }
        EmitAwaitSuspension(stateNumber, awaiterField, job, publicRoot, prepared.HasValue);

        IL.MarkLabel(continueLabel);
        var done = IL.DefineLabel();
        if (prepared is { } numericResult)
        {
            var ordinary = IL.DefineLabel();
            IL.Emit(OpCodes.Ldarg_0);
            IL.Emit(OpCodes.Ldfld, _awaitingNumber!);
            IL.Emit(OpCodes.Brfalse, ordinary);
            IL.Emit(OpCodes.Ldarg_0);
            IL.Emit(OpCodes.Ldc_I4_0);
            IL.Emit(OpCodes.Stfld, _awaitingNumber!);
            EmitAwaitGetResult(() =>
            {
                IL.Emit(OpCodes.Ldarg_0);
                IL.Emit(OpCodes.Ldfld, _numericAwaiter!);
                var loop = Ctx.PrivateNumericAwait!;
                IL.Emit(OpCodes.Call, numericResult.ReuseBox ? loop.GetBoxedResult : loop.GetResult);
                if (!numericResult.ReuseBox) IL.Emit(OpCodes.Box, Types.Double);
            });
            IL.Emit(OpCodes.Br, done);
            IL.MarkLabel(ordinary);
        }
        // The source can outlive this await by many iterations. Release it
        // before GetResult, including when the result throws.
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldfld, awaiterField);
        IL.Emit(OpCodes.Stloc, awaiterLocal);
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldflda, awaiterField);
        IL.Emit(OpCodes.Initobj, awaiterLocal.LocalType);
        EmitAwaitGetResult(() =>
        {
            IL.Emit(OpCodes.Ldloca, awaiterLocal);
            IL.Emit(OpCodes.Call, AsyncBuilder.GetAwaiterGetResultMethod());
        });

        IL.MarkLabel(done);
        SetStackUnknown();
    }

    // A fresh, unobservable fulfilled Promise needs a job, but no Task or GetResult.
    protected void EmitFulfilledAwait() => EmitAwaitSuspension(NextAwaitState());

    private void EmitAwaitSuspension(int stateNumber, FieldBuilder? awaiter = null,
        LocalBuilder? job = null, LocalBuilder? publicRoot = null, bool allowNumeric = false)
    {
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldc_I4, stateNumber);
        IL.Emit(OpCodes.Stfld, AsyncStateField);

        // Mirror live spill temps to fields before AwaitUnsafeOnCompleted boxes the state
        // machine: IL locals do not survive the MoveNext re-entry, and writes after the box
        // would not reach the continuation's snapshot (#400). Suspending path only.
        _helpers.PersistLiveSpillsBeforeSuspend();

        int yieldOffset = IL.ILOffset;
        if (allowNumeric)
        {
            var ordinary = IL.DefineLabel();
            IL.Emit(OpCodes.Ldarg_0);
            IL.Emit(OpCodes.Ldfld, _awaitingNumber!);
            IL.Emit(OpCodes.Brfalse, ordinary);
            IL.Emit(OpCodes.Ldarg_0);
            IL.Emit(OpCodes.Ldflda, AsyncBuilderField);
            IL.Emit(OpCodes.Ldarg_0);
            IL.Emit(OpCodes.Ldflda, _numericAwaiter!);
            IL.Emit(OpCodes.Ldarg_0);
            IL.Emit(OpCodes.Call, AsyncBuilder.GetBuilderAwaitUnsafeOnCompletedMethod(_numericAwaiter!.FieldType));
            IL.Emit(OpCodes.Leave, AwaitExitLabel);
            IL.MarkLabel(ordinary);
        }
        if (awaiter is not null && job is null)
            EmitTaskContinuation(awaiter, publicRoot);
        else
            EmitPromiseJob(job);
        IL.Emit(OpCodes.Leave, AwaitExitLabel);

        MarkAwaitResumeLabel(stateNumber);
        if (Ctx.DebugScope is { } debugScope && Ctx.CurrentMethod is { } currentMethod)
            debugScope.RecordAsyncStep(currentMethod, yieldOffset, IL.ILOffset);
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldc_I4_M1);
        IL.Emit(OpCodes.Stfld, AsyncStateField);
        _helpers.RehydrateLiveSpillsAfterResume();
    }

    private void EmitPromiseJob(LocalBuilder? job)
    {
        if (job is null)
        {
            job = IL.DeclareLocal(Ctx.Runtime!.RequirePromise().JobAwaiterType);
            IL.Emit(OpCodes.Ldloca, job);
            IL.Emit(OpCodes.Initobj, job.LocalType);
        }
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldflda, AsyncBuilderField);
        IL.Emit(OpCodes.Ldloca, job);
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Call, AsyncBuilder.GetBuilderAwaitUnsafeOnCompletedMethod(job.LocalType));
    }

    private void EmitTaskContinuation(FieldBuilder awaiterField, LocalBuilder? publicRoot)
    {
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldflda, AsyncBuilderField);
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldflda, awaiterField);
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Call, BuilderAwaitUnsafeOnCompletedMethod());

        if (publicRoot is not null)
        {
            // Promise jobs only enqueue work; none can observe this cell until the
            // current guest turn returns, after the final public Task is published.
            IL.Emit(OpCodes.Ldloc, publicRoot);
            IL.Emit(OpCodes.Ldarg_0);
            IL.Emit(OpCodes.Ldflda, AsyncBuilderField);
            IL.Emit(OpCodes.Call, AsyncBuilder.GetBuilderTaskGetter());
            IL.Emit(OpCodes.Stfld, Types.GetField(publicRoot.LocalType, "Value"));
        }
    }
}
