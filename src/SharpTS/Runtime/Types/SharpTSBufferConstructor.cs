using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Exceptions;
using Interp = SharpTS.Execution.Interpreter;

namespace SharpTS.Runtime.Types;

/// <summary>
/// Represents the global Buffer constructor/namespace object.
/// Provides static methods like Buffer.from(), Buffer.alloc(), etc.
/// </summary>
public sealed class SharpTSBufferConstructor
{
    private static readonly Dictionary<string, BuiltInMethod> Methods = new(StringComparer.Ordinal)
    {
        ["from"] = BuiltInMethod.CreateV2("from", 1, 3, BufferFrom),
        ["of"] = BuiltInMethod.CreateV2("of", 0, int.MaxValue, BufferOf),
        ["alloc"] = BuiltInMethod.CreateV2("alloc", 1, 3, BufferAlloc),
        ["allocUnsafe"] = BuiltInMethod.CreateV2("allocUnsafe", 1, BufferAllocUnsafe),
        ["allocUnsafeSlow"] = BuiltInMethod.CreateV2("allocUnsafeSlow", 1, BufferAllocUnsafe), // Same as allocUnsafe
        ["concat"] = BuiltInMethod.CreateV2("concat", 1, 2, BufferConcat),
        ["copyBytesFrom"] = BuiltInMethod.CreateV2("copyBytesFrom", 1, 3, BufferCopyBytesFrom),
        ["isBuffer"] = BuiltInMethod.CreateV2("isBuffer", 0, int.MaxValue, BufferIsBuffer).WithSpecLength(1),
        ["byteLength"] = BuiltInMethod.CreateV2("byteLength", 1, 2, BufferByteLength).WithSpecLength(2),
        ["compare"] = BuiltInMethod.CreateV2("compare", 2, BufferCompare),
        ["isEncoding"] = BuiltInMethod.CreateV2("isEncoding", 1, BufferIsEncoding),
    };

    /// <summary>
    /// The singleton instance of the Buffer constructor.
    /// </summary>
    public static readonly SharpTSBufferConstructor Instance = new();

    private SharpTSBufferConstructor() { }

    /// <summary>
    /// Buffer.poolSize — the internal pre-allocation pool size. SharpTS doesn't pool
    /// (every Buffer owns its byte[]), so this is purely informational; the default
    /// matches Node (8 KiB) and a write updates the stored value.
    /// </summary>
    public static double PoolSize { get; set; } = 8192;

    /// <summary>
    /// Gets a property from the Buffer namespace.
    /// </summary>
    public object? GetProperty(string name) => name == "poolSize" ? PoolSize : Methods.GetValueOrDefault(name);

