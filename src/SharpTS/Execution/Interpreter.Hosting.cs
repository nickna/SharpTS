using SharpTS.Modules;
using SharpTS.Modules.Stdlib;
using SharpTS.Parsing;
using SharpTS.Runtime;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.BuiltIns.Modules;
using SharpTS.Runtime.BuiltIns.Modules.Interpreter;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.DotNet;
using SharpTS.Runtime.Types;
using SharpTS.TypeSystem;

namespace SharpTS.Execution;

public partial class Interpreter
{
    private int? _hostedOwnerThreadId;
    private volatile bool _hostedAcceptingWork;
    private int _hostedShutdownCheckpointDepth;
    private Action? _hostedWorkAvailable;
    private Action? _hostedTimerChanged;
    private Action<Exception>? _hostedUnhandledError;
    private Action<int>? _hostedProcessExit;

    private bool AcceptsHostedMicrotasks => _hostedWorkAvailable is null || _hostedAcceptingWork
        || (_hostedShutdownCheckpointDepth > 0
            && _hostedOwnerThreadId == System.Environment.CurrentManagedThreadId);
    private RuntimeEnvironment? _hostedScriptEnvironment;
    private int _hostedExitCode;
    private readonly HashSet<string> _hostedPreparedModules =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _hostedExecutingModules =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<object?>> _hostedDynamicImports =
        new(StringComparer.OrdinalIgnoreCase);

    internal void ConfigureHosted(
        IReadOnlyList<ParsedModule> modules,
        ModuleResolver resolver,
        TypeMap typeMap,
        DecoratorMode decoratorMode,
        Action workAvailable,
        Action timerChanged,
        Action<Exception> unhandledError,
        Action<int> processExit)
    {
        ArgumentNullException.ThrowIfNull(modules);
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(typeMap);
        ArgumentNullException.ThrowIfNull(workAvailable);
        ArgumentNullException.ThrowIfNull(timerChanged);
        ArgumentNullException.ThrowIfNull(unhandledError);
        ArgumentNullException.ThrowIfNull(processExit);
        ThrowIfDisposedForHostedOperation();

        int ownerThreadId = System.Environment.CurrentManagedThreadId;
        if (_hostedOwnerThreadId != null)
            throw new InvalidOperationException("Hosted SharpTS interpreter has already been configured.");

        _hostedOwnerThreadId = ownerThreadId;
        _hostedAcceptingWork = true;
        _hostedWorkAvailable = workAvailable;
        _hostedTimerChanged = timerChanged;
        _hostedUnhandledError = unhandledError;
        _hostedProcessExit = processExit;
        _waitForTopLevelPromises = false;
        _typeMap = typeMap;
        _moduleResolver = resolver;
        SetDecoratorMode(decoratorMode);
        EmitProcessLifecycleEvents = true;
        _hostedScriptEnvironment = new RuntimeEnvironment(_environment) { IsGlobalVariableEnvironment = true };

        if (modules.Count > 0)
            EntryModulePath ??= modules[^1].Path;

        PrepareHostedModules(modules);
    }

    internal async Task ExecuteHostedModuleAsync(ParsedModule module, bool isEntryModule)
    {
        AssertHostedOwnerThread();
        if (!_hostedAcceptingWork)
            return;

        if ((module.IsScript || module.IsCommonJs) && TopLevelAwaitDetector.Contains(module.Statements))
        {
            string kind = module.IsCommonJs ? "CommonJS modules" : "scripts";
            throw new InterpreterException($"Top-level await is not supported in {kind}: '{module.Path}'.");
        }

        if (module.IsScript)
        {
            ExecuteScriptFile(module, _hostedScriptEnvironment!);
            return;
        }

        if (module.IsCommonJs)
        {
            if (isEntryModule)
                ExecuteModule(module);
            return;
        }

        ModuleInstance moduleInstance = _loadedModules[module.Path];
        if (moduleInstance.IsExecuted)
            return;

        // Static graphs are already supplied in dependency order. Dynamic graphs
        // can point back into a module whose body is suspended; observe its live
        // bindings without recursively entering that body and deadlocking.
        if (!_hostedExecutingModules.Add(module.Path))
            return;

        try
        {
            if (InitializeHostedSpecialModule(module, moduleInstance))
                return;

            var moduleEnvironment = CreateEsModuleEnvironment();
            BindModuleImports(module, moduleEnvironment);

            using (PushModuleContext(moduleEnvironment, module, moduleInstance))
            {
                HoistFunctionDeclarations(module.Statements);
                HoistLocalLoopVarDeclarations(module.Statements);
                foreach (Stmt statement in module.Statements)
                {
                    ExecutionResult result = statement is Stmt.Export export
                        ? await ExecuteHostedExportAsync(export)
                        : await ExecuteStatementAsync(statement);
                    if (result.Type == ExecutionResult.ResultType.Throw)
                        throw new InterpreterException(
                            Stringify(result.Value.ToObject()),
                            filePath: module.Path);
                    if (result.IsAbrupt)
                        break;
                }
            }

            moduleInstance.IsExecuted = true;
        }
        catch (Exception exception) when (_hostedAcceptingWork)
        {
            throw new InterpreterException(
                $"Hosted module initialization failed in '{module.Path}': {exception.Message}");
        }
        finally
        {
            _hostedExecutingModules.Remove(module.Path);
        }
    }

