using System.Threading;
using SharpTS.Runtime;
using SharpTS.Runtime.Types;

namespace SharpTS.Execution;

public partial class Interpreter
{
    // Continuations share lexical environments, but select their active scope
    // independently. Keep generator bindings separate so ordinary scope changes
    // can publish the environment itself without allocating a wrapper per call.
    private readonly AsyncLocal<RuntimeEnvironment?> _activeEnvironment = new();
    private readonly AsyncLocal<Func<object?, bool, object?>?> _yieldCallback = new();
    private readonly AsyncLocal<SharpTSAsyncGenerator?> _asyncGenerator = new();
    private readonly RuntimeEnvironment _rootEnvironment = new();

    private RuntimeEnvironment _environment
    {
        get => _activeEnvironment.Value ?? _rootEnvironment;
        // A scope guard can unwind after disposal. Never reinstall a retained
        // environment in that context. The root needs no async-local entry.
        set => _activeEnvironment.Value = _isDisposed || ReferenceEquals(value, _rootEnvironment) ? null : value;
    }
}
