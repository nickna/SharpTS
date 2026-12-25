using System.Collections.Frozen;
using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Parsing;
using TSTypeInfo = SharpTS.TypeSystem.TypeInfo;

namespace SharpTS.Compilation;

/// <summary>
/// Property and field handling for class compilation.
/// </summary>
public partial class ILCompiler
{
    // A guest Promise may be a Task<object> or a $Promise, regardless of
    // its fulfillment type. Store the original reference in every field
    // representation, including when only the annotation is available.
    private Type MapFieldStorage(string annotation, TSTypeInfo? type = null) => type switch
    {
        TSTypeInfo.Promise => _types.Object,
        TSTypeInfo.Union union when union.FlattenedTypes.Any(t => t is TSTypeInfo.Promise) => _types.Object,
        // Without checker information, only primitive annotations have
        // a known CLR representation suitable for a guest field.
        null => PrimitiveTypeMappings.StringToClrType.GetValueOrDefault(annotation, _types.Object),
        _ => _typeMapper.MapTypeInfoStrict(type)
    };

    /// <summary>
    /// Gets the .NET type for a field based on its TypeScript type annotation.
    /// Uses TypeInfo from TypeMap for accurate type resolution (including typed arrays).
    /// </summary>
    /// <param name="field">The field statement</param>
    /// <param name="className">The class name to look up field types from TypeMap</param>
    /// <param name="classGenericParams">Optional generic type parameters for the class</param>
    private Type GetFieldType(Stmt.Field field, string? className = null, GenericTypeParameterBuilder[]? classGenericParams = null)
    {
        if (field.TypeAnnotation == null)
            return typeof(object);

        // Check if the type annotation is a generic type parameter
        if (classGenericParams != null)
        {
            var param = classGenericParams.FirstOrDefault(p => p.Name == field.TypeAnnotation);
            if (param != null)
            {
                return param; // Return the GenericTypeParameterBuilder as the type
            }
        }

        // Try to get typed field info from TypeMap for accurate typing
        if (className != null)
        {
            var classType = _typeMap.GetClassType(className);
            if (classType != null && classType.FieldTypes.TryGetValue(field.Name.Lexeme, out var fieldTypeInfo))
            {
                // Undefined is an emitted singleton, not CLR null. Even reference types
                // and Nullable<T> cannot store that singleton alongside the declared value.
                if (fieldTypeInfo is TSTypeInfo.Union { ContainsUndefined: true })
                    return _types.Object;

                var mapped = MapFieldStorage(field.TypeAnnotation, fieldTypeInfo);
                // Guest callables use $TSFunction rather than CLR Delegate storage. Concrete
                // CLR delegate types retain their own interop signatures and conversion policy.
                if (mapped == _types.Delegate)
                    return _types.Object;
                // A field whose runtime value is a dynamic $TSDate/$RegExp/$Array/$Map/$Set — mapped
                // strictly to DateTime/Regex/List<T>/Dictionary/HashSet — must use an object backing
                // field: the runtime value is not a CLR instance of that type, so a typed field throws
                // InvalidCastException on store/read (e.g. a `d: Date` parameter-property storing a
                // $TSDate). This generalizes the original typed-array carve-out to the whole dynamic
                // family; other mapped field types stay typed. (#573)
                if (!_typeMapper.IsDynamicRuntimeType(mapped))
                {
                    return mapped;
                }
            }
        }

        return MapFieldStorage(field.TypeAnnotation);
    }

