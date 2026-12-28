using System.Reflection;
using System.Reflection.Emit;
using System.Text;

namespace SharpTS.Compilation;

// Split out of RuntimeEmitter.CoreUtilities.cs (#1141). Emits the runtime
// coercion helpers: JS ToString/stringify, ToNumber/ToInt32, and IsTruthy.
public partial class RuntimeEmitter
{
    private readonly record struct AbstractNumberInputs(
        Type UndefinedType,
        Type SymbolType,
        EmittedArrayStorageRuntime ArrayStorage,
        FieldInfo SymbolToPrimitive,
        MethodInfo ReflectGet,
        MethodInfo InvokeMethodValue,
        MethodInfo TypeOf,
        MethodInfo CreateException,
        ConstructorInfo TypeErrorCtor);

    // Immutable inputs for language ToString while peer families retain their own declarations.
    // Constructed for this body only; never retained as emitter state.
    private readonly record struct StringCoercionInputs(
        Type UndefinedType,
        Type SymbolType,
        FieldInfo GlobalThisSingleton,
        MethodInfo GlobalThisGetProperty,
        MethodInfo TypeOf,
        MethodInfo InvokeMethodValue,
        Type ArgumentsType,
        MethodInfo GetProperty,
        Type ObjectType,
        Type FunctionType,
        Type BoundFunctionType,
        MethodInfo HasOwnProperty,
        Type HasFieldsType,
        MethodInfo GetSymbolDictionary,
        FieldInfo SymbolToPrimitive,
        MethodInfo ReflectGet,
        Type DescriptorType,
        MethodInfo DescriptorGetter,
        MethodInfo DescriptorSetter,
        MethodInfo DescriptorValue,
        MethodInfo HasPrototypeEntry,
        MethodInfo GetPrototype,
        MethodInfo CreateException,
        ConstructorInfo TypeErrorCtor,
        EmittedVmRuntime? Vm = null);

    private void EmitStringify(TypeBuilder typeBuilder, EmittedStringCoercionRuntime coercion,
        EmittedConsoleRuntime console, MethodBuilder? inspectPromise,
        EmittedArrayStorageRuntime arrays,
        Type undefinedType,
        MethodInfo formatNumber,
        Type functionType,
        MethodInfo functionInvokeWithThis)
    {
        // Signature was forward-declared by DefineRuntimeClassPhase1 so
        // helper types that emit before $Runtime (notably $RegExp's
        // Symbol.* protocol methods) can call us. Just emit the body on
        // the existing MethodBuilder.
        var method = coercion.Stringify;
        if (inspectPromise == null)
        {
            console.Display = method;
        }
        else
        {
            // Keep inspection out of guest coercion. Carry the display
            // flag through array and object recursion without ambient state.
            method = typeBuilder.DefineMethod("StringifyCore", MethodAttributes.Private | MethodAttributes.Static,
                _types.String, [_types.Object, _types.Boolean]);
            console.Display = typeBuilder.DefineMethod("ConsoleDisplay", MethodAttributes.Public | MethodAttributes.Static,
                _types.String, [_types.Object]);
            Forward(coercion.Stringify, OpCodes.Ldc_I4_0);
            Forward(console.Display, OpCodes.Ldc_I4_1);

            void Forward(MethodBuilder entry, OpCode flag)
            {
                var body = entry.GetILGenerator();
                body.Emit(OpCodes.Ldarg_0);
                body.Emit(flag);
                body.Emit(OpCodes.Call, method);
                body.Emit(OpCodes.Ret);
            }
        }

        var il = method.GetILGenerator();
        var nullLabel = il.DefineLabel();
        var undefinedLabel = il.DefineLabel();
        var boolLabel = il.DefineLabel();
        var doubleLabel = il.DefineLabel();
        var listLabel = il.DefineLabel();
        var endLabel = il.DefineLabel();

        // if (value == null) return "null"
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, nullLabel);

