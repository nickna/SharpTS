using SharpTS.Compilation;
using SharpTS.Parsing;
using SharpTS.Runtime;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;
using SharpTS.TypeSystem;

namespace SharpTS.Execution;

// Note: This file uses InterpreterException for runtime errors

/// <summary>
/// Async expression and statement evaluation for async/await support.
/// </summary>
public partial class Interpreter
{
    // ===================== Async Statement Execution =====================

    /// <summary>
    /// Asynchronously executes a block of statements.
    /// Uses registry-based dispatch via ExecuteStatementAsync.
    /// </summary>
    /// <summary>
    /// Awaits a guest task while preserving the interpreter's ambient
    /// environment across the suspension (#207). The resume may run on a
    /// later event-loop turn — after other callbacks ran, or after the
    /// module-init/top-level frame that was active at suspension time
    /// finished and restored <c>_environment</c> to an outer scope. The
    /// tree-walk resolves variables through the ambient environment, so a
    /// resumed async frame that doesn't re-assert its scope sees the wrong
    /// chain ("Undefined variable 'x'" for closure/module bindings).
    /// Every await of a guest-pending task must route through here.
    /// </summary>
    internal async Task<object?> AwaitPreservingEnvironment(Task<object?> task)
    {
        var saved = _environment;
        // Also preserve the active async generator: a generator body whose yielded expression awaits
        // must resume with its own generator (and scope) restored, even if interleaved event-loop work
        // ran another generator in the meantime (#752).
        var savedGen = CurrentAsyncGenerator;
        // While suspended at this await the body is off the call stack, so a request issued during the
        // gap is a legit concurrent next(), not re-entrancy. Clear the active generator's running guard
        // and re-set it on resume (success or rejection — a body unwinding a rejected await is still
        // synchronously on the stack), so a re-entrant next() after a genuinely-pending await is still
        // caught (#771). No-op when no async generator is active.
        savedGen?.MarkBodySuspended();
        try
        {
            return await (IsHostedExecution
                ? task.WaitAsync(ShutdownToken)
                : task);
        }
        finally
        {
            _environment = saved;
            CurrentAsyncGenerator = savedGen;
            savedGen?.MarkBodyResumed();
        }
    }

    /// <summary>
    /// Yields to the scheduler without letting another async frame's ambient environment
    /// replace the current frame's scope when execution resumes. Unlike guest await values,
    /// <see cref="Task.Yield"/> is not represented by a <see cref="Task{TResult}"/>, so it
    /// needs its own environment-preserving path.
    /// </summary>
    internal async ValueTask YieldPreservingEnvironment()
    {
        RuntimeEnvironment saved = _environment;
        var savedGen = CurrentAsyncGenerator;
        savedGen?.MarkBodySuspended();
        try
        {
            await Task.Yield();
        }
        finally
        {
            _environment = saved;
            CurrentAsyncGenerator = savedGen;
            savedGen?.MarkBodyResumed();
        }
    }

    internal async ValueTask<ExecutionResult> ExecuteBlockAsync(List<Stmt> statements, RuntimeEnvironment environment)
    {
        if (statements.Any(statement => statement is Stmt.Using))
            return await ExecuteUsingHandlerBlockCore(new AsyncEvaluationContext(this), statements, environment);

        using (PushScope(environment))
        {
            ReserveLexicalDeclarations(statements);
            // JS hoists function declarations to the top of their enclosing function/block scope.
            // The sync ExecuteBlock does the same; without it an async body never sees a function
            // declared after a reference to it — e.g. the `async function* __genArrow_N` the
            // GeneratorArrowLifter appends at body END to lift an async-generator expression that
            // closes over an enclosing local, which the `const g = __genArrow_N` reference precedes
            // (#924, the async analog of #534).
            HoistFunctionDeclarations(statements);

            var completion = ExecutionResult.Success();
            foreach (Stmt statement in statements)
            {
                var result = (await ExecuteStatementAsync(statement)).UpdateEmpty(completion);
                if (result.IsAbrupt) return result;
                completion = result;
            }
            return completion;
        }
    }

