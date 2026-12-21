using SharpTS.Execution;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;

namespace SharpTS.Runtime.BuiltIns;

/// <summary>Realm-local Uint8Array constructor and its text conversion methods.</summary>
internal sealed class Uint8ArrayConstructorImpl : ISharpTSFunctionObject, IBuiltInTypeConstructor
{
    private readonly ISharpTSCallable _factory;
    public SharpTSObject OwnProperties { get; } = FunctionObjectProperties.Create(BuiltInNames.Uint8Array, 3);

    internal Uint8ArrayConstructorImpl(ISharpTSCallable factory, SharpTSObject prototype)
    {
        _factory = factory;
        OwnProperties.DefineProperty("prototype", new SharpTSPropertyDescriptor(
            prototype, writable: false, enumerable: false, configurable: false));
        OwnProperties.DefineProperty("BYTES_PER_ELEMENT", new SharpTSPropertyDescriptor(
            1d, writable: false, enumerable: false, configurable: false));

        Define(OwnProperties, "fromBase64", 1, static (interp, _, args) => Decode(interp, null, args, hex: false));
        Define(OwnProperties, "fromHex", 1, static (interp, _, args) => Decode(interp, null, args, hex: true));
        Define(prototype, "setFromBase64", 1, static (interp, receiver, args) =>
            Decode(interp, RequireView(receiver, "setFromBase64"), args, hex: false));
        Define(prototype, "setFromHex", 1, static (interp, receiver, args) =>
            Decode(interp, RequireView(receiver, "setFromHex"), args, hex: true));
        Define(prototype, "toBase64", 0, static (interp, receiver, args) =>
            Encode(interp, RequireView(receiver, "toBase64"), args, hex: false));
        Define(prototype, "toHex", 0, static (interp, receiver, args) =>
            Encode(interp, RequireView(receiver, "toHex"), args, hex: true));
    }

    public int Arity() => _factory.Arity();
    public object? Call(Interpreter interpreter, List<object?> arguments) => _factory.Call(interpreter, arguments);
    public bool IsInstance(object? value) => value is SharpTSUint8Array;

    private static void Define(SharpTSObject owner, string name, int length,
        Func<Interpreter, RuntimeValue, ReadOnlySpan<RuntimeValue>, RuntimeValue> call)
    {
        var method = BuiltInMethod.CreateV2(name, 0, int.MaxValue, call)
            .WithSpecLength(length).AsNonConstructor().MarkRealmOwned();
        owner.DefineProperty(name, SharpTSPropertyDescriptor.ForMethod(method));
    }

    private static SharpTSUint8Array RequireView(RuntimeValue receiver, string method) =>
        receiver.ToObject() as SharpTSUint8Array
        ?? throw new ThrowException(new SharpTSTypeError($"Uint8Array.prototype.{method} called on incompatible receiver"));

    private static RuntimeValue Encode(Interpreter interpreter, SharpTSUint8Array view,
        ReadOnlySpan<RuntimeValue> args, bool hex)
    {
        bool url = false, omitPadding = false;
        if (!hex && !args.IsEmpty && !args[0].IsUndefined)
        {
            object options = RequireOptions(args[0]);
            url = ReadAlphabet(interpreter, options);
            omitPadding = RuntimeValue.FromBoxed(interpreter.GetPropertyValue(options, "omitPadding")).IsTruthy();
        }

        // Option getters can mutate the bytes or detach the backing buffer.
        view.ValidateAttachedBuffer();
        return RuntimeValue.FromString(Uint8ArrayCodec.Encode(
            view.Buffer, view.ByteOffset, view.ByteLength, hex, url, omitPadding));
    }

    private static RuntimeValue Decode(Interpreter interpreter, SharpTSUint8Array? view,
        ReadOnlySpan<RuntimeValue> args, bool hex)
    {
        if (args.IsEmpty || !args[0].IsString)
        {
            string method = view is null ? (hex ? "fromHex" : "fromBase64") : (hex ? "setFromHex" : "setFromBase64");
            throw new ThrowException(new SharpTSTypeError($"Uint8Array.{method} requires a string"));
        }
        string input = args[0].AsStringUnsafe();
        bool url = false;
        string mode = "loose";
        if (!hex && args.Length > 1 && !args[1].IsUndefined)
        {
            object options = RequireOptions(args[1]);
            url = ReadAlphabet(interpreter, options);
            mode = interpreter.GetPropertyValue(options, "lastChunkHandling") switch
            {
                SharpTSUndefined or "loose" => "loose",
                "strict" => "strict",
                "stop-before-partial" => "stop-before-partial",
                _ => throw new ThrowException(new SharpTSTypeError("Invalid lastChunkHandling option"))
            };
        }

        view?.ValidateAttachedBuffer();
        byte[] buffer = view?.Buffer ?? new byte[hex ? input.Length / 2 : input.Length];
        int read = Uint8ArrayCodec.Decode(input, buffer, view?.ByteOffset ?? 0, view?.ByteLength ?? buffer.Length,
            hex, url, mode, out int written);
        // Decoding directly into a view commits complete groups even on a later syntax error.
        if (read < 0)
            throw new ThrowException(new SharpTSSyntaxError(hex ? "Invalid hexadecimal string" : "Invalid base64 string"));
        if (view is null)
            return RuntimeValue.FromObject(new SharpTSUint8Array(written == buffer.Length ? buffer : buffer[..written]));
        return RuntimeValue.FromObject(new SharpTSObject(new Dictionary<string, object?>
        {
            ["read"] = (double)read,
            ["written"] = (double)written
        }));
    }

    private static object RequireOptions(RuntimeValue value) => value.IsObject
        ? value.ToObject()!
        : throw new ThrowException(new SharpTSTypeError("Expected an options object"));

    private static bool ReadAlphabet(Interpreter interpreter, object options) =>
        interpreter.GetPropertyValue(options, "alphabet") switch
        {
            SharpTSUndefined or "base64" => false,
            "base64url" => true,
            _ => throw new ThrowException(new SharpTSTypeError("Invalid alphabet option"))
        };
}