    /// <summary>Sets a property on the Buffer namespace (currently only poolSize).</summary>
    public bool SetProperty(string name, object? value)
    {
        if (name == "poolSize" && value is double d)
        {
            PoolSize = d;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Buffer.of(...bytes) — creates a Buffer from the given byte values.
    /// </summary>
    private static RuntimeValue BufferOf(Interp interpreter, RuntimeValue receiver, ReadOnlySpan<RuntimeValue> args)
    {
        var items = new List<object?>(args.Length);
        foreach (var a in args)
            items.Add(a.ToObject());
        return RuntimeValue.FromObject(SharpTSBuffer.FromArray(items));
    }

    /// <summary>
    /// Buffer.copyBytesFrom(view[, offset[, length]]) (Node 19+) — copies the underlying
    /// bytes of a TypedArray view (offset/length are in view elements) into a new Buffer.
    /// </summary>
    private static RuntimeValue BufferCopyBytesFrom(Interp interpreter, RuntimeValue receiver, ReadOnlySpan<RuntimeValue> args)
    {
        if (args.Length == 0 || args[0].ToObject() is not SharpTSTypedArray view)
            throw new Exception("Buffer.copyBytesFrom requires a TypedArray argument");

        int elementSize = view.BytesPerElement;
        int offset = args.Length > 1 && args[1].IsNumber ? (int)args[1].AsNumberUnsafe() : 0;
        int length = args.Length > 2 && args[2].IsNumber ? (int)args[2].AsNumberUnsafe() : view.Length - offset;

        if (offset < 0) offset = 0;
        if (length < 0) length = 0;
        if (offset + length > view.Length) length = Math.Max(0, view.Length - offset);

        int byteStart = view.ByteOffset + offset * elementSize;
        int byteLen = length * elementSize;
        var bytes = new byte[byteLen];
        Array.Copy(view.Buffer, byteStart, bytes, 0, byteLen);
        return RuntimeValue.FromObject(new SharpTSBuffer(bytes));
    }

    /// <summary>
    /// Buffer.from(data, encoding?)
    /// Creates a Buffer from string, array, or another buffer, sharing an ArrayBuffer's bytes.
    /// </summary>
    private static RuntimeValue BufferFrom(Interp interpreter, RuntimeValue receiver, ReadOnlySpan<RuntimeValue> args)
    {
        if (args.Length == 0 || args[0].IsNull)
            throw new Exception("Buffer.from requires an argument");

        if (args[0].IsString)
        {
            var encoding = args.Length > 1 && args[1].IsString ? args[1].AsStringUnsafe() : BufferEncoding.Default;
            SharpTSBuffer.ValidateStringEncoding(encoding);
            return RuntimeValue.FromObject(SharpTSBuffer.FromString(args[0].AsStringUnsafe(), encoding));
        }

        var data = args[0].ToObject()!;  // Null check is above
        return RuntimeValue.FromObject(data switch
        {
            SharpTSBuffer buf => SharpTSBuffer.FromBuffer(buf),
            SharpTSArray arr => SharpTSBuffer.FromArray(arr),
            List<object?> list => SharpTSBuffer.FromArray(list),
            SharpTSArrayBuffer or SharpTSSharedArrayBuffer => FromArrayBuffer(interpreter, data, args),
            SharpTSTypedArray typed => FromTypedArray(interpreter, typed),
            _ => throw new Exception($"Buffer.from: unsupported data type: {data.GetType().Name}")
        });
    }

    private static SharpTSBuffer FromTypedArray(Interp interpreter, SharpTSTypedArray source)
    {
        if (source.Length != 0 && source is SharpTSBigInt64Array or SharpTSBigUint64Array)
            throw new ThrowException(new SharpTSTypeError("Cannot convert a BigInt value to a number"));
        var bytes = new byte[source.Length];
        for (int i = 0; i < bytes.Length; i++)
            bytes[i] = unchecked((byte)interpreter.ToUint32(source[i]));
        return new SharpTSBuffer(bytes);
    }

    private static SharpTSBuffer FromArrayBuffer(Interp interpreter, object source, ReadOnlySpan<RuntimeValue> args)
    {
        var offset = args.Length > 1 ? interpreter.ToNumberWithPrimitive(args[1].ToObject()) : 0;
        if (double.IsNaN(offset)) offset = 0;
        var ab = source as SharpTSArrayBuffer;
        int byteLength = ab?.ByteLength ?? ((SharpTSSharedArrayBuffer)source).ByteLength;
        double available = byteLength - offset;
        if (available < 0) throw OutsideBounds("offset");
        bool hasLength = args.Length > 2 && !args[2].IsUndefined;
        double length = hasLength
            ? interpreter.ToNumberWithPrimitive(args[2].ToObject()) : byteLength - Math.Truncate(offset);
        if (hasLength && length > available)
            throw OutsideBounds("length");
        if (offset <= -1) throw new ThrowException(new SharpTSRangeError("Invalid start offset"));
        if (ab is { IsDetached: true })
            throw new ThrowException(new SharpTSTypeError("Cannot create a Buffer from a detached ArrayBuffer"));
        var bytes = ab?.GetBackingArray() ?? ((SharpTSSharedArrayBuffer)source).GetBackingArray();
        return new SharpTSBuffer(bytes, (int)offset, length > 0 ? (int)length : 0, source);

        static ThrowException OutsideBounds(string parameter) => new(new SharpTSRangeError(
            $"\"{parameter}\" is outside of buffer bounds") { Code = "ERR_BUFFER_OUT_OF_BOUNDS" });
    }

    /// <summary>
    /// Buffer.alloc(size, fill?, encoding?)
    /// Allocates a new zero-filled Buffer of the specified size.
    /// </summary>
    private static RuntimeValue BufferAlloc(Interp interpreter, RuntimeValue receiver, ReadOnlySpan<RuntimeValue> args)
    {
        if (args.Length == 0 || !args[0].IsNumber)
            throw new Exception("Buffer.alloc requires a size argument");

        var fill = args.Length > 1 ? args[1].ToObject() : null;
        var encoding = args.Length > 2 && args[2].IsString ? args[2].AsStringUnsafe() : "utf8";

        return RuntimeValue.FromObject(SharpTSBuffer.Alloc((int)args[0].AsNumberUnsafe(), fill, encoding));
    }

    /// <summary>
    /// Buffer.allocUnsafe(size)
    /// Allocates a new uninitialized Buffer of the specified size.
    /// </summary>
    private static RuntimeValue BufferAllocUnsafe(Interp interpreter, RuntimeValue receiver, ReadOnlySpan<RuntimeValue> args)
    {
        if (args.Length == 0 || !args[0].IsNumber)
            throw new Exception("Buffer.allocUnsafe requires a size argument");

        return RuntimeValue.FromObject(SharpTSBuffer.AllocUnsafe((int)args[0].AsNumberUnsafe()));
    }

    /// <summary>
    /// Buffer.concat(list, totalLength?)
    /// Concatenates a list of Buffers.
    /// </summary>
    private static RuntimeValue BufferConcat(Interp interpreter, RuntimeValue receiver, ReadOnlySpan<RuntimeValue> args)
    {
        if (args.Length == 0)
            return RuntimeValue.FromObject(new SharpTSBuffer(0));

        IReadOnlyCollection<object?> buffers;
        if (args[0].ToObject() is SharpTSArray arr)
        {
            buffers = arr;
        }
        else if (args[0].ToObject() is IReadOnlyCollection<object?> coll)
        {
            buffers = coll;
        }
        else
        {
            return RuntimeValue.FromObject(new SharpTSBuffer(0));
        }

        int? totalLength = null;
        if (buffers.Count != 0 && args.Length > 1 && !args[1].IsUndefined)
        {
            if (!args[1].IsNumber)
                throw new ThrowException(new SharpTSTypeError("The Buffer.concat totalLength must be a number")
                    { Code = "ERR_INVALID_ARG_TYPE" });
            double length = args[1].AsNumberUnsafe();
            if (!(length >= 0 && length <= Array.MaxLength) || length != Math.Floor(length))
                throw new ThrowException(new SharpTSRangeError("The Buffer.concat totalLength is out of range")
                    { Code = "ERR_OUT_OF_RANGE" });
            totalLength = (int)length;
        }

        return RuntimeValue.FromObject(SharpTSBuffer.Concat(buffers, totalLength));
    }

    /// <summary>
    /// Buffer.isBuffer(obj)
    /// Checks if the given object is a Buffer.
    /// </summary>
    private static RuntimeValue BufferIsBuffer(Interp interpreter, RuntimeValue receiver, ReadOnlySpan<RuntimeValue> args)
    {
        if (args.Length == 0)
            return RuntimeValue.False;

        return RuntimeValue.FromBoolean(args[0].ToObject() is SharpTSBuffer);
    }

    /// <summary>
    /// Returns the byte length of an encoded string, buffer, or buffer view.
    /// </summary>
    private static RuntimeValue BufferByteLength(Interp interpreter, RuntimeValue receiver, ReadOnlySpan<RuntimeValue> args)
    {
        var input = args.Length > 0 ? args[0].ToObject() : null;
        if (input is SharpTSBuffer buf)
            return RuntimeValue.FromNumber(buf.Length);
        if (input is SharpTSArrayBuffer or SharpTSSharedArrayBuffer or SharpTSTypedArray or SharpTSDataView)
            return RuntimeValue.FromBoxed(interpreter.GetPropertyValue(input, "byteLength"));

        if (args.Length == 0 || !args[0].IsString)
            throw new ThrowException(new SharpTSTypeError("Buffer.byteLength requires a string, Buffer, ArrayBuffer, or ArrayBuffer view"));

        var text = args[0].AsStringUnsafe();
        if (text.Length == 0)
            return RuntimeValue.FromNumber(0);

        // Node uses encoding + "" for a truthy non-string encoding.
        var encoding = args.Length > 1 && args[1].IsTruthy()
            ? (string)interpreter.EvaluatePlus(args[1].ToObject(), "")
            : BufferEncoding.Default;
        return RuntimeValue.FromNumber(BufferEncoding.GetByteLength(text, encoding));
    }

    /// <summary>
    /// Buffer.compare(buf1, buf2)
    /// Compares two Buffers.
    /// </summary>
    private static RuntimeValue BufferCompare(Interp interpreter, RuntimeValue receiver, ReadOnlySpan<RuntimeValue> args)
    {
        static ReadOnlySpan<byte> VisibleBytes(RuntimeValue value) => value.ToObject() switch
        {
            SharpTSBuffer buffer => buffer.Bytes,
            SharpTSUint8Array view => view.Buffer.AsSpan(view.ByteOffset, view.ByteLength),
            _ => throw new ThrowException(new SharpTSTypeError("Buffer.compare requires Buffer or Uint8Array arguments"))
        };

        return RuntimeValue.FromNumber(Math.Sign(VisibleBytes(args[0]).SequenceCompareTo(VisibleBytes(args[1]))));
    }

    /// <summary>
    /// Buffer.isEncoding(encoding)
    /// Checks if the encoding is supported.
    /// </summary>
    private static RuntimeValue BufferIsEncoding(Interp interpreter, RuntimeValue receiver, ReadOnlySpan<RuntimeValue> args)
    {
        if (args.Length == 0 || !args[0].IsString)
            return RuntimeValue.False;

        string encoding = args[0].AsStringUnsafe();
        return RuntimeValue.FromBoolean(encoding.Length > 0 && BufferEncoding.IsSupported(encoding));
    }

    public override string ToString() => "[Function: Buffer]";
}