    private async Task<ExecutionResult> ExecuteForOfAsync(Stmt.ForOf forOf)
    {
        var completion = ExecutionResult.Success(RuntimeValue.Undefined);
        // Drain any labels parked by ExecuteLabeledStatementAsyncVT before evaluating the iterable, so a
        // `break`/`continue <label>` targeting this loop (including via the async-iterator path below) is
        // matched here rather than escaping — and so a labeled loop produced by the iterable expression
        // can't steal this loop's label. TakePendingLoopLabels returns empty when none are parked, so the
        // unlabeled path is unchanged (#728).
        var labels = TakePendingLoopLabels();
        object? iterable = (await EvaluateAsync(forOf.Iterable)).ToObject();

        // For 'for await...of', check for async iterator protocol first
        if (forOf.IsAsync)
        {
            var asyncIterator = TryGetAsyncIterator(iterable);
            if (asyncIterator is { } record)
            {
                return await IterateAsyncIterator(record, forOf, labels);
            }
            // Keep the result object through the async-from-sync continuation:
            // IEnumerable discards the final value before it can be adopted.
            if (iterable is not null && iterable is not string)
            {
                object? factory = GetSymbolPropertyValue(iterable, SharpTSSymbol.Iterator);
                if (factory is not null and not SharpTSUndefined)
                {
                    object? acquired = InvokeAsyncIteratorMethod(iterable, factory, "[Symbol.iterator]", []);
                    return await IterateAsyncIterator(CaptureAsyncIterator(acquired), forOf, labels, fromSync: true);
                }
                if (iterable is not (SharpTSBuffer or SharpTSTypedArray or SharpTSIterator))
                    throw new ThrowException(new SharpTSTypeError("[Symbol.iterator] must be a function"));
            }
            // Intrinsic values without a runtime protocol use their enumerable adapter.
        }

        // Check for Symbol.iterator protocol first (works for both sync and async for...of)
        var syncIterator = TryGetSymbolIterator(iterable);

        // for-await-of also accepts sync iterables. Keep this fallback aligned
        // with ExecuteForOf and GetIterableElements.
        IEnumerable<object?> items = syncIterator ?? (iterable switch
        {
            SharpTSArray arr => arr,
            SharpTSBuffer buffer => buffer.Data.Select(b => (object?)(double)b),
            SharpTSTypedArray typed => typed.ToArray(),
            SharpTSMap map => map.Entries().Elements,
            SharpTSSet set => set.Values().Elements,
            SharpTSIterator iter => iter.Elements,
            SharpTSGenerator => throw new ThrowException(new SharpTSTypeError("[Symbol.iterator] must be a function")),
            string s => StringBuiltIns.IterateCodePoints(s),
            _ => throw new ThrowException(new SharpTSTypeError(
                "for...of requires an iterable (array, Map, Set, or iterator)."))
        });

        var iterator = items.GetEnumerator();
        bool preserveThrow = false;
        bool disposeIterator = true;
        try
        {
            while (iterator.MoveNext())
            {
                ThrowIfExecutionCancelled();
                // CreateAsyncFromSyncIterator adopts each yielded value.
                object? value = iterator.Current;
                if (forOf.IsAsync)
                {
                    // Value adoption is part of AsyncFromSyncIterator.next(). A
                    // rejected step leaves the underlying iterator resumable.
                    disposeIterator = false;
                    value = await AwaitAsyncIterationValue(value);
                    disposeIterator = true;
                }

                var result = await ExecuteLoopBodyAsync(forOf.Variable, forOf.IsDeclaration && !forOf.IsVar, value, forOf.Body);
                result = UpdateLoopCompletion(ref completion, result);
                preserveThrow = result.Type == ExecutionResult.ResultType.Throw;
                var (shouldBreak, shouldContinue, abruptResult) = HandleLoopResult(result, labels);
                if (shouldBreak) return completion;
                if (shouldContinue) continue;
                if (abruptResult.HasValue) return abruptResult.Value;

                ProcessPendingCallbacks(processMicrotasks: false);
            }
            return completion;
        }
        catch
        {
            preserveThrow = true;
            throw;
        }
        finally
        {
            try { if (disposeIterator) iterator.Dispose(); }
            catch when (preserveThrow)
            {
                // A failing IteratorClose cannot replace an existing throw.
            }
        }
    }
    /// <summary>
    /// Applies the PromiseResolve-style value adoption required by
    /// CreateAsyncFromSyncIterator.
    /// </summary>
    private async Task<object?> AwaitAsyncIterationValue(object? value)
    {
        if (value is SharpTSPromise promise)
            return await AwaitPreservingEnvironment(NormalizePromiseForAwait(promise));
        if (value is Task<object?> task)
            return await AwaitPreservingEnvironment(task);
        if (TryGetThenable(value, out var thenFn))
            return await AwaitPreservingEnvironment(AdoptThenable(value!, thenFn));
        return value;
    }

    /// <summary>
    /// Performs Await's intrinsic PromiseResolve identity decision before
    /// choosing native task reuse or queued assimilation through the live then.
    /// </summary>
    private Task<object?> NormalizePromiseForAwait(SharpTSPromise promise)
    {
        // Read exactly once, without consulting a shadowable Promise binding.
        // A throwing constructor getter is an abrupt PromiseResolve completion.
        if (ReferenceEquals(GetProperty(promise, "constructor"), PromiseGlobalValue))
            return promise.GetValueAsync();

        // Inline settlement keeps resumed interpreter work visible to the event
        // loop, matching existing async-return/combinator capability adoption.
        var completion = new TaskCompletionSource<object?>();
        PromiseBuiltIns.ResolveThenableIntoCapability(this, completion, promise);
        return completion.Task;
    }

