using System.Reflection.Emit;

namespace SharpTS.Compilation;

/// <summary>
/// Datagram metadata for one compilation. Declarations support forward references;
/// completion validates and freezes handles after the receive worker and types are finalized.
/// </summary>
public sealed class EmittedDgramRuntime
{
    private readonly SingleAssignmentMetadata _metadata = new("Dgram");

    internal EmittedDgramRuntime() { }

    public bool IsComplete => _metadata.IsComplete;

    public MethodBuilder CreateSocket
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public TypeBuilder SocketType
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public ConstructorBuilder SocketCtor
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder ReceiveWorker
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public ConstructorBuilder MessageClosureCtor
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder MessageClosureRun
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    internal void CompleteEmission() => _metadata.Complete(ValidateDeclarations);

    private void ValidateDeclarations()
    {
        _ = CreateSocket;
        _ = SocketType;
        _ = SocketCtor;
        _ = ReceiveWorker;
        _ = MessageClosureCtor;
        _ = MessageClosureRun;
    }
}
