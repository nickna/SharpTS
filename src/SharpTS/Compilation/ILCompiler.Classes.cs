using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Parsing;
using TSTypeInfo = SharpTS.TypeSystem.TypeInfo;

namespace SharpTS.Compilation;

/// <summary>
/// Class definition and method emission for the IL compiler.
///
/// This partial class is split across multiple files:
/// - ILCompiler.Classes.cs: Core class definition (DefineClass, type mapping, type argument resolution)
/// - ILCompiler.Classes.ClassExpressions.cs: Class expression types, methods, and emission
/// - ILCompiler.Classes.HasFields.cs: $IHasFields interface method definition and emission
/// - ILCompiler.Classes.Properties.cs: Property/field handling
/// - ILCompiler.Classes.Methods.cs: Instance method definition and emission
/// - ILCompiler.Classes.Static.cs: Static methods and static constructor
/// - ILCompiler.Classes.Constructors.cs: Constructor emission
/// - ILCompiler.Classes.Accessors.cs: Getter/setter accessors
/// </summary>
public partial class ILCompiler
{
    private readonly struct ClassNamespaceScope : IDisposable
    {
        private readonly ILCompiler _compiler;
        private readonly string? _previous;

        public ClassNamespaceScope(ILCompiler compiler, Stmt.Class declaration)
        {
            _compiler = compiler;
            _previous = compiler._currentNamespacePath;
            compiler._currentNamespacePath = compiler._classes.DeclarationNamespaces.GetValueOrDefault(declaration);
        }

        public void Dispose() => _compiler._currentNamespacePath = _previous;
    }

    private static void MarkJsVariadicConstructor(ConstructorBuilder constructor)
    {
        var parameter = constructor.DefineParameter(
            1, ParameterAttributes.None, "__jsArgs");
        var paramArrayCtor = typeof(ParamArrayAttribute).GetConstructor(Type.EmptyTypes)!;
        parameter.SetCustomAttribute(paramArrayCtor, CustomAttributeEncoder.EmptyBlob);
    }