    // External async-generator return arguments use intrinsic PromiseResolve,
    // independently of ordinary body return/yield values.
    internal async Task<object?> AwaitAsyncGeneratorReturnValue(object? value)
    {
        var saved = _environment;
        var savedGen = CurrentAsyncGenerator;
        try
        {
            Task<object?> task;
            try
            {
                if (value is SharpTSPromise promise)
                    task = NormalizePromiseForAwait(promise);
                else if (value is Task<object?> nativeTask)
                    task = nativeTask;
                else
                {
                    var completion = new TaskCompletionSource<object?>();
                    PromiseBuiltIns.ResolveThenableIntoCapability(this, completion, value);
                    task = completion.Task;
                }
            }
            catch (Exception error) { task = Task.FromException<object?>(error); }

            // Even an available primitive resumes in a Promise job. This is
            // request adoption, so do not toggle a possibly unrelated caller
            // generator's running flag as a body await would.
            return await QueuePromiseReaction(() => task);
        }
        finally
        {
            _environment = saved;
            CurrentAsyncGenerator = savedGen;
        }
    }

    private async Task<ExecutionResult> ExecuteLoopBodyAsync(Token variable, bool isDeclaration, object? value, Stmt body)
    {
        var loopEnv = CreateIterationEnvironment(variable, isDeclaration, value);

        RuntimeEnvironment prev = _environment;
        _environment = loopEnv;
        try
        {
            return await ExecuteStatementAsync(body);
        }
        finally
        {
            _environment = prev;
        }
    }

    internal readonly record struct AsyncIteratorRecord(object Iterator, object? Next);

    /// <summary>
    /// Tries to get an async iterator from an object via Symbol.asyncIterator.
    /// Includes async generators' inherited method and observable overrides.
    /// </summary>
    internal AsyncIteratorRecord? TryGetAsyncIterator(object? iterable)
    {
        // Web Streams ReadableStream: wrap in an async iterator that
        // delegates next() to a default reader's read(). Matches Node 18+
        // behaviour where `for await (const chunk of rs)` works natively.
        if (iterable is SharpTSReadableStream rs)
        {
            if (rs.Locked)
            {
                throw new InterpreterException("TypeError: ReadableStream is already locked to a reader");
            }
            var reader = new SharpTSReadableStreamDefaultReader(rs);
            rs.Reader = reader;
            return CaptureAsyncIterator(new SharpTSReadableStreamAsyncIterator(rs, reader));
        }

        // node:stream Readable (incl. Duplex/Transform/PassThrough) — wrap in an async
        // iterator that pulls buffered chunks and parks on a slow producer (#1024).
        if (iterable is SharpTSReadable readable)
        {
            return CaptureAsyncIterator(new SharpTSReadableAsyncIterator(readable));
        }

        var asyncIteratorFn = iterable is null
            ? null
            : GetSymbolPropertyValue(iterable, SharpTSSymbol.AsyncIterator);
        // GetMethod permits the synchronous fallback only for an absent method.
        if (asyncIteratorFn is null or SharpTSUndefined)
            return null;
        if (asyncIteratorFn is not ISharpTSCallable callable)
            throw new ThrowException(new SharpTSTypeError("[Symbol.asyncIterator] must be a function"));
        return CaptureAsyncIterator(FunctionBuiltIns.CallWithThis(this, callable, iterable, []));
    }

    private AsyncIteratorRecord CaptureAsyncIterator(object? iterator)
    {
        if (!RuntimeValue.FromBoxed(iterator).IsObject)
            throw new ThrowException(new SharpTSTypeError("Symbol.asyncIterator must return an object."));
        return new(iterator!, GetPropertyValue(iterator, "next"));
    }

    internal object? InvokeAsyncIteratorMethod(object iterator, object? method, string name, List<object?> args)
    {
        if (method is not ISharpTSCallable callable)
            throw new ThrowException(new SharpTSTypeError($"Async iterator.{name} must be a function."));
        return FunctionBuiltIns.CallWithThis(this, callable, iterator, args);
    }