    private void PrepareHostedModules(IEnumerable<ParsedModule> modules)
    {
        var newModules = new List<ParsedModule>();
        foreach (ParsedModule module in modules)
        {
            module.EnsureRuntimeImportsSupported();
            if (!_hostedPreparedModules.Add(module.Path))
                continue;
            newModules.Add(module);
            if (!module.IsScript && !module.IsCommonJs)
                _loadedModules.TryAdd(module.Path, CreateModuleInstance(module));
        }

        var variableResolver = new VariableResolver(this);
        foreach (ParsedModule module in newModules)
        {
            if (!module.IsBuiltIn)
                variableResolver.Resolve(module.Statements);
        }
    }

    internal async Task<object?> ExecuteHostedDynamicImportAsync(
        ParsedModule requestedModule)
    {
        AssertHostedOwnerThread();
        if (!_hostedAcceptingWork)
            throw new OperationCanceledException(
                "Hosted module initialization was cancelled.", ShutdownToken);

        if (requestedModule.IsScript || requestedModule.IsCommonJs)
        {
            if (TopLevelAwaitDetector.Contains(requestedModule.Statements))
            {
                string kind = requestedModule.IsCommonJs ? "CommonJS module" : "script";
                throw new InterpreterException(
                    $"Top-level await is not supported in dynamically imported {kind} " +
                    $"'{requestedModule.Path}'.");
            }
            ExecuteModule(requestedModule);
            return _loadedModules[requestedModule.Path].ExportsAsObject();
        }

        List<ParsedModule> modules = _moduleResolver!.GetRuntimeModulesInOrder(requestedModule);
        PrepareHostedModules(modules);
        foreach (ParsedModule module in modules)
        {
            if (!_hostedAcceptingWork)
            {
                throw new OperationCanceledException(
                    "Hosted module initialization was cancelled.", ShutdownToken);
            }
            Task execution = ExecuteHostedModuleAsync(module, isEntryModule: false);
            bool suspended = !execution.IsCompleted;
            await execution;
            if (suspended)
            {
                // Resume behind jobs queued by this completed module, without
                // draining nested jobs ahead of synchronous dependent modules.
                await WaitForHostedModuleJobAsync();
            }
            else
            {
                ProcessMicrotasks();
            }
            if (!_hostedAcceptingWork)
            {
                throw new OperationCanceledException(
                    "Hosted module initialization was cancelled.", ShutdownToken);
            }
        }

        // Publish the graph's namespace in a later job, after reactions queued
        // while its synchronous dependents were finishing.
        await WaitForHostedModuleJobAsync();
        if (!_hostedAcceptingWork)
        {
            throw new OperationCanceledException(
                "Hosted module initialization was cancelled.", ShutdownToken);
        }
        return _loadedModules[requestedModule.Path].ExportsAsObject();
    }

    private Task WaitForHostedModuleJobAsync()
    {
        AssertHostedOwnerThread();
        CancellationToken shutdownToken = ShutdownToken;
        if (!_hostedAcceptingWork)
        {
            throw new OperationCanceledException(
                "Hosted module initialization was cancelled.", shutdownToken);
        }

        var completion = new TaskCompletionSource<object?>();
        EnqueuePromiseJob(() => completion.TrySetResult(null));
        return completion.Task.WaitAsync(shutdownToken);
    }

    internal bool TryGetHostedDynamicImport(string path, out Task<object?> task) =>
        _hostedDynamicImports.TryGetValue(path, out task!);