    private void DefineClass(Stmt.Class classStmt)
    {
        _classes.Declarations.Add(classStmt);
        RegisterLiveSuperConstruction(classStmt, _typeMap.GetClassType(classStmt));
        if (ClassConstructorMayReplace(classStmt.Methods) && _typeMap.GetClassType(classStmt) is { } replacementClass)
            _typeMapper.RegisterDynamicClassInstance(replacementClass.Core.DeclarationId);
        if (TryDefineRuntimeClassDeclaration(classStmt)) return;
        var ctx = GetDefinitionContext();

        // Get qualified class name (includes module prefix and .NET namespace if set)
        string qualifiedClassName = GetQualifiedClassDeclarationName(classStmt);

        var checkedClass = _typeMap.GetClassType(classStmt);
        if (_currentNamespacePath is not null)
            qualifiedClassName = ctx.GetRawQualifiedName(
                $"$nsclass_{_currentNamespacePath.Replace('.', '_')}_{checkedClass?.Core.DeclarationId}_{classStmt.Name.Lexeme}");
        void RecordClassIdentity()
        {
            _classes.DeclarationNames[classStmt] = qualifiedClassName;
            _classes.DeclarationNamespaces[classStmt] = _currentNamespacePath;
            _classes.ScopedNames[(_modules.CurrentPath, _currentNamespacePath, classStmt.Name.Lexeme)] = qualifiedClassName;
            if (checkedClass is not null)
            {
                _classes.CheckedDeclarationNames[checkedClass.Core.DeclarationId] = qualifiedClassName;
                _typeMapper.RegisterCheckedClassName(checkedClass.Core.DeclarationId, qualifiedClassName);
                _typeMap.SetClassType(qualifiedClassName, checkedClass);
            }
        }
        RecordClassIdentity();

        // Track simple name -> module mapping for later lookups
        if (_modules.CurrentPath != null && _currentNamespacePath is null && !_classes.BlockScopedNames.ContainsKey(classStmt))
        {
            _modules.ClassToModule[classStmt.Name.Lexeme] = _modules.CurrentPath;
        }

        // Check for @DotNetType decorator - external .NET type mapping
        string? dotNetTypeName = GetDotNetTypeMapping(classStmt);
        if (dotNetTypeName != null)
        {
            // Resolve ordinary and constructed-generic friendly names through the same parser
            // interpreter mode and dotnet: imports use.
            Type? externalType = Runtime.DotNet.DotNetTypeRegistry.ResolveFriendly(
                dotNetTypeName, TryResolveExternalType);

            if (externalType != null)
            {
                // Register both aliases with the single external metadata owner.
                _typeMapper.RegisterExternalType(qualifiedClassName, externalType);
                _typeMapper.RegisterExternalType(classStmt.Name.Lexeme, externalType);

                // Collect @DotNetOverload hints so external-call emission can disambiguate.
                var hints = GetOverloadHints(classStmt);
                if (hints.Count > 0)
                {
                    _typeMapper.RegisterOverloadHints(externalType, hints);
                }
            }
            else
            {
                // Warning: type not found but continue compilation
                AddWarning($"External .NET type '{dotNetTypeName}' not found in loaded assemblies.");
            }

            // Skip DefineType - don't emit TypeBuilder for external types
            return;
        }

        // Ambient declarations describe types but have no runtime class or emitted bodies.
        // Decorated external mappings above still participate in type resolution.
        if (!EmitsSourceClassBody(classStmt))
            return;

        if (_nativeSourceTypeNames is not null)
        {
            qualifiedClassName = _nativeSourceTypeNames.Declare(classStmt, qualifiedClassName,
                !_classes.BlockScopedNames.ContainsKey(classStmt) && _currentNamespacePath is null);
            RecordClassIdentity();
        }

        // Plain methods need the same shared function environment as free functions when a nested
        // closure captures a method-local binding.
        RegisterSyncMethodFunctionDisplayClasses(classStmt.Methods, qualifiedClassName);

        // Register live function storage for captured locals in sync/async, instance/static generator
        // methods before Phase 5's PropagateFunctionDCRequirements runs. Skipped for external
        // (@DotNetType) classes, which return above without an emitted body.
        RegisterGeneratorMethodFunctionDisplayClasses(classStmt, qualifiedClassName);

        // Same, for async (non-generator) methods whose nested sync arrow writes a captured method local,
        // before Phase 5's PropagateFunctionDCRequirements runs.
        RegisterAsyncMethodFunctionDisplayClasses(classStmt.Methods, qualifiedClassName);

        // Set TypeAttributes.Abstract if the class is abstract
        TypeAttributes typeAttrs = TypeAttributes.Public | TypeAttributes.Class;
        if (classStmt.IsAbstract)
        {
            typeAttrs |= TypeAttributes.Abstract;
        }

        // Resolve superclass name for tracking (before creating TypeBuilder)
        string? qualifiedSuperclassName = null;
        if (classStmt.SuperclassExpr != null)
        {
            string? superclassLeaf = Expr.GetSuperclassLeafName(classStmt.SuperclassExpr);
            if (superclassLeaf != null)
                qualifiedSuperclassName = ctx.ResolveClassName(superclassLeaf);
        }

        // Create TypeBuilder initially without parent - we'll set it after defining generic params
        // This is necessary because the base type may reference our generic params (e.g., class Foo<T> extends Box<T>)
        var typeBuilder = EmitTypeDefinitions.DefineType(_moduleBuilder,
            qualifiedClassName,
            typeAttrs
        );
        typeBuilder.SetCustomAttribute(
            _runtime.FunctionAttributes.FunctionNameCtor,
            CustomAttributeEncoder.Encode(_runtime.FunctionAttributes.FunctionNameCtor, classStmt.Name.Lexeme));
        if (_classes.BlockScopedNames.ContainsKey(classStmt))
            _classes.BlockScopedBuilders[classStmt] = typeBuilder;

        // Track superclass for inheritance-aware method resolution
        _classes.Superclass[qualifiedClassName] = qualifiedSuperclassName;

        // Handle generic type parameters FIRST (before resolving superclass type args)
        GenericTypeParameterBuilder[]? classGenericParams = null;
        Type[] canonicalArguments = [];
        if (classStmt.TypeParams != null && classStmt.TypeParams.Count > 0)
        {
            string[] typeParamNames = classStmt.TypeParams.Select(tp => tp.Name.Lexeme).ToArray();
            classGenericParams = typeBuilder.DefineGenericParameters(typeParamNames);
            canonicalArguments = Enumerable.Repeat(_types.Object, classGenericParams.Length).ToArray();

            // Apply constraints
            for (int i = 0; i < classStmt.TypeParams.Count; i++)
            {
                var constraint = classStmt.TypeParams[i].Constraint;
                if (constraint != null)
                {
                    Type constraintType = ResolveConstraintType(constraint);
                    canonicalArguments[i] = constraintType;
                    if (constraintType.IsInterface)
                        classGenericParams[i].SetInterfaceConstraints(constraintType);
                    else
                        EmitTypeDefinitions.SetBaseTypeConstraint(classGenericParams[i], constraintType);
                }
            }
        }

        _classes.GenericParameters.Declare(typeBuilder, classGenericParams ?? [], canonicalArguments);

        // NOW resolve the base type (may use our generic params for type arguments)
        Type? baseType = null;
        if (classStmt.SuperclassExpr != null && ResolveClassExpressionParent(
                _typeMap.GetClassType(classStmt)?.Superclass, classStmt.SuperclassExpr) is { } superclassExpr)
        {
            // Decorated declarations retain nominal CLR construction. The
            // checked expression parent can precede its normal definition pass.
            DefineClassExpression(superclassExpr);
            var parent = _classExprs.Builders[superclassExpr];
            baseType = classStmt.SuperclassTypeArgs is { Count: > 0 } typeArgs
                ? _types.MakeGenericType(parent, ResolveSuperclassTypeArguments(typeArgs, classGenericParams, classStmt.TypeParams))
                : parent;
        }
        else if (qualifiedSuperclassName != null && _classes.Builders.TryGetValue(qualifiedSuperclassName, out var superBuilder))
        {
            if (classStmt.SuperclassTypeArgs != null && classStmt.SuperclassTypeArgs.Count > 0)
            {
                // Resolve type arguments - may reference our own generic params
                var typeArgs = ResolveSuperclassTypeArguments(
                    classStmt.SuperclassTypeArgs,
                    classGenericParams,
                    classStmt.TypeParams);
                baseType = _types.MakeGenericType(superBuilder, typeArgs);
            }
            else
            {
                baseType = superBuilder;
            }
        }
        else if (qualifiedSuperclassName != null && classStmt.SuperclassExpr != null
            && Runtime.BuiltIns.BuiltInNames.IsErrorTypeName(Expr.GetSuperclassLeafName(classStmt.SuperclassExpr)!))
        {
            // Built-in error types: extend the emitted $Error/$TypeError/etc.
            baseType = GetEmittedErrorType(Expr.GetSuperclassLeafName(classStmt.SuperclassExpr)!);
        }
        else if (qualifiedSuperclassName != null && classStmt.SuperclassExpr != null
            && Expr.GetSuperclassLeafName(classStmt.SuperclassExpr) == "Array")
        {
            // `extends Array` (#233): derive from the emitted $Array, which
            // itself inherits List<object?> — every IList-based array dispatch
            // (push/length/iteration/Array.isArray/instanceof Array) applies
            // to instances unchanged.
            baseType = _runtime.ArrayStorage.Type;
        }
        else if (qualifiedSuperclassName != null && classStmt.SuperclassExpr != null
            && Expr.GetSuperclassLeafName(classStmt.SuperclassExpr) == "Promise")
        {
            // `extends Promise` (#242): derive from the emitted $Promise, the
            // promise object representation (wraps Task<object?>) — await,
            // then/catch/finally, and instanceof Promise apply to instances
            // unchanged.
            baseType = _runtime.RequirePromise().Type;
        }
        else if (qualifiedSuperclassName != null && classStmt.SuperclassExpr != null
            && Expr.GetSuperclassLeafName(classStmt.SuperclassExpr) is
                "Map" or "Set" or "WeakMap" or "WeakSet" or "Date" or "RegExp" or "Buffer")
        {
            // Built-in constructors without a subclassing bridge (#233/#221):
            // fail loudly at compile time rather than silently extending
            // System.Object and misbehaving at runtime. Mirrors the
            // interpreter's "subclassing this built-in is not supported yet".
            throw new Diagnostics.Exceptions.CompileException(
                $"Class '{classStmt.Name.Lexeme}' cannot extend built-in '{Expr.GetSuperclassLeafName(classStmt.SuperclassExpr)}': subclassing this built-in is not supported yet.");
        }

        // Track Error subclass status (direct or transitive)
        if (Expr.GetSuperclassLeafName(classStmt.SuperclassExpr) is { } errorParentName && Runtime.BuiltIns.BuiltInNames.IsErrorTypeName(errorParentName))
        {
            _classes.ErrorSubclasses.Add(qualifiedClassName);
        }
        else if (qualifiedSuperclassName != null && _classes.ErrorSubclasses.Contains(qualifiedSuperclassName))
        {
            _classes.ErrorSubclasses.Add(qualifiedClassName);
        }

        // Track Array subclass status (direct or transitive) for constructor
        // base-call emission (#233)
        if (classStmt.SuperclassExpr != null && Expr.GetSuperclassLeafName(classStmt.SuperclassExpr) == "Array"
            && !_classes.Builders.ContainsKey(qualifiedSuperclassName ?? ""))
        {
            _classes.ArraySubclasses.Add(qualifiedClassName);
        }
        else if (qualifiedSuperclassName != null && _classes.ArraySubclasses.Contains(qualifiedSuperclassName))
        {
            _classes.ArraySubclasses.Add(qualifiedClassName);
        }

        // Track Promise subclass status (direct or transitive) for constructor
        // base-call emission and static-side inheritance (#242)
        if (classStmt.SuperclassExpr != null && Expr.GetSuperclassLeafName(classStmt.SuperclassExpr) == "Promise"
            && !_classes.Builders.ContainsKey(qualifiedSuperclassName ?? ""))
        {
            _classes.PromiseSubclasses.Add(qualifiedClassName);
        }
        else if (qualifiedSuperclassName != null && _classes.PromiseSubclasses.Contains(qualifiedSuperclassName))
        {
            _classes.PromiseSubclasses.Add(qualifiedClassName);
        }

        // Set the parent type (defaults to Object if baseType is null)
        if (baseType != null)
        {
            EmitTypeDefinitions.SetParent(typeBuilder, baseType);
        }

        // Implement $IHasFields interface for unified property access
        // All classes implement this interface (including derived classes)
        // Each class emits its own GetProperty/SetProperty methods that access its _fields
        NativeSourceOwnerCatalog.Implement(typeBuilder, _runtime.ObjectFields.Interface, _runtime.ClassInitialization.SourceOwners);

        string className = qualifiedClassName;
        if (_runtime.GuestOwnProperties != null && !_classes.CompactStorageClasses.Contains(classStmt))
            _observableFieldOwners.Add(typeBuilder);
        if (_nativeAotProjectOutput && _runtime.GuestOwnProperties != null && classStmt.SuperclassExpr == null && !classStmt.IsAbstract
            && !_repeatingClassDeclarations.Contains(classStmt) && !_runtimeClassDeclarations.ContainsKey(classStmt)
            && !(classStmt.AutoAccessors?.Any(accessor => !accessor.IsStatic) ?? false)
            && !classStmt.Fields.Any(field => !field.IsStatic && !field.IsPrivate && field.ComputedKey != null)
            && !classStmt.Fields.Where(field => !field.IsStatic && !field.IsPrivate && !field.IsDeclare)
                .GroupBy(field => NamingConventions.ToPascalCase(field.Name.Lexeme), StringComparer.Ordinal)
                .Any(group => group.Skip(1).Any())
            && !classStmt.Methods.Any(method => method.Name.Lexeme == "constructor"
                && method.Parameters.Any(parameter => parameter.IsParameterProperty)))
            _nativeOwnSourceDeclarations.Add(typeBuilder, classStmt);

        // Initialize property tracking dictionaries for this class
        _typedInterop.PropertyBackingFields[className] = [];
        _typedInterop.ClassProperties[className] = [];
        _typedInterop.DeclaredPropertyNames[className] = [];
        _typedInterop.ReadonlyPropertyNames[className] = [];
        _typedInterop.PropertyTypes[className] = [];

        // Proven non-escaping exact classes keep rare dynamic own properties in weak side
        // storage instead of reserving a reference slot on every instance. All other classes
        // retain the direct instance dictionary slot so dynamic property traffic stays fast.
        bool useCompactStorage = _classes.CompactStorageClasses.Contains(classStmt);
        var dynamicFieldsType = useCompactStorage
            ? EmitGenerics.MakeGenericType(
                typeof(System.Runtime.CompilerServices.ConditionalWeakTable<,>),
                typeof(object),
                typeof(Dictionary<string, object>))
            : typeof(Dictionary<string, object>);
        var fieldsField = typeBuilder.DefineField(
            "_fields",
            dynamicFieldsType,
            useCompactStorage
                ? FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.InitOnly
                : FieldAttributes.Private
        );
        _typedInterop.ExtrasFields[className] = fieldsField;
        _classes.InstanceFieldsField[className] = fieldsField;

        // Analyze @lock decorator requirements and emit lock fields
        var (needsSyncLock, needsAsyncLock, needsStaticSyncLock, needsStaticAsyncLock) = AnalyzeLockRequirements(classStmt);

        // Emit instance lock fields
        if (needsSyncLock || needsAsyncLock)
        {
            // Sync lock object for Monitor
            var syncLockField = typeBuilder.DefineField(
                "_syncLock",
                typeof(object),
                FieldAttributes.Private | FieldAttributes.InitOnly
            );
            _locks.SyncLockFields[className] = syncLockField;

            // Async lock using SemaphoreSlim (permits: 1, max: 1)
            var asyncLockField = typeBuilder.DefineField(
                "_asyncLock",
                typeof(SemaphoreSlim),
                FieldAttributes.Private | FieldAttributes.InitOnly
            );
            _locks.AsyncLockFields[className] = asyncLockField;

            // Reentrancy tracking using AsyncLocal<int>
            var reentrancyField = typeBuilder.DefineField(
                "_lockReentrancy",
                typeof(AsyncLocal<int>),
                FieldAttributes.Private | FieldAttributes.InitOnly
            );
            _locks.ReentrancyFields[className] = reentrancyField;
        }

        // Emit static lock fields
        if (needsStaticSyncLock || needsStaticAsyncLock)
        {
            // Static sync lock object
            var staticSyncLockField = typeBuilder.DefineField(
                "_staticSyncLock",
                typeof(object),
                FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.InitOnly
            );
            _locks.StaticSyncLockFields[className] = staticSyncLockField;

            // Static async lock
            var staticAsyncLockField = typeBuilder.DefineField(
                "_staticAsyncLock",
                typeof(SemaphoreSlim),
                FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.InitOnly
            );
            _locks.StaticAsyncLockFields[className] = staticAsyncLockField;

            // Static reentrancy tracking
            var staticReentrancyField = typeBuilder.DefineField(
                "_staticLockReentrancy",
                typeof(AsyncLocal<int>),
                FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.InitOnly
            );
            _locks.StaticReentrancyFields[className] = staticReentrancyField;
        }

        // Define real .NET properties with typed backing fields for instance fields
        // Skip fields with generic type parameters - they'll use _extras dictionary instead
        // Skip ES2022 private fields (#field) - they're not exposed as .NET properties
        // Declare fields are type-only and have no runtime storage.
        foreach (var field in classStmt.Fields)
        {
            if (!field.IsStatic && !field.IsPrivate && !field.IsDeclare)
            {
                // Check if field type is a generic parameter
                bool isGenericField = classGenericParams != null &&
                    field.TypeAnnotation != null &&
                    classGenericParams.Any(p => p.Name == field.TypeAnnotation);

                if (!isGenericField)
                {
                    DefineInstanceProperty(typeBuilder, className, field, classGenericParams);
                }
                else if (field.ComputedKey == null)
                    DefineGuestDataField(typeBuilder, field, _types.Object);
            }
        }

        // Add static fields for static properties (use object type for backward compatibility)
        // Skip ES2022 private static fields (#field) - they're not exposed as .NET fields
        Dictionary<string, FieldBuilder> staticFieldBuilders = [];
        foreach (var field in classStmt.Fields)
        {
            if (field.IsStatic && !field.IsPrivate && !field.IsDeclare)
            {
                // Keep as object type for now to maintain compatibility with existing emission code
                var fieldBuilder = typeBuilder.DefineField(
                    field.Name.Lexeme,
                    typeof(object),
                    FieldAttributes.Public | FieldAttributes.Static
                );
                staticFieldBuilders[field.Name.Lexeme] = fieldBuilder;
                if (field.ComputedKey == null)
                    fieldBuilder.SetCustomAttribute(_runtime.ObjectKeys.ClassStaticPropertyConstructor,
                        CustomAttributeEncoder.Encode(_runtime.ObjectKeys.ClassStaticPropertyConstructor, field.Name.Lexeme, true));

                // Apply field-level decorators as .NET attributes
                if (_decoratorMode != DecoratorMode.None)
                {
                    ApplyFieldDecorators(field, fieldBuilder);
                }
            }
        }

        _classes.Builders[className] = typeBuilder;
        _classes.StaticFields[className] = staticFieldBuilders;

        // Define $IHasFields interface method stubs
        // Bodies are emitted later in EmitHasFieldsInterfaceMethodBodies after method definitions are available
        DefineHasFieldsInterfaceMethods(typeBuilder, className, fieldsField);
        if (_nativeOwnSourceDeclarations.ContainsKey(typeBuilder))
            DefineNativeOwnPropertyAdapter(typeBuilder, className);

        // ES2022 Private Class Elements: Define storage for private fields and methods
        DefinePrivateClassElements(typeBuilder, className, classStmt, classGenericParams);

        // Define auto-accessor properties (TypeScript 4.9+)
        if (classStmt.AutoAccessors != null)
        {
            foreach (var autoAccessor in classStmt.AutoAccessors)
            {
                DefineAutoAccessorProperty(typeBuilder, className, autoAccessor, classGenericParams);
            }
        }

        // Apply class-level decorators as .NET attributes
        if (_decoratorMode != DecoratorMode.None)
        {
            ApplyClassDecorators(classStmt, typeBuilder);
        }
    }