    /// <summary>
    /// Iterates an async iterator by repeatedly calling .next() and awaiting results.
    /// </summary>
    private async Task<ExecutionResult> IterateAsyncIterator(AsyncIteratorRecord record, Stmt.ForOf forOf,
        IReadOnlyList<string>? labels = null, bool fromSync = false)
    {
        var completion = ExecutionResult.Success(RuntimeValue.Undefined);
        object asyncIterator = record.Iterator;
        while (true)
        {
            ThrowIfExecutionCancelled();
            var nextResult = fromSync
                ? await AwaitSyncIteratorResult(asyncIterator,
                    InvokeAsyncIteratorMethod(asyncIterator, record.Next, "next", []), closeOnRejection: true)
                : await AwaitAsyncIteratorStep(asyncIterator, record.Next, "next", []);

            if (IsTruthy(GetPropertyValue(nextResult, "done"))) break;
            object? value = GetPropertyValue(nextResult, "value");

            ExecutionResult result;
            try
            {
                result = await ExecuteLoopBodyAsync(forOf.Variable, forOf.IsDeclaration && !forOf.IsVar, value, forOf.Body);
            }
            catch
            {
                // Binding initialization/assignment is part of the loop body
                // completion and must close a real async iterator on failure.
                await Close(preserveThrow: true);
                throw;
            }
            result = UpdateLoopCompletion(ref completion, result);
            var (shouldBreak, shouldContinue, abruptResult) = HandleLoopResult(result, labels);
            // An early exit (break, or a return/throw out of the loop body) closes the iterator before
            // leaving: ECMA-262 AsyncIteratorClose calls return() and awaits it, so a suspended async
            // generator runs its finally blocks (#697 / cleanup). A lazy generator is otherwise simply
            // abandoned at its yield and its finally never runs. The labels (#728) match a labeled
            // break/continue that targets this for-await loop rather than escaping it.
            if (shouldBreak)
            {
                await Close(preserveThrow: false);
                return completion;
            }
            if (shouldContinue) continue;
            if (abruptResult.HasValue)
            {
                await Close(
                    preserveThrow: abruptResult.Value.Type == ExecutionResult.ResultType.Throw);
                return abruptResult.Value;
            }

            // Process any pending timer callbacks
            ProcessPendingCallbacks(processMicrotasks: false);
        }

        return completion;

        Task Close(bool preserveThrow) => fromSync
            ? CloseAsyncFromSyncIterator(asyncIterator, preserveThrow)
            : CloseAsyncIteratorOnEarlyExit(asyncIterator, preserveThrow);
    }

    private async Task CloseAsyncFromSyncIterator(object iterator, bool preserveThrow)
    {
        try
        {
            object? method = GetPropertyValue(iterator, "return");
            if (method is null or SharpTSUndefined) return;
            await AwaitSyncIteratorResult(iterator,
                InvokeAsyncIteratorMethod(iterator, method, "return", []), closeOnRejection: false);
        }
        catch when (preserveThrow) { }
    }

    // Even a fulfilled value resumes in a later promise job for AsyncGeneratorYield
    // and Array.fromAsync. Keep the existing for-await fast path separate.
    internal Task<object?> AwaitQueuedIterationValue(object? value)
        => AwaitPreservingEnvironment(QueueNativeAwait(ResolveAsyncIteratorResult(value)));

    internal async Task<object?> AwaitSyncIteratorResult(
        object iterator, object? result, bool closeOnRejection, bool queueAdoption = false)
    {
        if (!RuntimeValue.FromBoxed(result).IsObject)
            throw new ThrowException(new SharpTSTypeError("Iterator result must be an object."));
        bool done = IsTruthy(GetPropertyValue(result, "done"));
        object? value = GetPropertyValue(result, "value");
        try
        {
            value = queueAdoption
                ? await AwaitQueuedIterationValue(value)
                : await AwaitAsyncIterationValue(value);
        }
        catch (Exception error) when (!done && closeOnRejection &&
            error is not (OperationCanceledException or WorkerTerminatedException or ThreadInterruptedException))
        {
            CloseIterator(iterator, preserveThrow: true);
            throw;
        }
        return new SharpTSIteratorResult(value, done);
    }

    /// <summary>
    /// AsyncIteratorClose preserves an existing throw after attempting cleanup.
    /// For other early exits, a failed return lookup/call/await or a nonobject
    /// result replaces the loop completion.
    /// </summary>
    internal async Task CloseAsyncIteratorOnEarlyExit(object asyncIterator, bool preserveThrow)
    {
        var saved = _environment;
        var savedGen = CurrentAsyncGenerator;
        try
        {
            // GetMethod distinguishes an absent method from a failed lookup or
            // a present noncallable. Read once and retain the iterator receiver.
            object? returnMethod = GetPropertyValue(asyncIterator, "return");
            if (returnMethod is null or SharpTSUndefined)
                return;
            if (returnMethod is not ISharpTSCallable callable)
                throw new ThrowException(new SharpTSTypeError(
                    "Async iterator.return must be a function."));

            object? result = FunctionBuiltIns.CallWithThis(this, callable, asyncIterator, []);

            // A delegate may eagerly repoint the ambient frame while starting
            // its cleanup. Await and its continuation belong to the loop owner.
            _environment = saved;
            CurrentAsyncGenerator = savedGen;
            var task = ResolveAsyncIteratorResult(result);
            _environment = saved;
            CurrentAsyncGenerator = savedGen;
            result = await AwaitPreservingEnvironment(QueueNativeAwait(task));

            // An original throw wins even over a primitive cleanup result.
            if (!preserveThrow && !RuntimeValue.FromBoxed(result).IsObject)
                throw new ThrowException(new SharpTSTypeError(
                    "Async iterator.return must return an object."));
        }
        catch when (preserveThrow)
        {
            // Preserve the original body throw, including null/falsy values.
        }
        finally
        {
            _environment = saved;
            CurrentAsyncGenerator = savedGen;
        }
    }