    internal void TrackHostedDynamicImport(string path, Task<object?> task) =>
        _hostedDynamicImports[path] = task;

    internal void CompleteHostedDynamicImport(string path, Task<object?> task)
    {
        if (_hostedDynamicImports.TryGetValue(path, out Task<object?>? current) &&
            ReferenceEquals(current, task))
        {
            _hostedDynamicImports.Remove(path);
        }
    }

    internal bool IsHostedModuleExecuting(string path) =>
        _hostedExecutingModules.Contains(path);

    internal async Task<int?> ExecuteHostedMainAsync(IReadOnlyList<Stmt> statements)
    {
        AssertHostedOwnerThread();
        Stmt.Function? declaration = statements.OfType<Stmt.Function>().FirstOrDefault(function =>
            function.Name.Lexeme == "main" &&
            function.Body != null &&
            (function.Parameters.Count == 0 ||
                (function.Parameters.Count == 1 && function.Parameters[0].Type == "string[]")) &&
            (function.ReturnType is null or "void" or "number" or "Promise<void>" or "Promise<number>"));
        if (declaration is null ||
            !_environment.TryGet(declaration.Name.Lexeme, out RuntimeValue runtimeValue) ||
            runtimeValue.ToObject() is not ISharpTSCallable callable)
        {
            return null;
        }

        List<object?> arguments = declaration.Parameters.Count == 0
            ? []
            : [ProcessBuiltIns.GetArgv()];
        object? result = callable.CallBoxed(this, arguments);
        if (result is SharpTSPromise promise)
            result = await promise.Task;
        else if (result is Task<object?> task)
            result = await task;
        return result is double exitCode ? (int)exitCode : null;
    }

    private bool InitializeHostedSpecialModule(ParsedModule module, ModuleInstance moduleInstance)
    {
        if (module.IsDotNetModule)
        {
            foreach (var (name, clrType) in module.DotNetExports!)
                moduleInstance.SetExport(name, new DotNetClass(name, clrType));
            moduleInstance.IsExecuted = true;
            return true;
        }

        if (module.IsDotNetExtensionModule)
        {
            moduleInstance.IsExecuted = true;
            return true;
        }

        if (!module.IsBuiltIn)
            return false;

        string? primitiveName = PrimitiveRegistry.GetPrimitiveName(module.Path);
        if (primitiveName != null && PrimitiveModuleValues.HasInterpreterSupport(primitiveName))
        {
            foreach (var (name, value) in PrimitiveModuleValues.GetPrimitiveExports(primitiveName))
                moduleInstance.SetExport(name, value);
            moduleInstance.DefaultExport = moduleInstance.ExportsAsObject();
            moduleInstance.IsExecuted = true;
            return true;
        }

        string? moduleName = BuiltInModuleRegistry.GetModuleName(module.Path);
        if (moduleName != null && BuiltInModuleValues.HasInterpreterSupport(moduleName))
        {
            var exports = BuiltInModuleValues.GetModuleExports(moduleName);
            if (moduleName == "worker_threads" && WorkerThreadsContext is { } worker)
            {
                exports["workerData"] = worker.WorkerData;
                exports["parentPort"] = worker.ParentPort;
                exports["threadId"] = worker.ThreadId;
                exports["isMainThread"] = false;
            }
            foreach (var (name, value) in exports)
                moduleInstance.SetExport(name, value);
            moduleInstance.NamespaceObject = BuiltInModuleValues.TryCreateNamespaceOverride(moduleName, exports);
            moduleInstance.DefaultExport = moduleInstance.ExportsAsObject();
        }
        moduleInstance.IsExecuted = true;
        return true;
    }