    /// <summary>
    /// Defines infrastructure for ES2022 private class elements (#field, #method).
    /// This includes:
    /// - ConditionalWeakTable for instance private field storage
    /// - Static fields for static private fields
    /// - Methods for private instance and static methods
    /// </summary>
    private void DefinePrivateClassElements(
        TypeBuilder typeBuilder,
        string className,
        Stmt.Class classStmt,
        GenericTypeParameterBuilder[]? classGenericParams,
        Expr.ClassExpr? expression = null)
    {
        // Collect private fields (IsPrivate flag indicates #field syntax)
        var instancePrivateFields = classStmt.Fields.Where(f => f.IsPrivate && !f.IsStatic).ToList();
        var staticPrivateFields = classStmt.Fields.Where(f => f.IsPrivate && f.IsStatic).ToList();

        // Collect private methods (IsPrivate flag indicates #method syntax)
        var instancePrivateMethods = classStmt.Methods.Where(m => m.IsPrivate && !m.IsStatic && m.Name.Lexeme != "constructor").ToList();
        var staticPrivateMethods = classStmt.Methods.Where(m => m.IsPrivate && m.IsStatic).ToList();

        FieldBuilder? privateStorage = null;
        List<string> privateFieldNames = [];
        Dictionary<string, FieldBuilder> privateStaticFields = new(StringComparer.Ordinal);
        Dictionary<string, MethodBuilder> privateMethods = new(StringComparer.Ordinal);
        Dictionary<string, MethodBuilder> privateStaticMethods = new(StringComparer.Ordinal);

        // The table is also the per-instance brand for private methods.  A class with only
        // private methods still needs an entry for each constructed instance so brand checks
        // reject access before super() and access through an unrelated receiver.
        if (instancePrivateFields.Count > 0 || instancePrivateMethods.Count > 0)
        {
            // Define: private static readonly ConditionalWeakTable<object, Dictionary<string, object?>> __privateFields
            var cwtType = EmitGenerics.MakeGenericType(typeof(System.Runtime.CompilerServices.ConditionalWeakTable<,>), typeof(object), typeof(Dictionary<string, object?>));

            // Use Assembly (internal) visibility so nested async/generator state machines can access this field
            var storageField = typeBuilder.DefineField(
                "__privateFields",
                cwtType,
                FieldAttributes.Assembly | FieldAttributes.Static | FieldAttributes.InitOnly
            );
            privateStorage = storageField;

            // Track private field names for initialization (preserve declaration order)
            foreach (var field in instancePrivateFields)
            {
                // Store the field name without the # prefix (the lexer includes it in the token)
                string fieldName = field.Name.Lexeme;
                if (fieldName.StartsWith('#'))
                    fieldName = fieldName[1..];
                privateFieldNames.Add(fieldName);
            }
        }

        // Define static private fields as actual static fields with mangled names
        foreach (var field in staticPrivateFields)
        {
            string fieldName = field.Name.Lexeme;
            if (fieldName.StartsWith('#'))
                fieldName = fieldName[1..];

            // Mangle the name to avoid collisions with public fields
            // Use Assembly (internal) visibility so nested async/generator state machines can access this field
            var staticField = typeBuilder.DefineField(
                $"__private_{fieldName}",
                typeof(object),
                FieldAttributes.Assembly | FieldAttributes.Static
            );
            privateStaticFields.Add(fieldName, staticField);
        }

        // Define private instance methods
        foreach (var method in instancePrivateMethods)
        {
            string methodName = method.Name.Lexeme;
            if (methodName.StartsWith('#'))
                methodName = methodName[1..];

            var paramTypes = method.Parameters.Select(p =>
                typeBuilder.IsGenericTypeDefinition && p.IsRest ? typeof(List<object>) : typeof(object)).ToArray();
            Type returnType = ResolvePrivateMethodReturnType(method, isStatic: false);

            // Use Assembly (internal) visibility so nested async/generator state machines can access this method
            var methodBuilder = typeBuilder.DefineMethod(
                $"__private_{methodName}",
                MethodAttributes.Assembly | MethodAttributes.HideBySig
                    | (typeBuilder.IsGenericTypeDefinition ? MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot : 0),
                returnType,
                paramTypes
            );
            privateMethods.Add(methodName, methodBuilder);
        }

        // Define static private methods
        foreach (var method in staticPrivateMethods)
        {
            string methodName = method.Name.Lexeme;
            if (methodName.StartsWith('#'))
                methodName = methodName[1..];

            var paramTypes = (expression == null ? Array.Empty<Type>() : new Type[] { _runtime.ClassDefinitions.Type })
                .Concat(method.Parameters.Select(_ => typeof(object))).ToArray();
            Type returnType = ResolvePrivateMethodReturnType(method, isStatic: true);

            // Use Assembly (internal) visibility so nested async/generator state machines can access this method
            var methodBuilder = typeBuilder.DefineMethod(
                $"__private_{methodName}",
                MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
                returnType,
                paramTypes
            );
            privateStaticMethods.Add(methodName, methodBuilder);
        }

        // Expression templates use their actual per-evaluation ClassDefinition
        // private table. A canonical declared-class bridge would both address
        // the wrong owner inventory and share brands across evaluations.
        var instanceBridge = expression is null && typeBuilder.IsGenericTypeDefinition && privateStorage is not null
            ? DefinePrivateInstanceBridge(typeBuilder, privateStorage, privateMethods) : null;
        _classes.PrivateElements.Declare(className, typeBuilder, privateStorage,
            privateFieldNames, privateStaticFields, privateMethods, privateStaticMethods, instanceBridge);
        if (privateStaticFields.Count > 0)
            _classes.PrivateElements.Require(className).StaticPresence = typeBuilder.DefineField(
                "__installedStaticPrivateFields", typeof(HashSet<string>), FieldAttributes.Assembly | FieldAttributes.Static);
        DefinePrivateMethodValues(className, typeBuilder, classStmt, expression);
    }