        // if (value is SharpTSUndefined) return "undefined"
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, undefinedType);
        il.Emit(OpCodes.Brtrue, undefinedLabel);

        // if (value is bool b) return b ? "true" : "false"
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Boolean);
        il.Emit(OpCodes.Brtrue, boolLabel);

        // if (value is double d) return d.ToString()
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brtrue, doubleLabel);

        if (inspectPromise != null)
        {
            var ordinary = il.DefineLabel();
            var inspect = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, _types.String);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Brfalse, inspect);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(inspect);
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Brfalse, ordinary);
            EmitTryInspectPromise(il, inspectPromise, OpCodes.Ldc_I4_0);
            il.MarkLabel(ordinary);
        }

        // if (value is List<object?>) return array string
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.ListOfObject);
        il.Emit(OpCodes.Brtrue, listLabel);

        // if (value is BigInteger) return value.ToString() + "n"
        var bigintLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.BigInteger);
        il.Emit(OpCodes.Brtrue, bigintLabel);

        // if (value is Dictionary<string, object?>) return "{ key: value, ... }"
        var dictLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
        il.Emit(OpCodes.Brtrue, dictLabel);

        // Default: return value.ToString() ?? "null"
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.Object, "ToString"));
        il.Emit(OpCodes.Dup);
        var notNullLabel = il.DefineLabel();
        il.Emit(OpCodes.Brtrue, notNullLabel);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldstr, "null");
        il.MarkLabel(notNullLabel);
        il.Emit(OpCodes.Br, endLabel);

        // null case
        il.MarkLabel(nullLabel);
        il.Emit(OpCodes.Ldstr, "null");
        il.Emit(OpCodes.Br, endLabel);

        // undefined case
        il.MarkLabel(undefinedLabel);
        il.Emit(OpCodes.Ldstr, "undefined");
        il.Emit(OpCodes.Br, endLabel);

        // bool case
        il.MarkLabel(boolLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Unbox_Any, _types.Boolean);
        var trueLabel = il.DefineLabel();
        il.Emit(OpCodes.Brtrue, trueLabel);
        il.Emit(OpCodes.Ldstr, "false");
        il.Emit(OpCodes.Br, endLabel);
        il.MarkLabel(trueLabel);
        il.Emit(OpCodes.Ldstr, "true");
        il.Emit(OpCodes.Br, endLabel);

        // double case - delegate to $Runtime.FormatNumber (ECMA-262 7.1.12.1
        // Number::toString: shortest round-trip + JS thresholds). Mirrors the
        // interpreter's RuntimeTypes.FormatNumber so the two modes agree.
        il.MarkLabel(doubleLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Unbox_Any, _types.Double);
        il.Emit(OpCodes.Call, formatNumber);
        il.Emit(OpCodes.Br, endLabel);

        // BigInteger case - format as value.ToString() + "n"
        il.MarkLabel(bigintLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Unbox_Any, _types.BigInteger);
        var bigintLocal = il.DeclareLocal(_types.BigInteger);
        il.Emit(OpCodes.Stloc, bigintLocal);
        il.Emit(OpCodes.Ldloca, bigintLocal);
        il.Emit(OpCodes.Call, _types.GetMethodNoParams(_types.BigInteger, "ToString"));
        il.Emit(OpCodes.Ldstr, "n");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "Concat", _types.String, _types.String));
        il.Emit(OpCodes.Br, endLabel);

        // List case - format as "[elem1, elem2, ...]"
        il.MarkLabel(listLabel);
        // Only the list path reads the boxed storage of a numeric $Array.
        EmitDeoptArgIfNumericArrayStorage(il, arrays, 0);

        // Use StringBuilder to build the result
        var sbLocal = il.DeclareLocal(_types.StringBuilder);
        il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.StringBuilder, _types.EmptyTypes));
        il.Emit(OpCodes.Stloc, sbLocal);

        // Append "["
        il.Emit(OpCodes.Ldloc, sbLocal);
        il.Emit(OpCodes.Ldstr, "[");
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.StringBuilder, "Append", _types.String));
        il.Emit(OpCodes.Pop);

        // Loop through list elements
        var listLocal = il.DeclareLocal(_types.ListOfObject);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.ListOfObject);
        il.Emit(OpCodes.Stloc, listLocal);

        var indexLocal = il.DeclareLocal(_types.Int32);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, indexLocal);

        var loopStart = il.DefineLabel();
        var loopEnd = il.DefineLabel();

        il.MarkLabel(loopStart);
        // if (index >= list.Count) break
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldloc, listLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.ListOfObject, "Count").GetGetMethod()!);
        il.Emit(OpCodes.Bge, loopEnd);

        // if (index > 0) append ", "
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        var skipComma = il.DefineLabel();
        il.Emit(OpCodes.Ble, skipComma);
        il.Emit(OpCodes.Ldloc, sbLocal);
        il.Emit(OpCodes.Ldstr, ", ");
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.StringBuilder, "Append", _types.String));
        il.Emit(OpCodes.Pop);
        il.MarkLabel(skipComma);

        // Append Stringify(list[index])
        il.Emit(OpCodes.Ldloc, sbLocal);
        il.Emit(OpCodes.Ldloc, listLocal);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.ListOfObject, "Item").GetGetMethod()!);
        if (inspectPromise != null) il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, method); // Recursive call to Stringify
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.StringBuilder, "Append", _types.String));
        il.Emit(OpCodes.Pop);

        // index++
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, indexLocal);
        il.Emit(OpCodes.Br, loopStart);

        il.MarkLabel(loopEnd);

        // Append "]" and return
        il.Emit(OpCodes.Ldloc, sbLocal);
        il.Emit(OpCodes.Ldstr, "]");
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.StringBuilder, "Append", _types.String));
        il.Emit(OpCodes.Pop);

        il.Emit(OpCodes.Ldloc, sbLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.StringBuilder, "ToString"));
        il.Emit(OpCodes.Br, endLabel);

        // Dictionary case - format as "{ key1: value1, key2: value2, ... }"
        il.MarkLabel(dictLabel);

        // ECMA-262 §7.1.17 ToString of an object goes through ToPrimitive,
        // which (hint "string") tries the object's own toString method first.
        // If the user installed a callable `toString` on the dictionary
        // (`{toString: () => 'foo'}`), invoke it and return the result.
        // This is the path test262's coerce-string.js exercises.
        var dictHasUserToString = il.DeclareLocal(_types.Object);
        var skipUserToStringLabel = il.DefineLabel();
        var castDictLocal = il.DeclareLocal(_types.DictionaryStringObject);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.DictionaryStringObject);
        il.Emit(OpCodes.Stloc, castDictLocal);

        // Try TryGetValue(d, "toString", out userToString).
        var tryGetValueResult = il.DeclareLocal(_types.Boolean);
        il.Emit(OpCodes.Ldloc, castDictLocal);
        il.Emit(OpCodes.Ldstr, "toString");
        il.Emit(OpCodes.Ldloca, dictHasUserToString);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "TryGetValue", _types.String, _types.Object.MakeByRefType()));
        il.Emit(OpCodes.Brfalse, skipUserToStringLabel);

        // If the value is a $TSFunction, invoke it with the dict as `this`
        // and (if it returns a string-coercible value) return the result.
        il.Emit(OpCodes.Ldloc, dictHasUserToString);
        il.Emit(OpCodes.Isinst, functionType);
        il.Emit(OpCodes.Brfalse, skipUserToStringLabel);

        // result = userToString.InvokeWithThis(dict, []);
        var userToStringResult = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldloc, dictHasUserToString);
        il.Emit(OpCodes.Castclass, functionType);
        il.Emit(OpCodes.Ldloc, castDictLocal);
        il.Emit(OpCodes.Call, EmitGenerics.MakeGenericMethod(_types.GetMethod(typeof(Array), "Empty"), _types.Object));
        il.Emit(OpCodes.Callvirt, functionInvokeWithThis);
        il.Emit(OpCodes.Stloc, userToStringResult);

        // Recursively Stringify the result so non-string returns coerce
        // properly (e.g. number → "42"). The result is normally a string
        // already, so this is a fast path through Stringify's string branch.
        il.Emit(OpCodes.Ldloc, userToStringResult);
        il.Emit(OpCodes.Call, coercion.Stringify);
        il.Emit(OpCodes.Br, endLabel);

        il.MarkLabel(skipUserToStringLabel);

        // Use StringBuilder to build the result
        var dictSbLocal = il.DeclareLocal(_types.StringBuilder);
        il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.StringBuilder, _types.EmptyTypes));
        il.Emit(OpCodes.Stloc, dictSbLocal);

        // Append "{ "
        il.Emit(OpCodes.Ldloc, dictSbLocal);
        il.Emit(OpCodes.Ldstr, "{ ");
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.StringBuilder, "Append", _types.String));
        il.Emit(OpCodes.Pop);

        // Get the dictionary
        var dictLocal = il.DeclareLocal(_types.DictionaryStringObject);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.DictionaryStringObject);
        il.Emit(OpCodes.Stloc, dictLocal);

        // Get enumerator
        var enumeratorLocal = il.DeclareLocal(_types.DictionaryStringObjectEnumerator);
        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.DictionaryStringObject, "GetEnumerator"));
        il.Emit(OpCodes.Stloc, enumeratorLocal);

        // Track if first element
        var isFirstLocal = il.DeclareLocal(_types.Boolean);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stloc, isFirstLocal);

        var dictLoopStart = il.DefineLabel();
        var dictLoopEnd = il.DefineLabel();

        il.MarkLabel(dictLoopStart);

        // if (!enumerator.MoveNext()) break
        il.Emit(OpCodes.Ldloca, enumeratorLocal);
        il.Emit(OpCodes.Call, _types.GetMethodNoParams(_types.DictionaryStringObjectEnumerator, "MoveNext"));
        il.Emit(OpCodes.Brfalse, dictLoopEnd);

        // if (!isFirst) append ", "
        var dictSkipComma = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, isFirstLocal);
        il.Emit(OpCodes.Brtrue, dictSkipComma);
        il.Emit(OpCodes.Ldloc, dictSbLocal);
        il.Emit(OpCodes.Ldstr, ", ");
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.StringBuilder, "Append", _types.String));
        il.Emit(OpCodes.Pop);
        il.MarkLabel(dictSkipComma);

        // isFirst = false
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, isFirstLocal);

        // Get current KeyValuePair
        var kvpLocal = il.DeclareLocal(_types.KeyValuePairStringObject);
        il.Emit(OpCodes.Ldloca, enumeratorLocal);
        il.Emit(OpCodes.Call, _types.GetProperty(_types.DictionaryStringObjectEnumerator, "Current").GetGetMethod()!);
        il.Emit(OpCodes.Stloc, kvpLocal);

        // Append key
        il.Emit(OpCodes.Ldloc, dictSbLocal);
        il.Emit(OpCodes.Ldloca, kvpLocal);
        il.Emit(OpCodes.Call, _types.GetProperty(_types.KeyValuePairStringObject, "Key").GetGetMethod()!);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.StringBuilder, "Append", _types.String));
        il.Emit(OpCodes.Pop);

        // Append ": "
        il.Emit(OpCodes.Ldloc, dictSbLocal);
        il.Emit(OpCodes.Ldstr, ": ");
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.StringBuilder, "Append", _types.String));
        il.Emit(OpCodes.Pop);

        // Append Stringify(value) - recursive call to emitted method
        il.Emit(OpCodes.Ldloc, dictSbLocal);
        il.Emit(OpCodes.Ldloca, kvpLocal);
        il.Emit(OpCodes.Call, _types.GetProperty(_types.KeyValuePairStringObject, "Value").GetGetMethod()!);
        if (inspectPromise != null) il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, method); // Recursive call to this Stringify method
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.StringBuilder, "Append", _types.String));
        il.Emit(OpCodes.Pop);

        il.Emit(OpCodes.Br, dictLoopStart);

        il.MarkLabel(dictLoopEnd);

        // Append " }" and return
        il.Emit(OpCodes.Ldloc, dictSbLocal);
        il.Emit(OpCodes.Ldstr, " }");
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.StringBuilder, "Append", _types.String));
        il.Emit(OpCodes.Pop);

        il.Emit(OpCodes.Ldloc, dictSbLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.StringBuilder, "ToString"));
        il.Emit(OpCodes.Br, endLabel);

        il.MarkLabel(endLabel);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits: <c>public static string StringRaw(object template, object[] substitutions)</c>.
    /// Implements <c>String.raw</c> per ECMA-262 22.1.2.4. Accepts:
    /// <list type="bullet">
    /// <item><c>string[]</c> — the legacy tagged-template-literal calling convention
    /// (used by <see cref="EmitStringRawTaggedTemplate"/>); used directly as the rawStrings array.</item>
    /// <item>any object with a <c>raw</c> property — the spec form
    /// (<c>String.raw({raw: [...]}, ...subs)</c>); reads <c>raw</c> via GetProperty,
    /// reads its <c>length</c>, iterates indexed members.</item>
    /// </list>
    /// </summary>
    private void EmitStringRaw(TypeBuilder typeBuilder, EmittedTemplateRuntime templates,
        Type undefinedType,
        MethodInfo getProperty,
        MethodInfo toNumber,
        MethodInfo toJsString,
        MethodInfo createException,
        ConstructorInfo typeErrorCtor)
    {
        // Second param is `List<object> substitutions` (not object[]) so
        // $TSFunction.AdjustArgs's rest-param recognition kicks in for direct
        // `String.raw(template, ...subs)` calls — otherwise only the first
        // substitution would land in the param.
        var method = typeBuilder.DefineMethod(
            "StringRaw",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.String,
            [_types.Object, _types.ListOfObject]
        );
        templates.Raw = method;

        var il = method.GetILGenerator();

        // We unify both shapes by extracting `length` and an indexed-access
        // closure into locals. For string[]: length = arr.Length, get(i) = arr[i].
        // For object: length = ToLength(template.length OR template.raw.length),
        // get(i) = ToString(template.raw[i]).
        var lengthLocal = il.DeclareLocal(_types.Int32);
        var rawListLocal = il.DeclareLocal(_types.Object); // either string[] or List<object> from raw
        var isStringArrayLocal = il.DeclareLocal(_types.Boolean);

        // Detect string[] (legacy tagged-template path).
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.StringArray);
        var notStringArrayLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, notStringArrayLabel);
        // string[] path: length = ((string[])arg0).Length, rawList = arg0
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.StringArray);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Stloc, lengthLocal);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Stloc, rawListLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stloc, isStringArrayLocal);
        var afterDispatchLabel = il.DefineLabel();
        il.Emit(OpCodes.Br, afterDispatchLabel);

        il.MarkLabel(notStringArrayLabel);
        // Object path (spec form): raw = template.raw; length = ToLength(raw.length).
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, isStringArrayLocal);

        // ECMA-262 22.1.2.4 step 2: ? RequireObjectCoercible(template). null/
        // undefined throws TypeError. Catches String.raw(undefined) / .call(null).
        il.Emit(OpCodes.Ldarg_0);
        var notNullishLabel = il.DefineLabel();
        il.Emit(OpCodes.Brtrue, notNullishLabel);
        var throwTypeErrorLabel = il.DefineLabel();
        il.MarkLabel(throwTypeErrorLabel);
        GuestErrorEmitter.ThrowError(il, createException, typeErrorCtor, "Cannot convert undefined or null to object");
        il.MarkLabel(notNullishLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, undefinedType);
        il.Emit(OpCodes.Brtrue, throwTypeErrorLabel);

        // raw = template.raw  via $Runtime.GetProperty
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "raw");
        il.Emit(OpCodes.Call, getProperty);
        il.Emit(OpCodes.Stloc, rawListLocal);

        // ECMA-262 22.1.2.4 step 4: ? ToObject(raw). If raw is null/undefined,
        // throw TypeError per spec. Required for `String.raw({raw: undefined})`
        // and `String.raw({})` (raw absent → undefined).
        il.Emit(OpCodes.Ldloc, rawListLocal);
        il.Emit(OpCodes.Brfalse, throwTypeErrorLabel);
        il.Emit(OpCodes.Ldloc, rawListLocal);
        il.Emit(OpCodes.Isinst, undefinedType);
        il.Emit(OpCodes.Brtrue, throwTypeErrorLabel);

        // ToLength(raw.length): use $Runtime.GetProperty(raw, "length") then
        // $Runtime.ToNumber → clamp to non-negative int.
        il.Emit(OpCodes.Ldloc, rawListLocal);
        il.Emit(OpCodes.Ldstr, "length");
        il.Emit(OpCodes.Call, getProperty);
        il.Emit(OpCodes.Call, toNumber);
        var lenDouble = il.DeclareLocal(_types.Double);
        il.Emit(OpCodes.Stloc, lenDouble);
        // NaN / negative / -Infinity → 0
        il.Emit(OpCodes.Ldloc, lenDouble);
        il.Emit(OpCodes.Ldloc, lenDouble);
        var notNaNLabel = il.DefineLabel();
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Brtrue, notNaNLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, lengthLocal);
        il.Emit(OpCodes.Br, afterDispatchLabel);
        il.MarkLabel(notNaNLabel);
        il.Emit(OpCodes.Ldloc, lenDouble);
        il.Emit(OpCodes.Ldc_R8, 0.0);
        var positiveLenLabel = il.DefineLabel();
        il.Emit(OpCodes.Bgt, positiveLenLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, lengthLocal);
        il.Emit(OpCodes.Br, afterDispatchLabel);
        il.MarkLabel(positiveLenLabel);
        // length = (int)Math.Min(d, 1<<24) — guard against runaway alloc.
        il.Emit(OpCodes.Ldloc, lenDouble);
        il.Emit(OpCodes.Ldc_R8, (double)(1 << 24));
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Math, "Min", [_types.Double, _types.Double])!);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Stloc, lengthLocal);

        il.MarkLabel(afterDispatchLabel);

        // ECMA-262 22.1.2.4 step 7: If literalSegments ≤ 0, return the empty string.
        il.Emit(OpCodes.Ldloc, lengthLocal);
        var hasSegmentsLabel = il.DefineLabel();
        il.Emit(OpCodes.Brtrue, hasSegmentsLabel);
        il.Emit(OpCodes.Ldstr, "");
        il.Emit(OpCodes.Ret);
        il.MarkLabel(hasSegmentsLabel);

        // var sb = new StringBuilder();
        var sbLocal = il.DeclareLocal(_types.StringBuilder);
        il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.StringBuilder, Type.EmptyTypes));
        il.Emit(OpCodes.Stloc, sbLocal);

        // for (int i = 0; i < length; i++) { ... }
        var iLocal = il.DeclareLocal(_types.Int32);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, iLocal);
        var loopStart = il.DefineLabel();
        var loopCondition = il.DefineLabel();
        il.Emit(OpCodes.Br, loopCondition);

        il.MarkLabel(loopStart);

        // segment = isStringArray ? rawList[i] : ToJsString(GetProperty(rawList, i.ToString()))
        var segmentLocal = il.DeclareLocal(_types.String);
        il.Emit(OpCodes.Ldloc, isStringArrayLocal);
        var segmentObjPathLabel = il.DefineLabel();
        var segmentDoneLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, segmentObjPathLabel);
        // string[] path
        il.Emit(OpCodes.Ldloc, rawListLocal);
        il.Emit(OpCodes.Castclass, _types.StringArray);
        il.Emit(OpCodes.Ldloc, iLocal);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Stloc, segmentLocal);
        il.Emit(OpCodes.Br, segmentDoneLabel);
        il.MarkLabel(segmentObjPathLabel);
        // object path: ToJsString(GetProperty(raw, i.ToString()))
        il.Emit(OpCodes.Ldloc, rawListLocal);
        il.Emit(OpCodes.Ldloca, iLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Int32, "ToString", Type.EmptyTypes)!);
        il.Emit(OpCodes.Call, getProperty);
        il.Emit(OpCodes.Call, toJsString);
        il.Emit(OpCodes.Stloc, segmentLocal);
        il.MarkLabel(segmentDoneLabel);

        // sb.Append(segment)
        il.Emit(OpCodes.Ldloc, sbLocal);
        il.Emit(OpCodes.Ldloc, segmentLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.StringBuilder, "Append", _types.String));
        il.Emit(OpCodes.Pop);

        // if (i + 1 < length) append substitution
        var skipSubLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, iLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldloc, lengthLocal);
        il.Emit(OpCodes.Bge, skipSubLabel);
        // if i < substitutions.Count, append ToJsString(substitutions[i])
        il.Emit(OpCodes.Ldloc, iLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.ListOfObject, "Count").GetGetMethod()!);
        il.Emit(OpCodes.Bge, skipSubLabel);
        var subStrLocal = il.DeclareLocal(_types.String);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, iLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.ListOfObject, "Item").GetGetMethod()!);
        il.Emit(OpCodes.Call, toJsString);
        il.Emit(OpCodes.Stloc, subStrLocal);
        il.Emit(OpCodes.Ldloc, sbLocal);
        il.Emit(OpCodes.Ldloc, subStrLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.StringBuilder, "Append", _types.String));
        il.Emit(OpCodes.Pop);
        il.MarkLabel(skipSubLabel);

        // i++
        il.Emit(OpCodes.Ldloc, iLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, iLocal);

        il.MarkLabel(loopCondition);
        il.Emit(OpCodes.Ldloc, iLocal);
        il.Emit(OpCodes.Ldloc, lengthLocal);
        il.Emit(OpCodes.Blt, loopStart);

        il.Emit(OpCodes.Ldloc, sbLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.StringBuilder, "ToString"));
        il.Emit(OpCodes.Ret);
    }

    // Emits an early-return guard for the language-level ToString coercion paths
    // (String(), template-literal interpolation, `+` concat): a bigint coerces to
    // its bare decimal form ("42"), NOT the "42n" debug form that console.log /
    // util.inspect (Stringify) uses. Mirrors the interpreter's Interpreter.Stringify
    // / SharpTSStringNamespace bigint handling so the two modes agree.
    private void EmitBigIntToStringReturn(ILGenerator il)
    {
        var notBigInt = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.BigInteger);
        il.Emit(OpCodes.Brfalse, notBigInt);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Unbox_Any, _types.BigInteger);
        var loc = il.DeclareLocal(_types.BigInteger);
        il.Emit(OpCodes.Stloc, loc);
        il.Emit(OpCodes.Ldloca, loc);
        il.Emit(OpCodes.Call, _types.GetMethodNoParams(_types.BigInteger, "ToString"));
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notBigInt);
    }

    // StringFromValue — ECMA-262 §22.1.1.1 String(value) constructor called as a
    // function. Identical to ToJsString except that Symbol arguments return
    // SymbolDescriptiveString instead of throwing: the String() call form is the
    // single coercion site the spec exempts from ToString's Symbol TypeError.
    private void EmitStringFromValue(EmittedStringCoercionRuntime coercion, Type symbolType)
    {
        var il = coercion.FromValue.GetILGenerator();

        // if (value is $TSSymbol) return value.ToString();  // "Symbol(desc)"
        var notSymbolLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, symbolType);
        il.Emit(OpCodes.Brfalse, notSymbolLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.Object, "ToString"));
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notSymbolLabel);

        // return ToJsString(value);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, coercion.ToJsString);
        il.Emit(OpCodes.Ret);
    }

    // StringifyCoerce — Stringify behind the ECMA-262 §7.1.17 Symbol guard.
    // Implicit ToString coercion sites (template-literal interpolation, string
    // +/+= concatenation) must throw TypeError for Symbol operands; everything
    // else keeps Stringify's display semantics. Signature forward-declared by
    // DefineRuntimeClassPhase1 because $Runtime.Add's string-concat arm is
    // emitted before this body is filled.
    private void EmitStringifyCoerce(EmittedStringCoercionRuntime coercion,
        Type symbolType,
        Type objectType,
        Type hasFieldsType,
        MethodInfo createException,
        ConstructorInfo typeErrorCtor,
        Type? promiseType)
    {
        var il = coercion.StringifyCoerce.GetILGenerator();

        var scalar = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Brfalse, scalar);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(scalar);
        il.Emit(OpCodes.Pop);

        // if (value is $TSSymbol) throw TypeError
        var notSymbolLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, symbolType);
        il.Emit(OpCodes.Brfalse, notSymbolLabel);
        GuestErrorEmitter.ThrowError(il, createException, typeErrorCtor, "Cannot convert a Symbol value to a string");
        il.MarkLabel(notSymbolLabel);

        // A bigint coerces to its bare decimal form ("42"), not Stringify's "42n".
        EmitBigIntToStringReturn(il);

        // An object-like value ($Object / Dictionary / List / user class instance)
        // coerces via ToJsString — the spec ToString → OrdinaryToPrimitive(string)
        // protocol, which honors an own toString override and unwraps a boxed
        // wrapper to its primitive (#574). Plain Stringify returns "[object Object]"
        // for a wrapper and the bare "<Class> instance" CLR form for a user class
        // instance, both wrong for template literals / string concat. A user class
        // instance is identified by the $IHasFields marker — $Error/Map/Set/
        // $TSFunction don't implement it, so they keep Stringify's path (#931).
        // Primitive values stay on the cheap Stringify path.
        var objectLikeLabel = il.DefineLabel();
        if (promiseType != null)
            EmitBranchIfPromiseOperand(il, promiseType, objectLikeLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, objectType);
        il.Emit(OpCodes.Brtrue, objectLikeLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
        il.Emit(OpCodes.Brtrue, objectLikeLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.ListOfObject);
        il.Emit(OpCodes.Brtrue, objectLikeLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, hasFieldsType);
        il.Emit(OpCodes.Brtrue, objectLikeLabel);

        // return Stringify(value);  (primitives)
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, coercion.Stringify);
        il.Emit(OpCodes.Ret);

        // return ToJsString(value);  (object-like)
        il.MarkLabel(objectLikeLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, coercion.ToJsString);
        il.Emit(OpCodes.Ret);
    }

    // ToJsString — ECMA-262 ToString protocol. For Dictionary/$Object receivers
    // with a user-defined "toString" function, invoke it and use the result.
    // Falls back to Stringify for primitives. Used by String.prototype methods
    // that take an object argument (search/indexOf/etc.).
    private void EmitToJsString(TypeBuilder typeBuilder, EmittedStringCoercionRuntime coercion,
        EmittedArrayStorageRuntime arrays,
        EmittedArrayOperationsRuntime arrayOperations,
        StringCoercionInputs peers,
        Type? regExpType, EmittedPromiseRuntime? promises)
    {
        // Signature forward-declared by DefineRuntimeClassPhase1 so $RegExp's
        // Symbol.* helpers (which emit before $Runtime's body) can bind to
        // it. Just fill the body on the existing MethodBuilder.
        var method = (MethodBuilder)coercion.ToJsString;
        var il = method.GetILGenerator();
        var fallbackLabel = il.DefineLabel();
        EmitPlainPromiseString(il, promises);

        // number[] unboxing: the `is List<object>` array branch below joins the base
        // list directly, so a numeric-mode $Array (empty base list) must materialize first.
        EmitDeoptArgIfNumericArrayStorage(il, arrays, 0);

        // null / undefined → handled by Stringify ("null" / "undefined")
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, fallbackLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, peers.UndefinedType);
        il.Emit(OpCodes.Brtrue, fallbackLabel);

        // ECMA-262 7.1.17 ToString — Symbol primitives throw TypeError.
        var notSymbolLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, peers.SymbolType);
        il.Emit(OpCodes.Brfalse, notSymbolLabel);
        GuestErrorEmitter.ThrowError(il, peers.CreateException, peers.TypeErrorCtor, "Cannot convert a Symbol value to a string");
        il.MarkLabel(notSymbolLabel);

        if (peers.Vm is { } vm)
        {
            var actualVmValue = il.DefineLabel();
            var nativeValue = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, vm.IsErrorValue);
            il.Emit(OpCodes.Brtrue, actualVmValue);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, vm.IsRelatedValue);
            il.Emit(OpCodes.Brtrue, actualVmValue);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, vm.IsMappedValue);
            il.Emit(OpCodes.Brfalse, nativeValue);
            il.MarkLabel(actualVmValue);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, vm.ToStringValue);
            il.Emit(OpCodes.Castclass, _types.String);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(nativeValue);
        }

        // A bigint coerces to its bare decimal form ("42"), not Stringify's "42n".
        EmitBigIntToStringReturn(il);

        // Already a string → return as-is (avoid CLR ToString round-trip).
        var alreadyStringLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Brtrue, alreadyStringLabel);

        // Classic-script top-level `this` is the global object. Its `var`
        // bindings are mirrored into GlobalThisProperties, so ToString must
        // observe a live global `toString` override just like an ordinary
        // object's own method. If no callable override exists, retain the
        // legacy fallback below.
        var notGlobalThisLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldsfld, peers.GlobalThisSingleton);
        il.Emit(OpCodes.Bne_Un, notGlobalThisLabel);
        var globalToStringLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldstr, "toString");
        il.Emit(OpCodes.Call, peers.GlobalThisGetProperty);
        il.Emit(OpCodes.Stloc, globalToStringLocal);
        il.Emit(OpCodes.Ldloc, globalToStringLocal);
        il.Emit(OpCodes.Call, peers.TypeOf);
        il.Emit(OpCodes.Ldstr, "function");
        il.Emit(OpCodes.Call, _types.GetMethod(
            _types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, fallbackLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, globalToStringLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Call, peers.InvokeMethodValue);
        il.Emit(OpCodes.Call, coercion.ToJsString);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notGlobalThisLabel);

        // ECMA-262 22.3.7 Arguments.prototype.toString inherits from
        // Object.prototype.toString → "[object Arguments]". Without this
        // check, $Arguments (which extends List<object>) hits the List
        // branch and gets comma-joined. Real-world code rarely relies on
        // this brand string, but Test262's `String.prototype.trim.call(arguments)`
        // test asserts on it.
        var notArgumentsBrandLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, peers.ArgumentsType);
        il.Emit(OpCodes.Brfalse, notArgumentsBrandLabel);
        il.Emit(OpCodes.Ldstr, "[object Arguments]");
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notArgumentsBrandLabel);

        // List<object> → ECMA-262 Array.prototype.toString returns join(","),
        // not Stringify's debug-style "[a, b]". Build the comma-joined form
        // inline so `String([1,2,3]) === "1,2,3"`. Recursively Stringify each
        // element (matches join's per-element ToString conversion).
        var notListLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.ListOfObject);
        il.Emit(OpCodes.Brfalse, notListLabel);

        // Array.prototype.toString is writable. Resolve and invoke the live
        // prototype slot before the intrinsic join fallback below so String
        // coercion observes overrides (for example assigning
        // Object.prototype.toString or a user function to that slot).
        il.Emit(OpCodes.Ldsfld, arrayOperations.PrototypeField);
        il.Emit(OpCodes.Ldstr, "toString");
        il.Emit(OpCodes.Call, peers.GetProperty);
        var arrayToStringMethodLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Stloc, arrayToStringMethodLocal);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, arrayToStringMethodLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Call, peers.InvokeMethodValue);
        il.Emit(OpCodes.Call, coercion.ToJsString);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(notListLabel);

        // KeyValuePair<object, object> → treat as a 2-element [key, value] tuple for
        // string coercion (ECMA-262 Array.prototype.toString ≡ join(",")). Map-spread
        // tuples land here in compiled mode because IterateToList falls through to the
        // IEnumerable path, yielding boxed KVP structs instead of List<object> pairs.
        var notKvpLabel = il.DefineLabel();
        var kvpType = _types.MakeGenericType(_types.KeyValuePairOpen, _types.Object, _types.Object);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, kvpType);
        il.Emit(OpCodes.Brfalse, notKvpLabel);
        var kvpLocal = il.DeclareLocal(kvpType);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Unbox_Any, kvpType);
        il.Emit(OpCodes.Stloc, kvpLocal);
        var sbKvpLocal = il.DeclareLocal(_types.StringBuilder);
        il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.StringBuilder, _types.EmptyTypes));
        il.Emit(OpCodes.Stloc, sbKvpLocal);
        // Key (index 0): skip if null/undefined, else recursive ToJsString
        var keyLocal = il.DeclareLocal(_types.Object);
        var skipKeyAppend = il.DefineLabel();
        il.Emit(OpCodes.Ldloca, kvpLocal);
        il.Emit(OpCodes.Call, _types.GetProperty(kvpType, "Key").GetGetMethod()!);
        il.Emit(OpCodes.Stloc, keyLocal);
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Brfalse, skipKeyAppend);
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Isinst, peers.UndefinedType);
        il.Emit(OpCodes.Brtrue, skipKeyAppend);
        il.Emit(OpCodes.Ldloc, sbKvpLocal);
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Call, coercion.ToJsString);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.StringBuilder, "Append", _types.String));
        il.Emit(OpCodes.Pop);
        il.MarkLabel(skipKeyAppend);
        il.Emit(OpCodes.Ldloc, sbKvpLocal);
        il.Emit(OpCodes.Ldstr, ",");
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.StringBuilder, "Append", _types.String));
        il.Emit(OpCodes.Pop);
        // Value (index 1): skip if null/undefined, else recursive ToJsString
        var valueLocal = il.DeclareLocal(_types.Object);
        var skipValueAppend = il.DefineLabel();
        il.Emit(OpCodes.Ldloca, kvpLocal);
        il.Emit(OpCodes.Call, _types.GetProperty(kvpType, "Value").GetGetMethod()!);
        il.Emit(OpCodes.Stloc, valueLocal);
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Brfalse, skipValueAppend);
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Isinst, peers.UndefinedType);
        il.Emit(OpCodes.Brtrue, skipValueAppend);
        il.Emit(OpCodes.Ldloc, sbKvpLocal);
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Call, coercion.ToJsString);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.StringBuilder, "Append", _types.String));
        il.Emit(OpCodes.Pop);
        il.MarkLabel(skipValueAppend);
        il.Emit(OpCodes.Ldloc, sbKvpLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.StringBuilder, "ToString"));
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notKvpLabel);

        // Only attempt JS-toString invocation for Dictionary, $Object, callable
        // objects, or user class instances ($IHasFields marker — #931).
        // Functions are Objects for OrdinaryToPrimitive and may carry own
        // toString/valueOf overrides; without this branch they fell through to
        // Stringify's debug "[Function]" before those properties were observed.
        // $Error/Map/Set don't implement $IHasFields, so they still fall through
        // to Stringify (Error keeps its overridden CLR ToString → "TypeError: x"). A user class
        // instance resolves toString/valueOf through its generated GetProperty,
        // yielding the user override or "[object Object]" when neither exists.
        var isObjectLikeLabel = il.DefineLabel();
        // Both Promise representations use the live guest conversion hooks.
        // Preserve the original receiver, including for a pending Promise.
        LocalBuilder? promise = null;
        if (promises != null)
        {
            promise = il.DeclareLocal(_types.Object);
            foreach (var type in new[] { _types.TaskOfObject, promises.Type })
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Isinst, type);
                il.Emit(OpCodes.Stloc, promise);
                il.Emit(OpCodes.Ldloc, promise);
                il.Emit(OpCodes.Brtrue, isObjectLikeLabel);
            }
        }
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
        il.Emit(OpCodes.Brtrue, isObjectLikeLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, peers.ObjectType);
        il.Emit(OpCodes.Brtrue, isObjectLikeLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, peers.FunctionType);
        il.Emit(OpCodes.Brtrue, isObjectLikeLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, peers.BoundFunctionType);
        il.Emit(OpCodes.Brtrue, isObjectLikeLabel);
        if (regExpType is not null)
        {
            // RegExp.prototype.toString is generic and observes both the
            // live prototype and overrides of source and flags.
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, regExpType);
            il.Emit(OpCodes.Brtrue, isObjectLikeLabel);
        }
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, peers.HasFieldsType);
        il.Emit(OpCodes.Brtrue, isObjectLikeLabel);
        il.Emit(OpCodes.Br, fallbackLabel);

        il.MarkLabel(isObjectLikeLabel);

        // ECMA-262 7.1.1 ToPrimitive(input, "string"): GetMethod(input, @@toPrimitive)
        // takes priority over OrdinaryToPrimitive. Look up Symbol.toPrimitive in the
        // value's symbol-dict (compiled mode stores symbol-keyed properties separately
        // from string-keyed ones). If found and callable, invoke with hint "string".
        // Per spec, the result must be primitive — if it's an object, throw TypeError.
        var afterToPrimSymLabel = il.DefineLabel();
        var symDictForToPrimLocal = il.DeclareLocal(_types.DictionaryObjectObject);
        var toPrimFnLocal = il.DeclareLocal(_types.Object);
        var descriptorValueReadyLabel = il.DefineLabel();
        if (regExpType is not null || promise != null)
        {
            // A replacement prototype can also supply @@toPrimitive.
            var ownSymbolLookup = il.DefineLabel();
            var inheritedLookup = il.DefineLabel();
            if (promise != null)
            {
                il.Emit(OpCodes.Ldloc, promise);
                il.Emit(OpCodes.Brtrue, inheritedLookup);
            }
            if (regExpType != null)
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Isinst, regExpType);
                il.Emit(OpCodes.Brtrue, inheritedLookup);
            }
            il.Emit(OpCodes.Br, ownSymbolLookup);
            il.MarkLabel(inheritedLookup);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldsfld, peers.SymbolToPrimitive);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, peers.ReflectGet);
            il.Emit(OpCodes.Stloc, toPrimFnLocal);
            il.Emit(OpCodes.Br, descriptorValueReadyLabel);
            il.MarkLabel(ownSymbolLookup);
        }
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, peers.GetSymbolDictionary);
        il.Emit(OpCodes.Stloc, symDictForToPrimLocal);
        il.Emit(OpCodes.Ldloc, symDictForToPrimLocal);
        il.Emit(OpCodes.Brfalse, afterToPrimSymLabel);
        il.Emit(OpCodes.Ldloc, symDictForToPrimLocal);
        il.Emit(OpCodes.Ldsfld, peers.SymbolToPrimitive);
        il.Emit(OpCodes.Ldloca, toPrimFnLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryObjectObject, "TryGetValue"));
        il.Emit(OpCodes.Brfalse, afterToPrimSymLabel);
        il.Emit(OpCodes.Ldloc, toPrimFnLocal);
        il.Emit(OpCodes.Brfalse, afterToPrimSymLabel);
        il.Emit(OpCodes.Ldloc, toPrimFnLocal);
        il.Emit(OpCodes.Isinst, peers.UndefinedType);
        il.Emit(OpCodes.Brtrue, afterToPrimSymLabel);

        // Symbol storage may contain either a data or accessor descriptor.
        // Materialize the property value using ordinary [[Get]] semantics.
        var notDescriptorLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, toPrimFnLocal);
        il.Emit(OpCodes.Isinst, peers.DescriptorType);
        il.Emit(OpCodes.Brfalse, notDescriptorLabel);
        var toPrimDescriptorLocal = il.DeclareLocal(peers.DescriptorType);
        var descGetterLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldloc, toPrimFnLocal);
        il.Emit(OpCodes.Castclass, peers.DescriptorType);
        il.Emit(OpCodes.Stloc, toPrimDescriptorLocal);
        il.Emit(OpCodes.Ldloc, toPrimDescriptorLocal);
        il.Emit(OpCodes.Callvirt, peers.DescriptorGetter);
        il.Emit(OpCodes.Stloc, descGetterLocal);
        il.Emit(OpCodes.Ldloc, descGetterLocal);
        var descriptorHasGetterLabel = il.DefineLabel();
        il.Emit(OpCodes.Brtrue, descriptorHasGetterLabel);
        il.Emit(OpCodes.Ldloc, toPrimDescriptorLocal);
        il.Emit(OpCodes.Callvirt, peers.DescriptorSetter);
        il.Emit(OpCodes.Brtrue, afterToPrimSymLabel);
        il.Emit(OpCodes.Ldloc, toPrimDescriptorLocal);
        il.Emit(OpCodes.Callvirt, peers.DescriptorValue);
        il.Emit(OpCodes.Stloc, toPrimFnLocal);
        il.Emit(OpCodes.Br, descriptorValueReadyLabel);
        il.MarkLabel(descriptorHasGetterLabel);
        il.Emit(OpCodes.Ldloc, descGetterLocal);
        il.Emit(OpCodes.Isinst, peers.UndefinedType);
        il.Emit(OpCodes.Brtrue, afterToPrimSymLabel);
        // result = InvokeMethodValue(receiver, getter, [])
        var emptyArgsForGetterStr = il.DeclareLocal(_types.ObjectArray);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Stloc, emptyArgsForGetterStr);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, descGetterLocal);
        il.Emit(OpCodes.Ldloc, emptyArgsForGetterStr);
        il.Emit(OpCodes.Call, peers.InvokeMethodValue);
        il.Emit(OpCodes.Stloc, toPrimFnLocal);
        il.MarkLabel(descriptorValueReadyLabel);
        // Re-check that the materialized value is non-null/non-undefined.
        il.Emit(OpCodes.Ldloc, toPrimFnLocal);
        il.Emit(OpCodes.Brfalse, afterToPrimSymLabel);
        il.Emit(OpCodes.Ldloc, toPrimFnLocal);
        il.Emit(OpCodes.Isinst, peers.UndefinedType);
        il.Emit(OpCodes.Brtrue, afterToPrimSymLabel);
        il.MarkLabel(notDescriptorLabel);

        // GetMethod(@@toPrimitive) throws a guest TypeError when the property
        // is present but not callable. Do this before InvokeMethodValue so a
        // CLR dispatch error cannot escape JavaScript catch/assert.throws.
        var toPrimStringCallableLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, toPrimFnLocal);
        il.Emit(OpCodes.Isinst, peers.FunctionType);
        il.Emit(OpCodes.Brtrue, toPrimStringCallableLabel);
        il.Emit(OpCodes.Ldloc, toPrimFnLocal);
        il.Emit(OpCodes.Isinst, peers.BoundFunctionType);
        il.Emit(OpCodes.Brtrue, toPrimStringCallableLabel);
        il.Emit(OpCodes.Ldloc, toPrimFnLocal);
        il.Emit(OpCodes.Isinst, _types.MethodInfo);
        il.Emit(OpCodes.Brtrue, toPrimStringCallableLabel);
        GuestErrorEmitter.ThrowError(il, peers.CreateException, peers.TypeErrorCtor, "Symbol.toPrimitive is not callable");
        il.MarkLabel(toPrimStringCallableLabel);

        // Build args array ["string"] and invoke.
        var hintArgsStrLocal = il.DeclareLocal(_types.ObjectArray);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Stloc, hintArgsStrLocal);
        il.Emit(OpCodes.Ldloc, hintArgsStrLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldstr, "string");
        il.Emit(OpCodes.Stelem_Ref);
        var toPrimResultLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, toPrimFnLocal);
        il.Emit(OpCodes.Ldloc, hintArgsStrLocal);
        il.Emit(OpCodes.Call, peers.InvokeMethodValue);
        il.Emit(OpCodes.Stloc, toPrimResultLocal);

        // Symbol is a valid primitive result. Re-enter ToJsString so its
        // Symbol guard throws before OrdinaryToPrimitive could try valueOf.
        void BranchIfPrimitive(LocalBuilder result, Label target)
        {
            il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Brfalse, target); // null
            foreach (var type in new[] { peers.UndefinedType, _types.String, _types.Double,
                                         _types.Boolean, _types.BigInteger, peers.SymbolType })
            {
                il.Emit(OpCodes.Ldloc, result);
                il.Emit(OpCodes.Isinst, type);
                il.Emit(OpCodes.Brtrue, target);
            }
        }

        var resIsPrimitiveLabel = il.DefineLabel();
        BranchIfPrimitive(toPrimResultLocal, resIsPrimitiveLabel);
        // Object result → TypeError per ECMA-262 7.1.1 step 1.b.iii.
        GuestErrorEmitter.ThrowError(il, peers.CreateException, peers.TypeErrorCtor, "Cannot convert object to primitive value");
        il.MarkLabel(resIsPrimitiveLabel);
        il.Emit(OpCodes.Ldloc, toPrimResultLocal);
        il.Emit(OpCodes.Call, coercion.ToJsString);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(afterToPrimSymLabel);

        // Boxed primitive marker fast-path: if the receiver carries
        // __primitiveType + __primitiveValue (Stage 4z19 wrappers), Stringify
        // the underlying primitive directly. Without this, toString walks the
        // prototype chain to the StringPrototypeGenericStub which doesn't read
        // the marker — returns receiver-as-string instead of the primitive's
        // natural string repr (`new Object(true).valueOf()` gives wrapper, not true).
        var primValLocal = il.DeclareLocal(_types.Object);
        var notBoxedLabel = il.DefineLabel();
        if (promise != null)
        {
            il.Emit(OpCodes.Ldloc, promise);
            il.Emit(OpCodes.Brtrue, notBoxedLabel);
        }
        if (regExpType is not null)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, regExpType);
            il.Emit(OpCodes.Brtrue, notBoxedLabel);
        }
        // #574: an own (instance) toString override must win over the boxed
        // __primitiveValue fast-path — ECMA-262 OrdinaryToPrimitive(O, "string")
        // calls the own toString first. When the wrapper carries an own toString,
        // defer to the OrdinaryToPrimitive section below (which invokes it). An
        // inherited prototype toString is NOT own, so un-overridden wrappers still
        // take the fast-path. (HasOwnPropertyHelper does not walk the prototype.)
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "toString");
        il.Emit(OpCodes.Call, peers.HasOwnProperty);
        il.Emit(OpCodes.Brtrue, notBoxedLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "__primitiveValue");
        il.Emit(OpCodes.Call, peers.GetProperty);
        il.Emit(OpCodes.Stloc, primValLocal);
        il.Emit(OpCodes.Ldloc, primValLocal);
        il.Emit(OpCodes.Brfalse, notBoxedLabel);
        il.Emit(OpCodes.Ldloc, primValLocal);
        il.Emit(OpCodes.Isinst, peers.UndefinedType);
        il.Emit(OpCodes.Brtrue, notBoxedLabel);
        // ECMA-262 §7.1.17 step 2: throw TypeError if the unwrapped primitive
        // is a Symbol. The entry-point check at line ~1856 only catches raw
        // Symbol values — Object(Symbol("x")) wraps it as $Object with
        // __primitiveValue=sym, and the unwrap below bypasses that guard,
        // letting Stringify run on a Symbol (returns "Symbol(x)" rather than
        // throwing). Required by indexOf/searchstring-tostring-errors et al.
        var unwrapNotSymLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, primValLocal);
        il.Emit(OpCodes.Isinst, peers.SymbolType);
        il.Emit(OpCodes.Brfalse, unwrapNotSymLabel);
        GuestErrorEmitter.ThrowError(il, peers.CreateException, peers.TypeErrorCtor, "Cannot convert a Symbol value to a string");
        il.MarkLabel(unwrapNotSymLabel);
        // Re-enter language ToString for the primitive. This is observably
        // different from debug Stringify for BigInt ("42" versus "42n").
        il.Emit(OpCodes.Ldloc, primValLocal);
        il.Emit(OpCodes.Call, coercion.ToJsString);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notBoxedLabel);

        // emptyArgs = new object[0]
        var emptyArgsLocal = il.DeclareLocal(_types.ObjectArray);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Stloc, emptyArgsLocal);

        // Track whether either toString or valueOf was defined+callable but
        // returned a non-primitive. ECMA-262 7.1.1.1 OrdinaryToPrimitive
        // requires throwing TypeError in this case (both methods produced
        // objects). The lenient "[object Object]" fallback is only correct
        // when neither method exists.
        var sawNonPrimitiveLocal = il.DeclareLocal(_types.Boolean);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, sawNonPrimitiveLocal);

        // ECMA-262 ToPrimitive(O, "string"): try toString, then valueOf.
        void TryInvoke(string name, Label afterLabel)
        {
            var fnLocal = il.DeclareLocal(_types.Object);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldstr, name);
            // The Promise member dispatcher exposes only its own built-ins.
            // Reflect.get also walks Promise.prototype and Object.prototype.
            var direct = il.DefineLabel();
            var loaded = il.DefineLabel();
            if (promise != null)
            {
                il.Emit(OpCodes.Ldloc, promise);
                il.Emit(OpCodes.Brfalse, direct);
                il.Emit(OpCodes.Ldloc, promise);
                il.Emit(OpCodes.Call, peers.ReflectGet);
                il.Emit(OpCodes.Br, loaded);
            }
            il.MarkLabel(direct);
            il.Emit(OpCodes.Call, peers.GetProperty);
            il.MarkLabel(loaded);
            il.Emit(OpCodes.Stloc, fnLocal);
            il.Emit(OpCodes.Ldloc, fnLocal);
            il.Emit(OpCodes.Brfalse, afterLabel);
            il.Emit(OpCodes.Ldloc, fnLocal);
            il.Emit(OpCodes.Isinst, peers.UndefinedType);
            il.Emit(OpCodes.Brtrue, afterLabel);
            // OrdinaryToPrimitive skips a present property that is not
            // callable; it does not attempt to invoke it.
            il.Emit(OpCodes.Ldloc, fnLocal);
            il.Emit(OpCodes.Call, peers.TypeOf);
            il.Emit(OpCodes.Ldstr, "function");
            il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
            il.Emit(OpCodes.Brfalse, afterLabel);

            // result = $Runtime.InvokeMethodValue(receiver, fn, emptyArgs)
            var resultLocal = il.DeclareLocal(_types.Object);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, fnLocal);
            il.Emit(OpCodes.Ldloc, emptyArgsLocal);
            il.Emit(OpCodes.Call, peers.InvokeMethodValue);
            il.Emit(OpCodes.Stloc, resultLocal);

            var resultIsPrimitive = il.DefineLabel();
            BranchIfPrimitive(resultLocal, resultIsPrimitive);
            // Not primitive — set the flag and continue to next attempt.
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stloc, sawNonPrimitiveLocal);
            il.Emit(OpCodes.Br, afterLabel);

            il.MarkLabel(resultIsPrimitive);
            il.Emit(OpCodes.Ldloc, resultLocal);
            il.Emit(OpCodes.Call, coercion.ToJsString);
            il.Emit(OpCodes.Ret);
        }

        var afterToString = il.DefineLabel();
        TryInvoke("toString", afterToString);
        il.MarkLabel(afterToString);
        var afterValueOf = il.DefineLabel();
        TryInvoke("valueOf", afterValueOf);
        il.MarkLabel(afterValueOf);

        // If at least one of toString/valueOf was defined+callable but returned
        // a non-primitive, ECMA-262 demands TypeError. Otherwise (neither method
        // existed), fall back to "[object Object]" — see comment below.
        var noThrowLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, sawNonPrimitiveLocal);
        il.Emit(OpCodes.Brfalse, noThrowLabel);
        GuestErrorEmitter.ThrowError(il, peers.CreateException, peers.TypeErrorCtor, "Cannot convert object to primitive value");
        il.MarkLabel(noThrowLabel);

        // An own nullish toString/valueOf shadows the inherited ordinary
        // coercion method. If no other candidate produced a primitive, that
        // shadow makes OrdinaryToPrimitive fail rather than licensing the
        // compatibility fallback below. This preserves the fallback only for
        // receiver shapes whose implicit Object.prototype is not yet surfaced
        // by GetProperty; explicit user state always follows ECMA-262.
        var noExplicitCoercionShadowLabel = il.DefineLabel();
        var explicitCoercionShadowLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "toString");
        il.Emit(OpCodes.Call, peers.HasOwnProperty);
        il.Emit(OpCodes.Brtrue, explicitCoercionShadowLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "valueOf");
        il.Emit(OpCodes.Call, peers.HasOwnProperty);
        il.Emit(OpCodes.Brfalse, noExplicitCoercionShadowLabel);
        il.MarkLabel(explicitCoercionShadowLabel);
        GuestErrorEmitter.ThrowError(il, peers.CreateException, peers.TypeErrorCtor, "Cannot convert object to primitive value");
        il.MarkLabel(noExplicitCoercionShadowLabel);

        // Object.create(null) has no inherited Object.prototype coercion
        // methods.  The compatibility fallback below is only for shapes whose
        // implicit prototype is not represented by GetProperty; an explicit
        // null [[Prototype]] must instead make OrdinaryToPrimitive fail.
        var noExplicitNullPrototypeLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, peers.HasPrototypeEntry);
        il.Emit(OpCodes.Brfalse, noExplicitNullPrototypeLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, peers.GetPrototype);
        il.Emit(OpCodes.Brtrue, noExplicitNullPrototypeLabel);
        GuestErrorEmitter.ThrowError(il, peers.CreateException, peers.TypeErrorCtor, "Cannot convert object to primitive value");
        il.MarkLabel(noExplicitNullPrototypeLabel);

        // No usable toString/valueOf on this object — fall back to "[object Object]"
        // per ECMA-262 19.1.3.6 (Object.prototype.toString returns this for plain objects).
        // Lenient: spec strictly throws TypeError when both are unusable, but the
        // compiled-mode prototype-chain walk doesn't reliably surface
        // Object.prototype's toString for user $TSObject receivers. Throwing
        // here regresses charAt/etc. on borrowed prototypes. Tests that depend
        // on the throw (`{toString: undefined, valueOf: undefined}`) are a
        // smaller bucket than tests that depend on the "[object Object]"
        // fallback for plain user objects.
        il.Emit(OpCodes.Ldstr, "[object Object]");
        il.Emit(OpCodes.Ret);

        il.MarkLabel(alreadyStringLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.String);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(fallbackLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, coercion.Stringify);
        il.Emit(OpCodes.Ret);
    }

    // Only bypass lookup in closed programs with no observable writes to
    // hooks, tags, or the Promise and Object prototype chains.
    private bool CanUseIntrinsicPromiseHooks =>
        !_emitHosted && !_features.UsesVm && !_features.UsesSourceExecution &&
        !_features.UsesCjsRequire && !_features.UsesDynamicImport && !_features.UsesWithEnvironment &&
        !_features.UsesOpaqueMemberWrites && !_features.UsesPropertyDeletion && !_features.MayRedefineClassFields &&
        !_features.UsesComputedClassMemberWrites && !_features.UsesClassPrototypeMutation &&
        !_features.UsesPromisePrototypeMutation && !_features.UsesReflect && !_features.UsesProxy &&
        !_features.UsesArrayFromAsync && !_features.AssignedMemberNames.Contains("toJSON") &&
        !_features.AssignedMemberNames.Contains("toString") && !_features.AssignedMemberNames.Contains("valueOf");

    // Legacy Object methods can be borrowed by computed name. An accessor
    // or prototype change through them can affect every raw Promise.
    private void EmitInvalidatePromiseHooks(ILGenerator il, FieldInfo? flag)
    {
        if (flag == null || !CanUseIntrinsicPromiseHooks) return;
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Volatile);
        il.Emit(OpCodes.Stsfld, flag);
    }

    // Guard raw tasks again at run time in case a host API added metadata.
    private void EmitPlainPromise(ILGenerator il, EmittedPromiseRuntime? promise, Action load, Action emit)
    {
        if (promise == null || !CanUseIntrinsicPromiseHooks) return;

        var ordinary = il.DefineLabel();
        load();
        il.Emit(OpCodes.Isinst, _types.TaskOfObject);
        il.Emit(OpCodes.Brfalse, ordinary);
        il.Emit(OpCodes.Volatile);
        il.Emit(OpCodes.Ldsfld, promise.MayHaveTaskMetadata);
        il.Emit(OpCodes.Brtrue, ordinary);
        emit();
        il.MarkLabel(ordinary);
    }

    private void EmitPlainPromiseString(ILGenerator il, EmittedPromiseRuntime? promise) =>
        EmitPlainPromise(il, promise, () => il.Emit(OpCodes.Ldarg_0), () =>
        {
            il.Emit(OpCodes.Ldstr, "[object Promise]");
            il.Emit(OpCodes.Ret);
        });

    private void EmitBranchIfPromiseOperand(ILGenerator il, Type promiseType, Label target)
    {
        foreach (var type in new[] { _types.TaskOfObject, promiseType })
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, type);
            il.Emit(OpCodes.Brtrue, target);
        }
    }

    // Addition chooses between concatenation and numeric addition only after
    // both operands have produced primitives. Keep comparison helpers separate
    // so they don't see a "default" hint in place of their own "number" hint.
    private void EmitAddPrimitive(MethodBuilder method, MethodInfo unwrap, EmittedPromiseRuntime promises, AbstractNumberInputs peers)
    {
        var il = method.GetILGenerator();
        var scalar = il.DefineLabel();
        var promise = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Brtrue, scalar);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brtrue, scalar);
        EmitPlainPromiseString(il, promises);
        EmitBranchIfPromiseOperand(il, promises.Type, promise);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, unwrap);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(scalar);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(promise);
        var value = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Stloc, value);
        EmitObjectToPrimitive(il, peers, value, "default");
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Ret);
    }

    private void EmitNumericToPrimitive(ILGenerator il, AbstractNumberInputs peers, LocalBuilder argLocal)
    {
        var done = il.DefineLabel();
        var convertObject = il.DefineLabel();
        var stringEquality = _types.StringOpEquality;

        il.Emit(OpCodes.Ldloc, argLocal);
        il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Ldloc, argLocal);
        il.Emit(OpCodes.Isinst, typeof(IConvertible));
        il.Emit(OpCodes.Brtrue, done);

        // Object identity is independent of its CLR storage representation.
        // The emitted typeof operation covers native carriers and callable
        // Proxies as well as records, arrays, wrappers and class instances.
        var inputKind = il.DeclareLocal(_types.String);
        il.Emit(OpCodes.Ldloc, argLocal);
        il.Emit(OpCodes.Call, peers.TypeOf);
        il.Emit(OpCodes.Stloc, inputKind);
        il.Emit(OpCodes.Ldloc, inputKind);
        il.Emit(OpCodes.Ldstr, "object");
        il.Emit(OpCodes.Call, stringEquality);
        il.Emit(OpCodes.Brtrue, convertObject);
        il.Emit(OpCodes.Ldloc, inputKind);
        il.Emit(OpCodes.Ldstr, "function");
        il.Emit(OpCodes.Call, stringEquality);
        il.Emit(OpCodes.Brfalse, done);
        il.MarkLabel(convertObject);

        // Array.prototype.toString consumes the boxed List storage. Materialize
        // packed numeric elements before the protocol walk, as ToJsString does,
        // while retaining the same receiver for every hook and accessor.
        EmitDeoptIfNumericArrayStorage(il, peers.ArrayStorage, () => il.Emit(OpCodes.Ldloc, argLocal));
        EmitObjectToPrimitive(il, peers, argLocal, "number");
        il.MarkLabel(done);
    }

    // Number and default-hint Promise conversion both try valueOf first
    // and use ordinary [[Get]] for inherited properties and accessors.
    private void EmitObjectToPrimitive(ILGenerator il, AbstractNumberInputs peers, LocalBuilder argLocal, string hint)
    {
        var stringEquality = _types.StringOpEquality;

        // A successful conversion accepts every primitive, including null and
        // undefined, while every object representation (arrays and functions
        // included) must continue ordinary conversion or fail the exotic hook.
        void BranchIfPrimitive(LocalBuilder value, Label primitive)
        {
            il.Emit(OpCodes.Ldloc, value);
            il.Emit(OpCodes.Brfalse, primitive);
            // CLR interop can return boxed int/float/decimal values rather than
            // the guest's usual double. Preserve that scalar conversion seam.
            il.Emit(OpCodes.Ldloc, value);
            il.Emit(OpCodes.Isinst, typeof(IConvertible));
            il.Emit(OpCodes.Brtrue, primitive);
            var kind = il.DeclareLocal(_types.String);
            il.Emit(OpCodes.Ldloc, value);
            il.Emit(OpCodes.Call, peers.TypeOf);
            il.Emit(OpCodes.Stloc, kind);
            var objectResult = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, kind);
            il.Emit(OpCodes.Ldstr, "object");
            il.Emit(OpCodes.Call, stringEquality);
            il.Emit(OpCodes.Brtrue, objectResult);
            il.Emit(OpCodes.Ldloc, kind);
            il.Emit(OpCodes.Ldstr, "function");
            il.Emit(OpCodes.Call, stringEquality);
            il.Emit(OpCodes.Brfalse, primitive);
            il.MarkLabel(objectResult);
        }

        void BranchIfCallable(LocalBuilder value, Label callable)
        {
            il.Emit(OpCodes.Ldloc, value);
            il.Emit(OpCodes.Call, peers.TypeOf);
            il.Emit(OpCodes.Ldstr, "function");
            il.Emit(OpCodes.Call, stringEquality);
            il.Emit(OpCodes.Brtrue, callable);
            // Interop property lookup can expose an unwrapped method token.
            il.Emit(OpCodes.Ldloc, value);
            il.Emit(OpCodes.Isinst, _types.MethodInfo);
            il.Emit(OpCodes.Brtrue, callable);
        }

        // GetMethod(@@toPrimitive) is observable: read it once and never run
        // wrapper unwrapping that would probe it again or skip inherited hooks.
        var ordinary = il.DefineLabel();
        var hook = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldloc, argLocal);
        il.Emit(OpCodes.Ldsfld, peers.SymbolToPrimitive);
        il.Emit(OpCodes.Ldloc, argLocal);
        il.Emit(OpCodes.Call, peers.ReflectGet);
        il.Emit(OpCodes.Stloc, hook);
        il.Emit(OpCodes.Ldloc, hook);
        il.Emit(OpCodes.Brfalse, ordinary);
        il.Emit(OpCodes.Ldloc, hook);
        il.Emit(OpCodes.Isinst, peers.UndefinedType);
        il.Emit(OpCodes.Brtrue, ordinary);
        var callableExotic = il.DefineLabel();
        BranchIfCallable(hook, callableExotic);
        GuestErrorEmitter.ThrowError(il, peers.CreateException, peers.TypeErrorCtor, "Symbol.toPrimitive is not callable");
        il.MarkLabel(callableExotic);

        var result = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldloc, argLocal);
        il.Emit(OpCodes.Ldloc, hook);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldstr, hint);
        il.Emit(OpCodes.Stelem_Ref);
        il.Emit(OpCodes.Call, peers.InvokeMethodValue);
        il.Emit(OpCodes.Stloc, result);
        var converted = il.DefineLabel();
        BranchIfPrimitive(result, converted);
        GuestErrorEmitter.ThrowError(il, peers.CreateException, peers.TypeErrorCtor, "Cannot convert object to primitive value");

        // OrdinaryToPrimitive uses the original receiver for both reads and
        // calls. An object result from valueOf reaches toString, including on
        // wrappers whose inherited intrinsic methods read the primitive slot.
        il.MarkLabel(ordinary);
        var emptyArgs = il.DeclareLocal(_types.ObjectArray);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Stloc, emptyArgs);
        foreach (var name in new[] { "valueOf", "toString" })
        {
            var next = il.DefineLabel();
            var callable = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, argLocal);
            il.Emit(OpCodes.Ldstr, name);
            il.Emit(OpCodes.Ldloc, argLocal);
            il.Emit(OpCodes.Call, peers.ReflectGet);
            il.Emit(OpCodes.Stloc, hook);
            BranchIfCallable(hook, callable);
            il.Emit(OpCodes.Br, next);
            il.MarkLabel(callable);
            il.Emit(OpCodes.Ldloc, argLocal);
            il.Emit(OpCodes.Ldloc, hook);
            il.Emit(OpCodes.Ldloc, emptyArgs);
            il.Emit(OpCodes.Call, peers.InvokeMethodValue);
            il.Emit(OpCodes.Stloc, result);
            BranchIfPrimitive(result, converted);
            il.MarkLabel(next);
        }
        GuestErrorEmitter.ThrowError(il, peers.CreateException, peers.TypeErrorCtor, "Cannot convert object to primitive value");

        il.MarkLabel(converted);
        il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Stloc, argLocal);
    }

    private void EmitToNumeric(TypeBuilder typeBuilder, EmittedNumericCoercionRuntime numeric,
        AbstractNumberInputs peers)
    {
        var method = typeBuilder.DefineMethod(
            "ToNumeric", MethodAttributes.Public | MethodAttributes.Static,
            _types.Object, [_types.Object]);
        numeric.ToNumeric = method;
        var il = method.GetILGenerator();
        // A boxed Number is already a ToNumeric result. Reuse it across the
        // read and update of ++/--, including hoisted locals and properties.
        var convert = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brfalse, convert);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(convert);
        var primitive = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Stloc, primitive);
        EmitNumericToPrimitive(il, peers, primitive);

        // Complete this operand's conversion before another operand's hook.
        // ToNumber rejects Symbols, but BigInt retains its primitive kind.
        var number = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, primitive);
        il.Emit(OpCodes.Isinst, _types.BigInteger);
        il.Emit(OpCodes.Brfalse, number);
        il.Emit(OpCodes.Ldloc, primitive);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(number);
        il.Emit(OpCodes.Ldloc, primitive);
        il.Emit(OpCodes.Call, numeric.ToNumber);
        il.Emit(OpCodes.Box, _types.Double);
        il.Emit(OpCodes.Ret);
    }

    private void EmitToNumber(TypeBuilder typeBuilder, EmittedNumericCoercionRuntime numeric,
        AbstractNumberInputs peers)
    {
        var method = (MethodBuilder)numeric.ToNumber;

        var il = method.GetILGenerator();
        var resultLocal = il.DeclareLocal(_types.Double);

        // ECMA-262 7.1.4 ToNumber on object: ToPrimitive(value, "number") which
        // tries valueOf first, then toString. Without this, Math.hypot(obj-with-
        // throwing-valueOf) silently returns NaN instead of propagating the
        // throw. Every supported guest object kind uses the shared hook walk.
        var argLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Stloc, argLocal);

        EmitNumericToPrimitive(il, peers, argLocal);

        // ECMA-262 7.1.4 ToNumber on Symbol → throws TypeError. Without this,
        // Convert.ToDouble would catch the InvalidCastException → NaN → 0,
        // silently masking the spec-required throw (e.g. `(0).toFixed(Symbol())`
        // must throw, not silently produce "0").
        var notSymbolLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, argLocal);
        il.Emit(OpCodes.Isinst, peers.SymbolType);
        il.Emit(OpCodes.Brfalse, notSymbolLabel);
        GuestErrorEmitter.ThrowError(il, peers.CreateException, peers.TypeErrorCtor, "Cannot convert a Symbol value to a number");
        il.MarkLabel(notSymbolLabel);

        // ECMA-262 7.1.4 step 2: BigInt → TypeError. `(0).toFixed(0n)` must
        // throw not silently coerce. Convert.ToDouble would otherwise narrow
        // BigInteger to its double value (or throw OverflowException → NaN).
        var notBigIntLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, argLocal);
        il.Emit(OpCodes.Isinst, _types.BigInteger);
        il.Emit(OpCodes.Brfalse, notBigIntLabel);
        GuestErrorEmitter.ThrowError(il, peers.CreateException, peers.TypeErrorCtor, "Cannot convert a BigInt to a number");
        il.MarkLabel(notBigIntLabel);

        // ConvertToNumber owns the complete StringNumericLiteral parser,
        // including ECMAScript whitespace trimming. Delegate primitive strings
        // only after the Symbol/BigInt guards above so abstract ToNumber keeps
        // rejecting those two numeric-incompatible primitive kinds.
        var notStringNumberLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, argLocal);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Brfalse, notStringNumberLabel);
        il.Emit(OpCodes.Ldloc, argLocal);
        il.Emit(OpCodes.Call, numeric.ConvertToNumber);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notStringNumberLabel);

        // Strings returned above through the shared parser. Remaining
        // primitive/CLR scalars retain Convert.ToDouble with a NaN fallback.
        il.BeginExceptionBlock();
        il.Emit(OpCodes.Ldloc, argLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Convert, "ToDouble", _types.Object));
        il.Emit(OpCodes.Stloc, resultLocal);
        il.BeginCatchBlock(_types.Exception);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldc_R8, double.NaN);
        il.Emit(OpCodes.Stloc, resultLocal);
        il.EndExceptionBlock();
        il.Emit(OpCodes.Ldloc, resultLocal);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits JsToInt32(object) → int that implements ECMA-262 ToInt32
    /// (7.1.6 in the spec). Unlike Convert.ToInt32, NaN / ±Infinity / out-of-range
    /// doubles wrap modulo 2^32 instead of throwing, matching JavaScript's
    /// bitwise-op and `x | 0` semantics. Required for packages like lodash
    /// and debug that rely on <c>hash |= 0</c> idioms.
    /// </summary>
    /// <summary>
    /// Emits IL that parses "0[Pp]<digits>" prefixed integer-literal strings
    /// to a double. If the string at <paramref name="strLocal"/> doesn't
    /// match the prefix shape, falls through. Used by ToNumber for binary
    /// (0b/0B, radix 2) and octal (0o/0O, radix 8) literal support per
    /// ECMA-262 7.1.4.1. Hex (0x/0X) has its own inline path since it
    /// predates this helper.
    /// </summary>
    private void EmitParsePrefixedInt(ILGenerator il, LocalBuilder strLocal,
        LocalBuilder resultLocal, char prefix, int radix)
    {
        var skipLabel = il.DefineLabel();

        // strLocal == null? skip.
        il.Emit(OpCodes.Ldloc, strLocal);
        il.Emit(OpCodes.Brfalse, skipLabel);

        // Length >= 3?
        il.Emit(OpCodes.Ldloc, strLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.String, "Length").GetGetMethod()!);
        il.Emit(OpCodes.Ldc_I4_3);
        il.Emit(OpCodes.Blt, skipLabel);

        // strLocal[0] == '0'?
        il.Emit(OpCodes.Ldloc, strLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.String, "get_Chars", [_types.Int32])!);
        il.Emit(OpCodes.Ldc_I4, (int)'0');
        il.Emit(OpCodes.Bne_Un, skipLabel);

        // (strLocal[1] | 0x20) == prefix?
        il.Emit(OpCodes.Ldloc, strLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.String, "get_Chars", [_types.Int32])!);
        il.Emit(OpCodes.Ldc_I4, 0x20);
        il.Emit(OpCodes.Or);
        il.Emit(OpCodes.Ldc_I4, (int)prefix);
        il.Emit(OpCodes.Bne_Un, skipLabel);

        // try { result = (double)Convert.ToInt64(strLocal.Substring(2), radix); }
        il.BeginExceptionBlock();
        il.Emit(OpCodes.Ldloc, strLocal);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.String, "Substring", [_types.Int32])!);
        il.Emit(OpCodes.Ldc_I4, radix);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Convert, "ToInt64", _types.String, _types.Int32));
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Stloc, resultLocal);
        il.BeginCatchBlock(_types.Exception);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldc_R8, double.NaN);
        il.Emit(OpCodes.Stloc, resultLocal);
        il.EndExceptionBlock();
        il.Emit(OpCodes.Ldloc, resultLocal);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(skipLabel);
    }

    private void DeclareJsNumberToInt32(TypeBuilder typeBuilder, EmittedNumericCoercionRuntime numeric)
    {
        var numberMethod = typeBuilder.DefineMethod(
            "JsNumberToInt32",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Int32,
            [_types.Double]);
        numberMethod.SetImplementationFlags(MethodImplAttributes.AggressiveInlining);
        numeric.JsNumberToInt32 = numberMethod;
    }

    private void EmitJsToInt32(EmittedNumericCoercionRuntime numeric)
    {
        var numberMethod = numeric.JsNumberToInt32;
        EmitJsNumberToInt32Body(numberMethod.GetILGenerator());

        // Signature forward-declared by DefineRuntimeClassPhase1 so $RegExp
        // (which emits before $Runtime's body) can call it; reuse that slot.
        var method = (MethodBuilder)numeric.JsToInt32;
        var il = method.GetILGenerator();

        // Dynamic operands retain the complete ToNumber / ToPrimitive pipeline,
        // then share the exact numeric conversion used by the unboxed fast path.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, numeric.ToNumber);
        il.Emit(OpCodes.Call, numberMethod);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits ECMA-262 ToInt32 for an already-unboxed JavaScript Number. The common
    /// in-range case is a single checked-range branch pair plus <c>conv.i4</c>;
    /// non-finite and out-of-range values use the full modulo-2^32 algorithm.
    /// </summary>
    private void EmitJsNumberToInt32Body(ILGenerator il)
    {
        const double TWO_32 = 4294967296.0;
        const double TWO_31 = 2147483648.0;

        var slowLabel = il.DefineLabel();

        // Fast path: conversion is well-defined for every finite value in the
        // signed int32 range and conv.i4 supplies the required truncation.
        // blt.un also sends NaN to the slow path (unordered comparison).
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_R8, -2147483648.0);
        il.Emit(OpCodes.Blt_Un, slowLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_R8, 2147483647.0);
        il.Emit(OpCodes.Bgt, slowLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(slowLabel);

        // Keep the argument in a local for the slow modulo path.
        var nLocal = il.DeclareLocal(_types.Double);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Stloc, nLocal);

        // if (!double.IsFinite(n)) return 0
        var finiteLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, nLocal);
        il.Emit(OpCodes.Call, typeof(double).GetMethod("IsFinite", [typeof(double)])!);
        il.Emit(OpCodes.Brtrue, finiteLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(finiteLabel);

        // truncated = n >= 0 ? Math.Floor(n) : Math.Ceiling(n)
        var truncLocal = il.DeclareLocal(_types.Double);
        var negLabel = il.DefineLabel();
        var truncDoneLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, nLocal);
        il.Emit(OpCodes.Ldc_R8, 0.0);
        il.Emit(OpCodes.Blt, negLabel);
        il.Emit(OpCodes.Ldloc, nLocal);
        il.Emit(OpCodes.Call, typeof(Math).GetMethod("Floor", [typeof(double)])!);
        il.Emit(OpCodes.Stloc, truncLocal);
        il.Emit(OpCodes.Br, truncDoneLabel);
        il.MarkLabel(negLabel);
        il.Emit(OpCodes.Ldloc, nLocal);
        il.Emit(OpCodes.Call, typeof(Math).GetMethod("Ceiling", [typeof(double)])!);
        il.Emit(OpCodes.Stloc, truncLocal);
        il.MarkLabel(truncDoneLabel);

        // int32bit = truncated - Math.Floor(truncated / 2^32) * 2^32   (mathematical mod)
        var int32bitLocal = il.DeclareLocal(_types.Double);
        il.Emit(OpCodes.Ldloc, truncLocal);
        il.Emit(OpCodes.Ldloc, truncLocal);
        il.Emit(OpCodes.Ldc_R8, TWO_32);
        il.Emit(OpCodes.Div);
        il.Emit(OpCodes.Call, typeof(Math).GetMethod("Floor", [typeof(double)])!);
        il.Emit(OpCodes.Ldc_R8, TWO_32);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stloc, int32bitLocal);

        // return int32bit >= 2^31 ? (int)(int32bit - 2^32) : (int)int32bit
        var smallLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, int32bitLocal);
        il.Emit(OpCodes.Ldc_R8, TWO_31);
        il.Emit(OpCodes.Blt, smallLabel);
        il.Emit(OpCodes.Ldloc, int32bitLocal);
        il.Emit(OpCodes.Ldc_R8, TWO_32);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(smallLabel);
        il.Emit(OpCodes.Ldloc, int32bitLocal);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Pre-declares the $Runtime.ConvertToNumber MethodBuilder so its slot is
    /// assigned before any other emitter binds to it. Body is filled in by
    /// <see cref="EmitConvertToNumber"/> later, after GetProperty/InvokeMethodValue
    /// are available (ordinary valueOf/toString coercion on Dictionary/$Object
    /// args calls those helpers). Its explicit BigInt adapter differs from ToNumber.
    /// </summary>
    internal void DeclareConvertToNumber(TypeBuilder typeBuilder, EmittedNumericCoercionRuntime numeric)
    {
        var method = typeBuilder.DefineMethod(
            "ConvertToNumber",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Double,
            [_types.Object]
        );
        numeric.ConvertToNumber = method;
    }

    private void EmitTrimNumericString(ILGenerator il, LocalBuilder text)
    {
        // StrWhiteSpaceChar is a fixed ECMAScript set. NEL is excluded and BOM
        // is included, so neither string.Trim nor char.IsWhiteSpace is suitable.
        const string whitespace = "\u0009\u000A\u000B\u000C\u000D\u0020\u00A0\u1680"
            + "\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200A"
            + "\u2028\u2029\u202F\u205F\u3000\uFEFF";
        var start = il.DeclareLocal(_types.Int32);
        var end = il.DeclareLocal(_types.Int32);
        var scanStart = il.DefineLabel();
        var scanEnd = il.DefineLabel();
        var trimmed = il.DefineLabel();
        var substring = il.DefineLabel();
        var done = il.DefineLabel();
        var length = _types.GetProperty(_types.String, "Length").GetGetMethod()!;
        var character = _types.GetMethod(_types.String, "get_Chars", _types.Int32);
        var indexOf = _types.GetMethod(_types.String, "IndexOf", _types.Char);

        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, start);
        il.Emit(OpCodes.Ldloc, text);
        il.Emit(OpCodes.Callvirt, length);
        il.Emit(OpCodes.Stloc, end);

        il.MarkLabel(scanStart);
        il.Emit(OpCodes.Ldloc, start);
        il.Emit(OpCodes.Ldloc, end);
        il.Emit(OpCodes.Bge, trimmed);
        il.Emit(OpCodes.Ldstr, whitespace);
        il.Emit(OpCodes.Ldloc, text);
        il.Emit(OpCodes.Ldloc, start);
        il.Emit(OpCodes.Callvirt, character);
        il.Emit(OpCodes.Callvirt, indexOf);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Blt, scanEnd);
        il.Emit(OpCodes.Ldloc, start);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, start);
        il.Emit(OpCodes.Br, scanStart);

        il.MarkLabel(scanEnd);
        il.Emit(OpCodes.Ldloc, end);
        il.Emit(OpCodes.Ldloc, start);
        il.Emit(OpCodes.Ble, trimmed);
        il.Emit(OpCodes.Ldstr, whitespace);
        il.Emit(OpCodes.Ldloc, text);
        il.Emit(OpCodes.Ldloc, end);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Callvirt, character);
        il.Emit(OpCodes.Callvirt, indexOf);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Blt, trimmed);
        il.Emit(OpCodes.Ldloc, end);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stloc, end);
        il.Emit(OpCodes.Br, scanEnd);

        // Keep the original string when its boundaries are already correct.
        il.MarkLabel(trimmed);
        il.Emit(OpCodes.Ldloc, start);
        il.Emit(OpCodes.Brtrue, substring);
        il.Emit(OpCodes.Ldloc, end);
        il.Emit(OpCodes.Ldloc, text);
        il.Emit(OpCodes.Callvirt, length);
        il.Emit(OpCodes.Beq, done);
        il.MarkLabel(substring);
        il.Emit(OpCodes.Ldloc, text);
        il.Emit(OpCodes.Ldloc, start);
        il.Emit(OpCodes.Ldloc, end);
        il.Emit(OpCodes.Ldloc, start);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.String, "Substring", _types.Int32, _types.Int32));
        il.Emit(OpCodes.Stloc, text);
        il.MarkLabel(done);
    }

    private void EmitConvertToNumber(TypeBuilder typeBuilder, EmittedNumericCoercionRuntime numeric,
        AbstractNumberInputs peers, MethodInfo bigIntToNumber)
    {
        var method = (MethodBuilder)numeric.ConvertToNumber;

        var il = method.GetILGenerator();

        var nullLabel = il.DefineLabel();
        var undefinedLabel = il.DefineLabel();
        var doubleLabel = il.DefineLabel();
        var boolLabel = il.DefineLabel();
        var stringLabel = il.DefineLabel();
        var nanLabel = il.DefineLabel();

        // ECMA-262 7.1.4 ToNumber on object: ToPrimitive(value, "number") which
        // tries valueOf first, then toString. Without this, Number({valueOf:
        // () => 1}) returns NaN (object falls through to nan-label).
        // The shared hook walk includes array/arguments storage, callables,
        // Dates and wrappers; inherited intrinsic valueOf methods extract
        // boxed primitive values through their normal guest-visible calls.
        var argLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Stloc, argLocal);

        EmitNumericToPrimitive(il, peers, argLocal);

        // null => 0.0
        il.Emit(OpCodes.Ldloc, argLocal);
        il.Emit(OpCodes.Brfalse, nullLabel);

        // ECMA-262 21.1.1.1 → 7.1.4: Number(Symbol) throws TypeError. Without
        // this branch the value falls through to the "everything else → NaN"
        // tail, masking the spec-required throw.
        var notSymbolConvLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, argLocal);
        il.Emit(OpCodes.Isinst, peers.SymbolType);
        il.Emit(OpCodes.Brfalse, notSymbolConvLabel);
        GuestErrorEmitter.ThrowError(il, peers.CreateException, peers.TypeErrorCtor, "Cannot convert a Symbol value to a number");
        il.MarkLabel(notSymbolConvLabel);

        // ECMA-262 21.1.1.1 step 5: Number(BigInt) returns a Number with the
        // same mathematical value (rounded per 21.1.1.1.1 NumberFromBigInt).
        // System.Numerics.BigInteger has an explicit op_Explicit(BigInteger)
        // → double — use it. Don't throw (ToNumber's spec wants throw, but
        // ConvertToNumber backs the Number() constructor's spec which coerces).
        var notBigIntConvLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, argLocal);
        il.Emit(OpCodes.Isinst, _types.BigInteger);
        il.Emit(OpCodes.Brfalse, notBigIntConvLabel);
        il.Emit(OpCodes.Ldloc, argLocal);
        il.Emit(OpCodes.Unbox_Any, _types.BigInteger);
        il.Emit(OpCodes.Call, bigIntToNumber);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notBigIntConvLabel);

        // undefined => NaN
        il.Emit(OpCodes.Ldloc, argLocal);
        il.Emit(OpCodes.Isinst, peers.UndefinedType);
        il.Emit(OpCodes.Brtrue, undefinedLabel);

        // double => return as-is
        il.Emit(OpCodes.Ldloc, argLocal);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brtrue, doubleLabel);

        // bool => true:1.0, false:0.0
        il.Emit(OpCodes.Ldloc, argLocal);
        il.Emit(OpCodes.Isinst, _types.Boolean);
        il.Emit(OpCodes.Brtrue, boolLabel);

        // string => trim, empty→0, tryparse, else NaN
        il.Emit(OpCodes.Ldloc, argLocal);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Brtrue, stringLabel);

        // .NET interop: boxed non-double numerics (float, int, long, decimal, …)
        // arrive via @DotNetType calls. Convert them numerically rather than
        // falling through to NaN (EnsureDouble routes through this method).
        var notConvertibleLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, argLocal);
        il.Emit(OpCodes.Isinst, typeof(IConvertible));
        il.Emit(OpCodes.Brfalse, notConvertibleLabel);
        il.Emit(OpCodes.Ldloc, argLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Convert, "ToDouble", _types.Object));
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notConvertibleLabel);

        // everything else => NaN
        il.Emit(OpCodes.Br, nanLabel);

        // null case: return 0.0
        il.MarkLabel(nullLabel);
        il.Emit(OpCodes.Ldc_R8, 0.0);
        il.Emit(OpCodes.Ret);

        // undefined case: return NaN
        il.MarkLabel(undefinedLabel);
        il.Emit(OpCodes.Ldc_R8, double.NaN);
        il.Emit(OpCodes.Ret);

        // double case: unbox and return
        il.MarkLabel(doubleLabel);
        il.Emit(OpCodes.Ldloc, argLocal);
        il.Emit(OpCodes.Unbox_Any, _types.Double);
        il.Emit(OpCodes.Ret);

        // bool case: unbox, convert to float
        il.MarkLabel(boolLabel);
        il.Emit(OpCodes.Ldloc, argLocal);
        il.Emit(OpCodes.Unbox_Any, _types.Boolean);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Ret);

        // string case: trim, check empty, try parse
        il.MarkLabel(stringLabel);
        var trimmedLocal = il.DeclareLocal(_types.String);
        var resultLocal = il.DeclareLocal(_types.Double);
        il.Emit(OpCodes.Ldloc, argLocal);
        il.Emit(OpCodes.Castclass, _types.String);
        il.Emit(OpCodes.Stloc, trimmedLocal);
        EmitTrimNumericString(il, trimmedLocal);

        // if (trimmed.Length == 0) return 0.0
        var nonEmptyLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, trimmedLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.String, "Length")!.GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, nonEmptyLabel);
        il.Emit(OpCodes.Ldc_R8, 0.0);
        il.Emit(OpCodes.Ret);

        // ECMA-262 21.1.1.1 / 7.1.4: numeric string can be hex ("0x..."/"0X..."),
        // Infinity (already short-circuited by ToNumber), or float. Try hex first.
        il.MarkLabel(nonEmptyLabel);
        var notHexInConvLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, trimmedLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.String, "Length").GetGetMethod()!);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Blt, notHexInConvLabel);
        il.Emit(OpCodes.Ldloc, trimmedLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.String, "get_Chars", [_types.Int32])!);
        il.Emit(OpCodes.Ldc_I4, (int)'0');
        il.Emit(OpCodes.Bne_Un, notHexInConvLabel);
        il.Emit(OpCodes.Ldloc, trimmedLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.String, "get_Chars", [_types.Int32])!);
        il.Emit(OpCodes.Ldc_I4, 0x20);
        il.Emit(OpCodes.Or);
        il.Emit(OpCodes.Ldc_I4, (int)'x');
        il.Emit(OpCodes.Bne_Un, notHexInConvLabel);
        il.BeginExceptionBlock();
        il.Emit(OpCodes.Ldloc, trimmedLocal);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.String, "Substring", [_types.Int32])!);
        il.Emit(OpCodes.Ldc_I4, (int)System.Globalization.NumberStyles.HexNumber);
        il.Emit(OpCodes.Call, typeof(System.Globalization.CultureInfo).GetProperty("InvariantCulture")!.GetGetMethod()!);
        il.Emit(OpCodes.Call, typeof(long).GetMethod("Parse", [typeof(string), typeof(System.Globalization.NumberStyles), typeof(IFormatProvider)])!);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Stloc, resultLocal);
        il.BeginCatchBlock(_types.Exception);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldc_R8, double.NaN);
        il.Emit(OpCodes.Stloc, resultLocal);
        il.EndExceptionBlock();
        il.Emit(OpCodes.Ldloc, resultLocal);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(notHexInConvLabel);
        // ECMA-262: "0b"/"0B" → binary, "0o"/"0O" → octal literal parsing.
        EmitParsePrefixedInt(il, trimmedLocal, resultLocal, 'b', 2);
        EmitParsePrefixedInt(il, trimmedLocal, resultLocal, 'o', 8);

        // ECMA-262 7.1.4: only the case-sensitive forms "Infinity", "+Infinity",
        // "-Infinity" are valid Infinity literals. .NET's Double.TryParse
        // (NumberStyles.Float) accepts "infinity"/"INFINITY"/etc case-
        // insensitively — must reject those before TryParse runs.
        var notCiInfLabel = il.DefineLabel();
        // Exact case-sensitive forms first → return ±Infinity.
        var trimEqInfLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, trimmedLocal);
        il.Emit(OpCodes.Ldstr, "Infinity");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, trimEqInfLabel);
        il.Emit(OpCodes.Ldc_R8, double.PositiveInfinity);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(trimEqInfLabel);
        var trimEqPlusInfLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, trimmedLocal);
        il.Emit(OpCodes.Ldstr, "+Infinity");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, trimEqPlusInfLabel);
        il.Emit(OpCodes.Ldc_R8, double.PositiveInfinity);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(trimEqPlusInfLabel);
        var trimEqMinusInfLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, trimmedLocal);
        il.Emit(OpCodes.Ldstr, "-Infinity");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, trimEqMinusInfLabel);
        il.Emit(OpCodes.Ldc_R8, double.NegativeInfinity);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(trimEqMinusInfLabel);
        // Now reject any string that contains "infinity" case-insensitively
        // (since the exact-case forms have already been short-circuited).
        // Use String.Contains(string, StringComparison) — net8+ overload.
        il.Emit(OpCodes.Ldloc, trimmedLocal);
        il.Emit(OpCodes.Ldstr, "infinity");
        il.Emit(OpCodes.Ldc_I4_5); // StringComparison.OrdinalIgnoreCase
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.String, "Contains", [_types.String, typeof(StringComparison)])!);
        il.Emit(OpCodes.Brfalse, notCiInfLabel);
        // Case-insensitive but not exact → NaN.
        il.Emit(OpCodes.Ldc_R8, double.NaN);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notCiInfLabel);

        // Whitespace has already been handled by the ECMAScript policy above.
        il.Emit(OpCodes.Ldloc, trimmedLocal);
        il.Emit(OpCodes.Ldc_I4, (int)(System.Globalization.NumberStyles.AllowLeadingSign
            | System.Globalization.NumberStyles.AllowDecimalPoint
            | System.Globalization.NumberStyles.AllowExponent));
        il.Emit(OpCodes.Call, typeof(System.Globalization.CultureInfo).GetProperty("InvariantCulture")!.GetGetMethod()!);
        il.Emit(OpCodes.Ldloca, resultLocal);
        il.Emit(OpCodes.Call, typeof(double).GetMethod("TryParse", [typeof(string), typeof(System.Globalization.NumberStyles), typeof(IFormatProvider), typeof(double).MakeByRefType()])!);
        var parseSuccessLabel = il.DefineLabel();
        il.Emit(OpCodes.Brtrue, parseSuccessLabel);
        // parse failed => NaN
        il.Emit(OpCodes.Ldc_R8, double.NaN);
        il.Emit(OpCodes.Ret);
        // parse succeeded => return result
        il.MarkLabel(parseSuccessLabel);
        il.Emit(OpCodes.Ldloc, resultLocal);
        il.Emit(OpCodes.Ret);

        // NaN fallback
        il.MarkLabel(nanLabel);
        il.Emit(OpCodes.Ldc_R8, double.NaN);
        il.Emit(OpCodes.Ret);
    }

    private void EmitIsTruthy(TypeBuilder typeBuilder, EmittedBooleanRuntime booleans, Type undefinedType)
    {
        // Signature forward-declared by DefineRuntimeClassPhase1 so $RegExp
        // (which emits before $Runtime's body) can call it; reuse that slot.
        var method = (MethodBuilder)booleans.IsTruthy;

        var il = method.GetILGenerator();
        var falseLabel = il.DefineLabel();
        var checkBool = il.DefineLabel();
        var checkDouble = il.DefineLabel();
        var checkString = il.DefineLabel();
        var checkBigInt = il.DefineLabel();
        var trueLabel = il.DefineLabel();

        // null => false
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, falseLabel);

        // undefined => false
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, undefinedType);
        il.Emit(OpCodes.Brtrue, falseLabel);

        // bool => return value
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Boolean);
        il.Emit(OpCodes.Brtrue, checkBool);

        // double => check for 0 and NaN
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brtrue, checkDouble);

        // string => check for empty
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Brtrue, checkString);

        // bigint => 0n is falsy (ToBoolean(bigint): false iff zero)
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.BigInteger);
        il.Emit(OpCodes.Brtrue, checkBigInt);

        // everything else => true
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);

        // Check bool value
        il.MarkLabel(checkBool);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Unbox_Any, _types.Boolean);
        il.Emit(OpCodes.Ret);

        // Check double: 0 and NaN are falsy
        il.MarkLabel(checkDouble);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Unbox_Any, _types.Double);
        var dLocal = il.DeclareLocal(_types.Double);
        il.Emit(OpCodes.Stloc, dLocal);
        // Check if d == 0
        il.Emit(OpCodes.Ldloc, dLocal);
        il.Emit(OpCodes.Ldc_R8, 0.0);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Brtrue, falseLabel);
        // Check if d is NaN (NaN != NaN)
        il.Emit(OpCodes.Ldloc, dLocal);
        il.Emit(OpCodes.Ldloc, dLocal);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Brfalse, falseLabel); // If d != d, it's NaN
        // Not 0 and not NaN => truthy
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);

        // Check string: empty is falsy
        il.MarkLabel(checkString);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.String);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "get_Length"));
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Cgt);
        il.Emit(OpCodes.Ret);

        // Check bigint: truthy iff non-zero (value != BigInteger.Zero).
        il.MarkLabel(checkBigInt);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Unbox_Any, _types.BigInteger);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.BigInteger, "get_Zero"));
        il.Emit(OpCodes.Call, _types.GetMethod(_types.BigInteger, "op_Inequality", _types.BigInteger, _types.BigInteger));
        il.Emit(OpCodes.Ret);

        il.MarkLabel(falseLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
    }
}
