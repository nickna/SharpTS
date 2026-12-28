using System.Runtime.CompilerServices;
using SharpTS.Runtime;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;

namespace SharpTS.Execution;

/// <summary>
/// Unhandled-rejection reporting for stored and discarded guest promises (#4408)
/// and callbacks invoked by built-in code (#228), wired to the process
/// 'unhandledRejection' / 'rejectionHandled' events (#1080).
/// </summary>
/// <remarks>
/// A callback may return a promise also retained in a binding. Check once at
/// the end of the job, after guest code has had a chance to attach handlers.
/// A process 'unhandledRejection' listener receives (reason, promise) and
/// suppresses the default stderr diagnostic and nonzero exit. A later catch
/// or rejection handler on a reported promise fires 'rejectionHandled'.
/// </remarks>
public partial class Interpreter
{
    /// <summary>
    /// Promises already surfaced through 'unhandledRejection', eligible for a
    /// later 'rejectionHandled'. Weak-keyed so reporting keeps nothing alive.
    /// </summary>
    private static readonly ConditionalWeakTable<SharpTSPromise, object> _reportedRejections = new();

    /// <summary>
    /// True once any unhandled promise rejection has been reported. The CLI
    /// turns this into a nonzero process exit code after the event loop drains,
    /// matching Node's default unhandled-rejection behavior.
    /// </summary>
    public bool HadUnhandledRejection { get; private set; }

    /// <summary>
    /// Invokes a guest callback whose result the caller would otherwise discard,
    /// and reports the rejection if the callback was async and its promise faults.
    /// Built-in invocation sites should prefer this over calling
    /// <c>callback.Call(...)</c> directly and dropping the result.
    /// </summary>
    public void InvokeGuestCallback(ISharpTSCallable callback, List<object?> args)
    {
        ObserveDiscardedCallbackResult(callback.Call(this, args));
    }

