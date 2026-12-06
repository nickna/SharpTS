using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation.Emitters;

/// <summary>
/// Emitter strategy for Object static method calls.
/// Handles Object.keys(), Object.values(), Object.entries().
/// </summary>
public sealed class ObjectStaticEmitter : IStaticTypeEmitterStrategy
{
    /// <summary>
    /// Attempts to emit IL for an Object static method call.
    /// </summary>
    public bool TryEmitStaticCall(IEmitterContext emitter, string methodName, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        bool takesPropertyKey = methodName == "getOwnPropertyDescriptor";
        bool expandEnumerationArgs = methodName is "keys" or "values" or "entries"
            && (arguments.Count != 1 || arguments[0] is Expr.Spread);
        if (takesPropertyKey || expandEnumerationArgs)
        {
            var method = methodName switch
            {
                "keys" => ctx.Runtime!.ObjectKeys.Keys,
                "values" => ctx.Runtime!.ObjectOperations.Values,
                "entries" => ctx.Runtime!.ObjectOperations.Entries,
                _ => ctx.Runtime!.ObjectDescriptors.GetOwnPropertyDescriptorValueForm
            };
            if (arguments.Any(argument => argument is Expr.Spread))
            {
                emitter.EmitArgsArrayWithSpread(arguments);
                var values = il.DeclareLocal(ctx.Types.ObjectArray);
                il.Emit(OpCodes.Stloc, values);
                void EmitArgument(int index)
                {
                    var present = il.DefineLabel();
                    var done = il.DefineLabel();
                    il.Emit(OpCodes.Ldloc, values);
                    il.Emit(OpCodes.Ldlen);
                    il.Emit(OpCodes.Conv_I4);
                    il.Emit(OpCodes.Ldc_I4, index);
                    il.Emit(OpCodes.Bgt, present);
                    il.Emit(OpCodes.Ldsfld, ctx.Runtime!.Sentinels.UndefinedInstance);
                    il.Emit(OpCodes.Br, done);
                    il.MarkLabel(present);
                    il.Emit(OpCodes.Ldloc, values);
                    il.Emit(OpCodes.Ldc_I4, index);
                    il.Emit(OpCodes.Ldelem_Ref);
                    il.MarkLabel(done);
                }
                EmitArgument(0);
                if (takesPropertyKey) EmitArgument(1);
                il.Emit(OpCodes.Call, method);
                return true;
            }
            // Finish argument expressions before ToObject, preserving their
            // values across an await in a later argument. The public entry
            // rejects nullish targets before converting the property key.
            var target = arguments.Count > 0 ? emitter.SpillBoxedArg(arguments[0]) : null;
            var key = takesPropertyKey && arguments.Count > 1 ? emitter.SpillBoxedArg(arguments[1]) : null;
            for (int index = takesPropertyKey ? 2 : 1; index < arguments.Count; index++)
            {
                emitter.EmitExpression(arguments[index]);
                emitter.EmitBoxIfNeeded(arguments[index]);
                il.Emit(OpCodes.Pop);
            }
            if (target is not null) il.Emit(OpCodes.Ldloc, target);
            else il.Emit(OpCodes.Ldsfld, ctx.Runtime!.Sentinels.UndefinedInstance);
            if (takesPropertyKey)
            {
                if (key is not null) il.Emit(OpCodes.Ldloc, key);
                else il.Emit(OpCodes.Ldsfld, ctx.Runtime!.Sentinels.UndefinedInstance);
            }
            il.Emit(OpCodes.Call, method);
            return true;
        }

        // Closed non-escaping record (#1506): Object.keys(o) needs a fresh mutable result, but it
        // does not need to box/materialize o or enter GetKeys' descriptor/reflection dispatch. Shape
        // field order is the proven enumerable string-key order for this restricted record domain.
        if (methodName == "keys" && arguments is [Expr.Variable receiver]
            && ctx.TryGetPromotedObjectLocal(receiver.Name.Lexeme) is { } promoted)
        {
            il.Emit(OpCodes.Ldsfld, promoted.Shape.KeyMetadataField);
            il.Emit(OpCodes.Newobj, ctx.Types.GetConstructor(
                ctx.Types.ListOfObject, ctx.Types.IEnumerableOfObject));
            return true;
        }

        // Object methods take exactly one argument. The first arg is pushed
        // by the shared prologue below. Object.is is the exception — missing
        // arg1 should default to undefined (not null) so Object.is() returns
        // true (SameValue(undefined, undefined)) per ECMA-262 §20.1.2.13.
        if (arguments.Count > 0)
        {
            emitter.EmitExpression(arguments[0]);
            emitter.EmitBoxIfNeeded(arguments[0]);
        }
        else if (methodName == "is")
        {
            il.Emit(OpCodes.Ldsfld, ctx.Runtime!.Sentinels.UndefinedInstance);
        }
        else
        {
            il.Emit(OpCodes.Ldnull);
        }

        switch (methodName)
        {
            case "keys":
                il.Emit(OpCodes.Call, ctx.Runtime!.ObjectKeys.Keys);
                return true;
            case "values":
                il.Emit(OpCodes.Call, ctx.Runtime!.ObjectOperations.Values);
                return true;
            case "entries":
                il.Emit(OpCodes.Call, ctx.Runtime!.ObjectOperations.Entries);
                return true;
            case "fromEntries":
                // Load Symbol.iterator and runtime type for IterateToList
                il.Emit(OpCodes.Ldsfld, ctx.Runtime!.Symbols.Iterator);
                il.Emit(OpCodes.Ldtoken, ctx.Runtime!.RuntimeClass.Type);
                il.Emit(OpCodes.Call, ctx.Types.TypeGetTypeFromHandle);
                il.Emit(OpCodes.Call, ctx.Runtime!.ObjectOperations.FromEntries);
                return true;
            case "hasOwn":
                // hasOwn takes 2 arguments: obj and key
                // First argument is already on the stack, emit second argument
                if (arguments.Count > 1)
                {
                    emitter.EmitExpression(arguments[1]);
                    emitter.EmitBoxIfNeeded(arguments[1]);
                }
                else
                {
                    il.Emit(OpCodes.Ldnull);
                }
                il.Emit(OpCodes.Call, ctx.Runtime!.ObjectOwnProperties.HasOwn);
                // Box the bool result for consistency with other methods
                il.Emit(OpCodes.Box, typeof(bool));
                return true;
            case "is":
                // is takes 2 arguments: value1 and value2
                // First argument is already on the stack, emit second argument.
                // ECMA-262: missing arg2 → undefined (NOT null). Object.is(null)
                // is SameValue(null, undefined) which is false (different types).
                if (arguments.Count > 1)
                {
                    emitter.EmitExpression(arguments[1]);
                    emitter.EmitBoxIfNeeded(arguments[1]);
                }
                else
                {
                    il.Emit(OpCodes.Ldsfld, ctx.Runtime!.Sentinels.UndefinedInstance);
                }
                il.Emit(OpCodes.Call, ctx.Runtime!.ObjectOperations.Is);
                // Box the bool result for consistency with other methods
                il.Emit(OpCodes.Box, typeof(bool));
                return true;
            case "assign":
                // Object.assign(target, ...sources)
                // First argument (target) is already on the stack
                // Create a List<object> for all source arguments
                var listType = typeof(List<object?>);
                var listCtor = listType.GetConstructor(Type.EmptyTypes)!;
                var listAdd = listType.GetMethod("Add")!;

                // Create the sources list
                il.Emit(OpCodes.Newobj, listCtor);

                // Add each source argument to the list
                for (int i = 1; i < arguments.Count; i++)
                {
                    il.Emit(OpCodes.Dup);  // Duplicate list reference
                    emitter.EmitExpression(arguments[i]);
                    emitter.EmitBoxIfNeeded(arguments[i]);
                    il.Emit(OpCodes.Callvirt, listAdd);
                }

                il.Emit(OpCodes.Call, ctx.Runtime!.ObjectOperations.Assign);
                return true;
            case "freeze":
                // Object.freeze(obj) - freezes the object and returns it
                il.Emit(OpCodes.Call, ctx.Runtime!.ObjectState.Freeze);
                return true;
            case "seal":
                // Object.seal(obj) - seals the object and returns it
                il.Emit(OpCodes.Call, ctx.Runtime!.ObjectState.Seal);
                return true;
            case "isFrozen":
                // Object.isFrozen(obj) - returns true if the object is frozen
                il.Emit(OpCodes.Call, ctx.Runtime!.ObjectState.IsFrozen);
                il.Emit(OpCodes.Box, typeof(bool));
                return true;
            case "isSealed":
                // Object.isSealed(obj) - returns true if the object is sealed
                il.Emit(OpCodes.Call, ctx.Runtime!.ObjectState.IsSealed);
                il.Emit(OpCodes.Box, typeof(bool));
                return true;
            case "defineProperty":
                // Object.defineProperty(obj, prop, descriptor) - defines a property
                // First argument (obj) is already on the stack
                // Emit second argument (property name)
                if (arguments.Count > 1)
                {
                    emitter.EmitExpression(arguments[1]);
                    emitter.EmitBoxIfNeeded(arguments[1]);
                }
                else
                {
                    il.Emit(OpCodes.Ldnull);
                }
                // Emit third argument (descriptor)
                if (arguments.Count > 2)
                {
                    emitter.EmitExpression(arguments[2]);
                    emitter.EmitBoxIfNeeded(arguments[2]);
                }
                else
                {
                    il.Emit(OpCodes.Ldnull);
                }
                il.Emit(OpCodes.Call, ctx.Runtime!.ObjectDescriptors.DefineProperty);
                return true;
            case "getOwnPropertyNames":
                // Object.getOwnPropertyNames(obj) - gets all own property names
                il.Emit(OpCodes.Call, ctx.Runtime!.ObjectKeys.Names);
                return true;
            case "create":
                // Object.create(proto, propertiesObject?) - creates a new object with prototype
                // First argument (proto) is already on the stack
                // Emit second argument (propertiesObject) - optional. ECMA-262
                // §20.1.2.2 step 3 distinguishes Properties === undefined (skip)
                // from Properties === null (TypeError via ObjectDefineProperties).
                // Push $Undefined.Instance for the missing-arg case so the
                // runtime can apply the correct branch.
                if (arguments.Count > 1)
                {
                    emitter.EmitExpression(arguments[1]);
                    emitter.EmitBoxIfNeeded(arguments[1]);
                }
                else
                {
                    il.Emit(OpCodes.Ldsfld, ctx.Runtime!.Sentinels.UndefinedInstance);
                }
                il.Emit(OpCodes.Call, ctx.Runtime!.ObjectPrototypes.Create);
                return true;
            case "preventExtensions":
                // Object.preventExtensions(obj) - prevents adding new properties
                il.Emit(OpCodes.Call, ctx.Runtime!.ObjectState.PreventExtensions);
                return true;
            case "isExtensible":
                // Object.isExtensible(obj) - returns whether object can have new properties
                il.Emit(OpCodes.Call, ctx.Runtime!.ObjectState.IsExtensible);
                il.Emit(OpCodes.Box, typeof(bool));
                return true;
            case "getOwnPropertySymbols":
                // Object.getOwnPropertySymbols(obj) - returns array of symbol-keyed properties
                il.Emit(OpCodes.Call, ctx.Runtime!.ObjectKeys.Symbols);
                return true;
            case "getPrototypeOf":
                // Object.getPrototypeOf(obj) - returns the prototype
                il.Emit(OpCodes.Call, ctx.Runtime!.ObjectPrototypes.GetPrototypeOf);
                return true;
            case "setPrototypeOf":
                // Object.setPrototypeOf(obj, proto) - sets the prototype
                // First argument (obj) is already on the stack
                // Emit second argument (proto)
                if (arguments.Count > 1)
                {
                    emitter.EmitExpression(arguments[1]);
                    emitter.EmitBoxIfNeeded(arguments[1]);
                }
                else
                {
                    // A missing prototype argument is undefined, not null;
                    // Object.setPrototypeOf({}, undefined) must reject it.
                    il.Emit(OpCodes.Ldsfld, ctx.Runtime!.Sentinels.UndefinedInstance);
                }
                il.Emit(OpCodes.Call, ctx.Runtime!.ObjectPrototypes.SetPrototypeOf);
                return true;
            case "groupBy":
                // Object.groupBy(iterable, callback) - groups elements by callback return
                // First argument (iterable) is already on the stack
                if (arguments.Count > 1)
                {
                    emitter.EmitExpression(arguments[1]);
                    emitter.EmitBoxIfNeeded(arguments[1]);
                }
                else
                {
                    il.Emit(OpCodes.Ldnull);
                }
                il.Emit(OpCodes.Call, ctx.Runtime!.ObjectOperations.GroupBy);
                return true;
            case "defineProperties":
                // Object.defineProperties(obj, props) - defines multiple properties
                // First argument (obj) is already on the stack
                if (arguments.Count > 1)
                {
                    emitter.EmitExpression(arguments[1]);
                    emitter.EmitBoxIfNeeded(arguments[1]);
                }
                else
                {
                    il.Emit(OpCodes.Ldnull);
                }
                il.Emit(OpCodes.Call, ctx.Runtime!.ObjectDescriptors.DefineProperties);
                return true;
            case "getOwnPropertyDescriptors":
                // Object.getOwnPropertyDescriptors(obj) - gets all property descriptors
                // First argument (obj) is already on the stack
                il.Emit(OpCodes.Call, ctx.Runtime!.ObjectDescriptors.GetOwnPropertyDescriptors);
                return true;
            default:
                // Pop the argument we pushed and return false
                il.Emit(OpCodes.Pop);
                return false;
        }
    }

    /// <summary>
    /// Object has no static properties.
    /// </summary>
    public bool TryEmitStaticPropertyGet(IEmitterContext emitter, string propertyName)
    {
        var ctx = emitter.Context;
        var runtime = ctx.Runtime!;
        var il = ctx.IL;

        // Route static property reads through the value-form runtime lookup.
        // It checks PDS shadows before intrinsic members, so assignments such
        // as `Object.keys = replacement` become observable while retaining the
        // identity-stable wrappers used for untouched built-ins.
        il.Emit(OpCodes.Ldtoken, ctx.Types.Object);
        il.Emit(OpCodes.Call, ctx.Types.GetMethod(ctx.Types.Type, "GetTypeFromHandle")!);
        il.Emit(OpCodes.Ldstr, propertyName);
        il.Emit(OpCodes.Call, runtime.ObjectRead.Property);
        return true;
    }

    // Keep typeof's built-in-method shortcut from classifying Object's
    // non-callable constructor metadata as functions.
    public bool HasStaticProperty(string memberName) => memberName is
        "prototype" or "length" or "name";

}