    private async Task<ExecutionResult> ExecuteHostedExportAsync(Stmt.Export export)
    {
        if (!export.HasRuntimeBinding)
            return ExecutionResult.Success();

        if (export.ExportAssignment != null)
        {
            object? value = (await EvaluateAsync(export.ExportAssignment)).ToObject();
            if (_currentModule != null)
            {
                _currentModule.HasExportAssignment = true;
                _currentModule.ExportAssignmentValue = value;
            }
            return ExecutionResult.Success();
        }

        if (export.IsDefaultExport)
        {
            if (export.Declaration != null)
            {
                ExecutionResult result = await ExecuteStatementAsync(export.Declaration);
                if (result.IsAbrupt)
                    return result;
                var declaration = export.Declaration;
                RuntimeEnvironment bindingEnvironment = _environment;
                _currentModuleInstance!.SetDefaultExport(GetDeclaredValue(declaration, bindingEnvironment));
                _currentModuleInstance.SetLiveExport("default", bindingEnvironment, GetDeclaredToken(declaration));
            }
            else if (export.DefaultExpr != null)
            {
                _currentModuleInstance!.SetDefaultExport((await EvaluateAsync(export.DefaultExpr)).ToObject());
            }
            return ExecutionResult.Success();
        }

        if (export.Declaration != null)
        {
            ExecutionResult result = await ExecuteStatementAsync(export.Declaration);
            if (result.IsAbrupt)
                return result;
            if (!IsTypeOnlyDeclaration(export.Declaration))
            {
                foreach (var declaration in ExportDeclarationSequence.Declarations(export.Declaration))
                {
                    if (IsTypeOnlyDeclaration(declaration)) continue;
                    string name = GetDeclaredName(declaration);
                    RuntimeEnvironment bindingEnvironment = _environment;
                    _currentModuleInstance!.SetExport(name, GetDeclaredValue(declaration, bindingEnvironment));
                    _currentModuleInstance!.SetLiveExport(name, bindingEnvironment, GetDeclaredToken(declaration));
                }
            }
            return ExecutionResult.Success();
        }

        // Named exports and re-exports contain no locally evaluated expression.
        return ExecuteExport(export);
    }

    internal bool TryExecuteOneHostedMacrotask(bool timerDeadlineElapsed, out bool ranTimer)
    {
        AssertHostedOwnerThread();
        return TryExecuteOneOwnedMacrotask(timerDeadlineElapsed, out ranTimer);
    }

    private bool TryExecuteOneOwnedMacrotask(bool timerDeadlineElapsed, out bool ranTimer)
    {
        ranTimer = false;
        if (!_hostedAcceptingWork)
            return false;

        if (_callbackQueue.TryTake(out Action? callback, TimeSpan.Zero))
        {
            callback();
            return true;
        }

        VirtualTimer? timer = null;
        lock (_virtualTimersLock)
        {
            while (_virtualTimerQueue.TryPeek(out VirtualTimer? candidate, out var priority))
            {
                if (candidate.IsCancelled)
                {
                    _virtualTimerQueue.Dequeue();
                    continue;
                }

                if (!timerDeadlineElapsed && priority.FireTime > TimerNowMs)
                    break;

                timer = _virtualTimerQueue.Dequeue();
                if (timer.IsInterval && !timer.IsCancelled)
                {
                    timer.FireTimeMs += timer.IntervalMs;
                    _virtualTimerQueue.Enqueue(timer, (timer.FireTimeMs, _timerSequence++));
                }
                break;
            }
            _hasScheduledTimers = _virtualTimerQueue.Count > 0;
        }

        if (timer == null || timer.IsCancelled || _isDisposed)
            return false;
        ranTimer = true;
        timer.Callback();
        return true;
    }

    internal bool HasHostedImmediateWork(bool timerDeadlineElapsed)
    {
        if (!_hostedAcceptingWork || _isDisposed)
            return false;
        if (_callbackQueue.Count != 0)
            return true;
        if (Volatile.Read(ref _hasMicrotasks) != 0)
            return true;
        lock (_virtualTimersLock)
        {
            while (_virtualTimerQueue.TryPeek(out VirtualTimer? timer, out var priority))
            {
                if (!timer.IsCancelled)
                    return timerDeadlineElapsed || priority.FireTime <= TimerNowMs;
                _virtualTimerQueue.Dequeue();
            }
            _hasScheduledTimers = false;
        }
        return false;
    }

    internal (long FireTime, long Sequence, TimeSpan Delay)? GetHostedNextTimer()
    {
        lock (_virtualTimersLock)
        {
            while (_virtualTimerQueue.TryPeek(out VirtualTimer? timer, out var priority))
            {
                if (timer.IsCancelled)
                {
                    _virtualTimerQueue.Dequeue();
                    continue;
                }
                long milliseconds = Math.Max(0, priority.FireTime - TimerNowMs);
                return (priority.FireTime, priority.Seq, TimeSpan.FromMilliseconds(milliseconds));
            }
            _hasScheduledTimers = false;
            return null;
        }
    }

    internal void RejectHostedWork() => _hostedAcceptingWork = false;

    internal bool IsHostedExecution => _hostedOwnerThreadId != null;

    internal int GetProcessExitCode() =>
        IsHostedExecution ? _hostedExitCode : System.Environment.ExitCode;

