using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public partial class AsyncGeneratorMoveNextEmitter
{
    protected override void EmitBinary(Expr.Binary binary)
    {
        if (_protectedRegionDepth != 0 || (_currentTryExceptionLocal is null && !_inHandlerBody)
            || !ExprContainsSuspension(binary))
        {
            base.EmitBinary(binary);
            return;
        }

        // Protect each stack-empty synchronous segment, leaving nested
        // suspension resume labels outside the protected regions.
        var left = SpillAwaitSafeArgument(binary.Left);
        var right = SpillAwaitSafeArgument(binary.Right);
        EmitGuardedExpressionResult(() => EmitSpilledBinaryOperation(binary, left, right));
    }

    protected override void EmitPreparedStaticCall(Expr.Call call, MethodInfo target)
    {
        if (!NeedsExpressionCapture(call))
        {
            base.EmitPreparedStaticCall(call, target);
            return;
        }

        // Move the prepared typed arguments off the stack before entering the
        // exception region. This also covers direct rest and arguments calls.
        var arguments = target.GetParameters()
            .Select(parameter => _il.DeclareLocal(parameter.ParameterType)).ToArray();
        for (int i = arguments.Length - 1; i >= 0; i--)
            _il.Emit(OpCodes.Stloc, arguments[i]);
        EmitGuardedExpressionResult(() =>
        {
            foreach (var argument in arguments)
                _il.Emit(OpCodes.Ldloc, argument);
            base.EmitPreparedStaticCall(call, target);
        });
    }

    protected override void EmitCallCompletion(Expr.Call call, Action emit)
    {
        if (NeedsExpressionCapture(call))
            EmitGuardedExpressionResult(emit);
        else
            emit();
    }

    protected override void EmitDynamicPropertyRead(Expr.Get read)
    {
        if (!NeedsExpressionCapture(read))
        {
            base.EmitDynamicPropertyRead(read);
            return;
        }

        var receiver = SpillAwaitSafeArgument(read.Object);
        EmitGuardedExpressionResult(() =>
        {
            _il.Emit(OpCodes.Ldloc, receiver);
            EmitDynamicPropertyReadFromStack(read);
        });
    }

    protected override void EmitIndexReadCompletion(Expr.GetIndex read, Action emit)
    {
        if (NeedsExpressionCapture(read))
            EmitGuardedExpressionResult(emit);
        else
            base.EmitIndexReadCompletion(read, emit);
    }

    protected override LocalBuilder SpillAwaitSafeArgument(Expr argument, Action? emitBoxed = null)
    {
        if (!CanCaptureExpressionException || ExprContainsSuspension(argument))
            return base.SpillAwaitSafeArgument(argument, emitBoxed);

        EmitGuardedExpressionResult(emitBoxed ?? (() => EmitExpression(argument)));
        return _helpers.SpillStoreObject();
    }

    private bool CanCaptureExpressionException
        => _protectedRegionDepth == 0 && (_currentTryExceptionLocal != null || _inHandlerBody);

    private bool NeedsExpressionCapture(Expr expression)
        => CanCaptureExpressionException && ExprContainsSuspension(expression);

    private void EmitGuardedExpressionResult(Action emit)
    {
        var result = _il.DeclareLocal(_types.Object);
        EmitCaptureTryOperation(() =>
        {
            emit();
            EnsureBoxed();
            _il.Emit(OpCodes.Stloc, result);
        });
        _il.Emit(OpCodes.Ldloc, result);
        SetStackUnknown();
    }

    #region Yield Expressions

    protected override void EmitYield(Expr.Yield y)
    {
        int stateNumber = _currentSuspensionState++;
        var resumeLabel = _stateLabels[stateNumber];

        // Handle yield* delegation
        if (y.IsDelegating && y.Value != null)
        {
            EmitYieldStar(y, stateNumber, resumeLabel);
            return;
        }

        // 1. Evaluate the operand before entering the yield suspension.
        var valueTemp = _il.DeclareLocal(typeof(object));
        if (y.Value != null)
        {
            EmitSuspensionOperand(y.Value, valueTemp);
            // AsyncGeneratorYield awaits its operand. Consumers of ordinary
            // async iterators must preserve a promise-valued result.value.
            _il.Emit(OpCodes.Ldloc, valueTemp);
            EmitAwaitFromValueOnStack(_currentSuspensionState++);
            _il.Emit(OpCodes.Stloc, valueTemp);
        }
        else
        {
            _il.Emit(OpCodes.Ldsfld, _ctx!.Runtime!.Sentinels.UndefinedInstance);
            _il.Emit(OpCodes.Stloc, valueTemp);
        }

        // 2. Store value in <>2__current field
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldloc, valueTemp);
        _il.Emit(OpCodes.Stfld, _builder.CurrentField);

        // 3. Set state to the resume point
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, stateNumber);
        _il.Emit(OpCodes.Stfld, _builder.StateField);

        // Mirror live spill temps to fields before the yield suspends (a value spilled before this yield
        // and used after it would otherwise be lost across the MoveNextAsync re-entry — #400 analog).
        _helpers.PersistLiveSpillsBeforeSuspend();

        // 4. Return ValueTask<bool>(true) - has value
        EmitReturnValueTaskBool(true);

        // 5. Mark the resume label (jumped to from state switch)
        _il.MarkLabel(resumeLabel);

        // Restore spill temps from their fields on the resumed path (reached only via the state switch).
        _helpers.RehydrateLiveSpillsAfterResume();

        EmitInjectedYieldThrow();
        EmitInjectedYieldReturn();

        // 6. Reset state to -1 (running)
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4_M1);
        _il.Emit(OpCodes.Stfld, _builder.StateField);

        // 7. The resumed `yield` expression evaluates to the value passed to next(v) — stored in SentField
        // by next() before driving MoveNextAsync (#473). Bare next() seeds SentField to $Undefined so
        // `const r = yield 1` without a sent value gives undefined, not null (#481/#443 analog).
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldfld, _builder.SentField);
        SetStackUnknown();
    }

    private void EmitSuspensionOperand(Expr operand, LocalBuilder value)
    {
        void EvaluateOperand()
        {
            EmitExpression(operand);
            EnsureBoxed();
            _il.Emit(OpCodes.Stloc, value);
        }

        // The state dispatch has to be able to branch to a nested suspension's resume label.
        if (ExprContainsSuspension(operand))
            EvaluateOperand();
        else
            EmitCaptureTryOperation(EvaluateOperand);
    }

    #endregion

    #region Await Expressions

    protected override void EmitAwait(Expr.Await a)
    {
        int stateNumber = _currentSuspensionState++;

        // 1. Emit the awaited expression (should produce Task<object> or $Promise or any value)
        var value = _il.DeclareLocal(typeof(object));
        EmitSuspensionOperand(a.Expression, value);
        _il.Emit(OpCodes.Ldloc, value);

        // 2+. Coerce to Task<object>, suspend the async generator until it settles, and leave the
        // awaited result on the stack.
        EmitAwaitFromValueOnStack(stateNumber);
    }

    /// <summary>
    /// Emits the await of a value already on the evaluation stack (boxed): coerces it to
    /// <c>Task&lt;object&gt;</c> using Await's intrinsic PromiseResolve policy,
    /// suspends the async-generator state machine until it settles (via
    /// <see cref="EmitAwaitSuspensionReturn"/> and the emitted AsyncGeneratorAwaitContinue), then leaves
    /// the awaited result on the stack. Shared by <see cref="EmitAwait"/>, the <c>for await…of</c> loop's
    /// implicit next()/return() awaits (#697), and <c>yield*</c> delegation's next() await (#688);
    /// <paramref name="stateNumber"/> is the reserved suspension state for this await. The shared
    /// AwaiterField/AwaitedTaskField are safe to reuse because the state machine only ever has one
    /// suspension in flight at a time.
    /// </summary>
    internal void EmitAwaitFromValueOnStack(int stateNumber)
    {
        var resumeLabel = _stateLabels[stateNumber];
        var continueLabel = _il.DefineLabel();

        // 2. Native promises use their backing task only when their live
        // constructor has intrinsic Promise identity; other promises assimilate.
        var taskLocal = _il.DeclareLocal(typeof(Task<object>));
        _il.Emit(OpCodes.Call, _ctx!.Runtime!.RequirePromise().AwaitValueToTaskMethod);
        if (_ctx.Runtime.EventLoop.Hosted is { } hostedEventLoop)
            _il.Emit(OpCodes.Call, hostedEventLoop.PrepareAwait);
        _il.Emit(OpCodes.Stloc, taskLocal);

        // 2b. Store the task in AwaitedTaskField (needed for continuation if not completed)
        // Stack: []
        _il.Emit(OpCodes.Ldarg_0);                // Stack: [this]
        _il.Emit(OpCodes.Ldloc, taskLocal);       // Stack: [this, task]
        _il.Emit(OpCodes.Stfld, _builder.AwaitedTaskField); // Stack: []
        _il.Emit(OpCodes.Ldloc, taskLocal);       // Stack: [task]

        // 3. Get awaiter: task.GetAwaiter()
        var getAwaiterMethod = typeof(Task<object>).GetMethod("GetAwaiter")!;
        _il.Emit(OpCodes.Call, getAwaiterMethod);

        // 4. Store awaiter to field
        var awaiterLocal = _il.DeclareLocal(_types.TaskAwaiterOfObject);
        _il.Emit(OpCodes.Stloc, awaiterLocal);
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldloc, awaiterLocal);
        _il.Emit(OpCodes.Stfld, _builder.AwaiterField);

        // 5. Check IsCompleted
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldflda, _builder.AwaiterField);
        var isCompletedGetter = _types.GetProperty(_types.TaskAwaiterOfObject, "IsCompleted")!.GetGetMethod()!;
        _il.Emit(OpCodes.Call, isCompletedGetter);
        _il.Emit(OpCodes.Brtrue, continueLabel);

        // 6. Not completed - suspend and return a pending ValueTask<bool>
        // Set state to resume point
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, stateNumber);
        _il.Emit(OpCodes.Stfld, _builder.StateField);

        // Mirror live spill temps to fields before the state machine suspends: IL locals do not survive
        // the MoveNextAsync re-entry, so a value spilled before this await and used after it would be lost
        // (#400 analog). Suspending path only. (#688/#697 exercise this via `param + (await …)` bodies.)
        _helpers.PersistLiveSpillsBeforeSuspend();

        // For async generators, we need to return a ValueTask<bool> that will complete when the await completes
        // The simplest approach: wrap the continuing task
        // Create a continuation that resumes MoveNextAsync
        int yieldOffset = _il.ILOffset;
        EmitAwaitSuspensionReturn();

        // 7. Resume point (jumped to from state switch)
        _il.MarkLabel(resumeLabel);
        if (_ctx.DebugScope is { } debugScope &&
            _ctx.CurrentMethod is { } currentMethod)
        {
            debugScope.RecordAsyncStep(
                currentMethod,
                yieldOffset,
                _il.ILOffset);
        }

        // Reset state to -1 (running)
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4_M1);
        _il.Emit(OpCodes.Stfld, _builder.StateField);

        // Restore spill temps from their fields — only on the resumed path; the synchronously-completed
        // path (continueLabel below) never persisted and keeps its locals.
        _helpers.RehydrateLiveSpillsAfterResume();

        // 8. Continue point (if was already completed)
        _il.MarkLabel(continueLabel);

        // 9. Get result: awaiter.GetResult(). A rejected awaited task throws here.
        var getResultMethod = _types.GetMethod(_types.TaskAwaiterOfObject, "GetResult")!;
        if (_currentTryExceptionLocal != null || _inHandlerBody)
        {
            // Inside a flag-based try: capture the rejection into the try's exception flag (as a sync
            // segment would) and `Leave` to the try's catch/finally, rather than letting it escape
            // MoveNextAsync unhandled (#617). The eval stack is empty here — the resume/continue labels
            // are state-switch targets — so opening a protected region is legal.
            var resultTemp = _il.DeclareLocal(typeof(object));
            EmitCaptureTryOperation(() =>
            {
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldflda, _builder.AwaiterField);
                _il.Emit(OpCodes.Call, getResultMethod);
                _il.Emit(OpCodes.Stloc, resultTemp);
            });
            _il.Emit(OpCodes.Ldloc, resultTemp); // normal path: push the awaited value
        }
        else
        {
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldflda, _builder.AwaiterField);
            _il.Emit(OpCodes.Call, getResultMethod);
        }

        // Result is now on stack
        SetStackUnknown();
    }

    private void EmitAwaitSuspensionReturn()
    {
        // Call emitted AsyncGeneratorAwaitContinue(task, generator)
        // This creates a proper continuation that calls MoveNextAsync after the await completes

        // Load the awaited task from field
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldfld, _builder.AwaitedTaskField);

        // Load this (the generator) as IAsyncEnumerator<object>
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Castclass, _types.IAsyncEnumeratorOfObject);

        // Call AsyncGeneratorAwaitContinue(task, generator) - use emitted method for standalone support
        _il.Emit(OpCodes.Call, _ctx!.Runtime!.RequireAsyncGenerators().RequireContinuations().AwaitContinue);

        // Returns ValueTask<bool>, return it
        _il.Emit(OpCodes.Ret);
    }

    #endregion

    #region Arrow Function Expressions

    protected override void EmitArrowFunction(Expr.ArrowFunction af)
    {
        // Check for async arrow functions first
        if (af.IsAsync)
        {
            EmitAsyncArrowFunction(af);
            return;
        }

        // The async-generator state machine has no function display class wired yet (#674 lifts the
        // sync free-function generator case; the async-generator path is tracked separately), so an
        // arrow that WRITES a captured generator local would snapshot it by value and silently drop
        // the write. Fail fast with a clear message instead of miscompiling to a wrong result.
        CapturedWriteAnalysis.ThrowIfCapturedWriteWouldBeLost(af, _ctx?.DisplayClassFields);

        // Get the method for this arrow function (pre-compiled)
        if (_ctx!.ArrowMethods == null || !_ctx.ArrowMethods.TryGetValue(af, out var method))
        {
            // Fallback if not found
            _il.Emit(OpCodes.Ldnull);
            SetStackUnknown();
            return;
        }

        // Check if this is a capturing arrow (has display class)
        if (_ctx.DisplayClasses != null && _ctx.DisplayClasses.TryGetValue(af, out var displayClass))
        {
            EmitCapturingArrowFunction(af, method, displayClass);
        }
        else
        {
            EmitNonCapturingArrowFunction(method);
        }
    }

    private void EmitAsyncArrowFunction(Expr.ArrowFunction af)
    {
        // For now, fallback to null for async arrow functions in async generators
        // Full implementation would need AsyncArrowBuilder support
        _il.Emit(OpCodes.Ldnull);
        SetStackUnknown();
    }

    private void EmitCapturingArrowFunction(Expr.ArrowFunction af, MethodBuilder method, TypeBuilder displayClass)
    {
        if (_ctx!.DisplayClassConstructors.TryGetValue(af, out var constructor))
            EmitCapturingArrowViaHooks(af, method, constructor);
        else EmitNullConstant();
    }

    private void EmitNonCapturingArrowFunction(MethodBuilder method)
    {
        _il.Emit(OpCodes.Ldnull);
        Types.EmitLoadMethodInfoViaHandle(_il, method);
        _il.Emit(OpCodes.Newobj, _ctx!.Runtime!.FunctionConstruction.Constructor);
        SetStackUnknown();
    }

    #endregion

    // EmitSuper is inherited from ExpressionEmitterBase (#1105): the base loads the
    // hoisted `this` and resolves through the lexical super home, which works in the async
    // generator state machine. The old override here pushed `null`, silently
    // miscompiling `super.x` inside an async generator body.
}