    internal async Task<object?> AwaitAsyncIteratorStep(object iterator, object? method, string name, List<object?> args)
    {
        // The caller's scope must survive starting another async generator (#689).
        var saved = _environment;
        var savedGen = CurrentAsyncGenerator;
        Task<object?> step;
        try
        {
            step = ResolveAsyncIteratorResult(InvokeAsyncIteratorMethod(iterator, method, name, args));
        }
        finally
        {
            _environment = saved;
            CurrentAsyncGenerator = savedGen;
        }

        var result = await AwaitPreservingEnvironment(QueueNativeAwait(step));
        if (!RuntimeValue.FromBoxed(result).IsObject)
            throw new ThrowException(new SharpTSTypeError($"Async iterator.{name} must return an object."));
        return result;
    }

    // Expose the synchronous PromiseResolve phase separately from awaiting its
    // result: async-from-sync consumers must close immediately if it throws.
    internal Task<object?> ResolveAsyncIteratorResult(object? result)
    {
        var saved = _environment;
        var savedGen = CurrentAsyncGenerator;
        try
        {
            if (result is SharpTSPromise promise)
                return NormalizePromiseForAwait(promise);
            if (result is Task<object?> task)
                return task;

            var completion = new TaskCompletionSource<object?>();
            PromiseBuiltIns.ResolveThenableIntoCapability(this, completion, result);
            return completion.Task;
        }
        finally
        {
            _environment = saved;
            CurrentAsyncGenerator = savedGen;
        }
    }

    private async Task<ExecutionResult> ExecuteForInAsync(Stmt.ForIn forIn)
    {
        var completion = ExecutionResult.Success(RuntimeValue.Undefined);
        var labels = TakePendingLoopLabels();
        object? obj = (await EvaluateAsync(forIn.Object)).ToObject();

        IEnumerable<string> keys = obj switch
        {
            SharpTSClass klass => EnumeratePrototypeForInKeys(klass),
            ISharpTSCallable callable => EnumeratePrototypeForInKeys(callable),
            ISharpTSOwnPropertyObject ownPropertyObject => ownPropertyObject.OwnProperties.OwnEnumerableKeys(),
            // Own enumerable keys only, hiding boxed-primitive internal slots and
            // honoring enumerability — consistent with Object.keys (#475).
            // Snapshot candidates before the body; keep descriptor checks live.
            SharpTSObject o => o.OwnVisibleStringKeys().ToArray().Where(o.IsOwnEnumerableProperty),
            SharpTSInstance inst => inst.OwnEnumerableKeys(),
            // for...in skips holes per ECMA-262.
            SharpTSArray arr => Enumerable.Range(0, arr.Length).Where(arr.HasIndex).Select(i => i.ToString()),
            SharpTSRegExp regex => regex.OwnEnumerableKeys(),
            // Plain Dictionary<string, object?> from runtime helpers (e.g.,
            // Web Streams iterator results) — see SharpTSReadableStream.MakeReadResult.
            IDictionary<string, object?> d => d.Keys,
            _ => throw new InterpreterException("for...in requires an object.")
        };

        foreach (var key in keys)
        {
            ThrowIfExecutionCancelled();
            var result = await ExecuteLoopBodyAsync(forIn.Variable, forIn.IsDeclaration && !forIn.IsVar, key, forIn.Body);
            result = UpdateLoopCompletion(ref completion, result);
            var (shouldBreak, shouldContinue, abruptResult) = HandleLoopResult(result, labels);
            if (shouldBreak) return completion;
            if (shouldContinue) continue;
            if (abruptResult.HasValue) return abruptResult.Value;

            // Process any pending timer callbacks
            ProcessPendingCallbacks(processMicrotasks: false);
        }

        return completion;
    }

    // ===================== Async Statement Handlers for Registry =====================
    // These methods return ValueTask<ExecutionResult> for use with DispatchStmtAsync.
    // They wrap the existing async execution logic in ValueTask.