    private PrivateInstanceBridge DefinePrivateInstanceBridge(TypeBuilder owner, FieldBuilder storage,
        IReadOnlyDictionary<string, MethodBuilder> methods)
    {
        var contract = _moduleBuilder.DefineType($"<>Private_{owner.Name}",
            TypeAttributes.NotPublic | TypeAttributes.Interface | TypeAttributes.Abstract);
        const MethodAttributes attributes = MethodAttributes.Public | MethodAttributes.Abstract | MethodAttributes.Virtual | MethodAttributes.NewSlot;
        var getter = contract.DefineMethod("GetStorage", attributes, storage.FieldType, Type.EmptyTypes);
        Dictionary<string, MethodInfo> declarations = new(StringComparer.Ordinal);
        foreach (var (name, method) in methods)
            declarations.Add(name, contract.DefineMethod(method.Name, attributes, method.ReturnType,
                method.GetParameters().Select(p => p.ParameterType).ToArray()));
        EmitTypeDefinitions.AddInterfaceImplementation(owner, contract);
        var implementation = owner.DefineMethod("<>GetPrivateStorage",
            MethodAttributes.Private | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot,
            storage.FieldType, Type.EmptyTypes);
        var il = implementation.GetILGenerator();
        il.Emit(OpCodes.Ldsfld, GetClassRegistry().ResolvePrivateStorage(owner.FullName!, storage));
        il.Emit(OpCodes.Ret);
        owner.DefineMethodOverride(implementation, getter);
        foreach (var (name, method) in methods)
            owner.DefineMethodOverride(method, declarations[name]);
        contract.CreateType();
        return new PrivateInstanceBridge(contract, getter, implementation, declarations);
    }