    internal void SetProcessExitCode(int exitCode)
    {
        if (IsHostedExecution)
            _hostedExitCode = exitCode;
        else
            System.Environment.ExitCode = exitCode;
    }

    internal Task<object?> QueuePromiseReaction(Func<Task<object?>> reaction)
    {
        // Promise reactions are always jobs, including when the input promise is
        // already settled.  Relying on an async-method await is insufficient:
        // TaskAwaiter continues inline for a completed task, which lets a then
        // handler run in the middle of the current JavaScript job (#1440).
        // Likewise, consumers must resume after this job, rather than inline
        // when it completes and ahead of previously posted continuations.
        var completion = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ExecutionContext? registrationContext = ExecutionContext.Capture();
        EnqueuePromiseJob(() =>
        {
                Task<object?> reactionTask;
                try
                {
                    if (registrationContext == null)
                    {
                        reactionTask = reaction();
                    }
                    else
                    {
                        Task<object?>? contextualTask = null;
                        ExecutionContext.Run(
                            registrationContext,
                            _ => contextualTask = reaction(),
                            null);
                        reactionTask = contextualTask!;
                    }
                }
                catch (Exception exception)
                {
                    completion.TrySetException(exception);
                    return;
                }

                if (reactionTask.IsCompleted)
                {
                    TransferCompletion(reactionTask, completion);
                    return;
                }
                reactionTask.ContinueWith(
                    static (task, state) =>
                    {
                        var target = (TaskCompletionSource<object?>)state!;
                        TransferCompletion(task, target);
                    },
                    completion,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
        });
        return completion.Task;
    }

    private static void TransferCompletion(
        Task<object?> source,
        TaskCompletionSource<object?> destination)
    {
        if (source.IsCanceled)
            destination.TrySetCanceled();
        else if (source.Exception != null)
            destination.TrySetException(source.Exception.InnerException ?? source.Exception);
        else
            destination.TrySetResult(source.Result);
    }

    internal void CancelTimer(VirtualTimer timer)
    {
        timer.IsCancelled = true;
        _hostedTimerChanged?.Invoke();
    }

    internal void BeginHostedShutdown()
    {
        _hostedAcceptingWork = false;
        try { _shutdownCts.Cancel(); }
        catch (ObjectDisposedException) { }

        while (_callbackQueue.TryTake(out _, TimeSpan.Zero)) { }
        while (_pendingTimers.TryTake(out SharpTSTimeout? timer))
            timer.Cancel();
        lock (_virtualTimersLock)
        {
            _virtualTimerQueue.Clear();
            _hasScheduledTimers = false;
        }
    }

    internal void RunHostedBeforeExitCheckpoint(int exitCode)
    {
        AssertHostedOwnerThread();
        // Shutdown still rejects external notifications and new macrotasks.
        // Its own lifecycle listener and jobs may finish this owner checkpoint.
        _hostedShutdownCheckpointDepth++;
        try
        {
            if (!_exitEventEmitted)
                SharpTSProcess.Instance.EmitWith(this, "beforeExit", (double)exitCode);
            ProcessMicrotasks();
        }
        finally
        {
            _hostedShutdownCheckpointDepth--;
        }
    }

    internal void EmitHostedExit(int exitCode)
    {
        AssertHostedOwnerThread();
        if (_exitEventEmitted)
            return;
        _exitEventEmitted = true;
        ProcessBuiltIns.EmitExitEvent(this, exitCode);
    }

    internal void RequestProcessExit(int exitCode)
    {
        if (_hostedProcessExit == null)
        {
            ProcessControl.Exit(exitCode);
            return;
        }

        _exitEventEmitted = true; // ProcessBuiltIns emitted it synchronously first.
        _hostedProcessExit(exitCode);
    }

    private void AssertHostedOwnerThread()
    {
        ThrowIfDisposedForHostedOperation();
        int current = System.Environment.CurrentManagedThreadId;
        if (_hostedOwnerThreadId is not int owner)
            throw new InvalidOperationException("Hosted SharpTS interpreter has not been configured.");
        if (owner != current)
        {
            throw new InvalidOperationException(
                $"Hosted SharpTS interpreter belongs to managed thread {owner}; thread {current} cannot run guest work.");
        }
    }

    private void ThrowIfDisposedForHostedOperation()
    {
        if (_isDisposed)
            throw new ObjectDisposedException(nameof(Interpreter));
    }
}
