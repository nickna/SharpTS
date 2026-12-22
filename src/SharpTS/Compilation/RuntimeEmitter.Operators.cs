using System.Reflection;
using System.Reflection.Emit;
using System.Text;

namespace SharpTS.Compilation;

// Split out of RuntimeEmitter.CoreUtilities.cs (#1141). Emits the runtime
// operator helpers: relational (<, <=), typeof, instanceof, in, +, ==, ===.
public partial class RuntimeEmitter
{
    private readonly record struct TypeOfInputs(
        EmittedClassDefinitionRuntime ClassDefinitions,
        EmittedArrayOperationsRuntime ArrayOperations,
        TypeBuilder BoundAnyFunctionType,
        TypeBuilder BoundTSFunctionType,
        TypeBuilder FunctionApplyWrapperType,
        TypeBuilder FunctionBindWrapperType,
        TypeBuilder FunctionCallWrapperType,
        Type IUnionTypeInterface,
        MethodInfo IUnionTypeValueGetter,
        EmittedMapRuntime? Map,
        EmittedPromiseRuntime? Promise,
        EmittedSetRuntime? Set,
        EmittedTypedArrayRuntime TypedArrays,
        EmittedSymbolRuntime Symbols,
        TypeBuilder TSFunctionType,
        Type UndefinedType,
        FieldInfo FunctionPrototype,
        MethodInfo? NativeProxyRejection
    );

    private readonly record struct InstanceOfInputs(
        EmittedArrayOperationsRuntime ArrayOperations,
        EmittedClassDefinitionRuntime ClassDefinitions,
        EmittedClassPrototypeRuntime ClassPrototypes,
        EmittedAbortRuntime? Abort,
        EmittedBooleanRuntime Booleans,
        EmittedBoxedPrimitiveRuntime BoxedPrimitives,
        EmittedDescriptorStorageRuntime DescriptorStorage,
        EmittedErrorRuntime Errors,
        EmittedFunctionBindingRuntime FunctionBindings,
        EmittedFunctionPrototypeRuntime FunctionPrototypes,
        MethodBuilder GetFunctionMethod,
        MethodBuilder InvokeMethodValue,
        Type IHasFieldsInterface,
        EmittedObjectPrototypeRuntime ObjectPrototypes,
        EmittedObjectReadRuntime ObjectRead,
        EmittedPromiseRuntime? Promise,
        EmittedRegExpRuntime RegExps,
        EmittedSymbolRuntime Symbols,
        TypeBuilder TSFunctionType,
        Type UndefinedType
    );

    private readonly record struct HasInInputs(
        EmittedArrayOperationsRuntime ArrayOperations,
        EmittedArrayStorageRuntime ArrayStorage,
        EmittedBooleanRuntime Booleans,
        EmittedDescriptorStorageRuntime DescriptorStorage,
        EmittedErrorRuntime Errors,
        MethodInfo IHasFieldsHasProperty,
        Type IHasFieldsInterface,
        MethodBuilder InvokeMethodUnwrapped,
        EmittedObjectDescriptorRuntime ObjectDescriptors,
        EmittedObjectPrototypeRuntime ObjectPrototypes,
        EmittedObjectReadRuntime ObjectRead,
        EmittedObjectStateRuntime ObjectState,
        EmittedObjectStorageRuntime ObjectStorage,
        EmittedStringCoercionRuntime StringCoercion,
        EmittedSymbolRuntime Symbols,
        MethodBuilder ToPascalCase,
        Type UndefinedType,
        TypeBuilder TSFunctionType,
        Type? DateType,
        Type? RegExpType,
        Type? Uint8ArrayType,
        Type? MapType,
        Type? WeakMapType,
        MethodInfo? NativeProxyRejection
    );

    private readonly record struct AddInputs(
        EmittedBoxedPrimitiveRuntime BoxedPrimitives,
        EmittedErrorRuntime Errors,
        EmittedNumericCoercionRuntime NumericCoercion,
        EmittedStringCoercionRuntime StringCoercion,
        Type UndefinedType
    );

    private readonly record struct EqualsInputs(
        EmittedBoxedPrimitiveRuntime BoxedPrimitives,
        EmittedNumericCoercionRuntime NumericCoercion,
        EmittedObjectStorageRuntime ObjectStorage,
        EmittedStringCoercionRuntime StringCoercion,
        Type UndefinedType,
        MethodInfo? BigIntLooseEquals
    );

