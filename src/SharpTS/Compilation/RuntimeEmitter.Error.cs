using System.Reflection;
using System.Reflection.Emit;

namespace SharpTS.Compilation;

/// <summary>
/// Error-related runtime emission methods.
/// Uses the emitted $Error class hierarchy for standalone assemblies.
/// </summary>
public partial class RuntimeEmitter
{
    private readonly record struct ErrorMethodsInputs(
        EmittedDescriptorStorageRuntime DescriptorStorage,
        MethodBuilder GetProperty,
        MethodBuilder TypeOf,
        MethodBuilder HasIn,
        EmittedStringCoercionRuntime StringCoercion,
        FieldInfo UndefinedInstance,
        Type UndefinedType,
        FieldInfo IteratorSymbol,
        MethodBuilder IterateIntoList
    );

    private void EmitErrorIsError(TypeBuilder typeBuilder, EmittedErrorRuntime errors)
    {
        var method = typeBuilder.DefineMethod(
            "ErrorIsError",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Boolean,
            [_types.Object]);
        errors.IsError = method;

        var il = method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, errors.Type);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Cgt_Un);
        il.Emit(OpCodes.Ret);
    }

    private void EmitErrorMethods(TypeBuilder typeBuilder, EmittedErrorRuntime errors, ErrorMethodsInputs inputs)
    {
        EmitErrorGetters(typeBuilder, errors);
        EmitErrorSetters(typeBuilder, errors);
        EmitErrorGetCause(typeBuilder, errors, inputs.UndefinedInstance);
        EmitErrorSetCause(typeBuilder, errors);
        EmitAggregateErrorGetErrors(typeBuilder, errors);
        EmitErrorDefineMessageProperty(typeBuilder, errors, inputs.DescriptorStorage);
        EmitInitializeAggregateError(typeBuilder, errors, inputs);
        // CreateError must come last - it references ErrorSetCause and other helpers
        EmitCreateError(typeBuilder, errors, inputs);
        var createDomException = errors.HasDomException
            ? EmitDomExceptionFactory(typeBuilder, errors, inputs.StringCoercion.ToJsString, inputs.UndefinedType)
            : null;
        EmitCreateErrorFromTypeOrNull(errors, createDomException);
    }

    /// <summary>
    /// Adapts emitted native-error Type tokens to the JavaScript-facing error
    /// factory. Dynamic <c>new</c> and Reflect.construct otherwise select CLR
    /// constructors directly, losing optional arguments and own descriptors.
    /// Returns null for non-error types so the caller can keep its normal path.
    /// </summary>
    private void EmitCreateErrorFromTypeOrNull(EmittedErrorRuntime errors, MethodBuilder? createDomException)
    {
        var method = errors.CreateErrorFromTypeOrNull;

        var il = method.GetILGenerator();
        var getTypeFromHandle = _types.GetMethod(
            _types.Type, "GetTypeFromHandle", _types.RuntimeTypeHandle);
        var typeEquality = _types.GetMethod(
            _types.Type, "op_Equality", _types.Type, _types.Type);

        void EmitCase(Type errorType, string? jsName, MethodBuilder factory)
        {
            var next = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldtoken, errorType);
            il.Emit(OpCodes.Call, getTypeFromHandle);
            il.Emit(OpCodes.Call, typeEquality);
            il.Emit(OpCodes.Brfalse, next);
            if (jsName is not null) il.Emit(OpCodes.Ldstr, jsName);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, factory);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(next);
        }

        EmitCase(errors.Type, "Error", errors.CreateError);
        EmitCase(errors.TypeErrorType, "TypeError", errors.CreateError);
        EmitCase(errors.RangeErrorType, "RangeError", errors.CreateError);
        EmitCase(errors.ReferenceErrorType, "ReferenceError", errors.CreateError);
        EmitCase(errors.SyntaxErrorType, "SyntaxError", errors.CreateError);
        EmitCase(errors.URIErrorType, "URIError", errors.CreateError);
        EmitCase(errors.EvalErrorType, "EvalError", errors.CreateError);
        EmitCase(errors.AggregateErrorType, "AggregateError", errors.CreateError);
        if (createDomException is not null)
            EmitCase(errors.DomExceptionType, null, createDomException);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);
        errors.MarkCreateFromTypeBodyEmitted();
    }

    /// <summary>
    /// Installs the spec-created own <c>message</c> data property after an
    /// emitted class constructor chains directly to a native Error base ctor.
    /// The ordinary Error factory performs the same operation inline, but a
    /// CLR base-constructor call otherwise bypasses that factory.
    /// </summary>
    private void EmitErrorDefineMessageProperty(
        TypeBuilder typeBuilder,
        EmittedErrorRuntime errors,
        EmittedDescriptorStorageRuntime descriptorStorage
    )
    {
        var method = typeBuilder.DefineMethod(
            "ErrorDefineMessageProperty",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Void,
            [_types.Object, _types.String]);
        errors.DefineMessageProperty = method;

        var il = method.GetILGenerator();
        var descriptorLocal = il.DeclareLocal(descriptorStorage.DescriptorType);
        il.Emit(OpCodes.Newobj, descriptorStorage.DescriptorConstructor);
        il.Emit(OpCodes.Stloc, descriptorLocal);
        il.Emit(OpCodes.Ldloc, descriptorLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, descriptorStorage.DescriptorValue.GetSetMethod()!);
        il.Emit(OpCodes.Ldloc, descriptorLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Callvirt, descriptorStorage.DescriptorWritable.GetSetMethod()!);
        il.Emit(OpCodes.Ldloc, descriptorLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Callvirt, descriptorStorage.DescriptorEnumerable.GetSetMethod()!);
        il.Emit(OpCodes.Ldloc, descriptorLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Callvirt, descriptorStorage.DescriptorConfigurable.GetSetMethod()!);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "message");
        il.Emit(OpCodes.Ldloc, descriptorLocal);
        il.Emit(OpCodes.Call, descriptorStorage.DefineProperty);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ret);
    }

    private void EmitCreateError(TypeBuilder typeBuilder, EmittedErrorRuntime errors, ErrorMethodsInputs inputs)
    {
        // CreateError(string errorTypeName, object[] args) -> object
        // Creates the appropriate error type based on the name
        var method = typeBuilder.DefineMethod(
            "CreateError",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.String, _types.ObjectArray]
        );
        errors.CreateError = method;

        var il = method.GetILGenerator();

        // AggregateError's first argument is an iterable. Even a speculative
        // string conversion here can invoke observable user code.
        var ordinaryError = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "AggregateError");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, ordinaryError);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ldnull);
        NativePrototypeFieldsLookup.EmitCarrierCreate(_nativePrototypeFields, il, errors.AggregateErrorConstructor);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, errors.InitializeAggregateError);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(ordinaryError);
        // Get message from args[0] if provided
        var messageLocal = il.DeclareLocal(_types.String);
        var hasMessageLocal = il.DeclareLocal(_types.Boolean);
        var noArgsLabel = il.DefineLabel();
        var afterMessageLabel = il.DefineLabel();

        // if (args == null || args.Length == 0) message = null
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Brfalse, noArgsLabel);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ble, noArgsLabel);

        // message = args[0] === undefined ? absent : ToString(args[0])
        // ECMA-262 §20.5.1.1 Error step 3: only ToString when message is not
        // undefined. ToJsString throws TypeError on Symbol per §7.1.17 step 2
        // — required by Error/error-message-tostring-symbol.js +
        // error-message-tostring-toprimitive.js. Store args[0] in a local so
        // the dup/branch dance doesn't leak stack into afterMessageLabel.
        var arg0Local = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Stloc, arg0Local);

        var argUndefinedLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, arg0Local);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, argUndefinedLabel);
        // Any non-undefined value, including JS null, is converted. ToJsString
        // maps CLR null to "null" and throws TypeError for Symbol.
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stloc, hasMessageLocal);
        il.Emit(OpCodes.Ldloc, arg0Local);
        il.Emit(OpCodes.Call, inputs.StringCoercion.ToJsString);
        il.Emit(OpCodes.Br, afterMessageLabel);
        il.MarkLabel(argUndefinedLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, hasMessageLocal);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Br, afterMessageLabel);

        il.MarkLabel(noArgsLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, hasMessageLocal);
        il.Emit(OpCodes.Ldnull);

        il.MarkLabel(afterMessageLabel);
        il.Emit(OpCodes.Stloc, messageLocal);

        // Switch on errorTypeName to create the appropriate error type
        var typeErrorLabel = il.DefineLabel();
        var rangeErrorLabel = il.DefineLabel();
        var referenceErrorLabel = il.DefineLabel();
        var syntaxErrorLabel = il.DefineLabel();
        var uriErrorLabel = il.DefineLabel();
        var evalErrorLabel = il.DefineLabel();
        var defaultErrorLabel = il.DefineLabel();
        var applyOptionsLabel = il.DefineLabel();

        // Local to hold the created error object and options index
        var errorLocal = il.DeclareLocal(_types.Object);

        // Check for "TypeError"
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "TypeError");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", [_types.String, _types.String])!);
        il.Emit(OpCodes.Brtrue, typeErrorLabel);

        // Check for "RangeError"
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "RangeError");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", [_types.String, _types.String])!);
        il.Emit(OpCodes.Brtrue, rangeErrorLabel);

        // Check for "ReferenceError"
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "ReferenceError");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", [_types.String, _types.String])!);
        il.Emit(OpCodes.Brtrue, referenceErrorLabel);

        // Check for "SyntaxError"
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "SyntaxError");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", [_types.String, _types.String])!);
        il.Emit(OpCodes.Brtrue, syntaxErrorLabel);

        // Check for "URIError"
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "URIError");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", [_types.String, _types.String])!);
        il.Emit(OpCodes.Brtrue, uriErrorLabel);

        // Check for "EvalError"
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "EvalError");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", [_types.String, _types.String])!);
        il.Emit(OpCodes.Brtrue, evalErrorLabel);

        // Default: create base Error
        il.Emit(OpCodes.Br, defaultErrorLabel);

        // Create TypeError
        il.MarkLabel(typeErrorLabel);
        il.Emit(OpCodes.Ldloc, messageLocal);
        NativePrototypeFieldsLookup.EmitCarrierCreate(_nativePrototypeFields, il, errors.TypeErrorConstructor);
        il.Emit(OpCodes.Stloc, errorLocal);
        il.Emit(OpCodes.Br, applyOptionsLabel);

        // Create RangeError
        il.MarkLabel(rangeErrorLabel);
        il.Emit(OpCodes.Ldloc, messageLocal);
        NativePrototypeFieldsLookup.EmitCarrierCreate(_nativePrototypeFields, il, errors.RangeErrorConstructor);
        il.Emit(OpCodes.Stloc, errorLocal);
        il.Emit(OpCodes.Br, applyOptionsLabel);

        // Create ReferenceError
        il.MarkLabel(referenceErrorLabel);
        il.Emit(OpCodes.Ldloc, messageLocal);
        NativePrototypeFieldsLookup.EmitCarrierCreate(_nativePrototypeFields, il, errors.ReferenceErrorConstructor);
        il.Emit(OpCodes.Stloc, errorLocal);
        il.Emit(OpCodes.Br, applyOptionsLabel);

        // Create SyntaxError
        il.MarkLabel(syntaxErrorLabel);
        il.Emit(OpCodes.Ldloc, messageLocal);
        NativePrototypeFieldsLookup.EmitCarrierCreate(_nativePrototypeFields, il, errors.SyntaxErrorConstructor);
        il.Emit(OpCodes.Stloc, errorLocal);
        il.Emit(OpCodes.Br, applyOptionsLabel);

        // Create URIError
        il.MarkLabel(uriErrorLabel);
        il.Emit(OpCodes.Ldloc, messageLocal);
        NativePrototypeFieldsLookup.EmitCarrierCreate(_nativePrototypeFields, il, errors.URIErrorConstructor);
        il.Emit(OpCodes.Stloc, errorLocal);
        il.Emit(OpCodes.Br, applyOptionsLabel);

        // Create EvalError
        il.MarkLabel(evalErrorLabel);
        il.Emit(OpCodes.Ldloc, messageLocal);
        NativePrototypeFieldsLookup.EmitCarrierCreate(_nativePrototypeFields, il, errors.EvalErrorConstructor);
        il.Emit(OpCodes.Stloc, errorLocal);
        il.Emit(OpCodes.Br, applyOptionsLabel);

        // Create base Error
        il.MarkLabel(defaultErrorLabel);
        il.Emit(OpCodes.Ldloc, messageLocal);
        NativePrototypeFieldsLookup.EmitCarrierCreate(_nativePrototypeFields, il, errors.MessageConstructor);
        il.Emit(OpCodes.Stloc, errorLocal);
        il.Emit(OpCodes.Br, applyOptionsLabel);

        // Apply options for non-AggregateError types: options is args[1]
        il.MarkLabel(applyOptionsLabel);
        EmitDefineErrorDataPropertyIfPresent(
            il,
            inputs.DescriptorStorage,
            errorLocal,
            "message",
            messageLocal,
            hasMessageLocal
        );
        EmitApplyErrorOptions(il, errors, inputs, errorLocal, EmitReadErrorOptions(il, inputs, 1));
        il.Emit(OpCodes.Ldloc, errorLocal);
        il.Emit(OpCodes.Ret);
    }

    // Both the factory and super(...) start with a fresh, empty native
    // carrier. Internal callers such as Promise.any already own collected lists.
    private void EmitInitializeAggregateError(TypeBuilder typeBuilder, EmittedErrorRuntime errors, ErrorMethodsInputs inputs)
    {
        var method = typeBuilder.DefineMethod(
            "InitializeAggregateError", MethodAttributes.Assembly | MethodAttributes.Static,
            _types.Void, [errors.AggregateErrorType, _types.ObjectArray]);
        errors.InitializeAggregateError = method;
        var il = method.GetILGenerator();
        var error = il.DeclareLocal(errors.AggregateErrorType);
        var source = il.DeclareLocal(_types.Object);
        var message = il.DeclareLocal(_types.String);
        var skipMessage = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Stloc, error);

        // Read message and cause before acquiring the iterator. A caught
        // failure can retry super() on the same CLR receiver, so publish its
        // properties only once all observable operations have succeeded.
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Brfalse, skipMessage);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Brfalse, skipMessage);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Stloc, source);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Blt, skipMessage);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, skipMessage);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Call, inputs.StringCoercion.ToJsString);
        il.Emit(OpCodes.Stloc, message);
        il.MarkLabel(skipMessage);
        var options = EmitReadErrorOptions(il, inputs, 2);

        // IntoList always copies, including for a List-backed input. ToList
        // can return the source itself, which would alias the caller's array.
        il.Emit(OpCodes.Ldloc, source);
        il.Emit(OpCodes.Ldsfld, inputs.IteratorSymbol);
        il.Emit(OpCodes.Ldtoken, typeBuilder);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, errors.AggregateErrorErrorsGetter);
        il.Emit(OpCodes.Call, inputs.IterateIntoList);
        var collected = il.DeclareLocal(_types.ListOfObject);
        il.Emit(OpCodes.Stloc, collected);

        var noMessage = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, message);
        il.Emit(OpCodes.Brfalse, noMessage);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, message);
        il.Emit(OpCodes.Callvirt, errors.MessageSetter);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, message);
        il.Emit(OpCodes.Call, errors.DefineMessageProperty);
        il.MarkLabel(noMessage);
        EmitApplyErrorOptions(il, errors, inputs, error, options);
        EmitDefineErrorDataPropertyIfPresent(il, inputs.DescriptorStorage, error, "errors", collected, null);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Installs one of the Error constructor's spec-created own data properties.
    /// Message, cause and errors are writable, non-enumerable and configurable.
    /// An optional presence flag guards the ordinary Error message.
    /// </summary>
    private static void EmitDefineErrorDataPropertyIfPresent(
        ILGenerator il,
        EmittedDescriptorStorageRuntime descriptorStorage,
        LocalBuilder errorLocal,
        string propertyName,
        LocalBuilder valueLocal,
        LocalBuilder? presentLocal
    )
    {
        var skipLabel = il.DefineLabel();
        if (presentLocal != null)
        {
            il.Emit(OpCodes.Ldloc, presentLocal);
            il.Emit(OpCodes.Brfalse, skipLabel);
        }

        var descriptorLocal = il.DeclareLocal(descriptorStorage.DescriptorType);
        il.Emit(OpCodes.Newobj, descriptorStorage.DescriptorConstructor);
        il.Emit(OpCodes.Stloc, descriptorLocal);
        il.Emit(OpCodes.Ldloc, descriptorLocal);
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Callvirt, descriptorStorage.DescriptorValue.GetSetMethod()!);
        il.Emit(OpCodes.Ldloc, descriptorLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Callvirt, descriptorStorage.DescriptorWritable.GetSetMethod()!);
        il.Emit(OpCodes.Ldloc, descriptorLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Callvirt, descriptorStorage.DescriptorEnumerable.GetSetMethod()!);
        il.Emit(OpCodes.Ldloc, descriptorLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Callvirt, descriptorStorage.DescriptorConfigurable.GetSetMethod()!);
        il.Emit(OpCodes.Ldloc, errorLocal);
        il.Emit(OpCodes.Ldstr, propertyName);
        il.Emit(OpCodes.Ldloc, descriptorLocal);
        il.Emit(OpCodes.Call, descriptorStorage.DefineProperty);
        il.Emit(OpCodes.Pop);

        il.MarkLabel(skipLabel);
    }

    /// <summary>
    /// Reads an optional cause, distinguishing absent from present but undefined.
    /// HasProperty precedes Get, including inherited accessors and proxy traps.
    /// </summary>
    private (LocalBuilder Present, LocalBuilder Cause) EmitReadErrorOptions(
        ILGenerator il, ErrorMethodsInputs inputs, int optionsArgIndex)
    {
        var present = il.DeclareLocal(_types.Boolean);
        var skipLabel = il.DefineLabel();
        var objectOptions = il.DefineLabel();

        // Check if args has enough elements for the options argument
        il.Emit(OpCodes.Ldarg_1); // args
        il.Emit(OpCodes.Brfalse, skipLabel);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldc_I4, optionsArgIndex + 1); // need at least optionsArgIndex+1 elements
        il.Emit(OpCodes.Blt, skipLabel);

        // Get the options object: args[optionsArgIndex]
        var optionsLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4, optionsArgIndex);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Stloc, optionsLocal);

        // Check if options is not null
        il.Emit(OpCodes.Ldloc, optionsLocal);
        il.Emit(OpCodes.Brfalse, skipLabel);

        // InstallErrorCause ignores primitives. The shared in operator checks
        // the prototype chain and dispatches [[HasProperty]] for proxies.
        var kind = il.DeclareLocal(_types.String);
        il.Emit(OpCodes.Ldloc, optionsLocal);
        il.Emit(OpCodes.Call, inputs.TypeOf);
        il.Emit(OpCodes.Stloc, kind);
        il.Emit(OpCodes.Ldloc, kind);
        il.Emit(OpCodes.Ldstr, "object");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brtrue, objectOptions);
        il.Emit(OpCodes.Ldloc, kind);
        il.Emit(OpCodes.Ldstr, "function");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brfalse, skipLabel);

        il.MarkLabel(objectOptions);
        il.Emit(OpCodes.Ldstr, "cause");
        il.Emit(OpCodes.Ldloc, optionsLocal);
        il.Emit(OpCodes.Call, inputs.HasIn);
        il.Emit(OpCodes.Brfalse, skipLabel);
        var causeLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldloc, optionsLocal);
        il.Emit(OpCodes.Ldstr, "cause");
        il.Emit(OpCodes.Call, inputs.GetProperty);
        il.Emit(OpCodes.Stloc, causeLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stloc, present);
        il.MarkLabel(skipLabel);
        return (present, causeLocal);
    }

    private static void EmitApplyErrorOptions(
        ILGenerator il, EmittedErrorRuntime errors, ErrorMethodsInputs inputs,
        LocalBuilder errorLocal, (LocalBuilder Present, LocalBuilder Cause) options)
    {
        var skipLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, options.Present);
        il.Emit(OpCodes.Brfalse, skipLabel);
        il.Emit(OpCodes.Ldloc, errorLocal);
        il.Emit(OpCodes.Ldloc, options.Cause);
        il.Emit(OpCodes.Call, errors.SetCause);
        EmitDefineErrorDataPropertyIfPresent(il, inputs.DescriptorStorage, errorLocal, "cause", options.Cause, null);
        il.MarkLabel(skipLabel);
    }

    private void EmitErrorGetters(TypeBuilder typeBuilder, EmittedErrorRuntime errors)
    {
        // ErrorGetName
        errors.GetName = EmitErrorPropertyGetter(typeBuilder, "ErrorGetName", errors.Type, errors.NameGetter);

        // ErrorGetMessage
        errors.GetMessage = EmitErrorPropertyGetter(typeBuilder, "ErrorGetMessage", errors.Type, errors.MessageGetter);

        // ErrorGetStack
        errors.GetStack = EmitErrorPropertyGetter(typeBuilder, "ErrorGetStack", errors.Type, errors.StackGetter);
    }

    private MethodBuilder EmitErrorPropertyGetter(TypeBuilder typeBuilder, string methodName, Type errorType, MethodBuilder propertyGetter)
    {
        var method = typeBuilder.DefineMethod(
            methodName,
            MethodAttributes.Public | MethodAttributes.Static,
            _types.String,
            [_types.Object]
        );

        var il = method.GetILGenerator();
        var nullLabel = il.DefineLabel();

        // Check if arg is $Error
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, errorType);
        il.Emit(OpCodes.Brfalse, nullLabel);

        // Call property getter
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, errorType);
        il.Emit(OpCodes.Callvirt, propertyGetter);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(nullLabel);
        il.Emit(OpCodes.Ldstr, "");
        il.Emit(OpCodes.Ret);

        return method;
    }

    private void EmitErrorSetters(TypeBuilder typeBuilder, EmittedErrorRuntime errors)
    {
        // ErrorSetName
        errors.SetName = EmitErrorPropertySetter(typeBuilder, "ErrorSetName", errors.Type, errors.NameSetter);

        // ErrorSetMessage
        errors.SetMessage = EmitErrorPropertySetter(typeBuilder, "ErrorSetMessage", errors.Type, errors.MessageSetter);

        // ErrorSetStack
        errors.SetStack = EmitErrorPropertySetter(typeBuilder, "ErrorSetStack", errors.Type, errors.StackSetter);
    }

    private MethodBuilder EmitErrorPropertySetter(TypeBuilder typeBuilder, string methodName, Type errorType, MethodBuilder propertySetter)
    {
        var method = typeBuilder.DefineMethod(
            methodName,
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Void,
            [_types.Object, _types.String]
        );

        var il = method.GetILGenerator();
        var endLabel = il.DefineLabel();

        // Check if arg is $Error
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, errorType);
        il.Emit(OpCodes.Brfalse, endLabel);

        // Call property setter
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, errorType);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, propertySetter);

        il.MarkLabel(endLabel);
        il.Emit(OpCodes.Ret);

        return method;
    }

    private void EmitErrorGetCause(TypeBuilder typeBuilder, EmittedErrorRuntime errors, FieldInfo undefinedInstance)
    {
        // ErrorGetCause(object errorObj) -> object?
        // Returns cause value if HasCause is true, otherwise returns $Undefined.Instance
        var method = typeBuilder.DefineMethod(
            "ErrorGetCause",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.Object]
        );
        errors.GetCause = method;

        var il = method.GetILGenerator();
        var undefinedLabel = il.DefineLabel();
        var noCauseLabel = il.DefineLabel();

        // Check if arg is $Error
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, errors.Type);
        il.Emit(OpCodes.Brfalse, undefinedLabel);

        // Check HasCause
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, errors.Type);
        il.Emit(OpCodes.Callvirt, errors.HasCauseGetter);
        il.Emit(OpCodes.Brfalse, noCauseLabel);

        // HasCause is true - return Cause value
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, errors.Type);
        il.Emit(OpCodes.Callvirt, errors.CauseGetter);
        il.Emit(OpCodes.Ret);

        // HasCause is false or not an error - return undefined
        il.MarkLabel(noCauseLabel);
        il.MarkLabel(undefinedLabel);
        il.Emit(OpCodes.Ldsfld, undefinedInstance);
        il.Emit(OpCodes.Ret);
    }

    private void EmitErrorSetCause(TypeBuilder typeBuilder, EmittedErrorRuntime errors)
    {
        // ErrorSetCause(object errorObj, object? value) -> void
        var method = typeBuilder.DefineMethod(
            "ErrorSetCause",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Void,
            [_types.Object, _types.Object]
        );
        errors.SetCause = method;

        var il = method.GetILGenerator();
        var endLabel = il.DefineLabel();

        // Check if arg is $Error
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, errors.Type);
        il.Emit(OpCodes.Brfalse, endLabel);

        // Call Cause property setter (which also sets HasCause)
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, errors.Type);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, errors.CauseSetter);

        il.MarkLabel(endLabel);
        il.Emit(OpCodes.Ret);
    }

    private void EmitAggregateErrorGetErrors(TypeBuilder typeBuilder, EmittedErrorRuntime errors)
    {
        var method = typeBuilder.DefineMethod(
            "AggregateErrorGetErrors",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.Object]
        );
        errors.AggregateErrorGetErrors = method;

        var il = method.GetILGenerator();
        var nullLabel = il.DefineLabel();

        // Check if arg is $AggregateError
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, errors.AggregateErrorType);
        il.Emit(OpCodes.Brfalse, nullLabel);

        // Call Errors property getter
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, errors.AggregateErrorType);
        il.Emit(OpCodes.Callvirt, errors.AggregateErrorErrorsGetter);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(nullLabel);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);
    }
}
