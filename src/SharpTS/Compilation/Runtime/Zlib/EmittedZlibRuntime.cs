using System.Reflection.Emit;

namespace SharpTS.Compilation;

/// <summary>
/// Zlib metadata for one compilation. Declared handles support forward references;
/// completion validates all handles and freezes the component for consumers.
/// </summary>
public sealed class EmittedZlibRuntime
{
    private readonly SingleAssignmentMetadata _metadata = new("Zlib");

    internal EmittedZlibRuntime() { }

    public bool IsComplete => _metadata.IsComplete;

    public ConstructorBuilder TransformCtor
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder GzipSync
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder GunzipSync
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder DeflateSync
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder InflateSync
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder DeflateRawSync
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder InflateRawSync
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder BrotliCompressSync
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder BrotliDecompressSync
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder ZstdCompressSync
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder ZstdDecompressSync
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder UnzipSync
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder Crc32
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder CreateGzip
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder CreateGunzip
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder CreateDeflate
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder CreateInflate
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder CreateDeflateRaw
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder CreateInflateRaw
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder CreateBrotliCompress
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder CreateBrotliDecompress
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder CreateZstdCompress
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder CreateZstdDecompress
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    public MethodBuilder CreateUnzip
    {
        get => _metadata.Require(field);
        internal set => _metadata.Declare(ref field, value);
    }

    internal void CompleteEmission() => _metadata.Complete(ValidateDeclarations);

    private void ValidateDeclarations()
    {
        _ = GzipSync;
        _ = GunzipSync;
        _ = DeflateSync;
        _ = InflateSync;
        _ = DeflateRawSync;
        _ = InflateRawSync;
        _ = BrotliCompressSync;
        _ = BrotliDecompressSync;
        _ = ZstdCompressSync;
        _ = ZstdDecompressSync;
        _ = UnzipSync;
        _ = Crc32;
        _ = CreateGzip;
        _ = CreateGunzip;
        _ = CreateDeflate;
        _ = CreateInflate;
        _ = CreateDeflateRaw;
        _ = CreateInflateRaw;
        _ = CreateBrotliCompress;
        _ = CreateBrotliDecompress;
        _ = CreateZstdCompress;
        _ = CreateZstdDecompress;
        _ = CreateUnzip;
        _ = TransformCtor;
    }
}