    internal ValueTask<ExecutionResult> ExecuteBlockAsyncVT(Stmt.Block block)
    {
        // A single expression introduces no bindings or cleanup. Still dispatch the
        // statement so debuggers see it and a nested await suspends normally.
        if (block.Statements is [Stmt.Expression expression])
            return ExecuteStatementAsync(expression);
        return ExecuteBlockAsync(block.Statements, GetBlockEnvironment(block));
    }

    internal async ValueTask<ExecutionResult> ExecuteSequenceAsyncVT(Stmt.Sequence seq)
    {
        var completion = ExecutionResult.Success();
        foreach (var s in seq.Statements)
        {
            var result = (await ExecuteStatementAsync(s)).UpdateEmpty(completion);
            if (result.IsAbrupt) return result;
            completion = result;
        }
        return completion;
    }

    internal async ValueTask<ExecutionResult> ExecuteExpressionAsyncVT(Stmt.Expression exprStmt)
    {
        var value = await EvaluateAsync(exprStmt.Expr);
        return exprStmt.HasEmptyCompletion ? ExecutionResult.Success() : ExecutionResult.Success(value);
    }

    internal async ValueTask<ExecutionResult> ExecuteIfAsyncVT(Stmt.If ifStmt)
    {
        if (IsTruthy(await EvaluateAsync(ifStmt.Condition)))
        {
            return (await ExecuteStatementAsync(ifStmt.ThenBranch)).UpdateEmpty(ExecutionResult.Success(RuntimeValue.Undefined));
        }
        else if (ifStmt.ElseBranch != null)
        {
            return (await ExecuteStatementAsync(ifStmt.ElseBranch)).UpdateEmpty(ExecutionResult.Success(RuntimeValue.Undefined));
        }
        return ExecutionResult.Success(RuntimeValue.Undefined);
    }

    internal ValueTask<ExecutionResult> ExecuteWhileAsyncVT(Stmt.While whileStmt)
    {
        var labels = TakePendingLoopLabels();
        return ExecuteWhileCore(_asyncContext, whileStmt, labels);
    }

    internal ValueTask<ExecutionResult> ExecuteDoWhileAsyncVT(Stmt.DoWhile doWhileStmt)
    {
        var labels = TakePendingLoopLabels();
        return ExecuteDoWhileCore(_asyncContext, doWhileStmt, labels);
    }

    internal ValueTask<ExecutionResult> ExecuteForAsyncVT(Stmt.For forStmt)
    {
        // Drain labels parked for this loop so a `break`/`continue <label>` targeting it (e.g. from an
        // inner `for await`) is matched here instead of escaping. Empty when unlabeled (#728).
        var labels = TakePendingLoopLabels();
        return ExecuteForCore(_asyncContext, forStmt, labels);
    }

    internal async ValueTask<ExecutionResult> ExecuteForOfAsyncVT(Stmt.ForOf forOf)
    {
        return await ExecuteForOfAsync(forOf);
    }

    internal async ValueTask<ExecutionResult> ExecuteForInAsyncVT(Stmt.ForIn forIn)
    {
        return await ExecuteForInAsync(forIn);
    }

    /// <summary>
    /// Async analog of <see cref="ExecuteLabeledStatement"/>. Parks the chain's labels for the loop it
    /// wraps (drained by the async loop at entry, so a matching <c>continue</c>/<c>break</c> targets that
    /// loop) and executes the inner statement through the <em>async</em> path. Registering this is what
    /// routes a labeled <c>for await</c> to the async-iterator lowering instead of the synchronous
    /// executor — the latter throws "requires an iterable" on an async iterator (#728).
    /// </summary>
    internal async ValueTask<ExecutionResult> ExecuteLabeledStatementAsyncVT(Stmt.LabeledStatement labeledStmt)
    {
        // Flatten a chain of labels (a: b: stmt) down to the statement they wrap.
        List<string> labels = [];
        Stmt inner = labeledStmt;
        while (inner is Stmt.LabeledStatement ls)
        {
            labels.Add(ls.Label.Lexeme);
            inner = ls.Statement;
        }

        bool isLoop = inner is Stmt.While or Stmt.DoWhile or Stmt.For or Stmt.ForOf or Stmt.ForIn;

        if (isLoop)
        {
            // Park the labels for the loop; it drains them at entry and handles a matching
            // continue/break itself. Restore on the way out so an undrained label can't leak.
            int baseCount = _pendingLoopLabels.Count;
            _pendingLoopLabels.AddRange(labels);
            ExecutionResult result;
            try
            {
                result = await ExecuteStatementAsync(inner);
            }
            finally
            {
                if (_pendingLoopLabels.Count > baseCount)
                    _pendingLoopLabels.RemoveRange(baseCount, _pendingLoopLabels.Count - baseCount);
            }
            // The loop absorbs continue/break for its labels; guard a matching break defensively.
            if (result.Type == ExecutionResult.ResultType.Break &&
                result.TargetLabel != null && labels.Contains(result.TargetLabel))
                return ExecutionResult.Success().UpdateEmpty(result);
            return result;
        }

        // Non-loop labeled statement: only `break <label>` is meaningful.
        var r = await ExecuteStatementAsync(inner);
        if (r.Type == ExecutionResult.ResultType.Break &&
            r.TargetLabel != null && labels.Contains(r.TargetLabel))
            return ExecutionResult.Success().UpdateEmpty(r);
        return r;
    }