    /// <summary>
    /// Defines a real .NET property with backing field for an instance field.
    /// The property uses typed backing field internally but exposes object-typed
    /// getter/setter for compatibility with existing emission code.
    /// </summary>
    /// <param name="typeBuilder">The type builder for the class</param>
    /// <param name="className">The class name</param>
    /// <param name="field">The field statement</param>
    /// <param name="classGenericParams">Optional generic type parameters for the class</param>
    private void DefineInstanceProperty(TypeBuilder typeBuilder, string className, Stmt.Field field, GenericTypeParameterBuilder[]? classGenericParams = null)
    {
        string fieldName = field.Name.Lexeme;
        string pascalName = GetClassRegistry().OwnGuestFieldPropertyName(typeBuilder, GetNominalClassDeclaration(typeBuilder)?.Fields ?? [], fieldName);
        Type propertyType = GetFieldType(field, className, classGenericParams);

        // Track as declared property (using PascalCase for .NET interop)
        _typedInterop.DeclaredPropertyNames[className].Add(pascalName);
        _typedInterop.PropertyTypes[className][pascalName] = propertyType;

        if (field.IsReadonly)
        {
            _typedInterop.ReadonlyPropertyNames[className].Add(pascalName);
        }

        // Define private backing field with __ prefix to avoid conflicts
        // Uses the actual typed field for efficiency
        var backingField = typeBuilder.DefineField(
            $"__{pascalName}",
            propertyType,
            FieldAttributes.Private
        );
        _typedInterop.PropertyBackingFields[className][pascalName] = backingField;

        // Apply field-level decorators as .NET attributes
        if (_decoratorMode != DecoratorMode.None)
        {
            ApplyFieldDecorators(field, backingField);
        }

        // Define the property with PascalCase name (for C# interop)
        var property = typeBuilder.DefineProperty(
            pascalName,
            PropertyAttributes.None,
            propertyType,
            null
        );
        _typedInterop.ClassProperties[className][pascalName] = property;

        // Define getter method - returns actual property type for proper C# interop
        var getter = typeBuilder.DefineMethod(
            $"get_{pascalName}",
            MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig | MethodAttributes.Virtual,
            propertyType,  // Return actual type for C# interop
            Type.EmptyTypes
        );

        // Field tokens inside a generic type's methods must reference the instantiated
        // form (Stack<!T>::field), not the open TypeDef — see EmitterTypeHelpers.SelfFieldReference
        var backingFieldRef = EmitterTypeHelpers.SelfFieldReference(backingField);

        var getterIL = getter.GetILGenerator();
        getterIL.Emit(OpCodes.Ldarg_0);                // this
        getterIL.Emit(OpCodes.Ldfld, backingFieldRef); // this.__fieldName (typed value)
        getterIL.Emit(OpCodes.Ret);                    // Return typed value directly

        property.SetGetMethod(getter);

        // Track getter for direct dispatch (using PascalCase key)
        if (!_classes.InstanceGetters.TryGetValue(className, out var classGetters))
        {
            classGetters = [];
            _classes.InstanceGetters[className] = classGetters;
        }
        classGetters[pascalName] = getter;

        // Define setter method - accepts actual property type for proper C# interop
        // For readonly fields: define the setter but don't register it for direct dispatch,
        // so type-checked code won't allow setting, but constructor can via runtime reflection
        {
            var setter = typeBuilder.DefineMethod(
                $"set_{pascalName}",
                MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig | MethodAttributes.Virtual,
                typeof(void),    // Standard setter returns void
                [propertyType]   // Accept actual type for C# interop
            );

            var setterIL = setter.GetILGenerator();
            setterIL.Emit(OpCodes.Ldarg_0);          // this
            setterIL.Emit(OpCodes.Ldarg_1);          // value (already typed)
            setterIL.Emit(OpCodes.Stfld, backingFieldRef);  // this.__fieldName = value
            if (_observableFieldOwners.Contains(typeBuilder)
                || propertyType == _types.Double || propertyType == _types.Boolean || propertyType == _types.String)
                EmitClearGuestFieldOverride(setterIL, _classes.InstanceFieldsField[className], fieldName);
            EmitObservableFieldWrite(setterIL, typeBuilder, fieldName);
            setterIL.Emit(OpCodes.Ret);
            if (field.ComputedKey == null)
                DefineGuestDataField(typeBuilder, field, propertyType, backingField, getter, setter);

            // Only link to PropertyBuilder for non-readonly (C# interop visibility)
            if (!field.IsReadonly)
            {
                property.SetSetMethod(setter);
            }

            // Track setter for direct dispatch ONLY for non-readonly fields (using PascalCase key)
            // This enforces readonly semantics at compile-time while allowing
            // constructor assignment via runtime SetFieldsProperty
            if (!field.IsReadonly)
            {
                if (!_classes.InstanceSetters.TryGetValue(className, out var classSetters))
                {
                    classSetters = [];
                    _classes.InstanceSetters[className] = classSetters;
                }
                classSetters[pascalName] = setter;
            }
        }
    }

    /// <summary>
    /// Emits IL to convert the value on the stack to the target type.
    /// </summary>
    private static void EmitTypeConversion(ILGenerator il, ILEmitter emitter, Expr source, Type targetType)
    {
        if (targetType == typeof(object))
        {
            // Need to box value types
            emitter.EmitBoxIfNeeded(source);
        }
        else if (targetType == typeof(double))
        {
            // Ensure we have a double on the stack
            emitter.EnsureDouble();
        }
        else if (targetType == typeof(bool))
        {
            // Ensure we have a bool on the stack
            emitter.EnsureBoolean();
        }
        else if (targetType == typeof(string))
        {
            // Strings don't need conversion from string
            // But may need conversion from object
            emitter.EnsureString();
        }
        else if (targetType.IsValueType || targetType.IsGenericParameter)
        {
            // For other value types, try to unbox
            emitter.EmitBoxIfNeeded(source);
            il.Emit(OpCodes.Unbox_Any, targetType);
        }
        else
        {
            // Reference types - box if needed then cast
            emitter.EmitBoxIfNeeded(source);
            if (targetType != typeof(object))
            {
                il.Emit(OpCodes.Castclass, targetType);
            }
        }
    }
}