    /// <summary>
    /// Observes a guest-callback result that the built-in caller is about to
    /// discard. A guest promise may also be stored or returned from more than
    /// one callback. Use the same observer and checkpoint as for bindings.
    /// </summary>
    public void ObserveDiscardedCallbackResult(object? result)
    {
        if (result is SharpTSPromise promise)
        {
            ObservePromiseSettlement(promise);
            return;
        }
        if (result is not Task<object?> task) return;

        if (task.IsCompleted)
        {
            if (task.IsFaulted)
            {
                ReportUnhandledRejection(task.Exception!.InnerException ?? task.Exception!);
            }
            return;
        }

        task.ContinueWith(
            t => ReportUnhandledRejection(t.Exception!.InnerException ?? t.Exception!),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>
    /// Called when a rejection handler is attached (.catch / .then(_, onRejected))
    /// to a promise. If the promise was previously reported through
    /// 'unhandledRejection', emits 'rejectionHandled' (Node semantics).
    /// </summary>
    internal void NotifyRejectionHandlerAttached(SharpTSPromise promise)
    {
        promise.IsRejectionHandled = true;
        if (!_reportedRejections.TryGetValue(promise, out _)) return;
        _reportedRejections.Remove(promise);

        try
        {
            EnqueueCallback(() =>
                SharpTSProcess.Instance.EmitWith(this, "rejectionHandled", promise));
        }
        catch
        {
            SharpTSProcess.Instance.EmitDirect("rejectionHandled", promise);
        }
    }

    // Observe each value as the literal evaluates it. Looking at the container
    // later could invoke getters, lose overwritten properties or reorder reports.
    private object? PublishLiteralValue(object? value)
    {
        if (value is SharpTSPromise promise) ObservePromiseResult(promise);
        return value;
    }

    private void ObservePromiseResult(RuntimeValue result)
    {
        if (result.TryAsObject<SharpTSPromise>(out var promise))
            ObservePromiseResult(promise);
    }

    private void ObservePromiseResult(SharpTSPromise promise)
    {
        // A binding can retain an initial rejection just as easily as the
        // result of then/catch/finally. Respect the host's ordinary opt-out.
        if (promise.IsNativeReactionResult || (_waitForTopLevelPromises && !promise.SuppressImplicitTopLevelWait))
            ObservePromiseSettlement(promise);
    }

    private void ObservePromiseSettlement(SharpTSPromise promise)
    {
        // Fulfilled promises need no tracking. Aliases share the same observer
        // even while pending, so publication never duplicates a report.
        if (promise.Task.IsCompletedSuccessfully || promise.HasRejectionObserver || promise.IsRejectionHandled) return;
        promise.HasRejectionObserver = true;
        if (promise.Task.IsCompleted)
        {
            if (promise.Task.IsFaulted) QueueDiscardedRejectionReport(promise);
            return;
        }
        ObservePendingSettlement(promise);
    }

    private void ObservePendingSettlement(SharpTSPromise promise)
    {
        // Publish in rejection order. Posting this observer as a reaction would
        // let a later Promise.reject overtake an earlier executor rejection.
        // Only queue work here; guest code runs at the owner checkpoint.
        _ = promise.Task.ContinueWith(
            _ => QueueDiscardedRejectionReport(promise), CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void QueueDiscardedRejectionReport(SharpTSPromise promise)
    {
        if (promise.IsRejectionHandled) return;
        // A handler installed by another Promise job in this turn still counts.
        EnqueueAfterPromiseCheckpoint(() =>
        {
            if (promise.IsRejectionHandled) return;
            var exception = promise.Task.Exception!;
            ReportUnhandledRejection(exception.InnerException ?? exception, promise, deliverOnCurrentCheckpoint: true);
        });
    }

    private void ReportUnhandledRejection(Exception exception, SharpTSPromise? promise = null,
        bool deliverOnCurrentCheckpoint = false)
    {
        object? debuggerReason = exception switch
        {
            SharpTSPromiseRejectedException rejected => rejected.Reason,
            ThrowException thrown => thrown.Value,
            StructuredClone.DataCloneError cloneError => new HostDataCloneErrorValue(cloneError).CreateGuestError(),
            _ => exception.Message,
        };
        if (DebugController?.BreakOnUnhandledRejection == true)
        {
            try
            {
                EnqueueCallback(() => NotifyDebuggerUnhandledRejection(debuggerReason));
            }
            catch
            {
                NotifyDebuggerUnhandledRejection(debuggerReason);
            }
        }

        // A process-level listener suppresses the default (stderr + nonzero
        // exit) and receives (reason, promise) instead — Node semantics.
        if (SharpTSProcess.Instance.HasListenersInternal("unhandledRejection"))
        {
            object? reason = debuggerReason;
            if (promise != null)
                _reportedRejections.AddOrUpdate(promise, new object());

            if (deliverOnCurrentCheckpoint)
            {
                SharpTSProcess.Instance.EmitWith(this, "unhandledRejection", reason,
                    promise ?? (object?)SharpTSUndefined.Instance);
                return;
            }
            try
            {
                EnqueueCallback(() =>
                    SharpTSProcess.Instance.EmitWith(this, "unhandledRejection", reason, promise ?? (object?)SharpTSUndefined.Instance));
            }
            catch
            {
                SharpTSProcess.Instance.EmitDirect("unhandledRejection", reason, promise ?? (object?)SharpTSUndefined.Instance);
            }
            return;
        }

        HadUnhandledRejection = true;
        _hostedUnhandledError?.Invoke(exception);

        string message = exception switch
        {
            SharpTSPromiseRejectedException rejected => rejected.Message,
            ThrowException thrown => SharpTSPromiseRejectedException.FormatReason(thrown.Value),
            _ => exception.Message,
        };

        try
        {
            Error.WriteLine($"Unhandled promise rejection: {message}");
            if (exception is SharpTSPromiseRejectedException { RejectionStack: { } stack })
            {
                Error.WriteLine(stack);
            }
        }
        catch
        {
            // Reporting must never take down the event loop (e.g. a closed
            // stderr writer during shutdown). The exit-code flag is already set.
        }
    }
}