    /// <summary>
    /// Return type for a private (ES2022 <c>#</c>) method's MethodBuilder, matching the state machine its
    /// body is emitted through (see <see cref="EmitPrivateMethodBody"/>): a real <c>Task&lt;object&gt;</c>
    /// for <c>async</c>, <c>IEnumerable&lt;object&gt;</c> for a generator (instance or static, since static
    /// generator support landed in #692), <c>IAsyncEnumerable&lt;object&gt;</c> for an async generator —
    /// mirroring <c>DefineClassMethodsOnly</c>'s public-method logic (#720). The one exception is a
    /// <em>static</em> async generator: that state machine is instance-only (#761), so it stays on the
    /// linear path and keeps the plain <c>object</c> slot to avoid a return-type/stack mismatch for an
    /// empty (yield-free) body.
    /// </summary>
    private Type ResolvePrivateMethodReturnType(Stmt.Function method, bool isStatic)
    {
        if (method.IsAsync && method.IsGenerator)
            return isStatic ? typeof(object) : _types.IAsyncEnumerableOfObject;
        if (method.IsAsync)
            return _types.TaskOfObject;
        if (method.IsGenerator)
            return _types.IEnumerableOfObject;
        return typeof(object);
    }

    /// <summary>
    /// Extracts the .NET type name from a @DotNetType decorator if present.
    /// Returns null if the decorator is not present.
    /// </summary>
    internal static bool EmitsSourceClassBody(Stmt.Class classStmt) =>
        !classStmt.IsDeclare && GetDotNetTypeMapping(classStmt) is null;