    internal async ValueTask<ExecutionResult> ExecuteSwitchAsyncVT(Stmt.Switch switchStmt)
    {
        return await ExecuteSwitchCore(_asyncContext, switchStmt);
    }

    internal async ValueTask<ExecutionResult> ExecuteTryCatchAsyncVT(Stmt.TryCatch tryCatch)
    {
        return await ExecuteTryCatchCore(_asyncContext, tryCatch);
    }

    internal async ValueTask<ExecutionResult> ExecuteThrowAsyncVT(Stmt.Throw throwStmt)
    {
        return ExecutionResult.Throw(await EvaluateAsync(throwStmt.Value));
    }

    internal async ValueTask<ExecutionResult> ExecuteVarAsyncVT(Stmt.Var varStmt)
    {
        RuntimeValue value = RuntimeValue.Undefined;
        if (varStmt.Initializer != null)
        {
            value = await EvaluateVariableInitializerCore(_asyncContext, varStmt.Initializer, varStmt.Name);
        }
        var target = varStmt.IsVar ? _environment.VarDeclarationTarget ?? _environment : _environment;
        if (varStmt.IsVar && varStmt.Initializer is null && target.IsDefinedLocally(varStmt.Name.Lexeme))
            return ExecutionResult.Success();
        target.DefineRV(varStmt.Name.Lexeme, value);
        ObserveDiscardedReactionResult(value);
        return ExecutionResult.Success();
    }

    internal async ValueTask<ExecutionResult> ExecuteConstAsyncVT(Stmt.Const constStmt)
    {
        RuntimeValue constValue = await EvaluateVariableInitializerCore(_asyncContext, constStmt.Initializer, constStmt.Name);
        _environment.DefineRV(constStmt.Name.Lexeme, constValue);
        ObserveDiscardedReactionResult(constValue);
        return ExecutionResult.Success();
    }

    internal async ValueTask<ExecutionResult> ExecuteReturnAsyncVT(Stmt.Return returnStmt)
    {
        // Bare `return;` completes with `undefined`, not null — see VisitReturn (#480).
        if (returnStmt.Value == null)
            return ExecutionResult.Return(RuntimeValue.Undefined);
        return ExecutionResult.Return((await EvaluateAsync(returnStmt.Value)).ToObject());
    }

    // ===================== Async Expression Helpers =====================

    private async ValueTask<RuntimeValue> EvaluateBinaryAsync(Expr.Binary binary)
    {
        var leftRV = await EvaluateAsync(binary.Left);
        var rightRV = await EvaluateAsync(binary.Right);

        // Fast path: both operands are numbers
        if (leftRV.IsNumber && rightRV.IsNumber)
        {
            double l = leftRV.AsNumber(), r = rightRV.AsNumber();
            var desc = SemanticOperatorResolver.Resolve(binary.Operator.Type);
            switch (desc)
            {
                case OperatorDescriptor.Plus:
                    return RuntimeValue.FromNumber(l + r);
                case OperatorDescriptor.Arithmetic:
                    return RuntimeValue.FromNumber(EvaluateArithmetic(binary.Operator.Type, l, r));
                case OperatorDescriptor.Power:
                    return RuntimeValue.FromNumber(Math.Pow(l, r));
                case OperatorDescriptor.Comparison:
                    return RuntimeValue.FromBoolean(EvaluateComparison(binary.Operator.Type, l, r));
                case OperatorDescriptor.Equality eq:
                    // ECMA-262 7.2.16: NaN is never strictly equal to anything
                    // (including itself). Use IEEE 754 `==` which returns false
                    // for NaN comparisons; Double.Equals is .NET-specific and
                    // treats NaN as equal to itself. Mirrors the sync fast path
                    // in EvaluateBinary (Interpreter.Calls.cs).
                    bool equal = l == r;
                    return RuntimeValue.FromBoolean(eq.IsNegated ? !equal : equal);
                case OperatorDescriptor.Bitwise or OperatorDescriptor.BitwiseShift:
                    return RuntimeValue.FromNumber(EvaluateBitwise(binary.Operator.Type, JsToInt32(l), JsToInt32(r)));
                case OperatorDescriptor.UnsignedRightShift:
                    return RuntimeValue.FromNumber((double)(JsToUint32(l) >> (JsToInt32(r) & 0x1F)));
            }
        }

        return EvaluateBinaryOperationRV(binary.Operator, leftRV, rightRV);
    }

