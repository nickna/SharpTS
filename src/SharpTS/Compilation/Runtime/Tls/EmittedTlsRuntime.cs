using System.Reflection.Emit;

namespace SharpTS.Compilation;

/// <summary>
/// TLS metadata for one compilation. Declarations support forward references;
/// completion validates and freezes handles after deferred bodies and types are finalized.
/// </summary>
public sealed class EmittedTlsRuntime
{
    private readonly SingleAssignmentMetadata _metadata = new("TLS");

    internal EmittedTlsRuntime() { }

    public bool IsComplete => _metadata.IsComplete;

    public MethodBuilder CreateServer
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder Connect
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder CreateSecureContext
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder GetDefaultMinVersion
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder GetDefaultMaxVersion
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder GetCiphers
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder RootCertificates
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder CreateSocket
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public Type SocketType
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public ConstructorBuilder SocketCtor
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public ConstructorBuilder ServerCtor
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    internal void CompleteEmission() => _metadata.Complete(ValidateDeclarations);

    private void ValidateDeclarations()
    {
        _ = CreateServer;
        _ = Connect;
        _ = CreateSecureContext;
        _ = GetDefaultMinVersion;
        _ = GetDefaultMaxVersion;
        _ = GetCiphers;
        _ = RootCertificates;
        _ = CreateSocket;
        _ = SocketType;
        _ = SocketCtor;
        _ = ServerCtor;
    }
}