    private static string? GetDotNetTypeMapping(Stmt.Class classStmt)
    {
        if (classStmt.Decorators == null) return null;

        foreach (var decorator in classStmt.Decorators)
        {
            if (decorator.Expression is Expr.Call call &&
                call.Callee is Expr.Variable v &&
                v.Name.Lexeme == "DotNetType" &&
                call.Arguments.Count == 1 &&
                call.Arguments[0] is Expr.Literal { Value: string typeName })
            {
                return typeName;
            }
        }
        return null;
    }

    /// <summary>
    /// Collects <c>@DotNetOverload("...")</c> hints from a <c>@DotNetType</c> shim
    /// class, keyed by TS method name (<c>"constructor"</c> for the constructor).
    /// Mirrors <c>Interpreter.DotNet.cs</c>'s <c>ExtractOverloadHints</c>.
    /// </summary>
    private static Dictionary<string, string> GetOverloadHints(Stmt.Class classStmt)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var method in classStmt.Methods)
        {
            if (method.Decorators == null) continue;
            foreach (var decorator in method.Decorators)
            {
                if (decorator.Expression is Expr.Call call &&
                    call.Callee is Expr.Variable v &&
                    v.Name.Lexeme == "DotNetOverload" &&
                    call.Arguments.Count == 1 &&
                    call.Arguments[0] is Expr.Literal { Value: string hint })
                {
                    result[method.Name.Lexeme] = hint;
                    break;
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Attempts to resolve an external .NET type by name.
    /// First tries the reference loader (for external assemblies),
    /// then falls back to standard type resolution.
    /// </summary>
    private Type? TryResolveExternalType(string clrTypeName)
    {
        // Try reference loader first (external assemblies)
        if (_referenceLoader != null)
        {
            var externalType = _referenceLoader.TryResolve(clrTypeName);
            if (externalType != null) return externalType;
        }

        // Try TypeProvider (BCL types)
        try
        {
            var provided = _types.Resolve(clrTypeName);
            if (provided != null) return provided;
        }
        catch
        {
            // Fall through to broader lookup below.
        }

        // The remaining lookup exists for managed embedders whose host assembly owns
        // the requested type. Native compilation supports the TypeProvider/BCL path
        // above but cannot consume arbitrary executable assemblies.
        if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
            return null;

        return TryResolveManagedHostType(clrTypeName);
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage(
        "Trimming",
        "IL2026",
        Justification = "Only managed embedders reach this fallback; Native AOT returns after the supported TypeProvider/BCL lookup.")]
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage(
        "Trimming",
        "IL2057",
        Justification = "Only managed embedders reach this fallback; Native AOT returns after the supported TypeProvider/BCL lookup.")]
    private static Type? TryResolveManagedHostType(string clrTypeName)
    {
        // Type.GetType only searches the executing assembly + mscorlib by default.
        // Search all currently loaded assemblies too, so types in referencing projects
        // (e.g., a host app with its own .NET domain model) are resolvable just like in
        // interpreter mode via DotNetTypeRegistry.
        var byGetType = Type.GetType(clrTypeName, throwOnError: false);
        if (byGetType != null) return byGetType;

        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            var t = assembly.GetType(clrTypeName, throwOnError: false);
            if (t != null) return t;
        }
        return null;
    }

    /// <summary>
    /// Returns the emitted Type for a built-in Error type name (Error, TypeError, etc.).
    /// </summary>
    private Type GetEmittedErrorType(string errorTypeName) => errorTypeName switch
    {
        "Error" => _runtime.Errors.Type,
        "TypeError" => _runtime.Errors.TypeErrorType,
        "RangeError" => _runtime.Errors.RangeErrorType,
        "ReferenceError" => _runtime.Errors.ReferenceErrorType,
        "SyntaxError" => _runtime.Errors.SyntaxErrorType,
        "URIError" => _runtime.Errors.URIErrorType,
        "EvalError" => _runtime.Errors.EvalErrorType,
        "AggregateError" => _runtime.Errors.AggregateErrorType,
        _ => _runtime.Errors.Type
    };

    /// <summary>
    /// Returns the emitted ConstructorBuilder for a built-in Error type (takes a single string? message param).
    /// </summary>
    private ConstructorBuilder GetEmittedErrorConstructor(string errorTypeName) => errorTypeName switch
    {
        "Error" => _runtime.Errors.MessageConstructor,
        "TypeError" => _runtime.Errors.TypeErrorConstructor,
        "RangeError" => _runtime.Errors.RangeErrorConstructor,
        "ReferenceError" => _runtime.Errors.ReferenceErrorConstructor,
        "SyntaxError" => _runtime.Errors.SyntaxErrorConstructor,
        "URIError" => _runtime.Errors.URIErrorConstructor,
        "EvalError" => _runtime.Errors.EvalErrorConstructor,
        "AggregateError" => _runtime.Errors.AggregateErrorConstructor,
        _ => _runtime.Errors.MessageConstructor
    };

    /// <summary>
    /// Resolves superclass type arguments to .NET Types.
    /// Handles primitive types, user-defined classes, array types, and type parameter forwarding.
    /// </summary>
    /// <param name="typeArgs">The type argument strings from the AST (e.g., ["string", "T"])</param>
    /// <param name="classGenericParams">The class's own generic type parameters (for forwarding like extends Box&lt;T&gt;)</param>
    /// <param name="classTypeParams">The class's type parameter declarations (for matching names)</param>
    /// <returns>Array of resolved .NET Types</returns>
    private Type[] ResolveSuperclassTypeArguments(
        List<string> typeArgs,
        GenericTypeParameterBuilder[]? classGenericParams,
        List<Parsing.TypeParam>? classTypeParams)
    {
        var result = new Type[typeArgs.Count];
        for (int i = 0; i < typeArgs.Count; i++)
        {
            result[i] = ResolveTypeArgument(typeArgs[i], classGenericParams, classTypeParams);
        }
        return result;
    }

    /// <summary>
    /// Resolves a single type argument string to a .NET Type.
    /// </summary>
    private Type ResolveTypeArgument(
        string typeArg,
        GenericTypeParameterBuilder[]? classGenericParams,
        List<Parsing.TypeParam>? classTypeParams)
    {
        // 1. Check if it's a reference to the class's own type parameter (e.g., class Foo<T> extends Box<T>)
        if (classGenericParams != null && classTypeParams != null)
        {
            for (int i = 0; i < classTypeParams.Count; i++)
            {
                if (classTypeParams[i].Name.Lexeme == typeArg)
                    return classGenericParams[i];
            }
        }

        // 2. Check if it's a primitive type
        var primitiveType = TypeMapper.GetClrType(typeArg);
        if (primitiveType != typeof(object))
            return primitiveType;

        // 3. Check for specific primitive type names that map to object but should be typed
        if (PrimitiveTypeMappings.StringToClrType.TryGetValue(typeArg, out var mappedType))
            return mappedType;

        // 4. Check if it's a user-defined class
        var defCtx = GetDefinitionContext();
        var resolvedClassName = defCtx.ResolveClassName(typeArg);
        if (_classes.Builders.TryGetValue(resolvedClassName, out var classBuilder))
            return _typeMapper.IsDynamicClassInstance(_typeMap.GetClassType(resolvedClassName)) ? _types.Object : classBuilder;

        // Also try the simple name
        if (_classes.Builders.TryGetValue(typeArg, out classBuilder))
            return _typeMapper.IsDynamicClassInstance(_typeMap.GetClassType(typeArg)) ? _types.Object : classBuilder;

        // 5. Check for array types (e.g., "number[]")
        if (typeArg.EndsWith("[]"))
        {
            var elementTypeArg = typeArg[..^2];
            var elementType = ResolveTypeArgument(elementTypeArg, classGenericParams, classTypeParams);
            return _types.MakeArrayType(elementType);
        }

        // 6. Check for nested generics (e.g., "Map<string, number>")
        if (typeArg.Contains('<'))
        {
            return ResolveNestedGenericTypeArgument(typeArg, classGenericParams, classTypeParams);
        }

        // Fallback to object
        return typeof(object);
    }

    /// <summary>
    /// Resolves a nested generic type argument (e.g., "Map&lt;string, number&gt;").
    /// </summary>
    private Type ResolveNestedGenericTypeArgument(
        string typeArg,
        GenericTypeParameterBuilder[]? classGenericParams,
        List<Parsing.TypeParam>? classTypeParams)
    {
        // Parse "Map<string, number>" into baseName and type args
        int angleIndex = typeArg.IndexOf('<');
        string baseName = typeArg[..angleIndex];
        string typeArgsStr = typeArg[(angleIndex + 1)..^1]; // Remove < and >

        // Split type args (handling nested generics)
        var nestedTypeArgs = ParseTypeArgsString(typeArgsStr);

        // Resolve base type
        Type? baseType = null;
        var defCtx = GetDefinitionContext();
        var resolvedBaseName = defCtx.ResolveClassName(baseName);
        if (_classes.Builders.TryGetValue(resolvedBaseName, out var classBuilder))
        {
            if (_typeMapper.IsDynamicClassInstance(_typeMap.GetClassType(resolvedBaseName))) return _types.Object;
            baseType = classBuilder;
        }
        else if (_classes.Builders.TryGetValue(baseName, out classBuilder))
        {
            if (_typeMapper.IsDynamicClassInstance(_typeMap.GetClassType(baseName))) return _types.Object;
            baseType = classBuilder;
        }
        else if (baseName == "Map")
        {
            baseType = typeof(Dictionary<,>);
        }
        else if (baseName == "Set")
        {
            baseType = typeof(HashSet<>);
        }
        else if (baseName == "Promise")
        {
            baseType = typeof(Task<>);
        }

        if (baseType == null)
            return typeof(object);

        // Resolve each type argument recursively
        var resolvedArgs = nestedTypeArgs
            .Select(ta => ResolveTypeArgument(ta.Trim(), classGenericParams, classTypeParams))
            .ToArray();

        return _types.MakeGenericType(baseType, resolvedArgs);
    }

    /// <summary>
    /// Parses a comma-separated type arguments string, handling nested generics.
    /// E.g., "string, Map&lt;string, number&gt;" -> ["string", "Map&lt;string, number&gt;"]
    /// </summary>
    private static List<string> ParseTypeArgsString(string typeArgsStr)
    {
        var result = new List<string>();
        int depth = 0;
        int start = 0;

        for (int i = 0; i < typeArgsStr.Length; i++)
        {
            char c = typeArgsStr[i];
            if (c == '<') depth++;
            else if (c == '>') depth--;
            else if (c == ',' && depth == 0)
            {
                result.Add(typeArgsStr[start..i].Trim());
                start = i + 1;
            }
        }

        // Add last segment
        if (start < typeArgsStr.Length)
        {
            result.Add(typeArgsStr[start..].Trim());
        }

        return result;
    }

}