    private ValueTask<RuntimeValue> EvaluateLogicalAsync(Expr.Logical logical) =>
        EvaluateLogicalCoreAsync(
            logical.Operator.Type,
            EvaluateAsync(logical.Left),
            () => EvaluateAsync(logical.Right));

    private ValueTask<RuntimeValue> EvaluateNullishCoalescingAsync(Expr.NullishCoalescing nc) =>
        EvaluateNullishCoalescingCoreAsync(
            EvaluateAsync(nc.Left),
            () => EvaluateAsync(nc.Right));

    private ValueTask<RuntimeValue> EvaluateTernaryAsync(Expr.Ternary ternary) =>
        EvaluateTernaryCoreAsync(
            EvaluateAsync(ternary.Condition),
            () => EvaluateAsync(ternary.ThenBranch),
            () => EvaluateAsync(ternary.ElseBranch));

    private async Task<RuntimeValue> EvaluateUnaryAsync(Expr.Unary unary)
    {
        // Parentheses preserve an identifier Reference for typeof's unresolvable exemption.
        if (unary.Operator.Type == TokenType.TYPEOF)
        {
            Expr reference = unary.Right;
            while (reference is Expr.Grouping grouping) reference = grouping.Expression;
            if (reference is Expr.Variable variable)
            {
                var right = LookupVariableRV(variable.Name, variable, allowUnresolvable: true);
                return RuntimeValue.FromString(right.TypeofString());
            }
        }

        var rv = await EvaluateAsync(unary.Right);
        return EvaluateUnaryOperationRV(unary.Operator, rv);
    }

    private async ValueTask<RuntimeValue> EvaluateAssignAsync(Expr.Assign assign)
    {
        var selected = SelectVariableAssignment(assign.Name, assign);
        var rv = assign.IsVarRedeclaration
            ? await EvaluateVariableInitializerCore(_asyncContext, assign.Value, assign.Name)
            : await EvaluateAsync(assign.Value);
        AssignSelectedVariable(selected, assign.Name, rv);

        ObserveDiscardedReactionResult(rv);
        return rv;
    }

    private async ValueTask<RuntimeValue> EvaluateCallAsync(Expr.Call call)
    {
        // Use async context with unified core - handles all special cases
        return RuntimeValue.FromBoxed(await EvaluateCallCore(_asyncContext, call));
    }

    private async Task<RuntimeValue> EvaluateNewAsync(Expr.New newExpr)
    {
        // Use async context with unified core - handles all built-in types
        return RuntimeValue.FromBoxed(await EvaluateNewCore(_asyncContext, newExpr));
    }

    private async Task<RuntimeValue> EvaluateArrayAsync(Expr.ArrayLiteral array)
    {
        // Use async context with unified core
        return RuntimeValue.FromBoxed(await EvaluateArrayCore(_asyncContext, array));
    }

    private async Task<RuntimeValue> EvaluateObjectAsync(Expr.ObjectLiteral obj)
    {
        // Use async context with unified core
        return RuntimeValue.FromBoxed(await EvaluateObjectCore(_asyncContext, obj));
    }

    private async Task<RuntimeValue> EvaluateTemplateLiteralAsync(Expr.TemplateLiteral template)
    {
        var evaluatedExprs = new List<object?>();
        foreach (var expr in template.Expressions)
        {
            // ToPrimitive (string hint) so boxed wrappers render their primitive (#708).
            evaluatedExprs.Add(ToPrimitive((await EvaluateAsync(expr)).ToObject(), PrimitiveHint.String));
        }
        return RuntimeValue.FromString(BuildTemplateLiteralString(template.Strings, evaluatedExprs));
    }

    private async Task<RuntimeValue> EvaluateTaggedTemplateLiteralAsync(Expr.TaggedTemplateLiteral tagged)
    {
        object? tag = await EvaluateMemberCallReference(_asyncContext, tagged.Tag);

        var stringsArray = GetTemplateObject(tagged);

        List<object?> args = [stringsArray];
        foreach (var expr in tagged.Expressions)
            args.Add((await EvaluateAsync(expr)).ToObject());

        if (tag is not Runtime.Types.ISharpTSCallable callable)
            throw new ThrowException(new SharpTSTypeError($"{GetTypeofString(tag)} is not a function"));

        return RuntimeValue.FromBoxed(callable.Call(this, args));
    }

}