    /// <summary>
    /// ToNumeric update helper used by ++/-- on object-typed storage. BigInt
    /// remains BigInt; all other values follow ToNumber and return a Number.
    /// </summary>
    private void DeclareUpdateNumeric(TypeBuilder typeBuilder, EmittedOperatorRuntime operators)
    {
        var method = typeBuilder.DefineMethod(
            "UpdateNumeric",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.Object, _types.Boolean]);
        operators.UpdateNumeric = method;
    }

    private void EmitUpdateNumeric(EmittedOperatorRuntime operators, EmittedNumericCoercionRuntime numericCoercion)
    {
        var il = operators.UpdateNumeric.GetILGenerator();
        var numberPath = il.DefineLabel();
        var subtractBigInt = il.DefineLabel();
        var subtractNumber = il.DefineLabel();
        var numeric = il.DeclareLocal(_types.Object);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, numericCoercion.ToNumeric);
        il.Emit(OpCodes.Stloc, numeric);
        il.Emit(OpCodes.Ldloc, numeric);
        il.Emit(OpCodes.Isinst, _types.BigInteger);
        il.Emit(OpCodes.Brfalse, numberPath);
        il.Emit(OpCodes.Ldloc, numeric);
        il.Emit(OpCodes.Unbox_Any, _types.BigInteger);
        il.Emit(OpCodes.Call, _types.GetProperty(_types.BigInteger, "One")!.GetGetMethod()!);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Brfalse, subtractBigInt);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.BigInteger, "op_Addition",
            _types.BigInteger, _types.BigInteger));
        il.Emit(OpCodes.Box, _types.BigInteger);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(subtractBigInt);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.BigInteger, "op_Subtraction",
            _types.BigInteger, _types.BigInteger));
        il.Emit(OpCodes.Box, _types.BigInteger);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(numberPath);
        il.Emit(OpCodes.Ldloc, numeric);
        il.Emit(OpCodes.Unbox_Any, _types.Double);
        il.Emit(OpCodes.Ldc_R8, 1.0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Brfalse, subtractNumber);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Box, _types.Double);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(subtractNumber);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Box, _types.Double);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits <c>$Runtime.JsLessThan(object x, object y) -&gt; bool</c>:
    /// ECMA-262 7.2.13 IsLessThan abstract algorithm (LeftFirst=true).
    /// If both operands are strings, lexicographic comparison.
    /// Otherwise both are coerced via ToNumber and numerically compared
    /// (NaN on either side yields false).
    /// </summary>
    private void EmitJsLessThan(
        TypeBuilder typeBuilder,
        EmittedOperatorRuntime operators,
        EmittedNumericCoercionRuntime numericCoercion
    )
    {
        var method = typeBuilder.DefineMethod(
            "JsLessThan",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Boolean,
            [_types.Object, _types.Object]);
        operators.LessThan = method;

        var il = method.GetILGenerator();

        // Native integer loop counters are an internal optimization, but they
        // are still JavaScript Numbers. Normalize them before the runtime type
        // dispatch so mixed BigInt/Number comparisons take the same path as a
        // boxed double instead of falling through to ToNumber(BigInt).
        var leftCounterNormalized = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Int64);
        il.Emit(OpCodes.Brfalse, leftCounterNormalized);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Unbox_Any, _types.Int64);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Box, _types.Double);
        il.Emit(OpCodes.Starg_S, 0);
        il.MarkLabel(leftCounterNormalized);

        var rightCounterNormalized = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, _types.Int64);
        il.Emit(OpCodes.Brfalse, rightCounterNormalized);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Unbox_Any, _types.Int64);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Box, _types.Double);
        il.Emit(OpCodes.Starg_S, 1);
        il.MarkLabel(rightCounterNormalized);

        // Mixed BigInt/Number relational comparison is permitted by
        // IsLessThan (unlike arithmetic mixing). Handle the boxed CLR shapes
        // before the ordinary ToNumber path, which correctly rejects BigInt.
        // Comparing against the truncated integer first preserves the result
        // around negative fractional Numbers without converting the BigInt to
        // an imprecise double.
        var normalComparison = il.DefineLabel();
        var leftBigIntNumber = il.DefineLabel();
        var rightBigIntNumber = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.BigInteger);
        var leftNotBigInt = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, leftNotBigInt);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brtrue, leftBigIntNumber);
        il.Emit(OpCodes.Br, normalComparison);
        il.MarkLabel(leftNotBigInt);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, _types.BigInteger);
        il.Emit(OpCodes.Brfalse, normalComparison);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brtrue, rightBigIntNumber);
        il.Emit(OpCodes.Br, normalComparison);

        var bigIntegerCtorDouble = _types.GetConstructor(_types.BigInteger, _types.Double);
        var bigIntegerLess = _types.GetMethod(_types.BigInteger, "op_LessThan",
            _types.BigInteger, _types.BigInteger);
        var bigIntegerGreater = _types.GetMethod(_types.BigInteger, "op_GreaterThan",
            _types.BigInteger, _types.BigInteger);
        var mixedBigInt = il.DeclareLocal(_types.BigInteger);
        var mixedNumber = il.DeclareLocal(_types.Double);
        var truncatedBigInt = il.DeclareLocal(_types.BigInteger);

        // BigInt < Number
        il.MarkLabel(leftBigIntNumber);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Unbox_Any, _types.BigInteger);
        il.Emit(OpCodes.Stloc, mixedBigInt);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Unbox_Any, _types.Double);
        il.Emit(OpCodes.Stloc, mixedNumber);
        var leftFinite = il.DefineLabel();
        var mixedReturnFalse = il.DefineLabel();
        var mixedReturnTrue = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, mixedNumber);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Double, "IsNaN", _types.Double));
        il.Emit(OpCodes.Brtrue, mixedReturnFalse);
        il.Emit(OpCodes.Ldloc, mixedNumber);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Double, "IsPositiveInfinity", _types.Double));
        il.Emit(OpCodes.Brtrue, mixedReturnTrue);
        il.Emit(OpCodes.Ldloc, mixedNumber);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Double, "IsNegativeInfinity", _types.Double));
        il.Emit(OpCodes.Brfalse, leftFinite);
        il.Emit(OpCodes.Br, mixedReturnFalse);
        il.MarkLabel(leftFinite);
        il.Emit(OpCodes.Ldloc, mixedNumber);
        il.Emit(OpCodes.Newobj, bigIntegerCtorDouble);
        il.Emit(OpCodes.Stloc, truncatedBigInt);
        il.Emit(OpCodes.Ldloc, mixedBigInt);
        il.Emit(OpCodes.Ldloc, truncatedBigInt);
        il.Emit(OpCodes.Call, bigIntegerLess);
        il.Emit(OpCodes.Brtrue, mixedReturnTrue);
        il.Emit(OpCodes.Ldloc, mixedBigInt);
        il.Emit(OpCodes.Ldloc, truncatedBigInt);
        il.Emit(OpCodes.Call, bigIntegerGreater);
        il.Emit(OpCodes.Brtrue, mixedReturnFalse);
        il.Emit(OpCodes.Ldloc, mixedNumber);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Math, "Truncate", _types.Double));
        il.Emit(OpCodes.Ldloc, mixedNumber);
        il.Emit(OpCodes.Clt);
        il.Emit(OpCodes.Ret);

        // Number < BigInt
        il.MarkLabel(rightBigIntNumber);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Unbox_Any, _types.BigInteger);
        il.Emit(OpCodes.Stloc, mixedBigInt);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Unbox_Any, _types.Double);
        il.Emit(OpCodes.Stloc, mixedNumber);
        var rightFinite = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, mixedNumber);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Double, "IsNaN", _types.Double));
        il.Emit(OpCodes.Brtrue, mixedReturnFalse);
        il.Emit(OpCodes.Ldloc, mixedNumber);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Double, "IsNegativeInfinity", _types.Double));
        il.Emit(OpCodes.Brtrue, mixedReturnTrue);
        il.Emit(OpCodes.Ldloc, mixedNumber);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Double, "IsPositiveInfinity", _types.Double));
        il.Emit(OpCodes.Brfalse, rightFinite);
        il.Emit(OpCodes.Br, mixedReturnFalse);
        il.MarkLabel(rightFinite);
        il.Emit(OpCodes.Ldloc, mixedNumber);
        il.Emit(OpCodes.Newobj, bigIntegerCtorDouble);
        il.Emit(OpCodes.Stloc, truncatedBigInt);
        il.Emit(OpCodes.Ldloc, truncatedBigInt);
        il.Emit(OpCodes.Ldloc, mixedBigInt);
        il.Emit(OpCodes.Call, bigIntegerLess);
        il.Emit(OpCodes.Brtrue, mixedReturnTrue);
        il.Emit(OpCodes.Ldloc, truncatedBigInt);
        il.Emit(OpCodes.Ldloc, mixedBigInt);
        il.Emit(OpCodes.Call, bigIntegerGreater);
        il.Emit(OpCodes.Brtrue, mixedReturnFalse);
        il.Emit(OpCodes.Ldloc, mixedNumber);
        il.Emit(OpCodes.Ldloc, mixedNumber);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Math, "Truncate", _types.Double));
        il.Emit(OpCodes.Clt);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(mixedReturnTrue);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(mixedReturnFalse);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(normalComparison);

        // If both args are strings, do lexicographic comparison (CompareOrdinal < 0).
        var notBothStrings = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Brfalse, notBothStrings);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Brfalse, notBothStrings);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.String);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Castclass, _types.String);
        var compareOrdinal = _types.GetMethod(_types.String, "CompareOrdinal", _types.String, _types.String);
        il.Emit(OpCodes.Call, compareOrdinal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Clt);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(notBothStrings);
        // Numeric path: a = ToNumber(arg0); b = ToNumber(arg1); a < b ? true : false (NaN → false).
        var aLocal = il.DeclareLocal(_types.Double);
        var bLocal = il.DeclareLocal(_types.Double);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, numericCoercion.ToNumber);
        il.Emit(OpCodes.Stloc, aLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, numericCoercion.ToNumber);
        il.Emit(OpCodes.Stloc, bLocal);
        // NaN check: a == a, b == b
        var notNaN = il.DefineLabel();
        var falseLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, aLocal);
        il.Emit(OpCodes.Ldloc, aLocal);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Brfalse, falseLabel);
        il.Emit(OpCodes.Ldloc, bLocal);
        il.Emit(OpCodes.Ldloc, bLocal);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Brfalse, falseLabel);
        il.MarkLabel(notNaN);
        il.Emit(OpCodes.Ldloc, aLocal);
        il.Emit(OpCodes.Ldloc, bLocal);
        il.Emit(OpCodes.Clt);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(falseLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits <c>$Runtime.JsLessOrEqual(object x, object y) -&gt; bool</c>:
    /// ECMA-262 abstract relational comparison: x &lt;= y is "y &lt; x is false
    /// AND neither operand is NaN". Implemented as !JsLessThan(y, x) provided
    /// neither is NaN; we replicate the helper inline to avoid double ToNumber.
    /// </summary>
    private void EmitJsLessOrEqual(
        TypeBuilder typeBuilder,
        EmittedOperatorRuntime operators,
        EmittedNumericCoercionRuntime numericCoercion
    )
    {
        var method = typeBuilder.DefineMethod(
            "JsLessOrEqual",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Boolean,
            [_types.Object, _types.Object]);
        operators.LessThanOrEqual = method;

        var il = method.GetILGenerator();

        // If both strings: CompareOrdinal <= 0
        var notBothStrings = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Brfalse, notBothStrings);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Brfalse, notBothStrings);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.String);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Castclass, _types.String);
        var compareOrdinal = _types.GetMethod(_types.String, "CompareOrdinal", _types.String, _types.String);
        il.Emit(OpCodes.Call, compareOrdinal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Cgt);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(notBothStrings);
        var aLocal = il.DeclareLocal(_types.Double);
        var bLocal = il.DeclareLocal(_types.Double);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, numericCoercion.ToNumber);
        il.Emit(OpCodes.Stloc, aLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, numericCoercion.ToNumber);
        il.Emit(OpCodes.Stloc, bLocal);
        var falseLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, aLocal);
        il.Emit(OpCodes.Ldloc, aLocal);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Brfalse, falseLabel);
        il.Emit(OpCodes.Ldloc, bLocal);
        il.Emit(OpCodes.Ldloc, bLocal);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Brfalse, falseLabel);
        // a <= b → !(a > b) → !(b < a)
        il.Emit(OpCodes.Ldloc, bLocal);
        il.Emit(OpCodes.Ldloc, aLocal);
        il.Emit(OpCodes.Clt);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(falseLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
    }

    private void EmitTypeOf(TypeBuilder typeBuilder, EmittedOperatorRuntime operators, TypeOfInputs inputs)
    {
        var method = typeBuilder.DefineMethod(
            "TypeOf",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.String,
            [_types.Object]
        );
        operators.TypeOf = method;

        var il = method.GetILGenerator();
        var nullLabel = il.DefineLabel();
        var undefinedLabel = il.DefineLabel();
        var boolLabel = il.DefineLabel();
        var numberLabel = il.DefineLabel();
        var stringLabel = il.DefineLabel();
        var symbolLabel = il.DefineLabel();
        var functionLabel = il.DefineLabel();
        var endLabel = il.DefineLabel();

        // null => "object" (JS typeof null === "object")
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, nullLabel);

        // undefined => "undefined"
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, undefinedLabel);

        // Check for union types using $IUnionType marker interface
        // If value implements $IUnionType, unwrap via Value property and recurse
        var notUnionLabel = il.DefineLabel();
        var unionLocal = il.DeclareLocal(inputs.IUnionTypeInterface);

        // Check: if (value is $IUnionType union)
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.IUnionTypeInterface);
        il.Emit(OpCodes.Stloc, unionLocal);
        il.Emit(OpCodes.Ldloc, unionLocal);
        il.Emit(OpCodes.Brfalse, notUnionLabel);

        // Get underlying value via interface: union.Value
        il.Emit(OpCodes.Ldloc, unionLocal);
        il.Emit(OpCodes.Callvirt, inputs.IUnionTypeValueGetter);

        // return TypeOf(underlyingValue) - recursive call
        il.Emit(OpCodes.Call, method);  // Recursive call to self
        il.Emit(OpCodes.Br, endLabel);

        il.MarkLabel(notUnionLabel);

        // bool => "boolean"
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Boolean);
        il.Emit(OpCodes.Brtrue, boolLabel);

        // double => "number"
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brtrue, numberLabel);

        // string => "string"
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Brtrue, stringLabel);

        // TSSymbol => "symbol"
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.Symbols.Type);
        il.Emit(OpCodes.Brtrue, symbolLabel);

        // The Function.prototype singleton is callable even though its own
        // properties use the same dictionary storage as ordinary prototypes.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldsfld, inputs.FunctionPrototype);
        il.Emit(OpCodes.Beq, functionLabel);

        // TSFunction => "function"
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.TSFunctionType);
        il.Emit(OpCodes.Brtrue, functionLabel);

        // $BoundTSFunction => "function" (returned by Function.prototype.bind
        // and similar paths; without this, `typeof fn.bind(x) === "object"`).
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.BoundTSFunctionType);
        il.Emit(OpCodes.Brtrue, functionLabel);

        // $FunctionBindWrapper / $FunctionCallWrapper / $FunctionApplyWrapper
        // => "function". These wrap non-$TSFunction targets for late-bound
        // dispatch and need to be callable from JS land.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.FunctionBindWrapperType);
        il.Emit(OpCodes.Brtrue, functionLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.FunctionCallWrapperType);
        il.Emit(OpCodes.Brtrue, functionLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.FunctionApplyWrapperType);
        il.Emit(OpCodes.Brtrue, functionLabel);

        if (inputs.Promise is not null)
        {
            // Promise resolving functions are callable built-ins even though
            // their optimized CLR representation is not a $TSFunction/delegate.
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.Promise!.ResolveCallbackType);
            il.Emit(OpCodes.Brtrue, functionLabel);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.Promise!.RejectCallbackType);
            il.Emit(OpCodes.Brtrue, functionLabel);
        }

        // Delegate => "function"
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Delegate);
        il.Emit(OpCodes.Brtrue, functionLabel);

        // $BoundArrayMethod / $BoundMapMethod / $BoundSetMethod / $BoundAnyFunction => "function"
        // These are callable wrappers returned by GetListProperty/GetMapProperty/GetSetProperty
        // for dynamic property access on arrays/maps/sets (duck typing across module boundaries)
        // and by `.bind` on non-$TSFunction targets.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.ArrayOperations.BoundMethodType);
        il.Emit(OpCodes.Brtrue, functionLabel);

        if (inputs.Map is not null)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.Map!.BoundMethodType);
            il.Emit(OpCodes.Brtrue, functionLabel);
        }

        if (inputs.Set is not null)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.Set!.BoundMethodType);
            il.Emit(OpCodes.Brtrue, functionLabel);
        }

        if (inputs.TypedArrays.Implementation is { } typedArrays)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, typedArrays.BoundMethodType);
            il.Emit(OpCodes.Brtrue, functionLabel);
        }

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.BoundAnyFunctionType);
        il.Emit(OpCodes.Brtrue, functionLabel);

        // System.Type => "function"
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.ClassDefinitions.Type);
        il.Emit(OpCodes.Brtrue, functionLabel);
        // Compiled class references (e.g. `const f = Foo` where Foo is a class) are
        // emitted as Ldtoken + GetTypeFromHandle, which yields a System.Type. Node/JS
        // spec says classes are functions, so `typeof Foo === 'function'` must hold.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Type);
        il.Emit(OpCodes.Brtrue, functionLabel);

        // $CJSModule => "object" (falls through naturally, but explicit null-isinst checks
        // above might have short-circuited — this branch ensures consistent routing).
        // No early return needed; falls through to the generic "object" default at the end.

        // BigInteger => "bigint"
        var bigintLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.BigInteger);
        il.Emit(OpCodes.Brtrue, bigintLabel);

        // Proxy => check IsCallable: "function" if callable, "object" otherwise
        // Uses FullName comparison to avoid SharpTS.dll dependency
        var notProxyLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Object, "GetType"));
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.Type, "FullName").GetGetMethod()!);
        il.Emit(OpCodes.Ldstr, ProxyTypeName);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, notProxyLabel);

        // It's a proxy - check IsCallable property getter via reflection
        EmitProxyMethodCall(il, () => il.Emit(OpCodes.Ldarg_0), "get_IsCallable", () =>
        {
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Newarr, _types.Object);
        }, inputs.NativeProxyRejection);
        il.Emit(OpCodes.Unbox_Any, _types.Boolean);
        il.Emit(OpCodes.Brtrue, functionLabel);
        il.Emit(OpCodes.Ldstr, "object");
        il.Emit(OpCodes.Br, endLabel);

        il.MarkLabel(notProxyLabel);

        // Default => "object"
        il.Emit(OpCodes.Ldstr, "object");
        il.Emit(OpCodes.Br, endLabel);

        il.MarkLabel(nullLabel);
        il.Emit(OpCodes.Ldstr, "object");
        il.Emit(OpCodes.Br, endLabel);

        il.MarkLabel(undefinedLabel);
        il.Emit(OpCodes.Ldstr, "undefined");
        il.Emit(OpCodes.Br, endLabel);

        il.MarkLabel(boolLabel);
        il.Emit(OpCodes.Ldstr, "boolean");
        il.Emit(OpCodes.Br, endLabel);

        il.MarkLabel(numberLabel);
        il.Emit(OpCodes.Ldstr, "number");
        il.Emit(OpCodes.Br, endLabel);

        il.MarkLabel(stringLabel);
        il.Emit(OpCodes.Ldstr, "string");
        il.Emit(OpCodes.Br, endLabel);

        il.MarkLabel(symbolLabel);
        il.Emit(OpCodes.Ldstr, "symbol");
        il.Emit(OpCodes.Br, endLabel);

        il.MarkLabel(functionLabel);
        il.Emit(OpCodes.Ldstr, "function");
        il.Emit(OpCodes.Br, endLabel);

        il.MarkLabel(bigintLabel);
        il.Emit(OpCodes.Ldstr, "bigint");
        il.Emit(OpCodes.Br, endLabel);

        il.MarkLabel(endLabel);
        il.Emit(OpCodes.Ret);
    }

    private void DeclareInstanceOf(TypeBuilder typeBuilder, EmittedOperatorRuntime operators)
    {
        operators.InstanceOf = typeBuilder.DefineMethod(
            "InstanceOf",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Boolean,
            [_types.Object, _types.Object]
        );
        operators.OrdinaryHasInstance = typeBuilder.DefineMethod(
            "OrdinaryHasInstance",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Boolean,
            [_types.Object, _types.Object]
        );
    }

    private void EmitInstanceOf(TypeBuilder typeBuilder, EmittedOperatorRuntime operators, InstanceOfInputs inputs)
    {
        var method = operators.InstanceOf;

        var il = method.GetILGenerator();
        var invalidRhsLabel = il.DefineLabel();

        // Protocol lookup precedes bound-target delegation and primitive-LHS
        // shortcuts: a custom handler can accept null or any other guest value.
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Brfalse, invalidRhsLabel);

        var ordinaryLabel = il.DefineLabel();
        var lookupHandlerLabel = il.DefineLabel();
        var rhsKind = il.DeclareLocal(_types.String);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, operators.TypeOf);
        il.Emit(OpCodes.Stloc, rhsKind);
        il.Emit(OpCodes.Ldloc, rhsKind);
        il.Emit(OpCodes.Ldstr, "object");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brtrue, lookupHandlerLabel);
        il.Emit(OpCodes.Ldloc, rhsKind);
        il.Emit(OpCodes.Ldstr, "function");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brfalse, invalidRhsLabel);
        il.MarkLabel(lookupHandlerLabel);

        var handler = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldsfld, inputs.Symbols.HasInstance);
        il.Emit(OpCodes.Call, inputs.ObjectRead.Index);
        il.Emit(OpCodes.Stloc, handler);
        il.Emit(OpCodes.Ldloc, handler);
        il.Emit(OpCodes.Brfalse, ordinaryLabel);
        il.Emit(OpCodes.Ldloc, handler);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, ordinaryLabel);
        il.Emit(OpCodes.Ldloc, handler);
        il.Emit(OpCodes.Call, operators.TypeOf);
        il.Emit(OpCodes.Ldstr, "function");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        var callableHandlerLabel = il.DefineLabel();
        il.Emit(OpCodes.Brtrue, callableHandlerLabel);
        GuestErrorEmitter.ThrowError(il, inputs.Errors.CreateException, inputs.Errors.TypeErrorConstructor,
            "Symbol.hasInstance is not a function");
        il.MarkLabel(callableHandlerLabel);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, handler);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Stelem_Ref);
        il.Emit(OpCodes.Call, inputs.InvokeMethodValue);
        il.Emit(OpCodes.Call, inputs.Booleans.IsTruthy);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(ordinaryLabel);

        var callableRhsLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, rhsKind);
        il.Emit(OpCodes.Ldstr, "function");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brtrue, callableRhsLabel);
        // AbortSignal's callable namespace is represented by a dictionary.
        if (inputs.Abort is not null)
        {
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldsfld, inputs.Abort.NamespaceField);
            il.Emit(OpCodes.Beq, callableRhsLabel);
        }
        GuestErrorEmitter.ThrowError(il, inputs.Errors.CreateException, inputs.Errors.TypeErrorConstructor,
            "Right-hand side of instanceof is not callable");
        il.MarkLabel(callableRhsLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, operators.OrdinaryHasInstance);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(invalidRhsLabel);
        GuestErrorEmitter.ThrowError(il, inputs.Errors.CreateException, inputs.Errors.TypeErrorConstructor,
            "Right-hand side of instanceof is not an object");

        // The intrinsic invokes this core directly, without reading its own
        // inherited Symbol.hasInstance property and recursively redispatching.
        il = operators.OrdinaryHasInstance.GetILGenerator();
        var falseLabel = il.DefineLabel();
        var trueLabel = il.DefineLabel();
        var callableReceiver = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, operators.TypeOf);
        il.Emit(OpCodes.Ldstr, "function");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brtrue, callableReceiver);
        if (inputs.Abort is not null)
        {
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldsfld, inputs.Abort.NamespaceField);
            il.Emit(OpCodes.Beq, callableReceiver);
        }
        il.Emit(OpCodes.Br, falseLabel);
        il.MarkLabel(callableReceiver);

        // Delegate through each bound target so ordinary constructor prototype
        // lookup remains live and repeated bindings retain target identity.
        foreach (var (boundType, targetField) in new[]
        {
            (inputs.FunctionBindings.BoundType, inputs.FunctionBindings.BoundTargetField),
            (inputs.FunctionBindings.AnyType, inputs.FunctionBindings.AnyTargetField)
        })
        {
            var notBound = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Isinst, boundType);
            il.Emit(OpCodes.Brfalse, notBound);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Castclass, boundType);
            il.Emit(OpCodes.Ldfld, targetField);
            il.Emit(OpCodes.Call, method);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notBound);
        }

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, falseLabel);
        var objectLhsLabel = il.DefineLabel();
        var lhsKind = il.DeclareLocal(_types.String);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, operators.TypeOf);
        il.Emit(OpCodes.Stloc, lhsKind);
        il.Emit(OpCodes.Ldloc, lhsKind);
        il.Emit(OpCodes.Ldstr, "object");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brtrue, objectLhsLabel);
        il.Emit(OpCodes.Ldloc, lhsKind);
        il.Emit(OpCodes.Ldstr, "function");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brfalse, falseLabel);
        il.MarkLabel(objectLhsLabel);

        var targetProtoLocal = il.DeclareLocal(_types.Object);
        var checkPrototypeLabel = il.DefineLabel();
        var validPrototypeLabel = il.DefineLabel();
        var invalidPrototypeLabel = il.DefineLabel();
        var notFunctionPrototype = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldsfld, inputs.FunctionPrototypes.Prototype);
        il.Emit(OpCodes.Bne_Un, notFunctionPrototype);
        // OrdinaryHasInstance checks the left operand before reading .prototype.
        // This callable intrinsic normally has no such property, which must
        // throw for an object candidate while primitive candidates return false.
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "prototype");
        il.Emit(OpCodes.Call, inputs.ObjectRead.Property);
        il.Emit(OpCodes.Stloc, targetProtoLocal);
        il.Emit(OpCodes.Br, checkPrototypeLabel);
        il.MarkLabel(notFunctionPrototype);

        // A plain Dictionary RHS is never a constructor — letting it reach the
        // IsAssignableFrom fallback matched EVERY dict-shaped value (object
        // literals, namespace singletons, module namespaces), so
        // `{} instanceof AbortSignal` was true (#246). The AbortSignal
        // namespace singleton brand-checks signal dicts via their
        // "_reasonSet" slot; any other dict RHS is false.
        var notDictRhsLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
        il.Emit(OpCodes.Brfalse, notDictRhsLabel);

        if (inputs.Abort is not null)
        {
            var lhsDictLocal = il.DeclareLocal(_types.DictionaryStringObject);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldsfld, inputs.Abort!.NamespaceField);
            il.Emit(OpCodes.Bne_Un, falseLabel);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
            il.Emit(OpCodes.Stloc, lhsDictLocal);
            il.Emit(OpCodes.Ldloc, lhsDictLocal);
            il.Emit(OpCodes.Brfalse, falseLabel);
            il.Emit(OpCodes.Ldloc, lhsDictLocal);
            il.Emit(OpCodes.Ldstr, "_reasonSet");
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "ContainsKey", _types.String));
            il.Emit(OpCodes.Ret);
        }
        else
        {
            il.Emit(OpCodes.Br, falseLabel);
        }

        il.MarkLabel(notDictRhsLabel);

        var notDefinition = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, inputs.ClassDefinitions.Type);
        il.Emit(OpCodes.Brfalse, notDefinition);
        var definitionPrototype = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Castclass, inputs.ClassDefinitions.Type);
        il.Emit(OpCodes.Ldfld, inputs.ClassDefinitions.Prototype);
        il.Emit(OpCodes.Stloc, definitionPrototype);
        var candidate = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Stloc, candidate);
        var walk = il.DefineLabel();
        il.MarkLabel(walk);
        il.Emit(OpCodes.Ldloc, candidate);
        il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
        il.Emit(OpCodes.Stloc, candidate);
        il.Emit(OpCodes.Ldloc, candidate);
        il.Emit(OpCodes.Brfalse, falseLabel);
        il.Emit(OpCodes.Ldloc, candidate);
        il.Emit(OpCodes.Ldloc, definitionPrototype);
        il.Emit(OpCodes.Beq, trueLabel);
        il.Emit(OpCodes.Br, walk);
        il.MarkLabel(notDefinition);

        // Per JS spec, `instance instanceof F` where F is a user function walks
        // instance's prototype chain looking for F.prototype. Compiled mode's
        // legacy InstanceOf used .NET IsAssignableFrom, which is type-system
        // semantics — wrong for $TSFunction callees (every $TSFunction has the
        // same .NET type, so the check was meaningless). With Stage 0b/0c
        // landed, F.prototype is a real $Object and `new F()` links newObj's
        // prototype to it; walking the chain via PDSGetPrototype now produces
        // the correct answer.
        var notTSFuncLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, inputs.TSFunctionType);
        il.Emit(OpCodes.Brfalse, notTSFuncLabel);

        // F.prototype = $Runtime.GetFunctionMethod(F, "prototype")
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "prototype");
        il.Emit(OpCodes.Call, inputs.GetFunctionMethod);
        il.Emit(OpCodes.Stloc, targetProtoLocal);

        il.MarkLabel(checkPrototypeLabel);
        il.Emit(OpCodes.Ldloc, targetProtoLocal);
        il.Emit(OpCodes.Brfalse, invalidPrototypeLabel);
        var prototypeKind = il.DeclareLocal(_types.String);
        il.Emit(OpCodes.Ldloc, targetProtoLocal);
        il.Emit(OpCodes.Call, operators.TypeOf);
        il.Emit(OpCodes.Stloc, prototypeKind);
        il.Emit(OpCodes.Ldloc, prototypeKind);
        il.Emit(OpCodes.Ldstr, "object");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brtrue, validPrototypeLabel);
        il.Emit(OpCodes.Ldloc, prototypeKind);
        il.Emit(OpCodes.Ldstr, "function");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brtrue, validPrototypeLabel);
        il.MarkLabel(invalidPrototypeLabel);
        GuestErrorEmitter.ThrowError(il, inputs.Errors.CreateException, inputs.Errors.TypeErrorConstructor,
            "Function has non-object prototype in instanceof check");
        il.MarkLabel(validPrototypeLabel);

        // Walk through [[GetPrototypeOf]] so Proxy traps participate and their
        // non-extensible-target invariant is enforced.
        // A proxy can report a cycle. Track identity after the first miss,
        // keeping the common direct-prototype match allocation-free.
        var visited = il.DeclareLocal(_types.HashSetOfObject);
        var currentLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
        il.Emit(OpCodes.Stloc, currentLocal);

        var loopLabel = il.DefineLabel();
        il.MarkLabel(loopLabel);
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Brfalse, falseLabel);

        // current === F.prototype ?
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Ldloc, targetProtoLocal);
        il.Emit(OpCodes.Beq, trueLabel);

        var haveVisited = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, visited);
        il.Emit(OpCodes.Brtrue, haveVisited);
        il.Emit(OpCodes.Call, _types.GetPropertyGetter(typeof(ReferenceEqualityComparer), "Instance"));
        il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.HashSetOfObject, [_types.IEqualityComparerOfObject])!);
        il.Emit(OpCodes.Stloc, visited);
        il.MarkLabel(haveVisited);
        il.Emit(OpCodes.Ldloc, visited);
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.HashSetOfObject, "Add", _types.Object));
        il.Emit(OpCodes.Brfalse, falseLabel);

        // current = current.[[GetPrototypeOf]]
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
        il.Emit(OpCodes.Stloc, currentLocal);
        il.Emit(OpCodes.Br, loopLabel);

        il.MarkLabel(notTSFuncLabel);

        // Get type of instance and check IsAssignableFrom (legacy path for
        // .NET-typed class-reference instanceof checks).
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, _types.Type);
        var notTypeLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, notTypeLabel);

        // Stage 4z19 boxed-primitive detection: when classType is one of the
        // primitive types (Boolean/Double/String) and instance is a $Object
        // wrapper with __primitiveType matching, return true. Only applies
        // when the legacy IsAssignableFrom would say false (since .NET
        // System.Boolean/Double/String are sealed value types, IsAssignableFrom
        // for a $Object always returns false; checking the marker comes first
        // to short-circuit).
        var classTypeLocal = il.DeclareLocal(_types.Type);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Castclass, _types.Type);
        il.Emit(OpCodes.Stloc, classTypeLocal);

        // Intrinsic constructors use their actual prototype objects, not CLR
        // carrier assignability. Reuse the ordinary chain walk above so null
        // roots, explicit overrides and Proxy [[GetPrototypeOf]] participate.
        var notObjectClassLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, classTypeLocal);
        il.Emit(OpCodes.Ldtoken, _types.Object);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Bne_Un, notObjectClassLabel);
        il.Emit(OpCodes.Call, inputs.ObjectPrototypes.Populate);
        il.Emit(OpCodes.Ldsfld, inputs.ObjectPrototypes.Prototype);
        il.Emit(OpCodes.Stloc, targetProtoLocal);
        il.Emit(OpCodes.Br, validPrototypeLabel);
        il.MarkLabel(notObjectClassLabel);

        var notFunctionClassLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, classTypeLocal);
        il.Emit(OpCodes.Ldtoken, inputs.TSFunctionType);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Bne_Un, notFunctionClassLabel);
        il.Emit(OpCodes.Call, inputs.FunctionPrototypes.Populate);
        il.Emit(OpCodes.Ldsfld, inputs.FunctionPrototypes.Prototype);
        il.Emit(OpCodes.Stloc, targetProtoLocal);
        il.Emit(OpCodes.Br, validPrototypeLabel);
        il.MarkLabel(notFunctionClassLabel);

        // Array exotic storage does not imply Array.prototype membership
        // after an explicit instance prototype change.
        var notArrayClassLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, classTypeLocal);
        il.Emit(OpCodes.Ldtoken, _types.IListOfObject);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Bne_Un, notArrayClassLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.HasPrototypeEntry);
        il.Emit(OpCodes.Brfalse, notArrayClassLabel);
        il.Emit(OpCodes.Call, inputs.ArrayOperations.PrototypePopulateMethod);
        il.Emit(OpCodes.Ldsfld, inputs.ArrayOperations.PrototypeField);
        il.Emit(OpCodes.Stloc, targetProtoLocal);
        il.Emit(OpCodes.Br, validPrototypeLabel);
        il.MarkLabel(notArrayClassLabel);

        // A RegExp keeps its internal slots even after losing RegExp.prototype.
        // Only the actual prototype chain determines instanceof membership.
        if (inputs.RegExps.Implementation is { } regExp)
        {
            var notRegExpClass = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, classTypeLocal);
            il.Emit(OpCodes.Ldtoken, regExp.Type);
            il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
            il.Emit(OpCodes.Bne_Un, notRegExpClass);
            il.Emit(OpCodes.Ldsfld, inputs.RegExps.Prototype);
            il.Emit(OpCodes.Stloc, targetProtoLocal);
            il.Emit(OpCodes.Br, validPrototypeLabel);
            il.MarkLabel(notRegExpClass);
        }

        // User-class membership follows the guest chain, including changes to
        // a class prototype's parent when the instance itself was not mutated.
        // Failure to find the prototype is terminal for user classes.
        var nominalClassInstance = il.DefineLabel();
        il.Emit(OpCodes.Ldtoken, inputs.IHasFieldsInterface);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Ldloc, classTypeLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "IsAssignableFrom", _types.Type));
        il.Emit(OpCodes.Brfalse, nominalClassInstance);
        var allocationPrototype = il.DeclareLocal(_types.Object);
        var allocationCandidate = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldloc, classTypeLocal);
        il.Emit(OpCodes.Call, inputs.ClassPrototypes.Get);
        il.Emit(OpCodes.Stloc, allocationPrototype);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Stloc, allocationCandidate);
        var allocationWalk = il.DefineLabel();
        il.MarkLabel(allocationWalk);
        il.Emit(OpCodes.Ldloc, allocationCandidate);
        il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
        il.Emit(OpCodes.Stloc, allocationCandidate);
        il.Emit(OpCodes.Ldloc, allocationCandidate);
        il.Emit(OpCodes.Brfalse, falseLabel);
        il.Emit(OpCodes.Ldloc, allocationCandidate);
        il.Emit(OpCodes.Ldloc, allocationPrototype);
        il.Emit(OpCodes.Beq, trueLabel);
        // Closed CLR generic instantiations have distinct storage prototypes,
        // but each is the prototype of the same erased source constructor.
        var nextAllocationPrototype = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, classTypeLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.Type, "IsGenericTypeDefinition")!.GetGetMethod()!);
        il.Emit(OpCodes.Brfalse, nextAllocationPrototype);
        il.Emit(OpCodes.Ldloc, allocationCandidate);
        il.Emit(OpCodes.Call, inputs.ClassPrototypes.NormalizePrototype);
        il.Emit(OpCodes.Ldloc, allocationPrototype);
        il.Emit(OpCodes.Call, inputs.ClassPrototypes.NormalizePrototype);
        il.Emit(OpCodes.Beq, trueLabel);
        il.MarkLabel(nextAllocationPrototype);
        il.Emit(OpCodes.Br, allocationWalk);
        il.MarkLabel(nominalClassInstance);

        // A guest class-definition receiver can inherit a selected user template
        // without CLR assignability. Consult its ordinary prototype chain first.
        var staticReceiver = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.ClassDefinitions.InstanceInterface);
        il.Emit(OpCodes.Brfalse, staticReceiver);
        var selectedPrototype = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldloc, classTypeLocal);
        il.Emit(OpCodes.Call, inputs.ClassPrototypes.Get); il.Emit(OpCodes.Stloc, selectedPrototype);
        var selectedCandidate = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Stloc, selectedCandidate);
        var selectedWalk = il.DefineLabel();
        il.MarkLabel(selectedWalk);
        il.Emit(OpCodes.Ldloc, selectedCandidate); il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
        il.Emit(OpCodes.Stloc, selectedCandidate);
        il.Emit(OpCodes.Ldloc, selectedCandidate); il.Emit(OpCodes.Brfalse, staticReceiver);
        il.Emit(OpCodes.Ldloc, selectedCandidate); il.Emit(OpCodes.Ldloc, selectedPrototype); il.Emit(OpCodes.Beq, trueLabel);
        il.Emit(OpCodes.Br, selectedWalk);
        il.MarkLabel(staticReceiver);

        // When classType is one of the primitive wrapper types (Number/String/
        // Boolean, which lower to the System.Double/String/Boolean Type tokens),
        // the decision is TERMINAL: per ECMA-262 OrdinaryHasInstance only a boxed
        // wrapper object (`new Number(5)`) is an instance — a bare primitive is
        // NOT. Branch to true iff `instance` carries the matching __primitiveType
        // marker, else to false. Falling through to the IsAssignableFrom fallback
        // below would wrongly match a bare boxed double/string/bool, since e.g.
        // IsAssignableFrom(double, double) is true (#375). Mirrors the terminal
        // intrinsic prototype-chain branches above.
        void CheckBoxed(Type primType, string typeTag)
        {
            var skip = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, classTypeLocal);
            il.Emit(OpCodes.Ldtoken, primType);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetTypeFromHandle", _types.RuntimeTypeHandle));
            il.Emit(OpCodes.Bne_Un, skip);
            // classType is the primitive wrapper type — true iff boxed marker matches.
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldstr, typeTag);
            il.Emit(OpCodes.Call, inputs.BoxedPrimitives.IsOfType);
            il.Emit(OpCodes.Brtrue, trueLabel);
            il.Emit(OpCodes.Br, falseLabel);
            il.MarkLabel(skip);
        }
        CheckBoxed(_types.Boolean, "Boolean");
        CheckBoxed(_types.Double,  "Number");
        CheckBoxed(_types.String,  "String");
        CheckBoxed(_types.BigInteger, "BigInt");
        // Symbol lowers to the $TSSymbol Type token, so a bare $TSSymbol would
        // otherwise reach the IsAssignableFrom($TSSymbol, $TSSymbol) fallback and
        // wrongly match. Terminal like the wrappers above: true iff `instance` is
        // a boxed Symbol wrapper (`Object(sym)`), false for a bare symbol (#449).
        CheckBoxed(inputs.Symbols.Type, "Symbol");

        // `x instanceof Promise`: the Promise identifier resolves to
        // typeof(Task<object?>), but $Promise instances (and #242 Promise
        // subclasses, which derive from $Promise) wrap their task instead of
        // being one — accept them here; raw tasks fall through to the
        // IsAssignableFrom below.
        if (inputs.Promise is not null)
        {
            var notTaskTargetLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, classTypeLocal);
            il.Emit(OpCodes.Ldtoken, _types.TaskOfObject);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetTypeFromHandle", _types.RuntimeTypeHandle));
            il.Emit(OpCodes.Bne_Un, notTaskTargetLabel);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.Promise!.Type);
            il.Emit(OpCodes.Brtrue, trueLabel);
            il.MarkLabel(notTaskTargetLabel);
        }

        // Generic class target: `b instanceof Box` emits the OPEN generic
        // definition (Box`1) while instances carry constructed types
        // (Box<object>) — IsAssignableFrom never matches across that gap.
        // Walk the instance's base-type chain comparing generic definitions.
        var notGenericDefLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, classTypeLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.Type, "IsGenericTypeDefinition")!.GetGetMethod()!);
        il.Emit(OpCodes.Brfalse, notGenericDefLabel);
        var walkTypeLocal = il.DeclareLocal(_types.Type);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.Object, "GetType"));
        il.Emit(OpCodes.Stloc, walkTypeLocal);
        var genericWalkLoop = il.DefineLabel();
        var genericWalkNext = il.DefineLabel();
        il.MarkLabel(genericWalkLoop);
        il.Emit(OpCodes.Ldloc, walkTypeLocal);
        il.Emit(OpCodes.Brfalse, falseLabel);
        il.Emit(OpCodes.Ldloc, walkTypeLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.Type, "IsGenericType")!.GetGetMethod()!);
        il.Emit(OpCodes.Brfalse, genericWalkNext);
        il.Emit(OpCodes.Ldloc, walkTypeLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.Type, "GetGenericTypeDefinition"));
        il.Emit(OpCodes.Ldloc, classTypeLocal);
        il.Emit(OpCodes.Beq, trueLabel);
        il.MarkLabel(genericWalkNext);
        il.Emit(OpCodes.Ldloc, walkTypeLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.Type, "BaseType")!.GetGetMethod()!);
        il.Emit(OpCodes.Stloc, walkTypeLocal);
        il.Emit(OpCodes.Br, genericWalkLoop);
        il.MarkLabel(notGenericDefLabel);

        // classType is Type, use it directly
        il.Emit(OpCodes.Ldloc, classTypeLocal);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.Object, "GetType"));
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "IsAssignableFrom", _types.Type));
        il.Emit(OpCodes.Ret);

        il.MarkLabel(notTypeLabel);
        // Other callable wrappers use the same ordinary prototype protocol.
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "prototype");
        il.Emit(OpCodes.Call, inputs.ObjectRead.Property);
        il.Emit(OpCodes.Stloc, targetProtoLocal);
        il.Emit(OpCodes.Br, checkPrototypeLabel);

        il.MarkLabel(trueLabel);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(falseLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        operators.MarkInstanceOfBodyEmitted();
    }

    /// <summary>
    /// Emits HasIn(object key, object obj) -> bool
    /// Implements the JavaScript 'in' operator: checks if a property exists in an object.
    /// Handles both symbol keys and string keys.
    /// </summary>
    private void EmitHasIn(TypeBuilder typeBuilder, EmittedOperatorRuntime operators, HasInInputs inputs)
    {
        var method = typeBuilder.DefineMethod(
            "HasIn",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Boolean,
            [_types.Object, _types.Object]
        );
        operators.HasIn = method;
        operators.ProxyOrdinaryHas = typeBuilder.DefineMethod(
            "ProxyOrdinaryHas",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Boolean,
            [_types.Object, _types.Object]);

        var il = method.GetILGenerator();
        var falseLabel = il.DefineLabel();
        var symbolKeyLabel = il.DefineLabel();
        var dictLabel = il.DefineLabel();
        var listLabel = il.DefineLabel();
        var invalidRhsLabel = il.DefineLabel();
        var validRhsLabel = il.DefineLabel();

        // The RHS of `in` must be an Object. Null, undefined, and all other
        // primitives throw a guest TypeError rather than returning false.
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Brfalse, invalidRhsLabel);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, invalidRhsLabel);
        var rhsType = il.DeclareLocal(_types.String);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, operators.TypeOf);
        il.Emit(OpCodes.Stloc, rhsType);
        il.Emit(OpCodes.Ldloc, rhsType);
        il.Emit(OpCodes.Ldstr, "object");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brtrue, validRhsLabel);
        il.Emit(OpCodes.Ldloc, rhsType);
        il.Emit(OpCodes.Ldstr, "function");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brfalse, invalidRhsLabel);
        il.MarkLabel(validRhsLabel);

        // Proxy check: uses obj.GetType().FullName comparison (no SharpTS.dll dependency)
        // Note: HasIn signature is (key, obj) so obj is arg_1
        var notProxyLabel = il.DefineLabel();
        EmitProxyHasCheck(
            il,
            () => il.Emit(OpCodes.Ldarg_1),
            () => il.Emit(OpCodes.Ldarg_0),
            notProxyLabel,
            operators,
            new ProxyHasCheckInputs(
                inputs.Booleans,
                inputs.InvokeMethodUnwrapped,
                inputs.ObjectDescriptors,
                inputs.ObjectRead,
                inputs.ObjectState,
                NativeProxyRejection: inputs.NativeProxyRejection
            )
        );

        il.MarkLabel(notProxyLabel);

        // Check if key is a symbol
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.Symbols.IsSymbol);
        il.Emit(OpCodes.Brtrue, symbolKeyLabel);

        // Ask [[GetOwnProperty]] before representation-specific fallbacks.
        // This covers intrinsic own properties such as boxed-string indices,
        // RegExp.lastIndex, and Function name/length.
        var noOrdinaryOwnDescriptorLabel = il.DefineLabel();
        var hasInDescriptorLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.ObjectDescriptors.GetOwnPropertyDescriptor);
        il.Emit(OpCodes.Stloc, hasInDescriptorLocal);
        il.Emit(OpCodes.Ldloc, hasInDescriptorLocal);
        il.Emit(OpCodes.Brfalse, noOrdinaryOwnDescriptorLabel);
        il.Emit(OpCodes.Ldloc, hasInDescriptorLocal);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, noOrdinaryOwnDescriptorLabel);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(noOrdinaryOwnDescriptorLabel);

        // Ordinary-function chains use existence-only own descriptors
        // and actual prototype links, including null termination and Proxy [[Has]].
        var defaultFunctionHas = il.DefineLabel();
        var ordinaryPrototypeHas = il.DefineLabel();
        // The codec and insertion functions are mutable prototype data
        // properties. Test their live descriptors without calling a getter.
        if (inputs.Uint8ArrayType is { } uint8Type)
            CheckPrototypeMembers(uint8Type, Uint8ArrayPrototypeMembers);
        if (inputs.MapType is { } mapType)
            CheckPrototypeMembers(mapType, ["getOrInsert", "getOrInsertComputed"]);
        if (inputs.WeakMapType is { } weakMapType)
            CheckPrototypeMembers(weakMapType, ["getOrInsert", "getOrInsertComputed"]);

        void CheckPrototypeMembers(Type type, string[] names)
        {
            var next = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Isinst, type);
            il.Emit(OpCodes.Brfalse, next);
            foreach (string name in names)
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Isinst, _types.String);
                il.Emit(OpCodes.Ldstr, name);
                il.Emit(OpCodes.Call, _types.StringOpEquality);
                il.Emit(OpCodes.Brtrue, ordinaryPrototypeHas);
            }
            il.MarkLabel(next);
        }
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, inputs.TSFunctionType);
        il.Emit(OpCodes.Brtrue, ordinaryPrototypeHas);
        il.Emit(OpCodes.Ldloc, rhsType);
        il.Emit(OpCodes.Ldstr, "function");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brtrue, ordinaryPrototypeHas);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, inputs.IHasFieldsInterface);
        il.Emit(OpCodes.Brtrue, ordinaryPrototypeHas);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, inputs.ArrayStorage.Type);
        il.Emit(OpCodes.Brtrue, ordinaryPrototypeHas);
        // Date and RegExp methods live on mutable prototypes. A missing
        // method must not reappear through the CLR method lookup below.
        if (inputs.DateType is { } dateType)
        {
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Isinst, dateType);
            il.Emit(OpCodes.Brtrue, ordinaryPrototypeHas);
        }
        if (inputs.RegExpType is { } regExpType)
        {
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Isinst, regExpType);
            il.Emit(OpCodes.Brtrue, ordinaryPrototypeHas);
        }
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, _types.ListOfObject);
        il.Emit(OpCodes.Brfalse, defaultFunctionHas);
        il.MarkLabel(ordinaryPrototypeHas);
        var functionHasKey = il.DeclareLocal(_types.String);
        var functionHasPrototype = il.DeclareLocal(_types.Object);
        var functionHasDescriptor = il.DeclareLocal(_types.Object);
        var functionHasLoop = il.DefineLabel();
        var functionHasAdvance = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.StringCoercion.ToJsString);
        il.Emit(OpCodes.Stloc, functionHasKey);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
        il.Emit(OpCodes.Stloc, functionHasPrototype);
        il.MarkLabel(functionHasLoop);
        il.Emit(OpCodes.Ldloc, functionHasPrototype);
        il.Emit(OpCodes.Brfalse, falseLabel);
        var functionHasNotProxy = il.DefineLabel();
        EmitProxyHasCheck(il,
            () => il.Emit(OpCodes.Ldloc, functionHasPrototype),
            () => il.Emit(OpCodes.Ldloc, functionHasKey),
            functionHasNotProxy, operators,
            new ProxyHasCheckInputs(inputs.Booleans, inputs.InvokeMethodUnwrapped,
                inputs.ObjectDescriptors, inputs.ObjectRead, inputs.ObjectState, NativeProxyRejection: inputs.NativeProxyRejection));
        il.MarkLabel(functionHasNotProxy);
        il.Emit(OpCodes.Ldloc, functionHasPrototype);
        il.Emit(OpCodes.Ldloc, functionHasKey);
        il.Emit(OpCodes.Call, inputs.ObjectDescriptors.GetOwnPropertyDescriptor);
        il.Emit(OpCodes.Stloc, functionHasDescriptor);
        il.Emit(OpCodes.Ldloc, functionHasDescriptor);
        il.Emit(OpCodes.Brfalse, functionHasAdvance);
        il.Emit(OpCodes.Ldloc, functionHasDescriptor);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, functionHasAdvance);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(functionHasAdvance);
        il.Emit(OpCodes.Ldloc, functionHasPrototype);
        il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
        il.Emit(OpCodes.Stloc, functionHasPrototype);
        il.Emit(OpCodes.Br, functionHasLoop);
        il.MarkLabel(defaultFunctionHas);

        // Use the shared HasProperty walk first for every ordinary property
        // key.  It covers own PDS-only accessors and prototype-chain entries
        // on dictionaries, $Object, arrays, and list-backed arguments.  The
        // type-specific code below remains as the fallback for emitted class
        // fields and CLR-reflected methods.
        var continueSpecializedHasIn = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.StringCoercion.ToJsString);
        il.Emit(OpCodes.Call, inputs.ArrayOperations.HasArrayLikeProperty);
        il.Emit(OpCodes.Brfalse, continueSpecializedHasIn);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(continueSpecializedHasIn);

        // String key path
        // Check if obj is $TSObject
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, inputs.ObjectStorage.Type);
        var notTSObjectLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, notTSObjectLabel);

        // $TSObject - call HasProperty(string)
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Castclass, inputs.ObjectStorage.Type);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.Object, "ToString"));
        il.Emit(OpCodes.Callvirt, inputs.ObjectStorage.HasProperty);
        il.Emit(OpCodes.Ret);

        // Check if obj is Dictionary<string, object>
        il.MarkLabel(notTSObjectLabel);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
        il.Emit(OpCodes.Brtrue, dictLabel);

        // $Array (check BEFORE the plain List check — $Array inherits
        // List<object?>; the List branch below reads base.Count and misses
        // sparse holes, and returns true for a hole index where it should
        // return false).
        var tsArrayHasLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, inputs.ArrayStorage.Type);
        il.Emit(OpCodes.Brtrue, tsArrayHasLabel);

        // Check if obj is List<object> (array)
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, _types.ListOfObject);
        il.Emit(OpCodes.Brtrue, listLabel);

        // Other types (e.g., emitted class instances) — check via $IHasFields + reflection
        var classKeyStrLocal = il.DeclareLocal(_types.String);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.Object, "ToString"));
        il.Emit(OpCodes.Stloc, classKeyStrLocal);

        var classTrueLabel = il.DefineLabel();

        // Check $IHasFields interface: call HasProperty(key) for typed backing fields + _fields dict
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, inputs.IHasFieldsInterface);
        var notHasFieldsLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, notHasFieldsLabel);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Castclass, inputs.IHasFieldsInterface);
        il.Emit(OpCodes.Ldloc, classKeyStrLocal);
        il.Emit(OpCodes.Callvirt, inputs.IHasFieldsHasProperty);
        il.Emit(OpCodes.Brtrue, classTrueLabel);

        il.MarkLabel(notHasFieldsLabel);

        // Also check for methods via reflection (e.g., inherited methods)
        // Convert camelCase key to PascalCase for .NET method lookup
        var classPascalNameLocal = il.DeclareLocal(_types.String);
        il.Emit(OpCodes.Ldloc, classKeyStrLocal);
        il.Emit(OpCodes.Call, inputs.ToPascalCase);
        il.Emit(OpCodes.Stloc, classPascalNameLocal);

        if (_nativeHasInMemberLookup is { } nativeMembers)
        {
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Object, "GetType"));
            il.Emit(OpCodes.Ldloc, classPascalNameLocal);
            il.Emit(OpCodes.Call, nativeMembers);
            il.Emit(OpCodes.Brtrue, classTrueLabel);
        }
        else
        {
            // obj.GetType().GetProperty(pascalName, Instance | Public | IgnoreCase)
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Object, "GetType"));
            il.Emit(OpCodes.Ldloc, classPascalNameLocal);
            il.Emit(OpCodes.Ldc_I4, (int)(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.IgnoreCase));
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "GetProperty", _types.String, typeof(System.Reflection.BindingFlags)));
            il.Emit(OpCodes.Brtrue, classTrueLabel);

            // obj.GetType().GetMethod(pascalName, Instance | Public | IgnoreCase)
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Object, "GetType"));
            il.Emit(OpCodes.Ldloc, classPascalNameLocal);
            il.Emit(OpCodes.Ldc_I4, (int)(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.IgnoreCase));
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "GetMethod", _types.String, typeof(System.Reflection.BindingFlags)));
            il.Emit(OpCodes.Brtrue, classTrueLabel);

        }

        il.Emit(OpCodes.Br, falseLabel);

        il.MarkLabel(classTrueLabel);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);

        // Dictionary - use ContainsKey
        il.MarkLabel(dictLabel);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Castclass, _types.DictionaryStringObject);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.Object, "ToString"));
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "ContainsKey", _types.String));
        il.Emit(OpCodes.Ret);

        // List (array) - check "length" property or numeric index
        il.MarkLabel(listLabel);
        var indexLocal = il.DeclareLocal(_types.Int32);
        var listKeyStrLocal = il.DeclareLocal(_types.String);

        // Convert key to string
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.Object, "ToString"));
        il.Emit(OpCodes.Stloc, listKeyStrLocal);

        // Check if key == "length" → return true
        var notLengthLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, listKeyStrLocal);
        il.Emit(OpCodes.Ldstr, "length");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, notLengthLabel);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(notLengthLabel);
        // Try int.TryParse(key, out index) → if fails, return false
        il.Emit(OpCodes.Ldloc, listKeyStrLocal);
        il.Emit(OpCodes.Ldloca, indexLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Int32, "TryParse", _types.String, _types.Int32.MakeByRefType()));
        il.Emit(OpCodes.Brfalse, falseLabel);

        // index >= 0 && index < list.Count
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Blt, falseLabel);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Castclass, _types.ListOfObject);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.ListOfObject, "Count").GetGetMethod()!);
        il.Emit(OpCodes.Bge, falseLabel);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);

        // $Array — "length" is always present; numeric keys use TSArrayHasIndex
        // (which returns false for holes, unlike the List branch's index-in-
        // range check). Non-numeric named keys aren't stored on arrays, so
        // fall back to false.
        il.MarkLabel(tsArrayHasLabel);
        {
            var tsArrKeyStrLocal = il.DeclareLocal(_types.String);
            var tsArrIndexLocal = il.DeclareLocal(_types.Int64);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.Object, "ToString"));
            il.Emit(OpCodes.Stloc, tsArrKeyStrLocal);

            // Array exotic objects still have ordinary own properties in the
            // descriptor store.  An accessor over a hole (for example index 2
            // installed with Object.defineProperty) is present for `in` even
            // though dense storage reports no element at that index.
            var tsArrNoOwnDescriptor = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, tsArrKeyStrLocal);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
            il.Emit(OpCodes.Brfalse, tsArrNoOwnDescriptor);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(tsArrNoOwnDescriptor);

            // if (key == "length") return true
            var tsArrNotLength = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, tsArrKeyStrLocal);
            il.Emit(OpCodes.Ldstr, "length");
            il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
            il.Emit(OpCodes.Brfalse, tsArrNotLength);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(tsArrNotLength);
            // long.TryParse(key, out idx) — if fails, key isn't numeric → false.
            il.Emit(OpCodes.Ldloc, tsArrKeyStrLocal);
            il.Emit(OpCodes.Ldloca, tsArrIndexLocal);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.Int64, "TryParse", _types.String, _types.Int64.MakeByRefType()));
            il.Emit(OpCodes.Brfalse, falseLabel);

            // arr.HasIndex(idx) — handles sparse + hole semantics.
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Castclass, inputs.ArrayStorage.Type);
            il.Emit(OpCodes.Ldloc, tsArrIndexLocal);
            il.Emit(OpCodes.Callvirt, inputs.ArrayStorage.HasIndex);
            il.Emit(OpCodes.Ret);
        }

        // Symbol key path. Check the own symbol dictionary, then continue up
        // [[Prototype]] so well-known symbol methods are inherited normally.
        il.MarkLabel(symbolKeyLabel);
        var symbolNotOwnLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.Symbols.GetStorage);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryObjectObject, "ContainsKey", _types.Object));
        il.Emit(OpCodes.Brfalse, symbolNotOwnLabel);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(symbolNotOwnLabel);
        var symbolPrototypeLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
        il.Emit(OpCodes.Stloc, symbolPrototypeLocal);
        il.Emit(OpCodes.Ldloc, symbolPrototypeLocal);
        il.Emit(OpCodes.Brfalse, falseLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, symbolPrototypeLocal);
        il.Emit(OpCodes.Call, operators.HasIn);
        il.Emit(OpCodes.Ret);

        // Return false
        il.MarkLabel(falseLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(invalidRhsLabel);
        GuestErrorEmitter.ThrowError(il, inputs.Errors.CreateException, inputs.Errors.TypeErrorConstructor, "Right-hand side of 'in' is not an object");

        // SharpTSProxy's compiled callback uses the natural (target, key)
        // order, while the emitted `in` helper uses (key, target).
        var proxyOrdinaryHasIl = operators.ProxyOrdinaryHas.GetILGenerator();
        proxyOrdinaryHasIl.Emit(OpCodes.Ldarg_1);
        proxyOrdinaryHasIl.Emit(OpCodes.Ldarg_0);
        proxyOrdinaryHasIl.Emit(OpCodes.Call, operators.HasIn);
        proxyOrdinaryHasIl.Emit(OpCodes.Ret);
    }

    private void EmitAdd(TypeBuilder typeBuilder, EmittedOperatorRuntime operators, AddInputs inputs)
    {
        var method = typeBuilder.DefineMethod(
            "Add",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.Object, _types.Object]
        );
        operators.Add = method;

        var il = method.GetILGenerator();
        var stringConcatLabel = il.DefineLabel();
        var undefinedNanLabel = il.DefineLabel();

        // A dynamic accumulator can still hold two primitive Numbers. Their
        // addition is fully determined before either ToPrimitive conversion.
        var coerce = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brfalse, coerce);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brfalse, coerce);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Unbox_Any, _types.Double);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Unbox_Any, _types.Double);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Box, _types.Double);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(coerce);

        // ECMA-262 §13.10.1 step 1-2: ToPrimitive both operands (default hint)
        // before the string-vs-numeric branch. UnwrapIfBoxed handles boxed
        // primitives and the observable valueOf/toString conversion for plain
        // objects (`new String("x") + "y"` → "xy" instead of
        // "[object Object]y").
        var leftLocal = il.DeclareLocal(_types.Object);
        var rightLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.BoxedPrimitives.UnwrapIfBoxed);
        il.Emit(OpCodes.Stloc, leftLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.BoxedPrimitives.UnwrapIfBoxed);
        il.Emit(OpCodes.Stloc, rightLocal);

        // if (left is string || right is string) string concat
        il.Emit(OpCodes.Ldloc, leftLocal);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Brtrue, stringConcatLabel);
        il.Emit(OpCodes.Ldloc, rightLocal);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Brtrue, stringConcatLabel);

        // ToNumeric preserves BigInt. Runtime-typed BigInt expressions (for
        // example a loop variable plus a BigInt literal in Test262) do not
        // reach the statically specialized emitter, so handle them here too.
        // Mixing BigInt and Number is a TypeError; two BigInts add exactly.
        var leftNotBigInt = il.DefineLabel();
        var addBigInts = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, leftLocal);
        il.Emit(OpCodes.Isinst, _types.BigInteger);
        il.Emit(OpCodes.Brfalse, leftNotBigInt);
        il.Emit(OpCodes.Ldloc, rightLocal);
        il.Emit(OpCodes.Isinst, _types.BigInteger);
        il.Emit(OpCodes.Brtrue, addBigInts);
        GuestErrorEmitter.ThrowError(il, inputs.Errors.CreateException, inputs.Errors.TypeErrorConstructor, "Cannot mix BigInt and other types");

        il.MarkLabel(leftNotBigInt);
        var neitherBigInt = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, rightLocal);
        il.Emit(OpCodes.Isinst, _types.BigInteger);
        il.Emit(OpCodes.Brfalse, neitherBigInt);
        GuestErrorEmitter.ThrowError(il, inputs.Errors.CreateException, inputs.Errors.TypeErrorConstructor, "Cannot mix BigInt and other types");

        il.MarkLabel(addBigInts);
        il.Emit(OpCodes.Ldloc, leftLocal);
        il.Emit(OpCodes.Unbox_Any, _types.BigInteger);
        il.Emit(OpCodes.Ldloc, rightLocal);
        il.Emit(OpCodes.Unbox_Any, _types.BigInteger);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.BigInteger, "op_Addition",
            _types.BigInteger, _types.BigInteger));
        il.Emit(OpCodes.Box, _types.BigInteger);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(neitherBigInt);

        // Either operand $Undefined → NaN (ECMA-262 12.8.3: ToNumber(undefined) = NaN,
        // and any arithmetic with NaN yields NaN). Convert.ToDouble($Undefined) throws
        // because $Undefined isn't IConvertible; short-circuit here.
        il.Emit(OpCodes.Ldloc, leftLocal);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, undefinedNanLabel);
        il.Emit(OpCodes.Ldloc, rightLocal);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, undefinedNanLabel);

        // Numeric addition.  Use the language ToNumber operation, not CLR
        // Convert.ToDouble: Date/Array/plain-object operands require
        // ToPrimitive, Symbol must throw a guest TypeError, and undefined is
        // NaN rather than an InvalidCastException.
        il.Emit(OpCodes.Ldloc, leftLocal);
        il.Emit(OpCodes.Call, inputs.NumericCoercion.ToNumber);
        il.Emit(OpCodes.Ldloc, rightLocal);
        il.Emit(OpCodes.Call, inputs.NumericCoercion.ToNumber);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Box, _types.Double);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(undefinedNanLabel);
        il.Emit(OpCodes.Ldc_R8, double.NaN);
        il.Emit(OpCodes.Box, _types.Double);
        il.Emit(OpCodes.Ret);

        // String concat - StringifyCoerce: JS-compatible conversion (null->"null",
        // bool->"true"/"false") that throws TypeError for Symbol operands (§7.1.17).
        il.MarkLabel(stringConcatLabel);
        il.Emit(OpCodes.Ldloc, leftLocal);
        il.Emit(OpCodes.Call, inputs.StringCoercion.StringifyCoerce);
        il.Emit(OpCodes.Ldloc, rightLocal);
        il.Emit(OpCodes.Call, inputs.StringCoercion.StringifyCoerce);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "Concat", _types.String, _types.String));
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Declares the Equals MethodBuilder shell. Body fills in via
    /// <see cref="EmitEquals"/>, which must run AFTER EmitToJsString so the
    /// Object-vs-String spec branch can reference <c>runtime.StringCoercion.ToJsString</c>.
    /// </summary>
    internal void DeclareEquals(TypeBuilder typeBuilder, EmittedOperatorRuntime operators)
    {
        operators.LooseEquals = typeBuilder.DefineMethod(
            "Equals",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Boolean,
            [_types.Object, _types.Object]
        );
    }

    private void EmitEquals(EmittedOperatorRuntime operators, EqualsInputs inputs)
    {
        var method = operators.LooseEquals;

        var il = method.GetILGenerator();
        var checkRightNullish = il.DefineLabel();
        var notBothNullish = il.DefineLabel();
        var objectEqualsLabel = il.DefineLabel();
        var endLabel = il.DefineLabel();

        // Retain the original operands until nullish and object-like
        // classification is complete. UnwrapIfBoxed performs observable
        // ToPrimitive work for plain objects, so calling it before these checks
        // would incorrectly invoke coercion hooks for object == null and for
        // object == object.
        var leftLocal = il.DeclareLocal(_types.Object);
        var rightLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Stloc, leftLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stloc, rightLocal);

        // Local to track if left is nullish
        var leftNullish = il.DeclareLocal(_types.Boolean);
        var rightNullish = il.DeclareLocal(_types.Boolean);

        // Check if left is nullish (null or undefined)
        // leftNullish = (left == null || left is SharpTSUndefined)
        il.Emit(OpCodes.Ldloc, leftLocal);
        il.Emit(OpCodes.Brfalse_S, checkRightNullish); // left is null
        il.Emit(OpCodes.Ldloc, leftLocal);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Cgt_Un); // true if left is SharpTSUndefined
        il.Emit(OpCodes.Stloc, leftNullish);
        il.Emit(OpCodes.Br_S, notBothNullish);

        il.MarkLabel(checkRightNullish);
        // Left is null - mark as nullish
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stloc, leftNullish);

        il.MarkLabel(notBothNullish);

        // Check if right is nullish (null or undefined)
        // rightNullish = (right == null || right is SharpTSUndefined)
        var rightNotNull = il.DefineLabel();
        var afterRightCheck = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, rightLocal);
        il.Emit(OpCodes.Brtrue_S, rightNotNull);
        // Right is null - mark as nullish
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stloc, rightNullish);
        il.Emit(OpCodes.Br_S, afterRightCheck);

        il.MarkLabel(rightNotNull);
        il.Emit(OpCodes.Ldloc, rightLocal);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Cgt_Un); // true if right is SharpTSUndefined
        il.Emit(OpCodes.Stloc, rightNullish);

        il.MarkLabel(afterRightCheck);

        // Nullish combinations are terminal and must not reach ToPrimitive.
        // If both are nullish, return true (null == undefined).
        var notBothNullishLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, leftNullish);
        il.Emit(OpCodes.Ldloc, rightNullish);
        il.Emit(OpCodes.And);
        il.Emit(OpCodes.Brfalse, notBothNullishLabel);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notBothNullishLabel);

        // If only one is nullish, return false.
        var neitherNullishLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, leftNullish);
        il.Emit(OpCodes.Ldloc, rightNullish);
        il.Emit(OpCodes.Or);
        il.Emit(OpCodes.Brfalse, neitherNullishLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(neitherNullishLabel);

        // Classify every non-nullish value through the runtime's JS typeof
        // implementation. Both "object" and "function" are object-like here,
        // covering $TSFunction, bound functions, delegates, class references,
        // and object-valued union wrappers without duplicating TypeOf's catalog.
        var leftObjectLike = il.DeclareLocal(_types.Boolean);
        var rightObjectLike = il.DeclareLocal(_types.Boolean);
        void EmitObjectLikeClassification(LocalBuilder operand, LocalBuilder result)
        {
            var typeOfLocal = il.DeclareLocal(_types.String);
            il.Emit(OpCodes.Ldloc, operand);
            il.Emit(OpCodes.Call, operators.TypeOf);
            il.Emit(OpCodes.Stloc, typeOfLocal);
            il.Emit(OpCodes.Ldloc, typeOfLocal);
            il.Emit(OpCodes.Ldstr, "object");
            il.Emit(OpCodes.Call, _types.StringOpEquality);
            il.Emit(OpCodes.Ldloc, typeOfLocal);
            il.Emit(OpCodes.Ldstr, "function");
            il.Emit(OpCodes.Call, _types.StringOpEquality);
            il.Emit(OpCodes.Or);
            il.Emit(OpCodes.Stloc, result);
        }

        EmitObjectLikeClassification(leftLocal, leftObjectLike);
        EmitObjectLikeClassification(rightLocal, rightObjectLike);

        // IsLooselyEqual compares two objects by identity/equality without
        // ToPrimitive, even when either object is callable.
        il.Emit(OpCodes.Ldloc, leftObjectLike);
        il.Emit(OpCodes.Ldloc, rightObjectLike);
        il.Emit(OpCodes.And);
        il.Emit(OpCodes.Brtrue, objectEqualsLabel);

        // ECMA-262 §7.2.14 steps 11/12: only the object operand is converted
        // when exactly one side is object-like and the other is a non-nullish
        // primitive. Primitive/primitive comparisons skip this observable path.
        var checkRightObjectLikeLabel = il.DefineLabel();
        var operandsReadyLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, leftObjectLike);
        il.Emit(OpCodes.Brfalse, checkRightObjectLikeLabel);
        il.Emit(OpCodes.Ldloc, leftLocal);
        il.Emit(OpCodes.Call, inputs.BoxedPrimitives.UnwrapIfBoxed);
        il.Emit(OpCodes.Stloc, leftLocal);
        il.Emit(OpCodes.Br, operandsReadyLabel);

        il.MarkLabel(checkRightObjectLikeLabel);
        il.Emit(OpCodes.Ldloc, rightObjectLike);
        il.Emit(OpCodes.Brfalse, operandsReadyLabel);
        il.Emit(OpCodes.Ldloc, rightLocal);
        il.Emit(OpCodes.Call, inputs.BoxedPrimitives.UnwrapIfBoxed);
        il.Emit(OpCodes.Stloc, rightLocal);
        il.MarkLabel(operandsReadyLabel);

        if (inputs.BigIntLooseEquals is { } bigIntEquals)
        {
            var compareBigInt = il.DefineLabel();
            var noBigInt = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, leftLocal);
            il.Emit(OpCodes.Isinst, _types.BigInteger);
            il.Emit(OpCodes.Brtrue, compareBigInt);
            il.Emit(OpCodes.Ldloc, rightLocal);
            il.Emit(OpCodes.Isinst, _types.BigInteger);
            il.Emit(OpCodes.Brfalse, noBigInt);
            il.MarkLabel(compareBigInt);
            il.Emit(OpCodes.Ldloc, leftLocal);
            il.Emit(OpCodes.Ldloc, rightLocal);
            il.Emit(OpCodes.Call, bigIntEquals);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(noBigInt);
        }

        // ECMA-262 7.2.14 IsLooselyEqual: when one side is a Dictionary/$Object
        // and the other is a String, Number, or Boolean, the spec calls
        // ToPrimitive(object) then recursively compares. Two cases for the
        // primitive type matter:
        //   - String: compare as strings (ToJsString fires the same ToPrimitive
        //     valueOf/toString chain ToNumber would, but yields a string —
        //     `new String("one") == "one"` returns true because
        //     ToPrimitive(wrapper) is "one", then "one" === "one").
        //   - Number/Boolean: compare as numbers (ToNumber on both sides;
        //     ToNumber(boolean)=0/1 per spec; ToNumber on the object does
        //     ToPrimitive(hint number) then ToNumber).
        // Without the String split, `wrapper == "non-numeric"` was always
        // false because ToNumber("non-numeric")=NaN and NaN!==NaN.

        // If LEFT is Dict/$Object and RIGHT is double/string/bool → coerce LEFT.
        var notLeftCoercibleLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, leftLocal);
        il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
        var leftIsDictLabel = il.DefineLabel();
        il.Emit(OpCodes.Brtrue, leftIsDictLabel);
        il.Emit(OpCodes.Ldloc, leftLocal);
        il.Emit(OpCodes.Isinst, inputs.ObjectStorage.Type);
        il.Emit(OpCodes.Brfalse, notLeftCoercibleLabel);
        il.MarkLabel(leftIsDictLabel);
        // Right is String → ToJsString(LEFT) and string-compare.
        il.Emit(OpCodes.Ldloc, rightLocal);
        il.Emit(OpCodes.Isinst, _types.String);
        var leftObjVsStringLabel = il.DefineLabel();
        il.Emit(OpCodes.Brtrue, leftObjVsStringLabel);
        // Right is double/bool → ToNumber both and Ceq.
        il.Emit(OpCodes.Ldloc, rightLocal);
        il.Emit(OpCodes.Isinst, _types.Double);
        var leftObjVsNumLabel = il.DefineLabel();
        il.Emit(OpCodes.Brtrue, leftObjVsNumLabel);
        il.Emit(OpCodes.Ldloc, rightLocal);
        il.Emit(OpCodes.Isinst, _types.Boolean);
        il.Emit(OpCodes.Brfalse, notLeftCoercibleLabel);
        il.MarkLabel(leftObjVsNumLabel);
        il.Emit(OpCodes.Ldloc, leftLocal);
        il.Emit(OpCodes.Call, inputs.NumericCoercion.ToNumber);
        il.Emit(OpCodes.Ldloc, rightLocal);
        il.Emit(OpCodes.Call, inputs.NumericCoercion.ToNumber);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Br, endLabel);
        // Object-vs-String: ToJsString(LEFT) and string-compare via op_Equality.
        il.MarkLabel(leftObjVsStringLabel);
        il.Emit(OpCodes.Ldloc, leftLocal);
        il.Emit(OpCodes.Call, inputs.StringCoercion.ToJsString);
        il.Emit(OpCodes.Ldloc, rightLocal);
        il.Emit(OpCodes.Castclass, _types.String);
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Br, endLabel);
        il.MarkLabel(notLeftCoercibleLabel);

        // Symmetric: RIGHT is Dict/$Object and LEFT is primitive.
        var notRightCoercibleLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, rightLocal);
        il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
        var rightIsDictLabel = il.DefineLabel();
        il.Emit(OpCodes.Brtrue, rightIsDictLabel);
        il.Emit(OpCodes.Ldloc, rightLocal);
        il.Emit(OpCodes.Isinst, inputs.ObjectStorage.Type);
        il.Emit(OpCodes.Brfalse, notRightCoercibleLabel);
        il.MarkLabel(rightIsDictLabel);
        // Left is String → ToJsString(RIGHT) and string-compare.
        il.Emit(OpCodes.Ldloc, leftLocal);
        il.Emit(OpCodes.Isinst, _types.String);
        var rightObjVsStringLabel = il.DefineLabel();
        il.Emit(OpCodes.Brtrue, rightObjVsStringLabel);
        // Left is double/bool → ToNumber both and Ceq.
        il.Emit(OpCodes.Ldloc, leftLocal);
        il.Emit(OpCodes.Isinst, _types.Double);
        var rightObjVsNumLabel = il.DefineLabel();
        il.Emit(OpCodes.Brtrue, rightObjVsNumLabel);
        il.Emit(OpCodes.Ldloc, leftLocal);
        il.Emit(OpCodes.Isinst, _types.Boolean);
        il.Emit(OpCodes.Brfalse, notRightCoercibleLabel);
        il.MarkLabel(rightObjVsNumLabel);
        il.Emit(OpCodes.Ldloc, leftLocal);
        il.Emit(OpCodes.Call, inputs.NumericCoercion.ToNumber);
        il.Emit(OpCodes.Ldloc, rightLocal);
        il.Emit(OpCodes.Call, inputs.NumericCoercion.ToNumber);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Br, endLabel);
        // String-vs-Object: ToJsString(RIGHT) and string-compare.
        il.MarkLabel(rightObjVsStringLabel);
        il.Emit(OpCodes.Ldloc, leftLocal);
        il.Emit(OpCodes.Castclass, _types.String);
        il.Emit(OpCodes.Ldloc, rightLocal);
        il.Emit(OpCodes.Call, inputs.StringCoercion.ToJsString);
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Br, endLabel);
        il.MarkLabel(notRightCoercibleLabel);

        // Primitive loose equality: Boolean first becomes Number, then mixed
        // Number/String operands use ToNumber. Two strings stay lexical, and
        // Symbol/BigInt must never be sent through numeric coercion here.
        void EmitBooleanAsNumber(LocalBuilder operand)
        {
            var notBoolean = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, operand);
            il.Emit(OpCodes.Isinst, _types.Boolean);
            il.Emit(OpCodes.Brfalse, notBoolean);
            il.Emit(OpCodes.Ldloc, operand);
            il.Emit(OpCodes.Call, inputs.NumericCoercion.ToNumber);
            il.Emit(OpCodes.Box, _types.Double);
            il.Emit(OpCodes.Stloc, operand);
            il.MarkLabel(notBoolean);
        }

        EmitBooleanAsNumber(leftLocal);
        EmitBooleanAsNumber(rightLocal);
        var leftNotNumber = il.DefineLabel();
        var numericComparison = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, leftLocal);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brfalse, leftNotNumber);
        il.Emit(OpCodes.Ldloc, rightLocal);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Brtrue, numericComparison);
        il.Emit(OpCodes.Br, objectEqualsLabel);
        il.MarkLabel(leftNotNumber);
        il.Emit(OpCodes.Ldloc, leftLocal);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Brfalse, objectEqualsLabel);
        il.Emit(OpCodes.Ldloc, rightLocal);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brfalse, objectEqualsLabel);
        il.MarkLabel(numericComparison);
        il.Emit(OpCodes.Ldloc, leftLocal);
        il.Emit(OpCodes.Call, inputs.NumericCoercion.ToNumber);
        il.Emit(OpCodes.Ldloc, rightLocal);
        il.Emit(OpCodes.Call, inputs.NumericCoercion.ToNumber);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Br, endLabel);

        // Primitive equality and object identity/equality share the existing
        // Object.Equals terminal path. Object/object branches arrive here with
        // the untouched original operands.
        il.MarkLabel(objectEqualsLabel);
        // CLR Double.Equals considers NaN equal to itself; JavaScript Number
        // equality does not. `ceq` has the required IEEE behavior.
        var notBothNumbers = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, leftLocal);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brfalse, notBothNumbers);
        il.Emit(OpCodes.Ldloc, rightLocal);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brfalse, notBothNumbers);
        il.Emit(OpCodes.Ldloc, leftLocal);
        il.Emit(OpCodes.Unbox_Any, _types.Double);
        il.Emit(OpCodes.Ldloc, rightLocal);
        il.Emit(OpCodes.Unbox_Any, _types.Double);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Br, endLabel);
        il.MarkLabel(notBothNumbers);
        il.Emit(OpCodes.Ldloc, leftLocal);
        il.Emit(OpCodes.Ldloc, rightLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Object, "Equals", _types.Object, _types.Object));
        il.Emit(OpCodes.Br, endLabel);

        il.MarkLabel(endLabel);
        il.Emit(OpCodes.Ret);
        operators.MarkEqualityBodyEmitted();
    }

    private void EmitStrictEquals(TypeBuilder typeBuilder, EmittedOperatorRuntime operators, Type undefinedType)
    {
        // ECMA-262 IsStrictlyEqual semantics: null/undefined are distinct values
        // (unlike loose ==). Used by Array.prototype.indexOf/lastIndexOf/includes,
        // which all forbid null/undefined unification per spec.
        var method = typeBuilder.DefineMethod(
            "StrictEquals",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Boolean,
            [_types.Object, _types.Object]
        );
        operators.StrictEquals = method;

        var il = method.GetILGenerator();
        var trueLabel = il.DefineLabel();
        var falseLabel = il.DefineLabel();
        var endLabel = il.DefineLabel();

        var leftIsNull = il.DefineLabel();
        var leftNotUndef = il.DefineLabel();

        // If left is CLR null → match iff right is CLR null.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, leftIsNull);

        // If left is $Undefined → match iff right is $Undefined.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, undefinedType);
        il.Emit(OpCodes.Brfalse, leftNotUndef);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, undefinedType);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Cgt_Un);
        il.Emit(OpCodes.Br, endLabel);

        il.MarkLabel(leftNotUndef);
        // Left is non-null, non-undefined. If right is null or undefined → false.
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Brfalse, falseLabel);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, undefinedType);
        il.Emit(OpCodes.Brtrue, falseLabel);

        // ECMA-262 IsStrictlyEqual: NaN !== NaN. Object.Equals(NaN, NaN) is true
        // in .NET (Double.Equals special-cases NaN as equal to itself), so test
        // upfront via double.IsNaN. Pre-fix `[NaN].indexOf(NaN)` returned 0
        // instead of -1.
        var notDoubleSEqLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brfalse, notDoubleSEqLabel);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brfalse, notDoubleSEqLabel);
        // Both are double — if either is NaN, return false.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Unbox_Any, _types.Double);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Double, "IsNaN", [_types.Double])!);
        il.Emit(OpCodes.Brtrue, falseLabel);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Unbox_Any, _types.Double);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Double, "IsNaN", [_types.Double])!);
        il.Emit(OpCodes.Brtrue, falseLabel);
        il.MarkLabel(notDoubleSEqLabel);

        // Both are concrete values — defer to Object.Equals (handles double,
        // string, reference equality for objects).
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Object, "Equals", _types.Object, _types.Object));
        il.Emit(OpCodes.Br, endLabel);

        il.MarkLabel(leftIsNull);
        // Left is CLR null. Match iff right is also CLR null (NOT $Undefined).
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Br, endLabel);

        il.MarkLabel(trueLabel);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Br, endLabel);

        il.MarkLabel(falseLabel);
        il.Emit(OpCodes.Ldc_I4_0);

        il.MarkLabel(endLabel);
        il.Emit(OpCodes.Ret);
    }
}
