using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

/// <summary>
/// Constructor emission for class compilation.
/// </summary>
public partial class ILCompiler
{
    private void EmitConstructor(TypeBuilder typeBuilder, Stmt.Class classStmt, FieldInfo fieldsField)
    {
        var defCtx = GetDefinitionContext();
        // Use qualified class name to match DefineClass/EmitClassMethods
        string className = GetQualifiedClassDeclarationName(classStmt);

        // Find constructor implementation (with body), not overload signatures
        var constructor = classStmt.Methods.FirstOrDefault(m => !m.IsStatic && m.Name.Lexeme == "constructor" && m.Body != null);

        // Reuse pre-defined constructor if available (from DefineClassMethodsOnly)
        ConstructorBuilder ctorBuilder;
        if (_classes.Constructors.TryGetValue(className, out var existingCtor))
        {
            ctorBuilder = existingCtor;
        }
        else
        {
            // Fallback: resolve typed parameters.
            // For Error subclasses without a constructor, accept a string? message param
            // so `new SimpleError("msg")` works.
            var paramTypes = constructor != null
                ? ParameterTypeResolver.ResolveConstructorParameters(className, constructor.Parameters, _typeMapper, _typeMap)
                : _classes.ErrorSubclasses.Contains(className)
                    ? Expr.GetSuperclassLeafName(classStmt.SuperclassExpr) == "AggregateError"
                        ? [typeof(object), typeof(object), typeof(object)]
                        : [typeof(object)]  // Accept any value; converted to string by base Error constructor
                    : _classes.PromiseSubclasses.Contains(className)
                        ? [typeof(object)]  // Executor arg, forwarded to PromiseFromExecutor (#242)
                    : _classes.ArraySubclasses.Contains(className)
                        ? [typeof(object[])] // Complete argument list, forwarded to Array
                    : [];
            ctorBuilder = typeBuilder.DefineConstructor(
                MethodAttributes.Public,
                CallingConventions.Standard,
                paramTypes
            );
            _classes.Constructors[className] = ctorBuilder;
            if (constructor == null && _classes.ArraySubclasses.Contains(className))
                MarkJsVariadicConstructor(ctorBuilder);
        }

        var canonicalConstructor = ctorBuilder;
        ctorBuilder = DefineNewTargetConstructor(canonicalConstructor);
        var il = ctorBuilder.GetILGenerator();
        if (RequiresConstructorReturnAdapter(classStmt))
        {
            // Guest initialization runs in the factory's explicit-receiver method.
            // Keep the CLR bookkeeping constructor valid on every return path.
            EmitClassPrototypeBaseConstructorCall(il, typeBuilder);
            il.Emit(OpCodes.Ret);
            return;
        }
        var ctx = CreateModuleMemberContext(il, ctorBuilder);
        if (ctorBuilder != canonicalConstructor) ctx.NewTargetParameterIndex = ctorBuilder.GetParameters().Length;
        ctx.IsStrictMode = true;
        ctx.CurrentSuperclassName = Expr.GetSuperclassLeafName(classStmt.SuperclassExpr);
        ctx.CurrentSuperclassIsAnonymousEmptyClass = classStmt.SuperclassExpr is Expr.ClassExpr
        {
            Methods.Count: 0,
            Fields.Count: 0,
            Accessors: null or { Count: 0 },
            AutoAccessors: null or { Count: 0 },
            StaticInitializers: null or { Count: 0 }
        };
        // Typed interop support
        ctx.PropertyBackingFields = _typedInterop.PropertyBackingFields;
        ctx.ClassProperties = _typedInterop.ClassProperties;
        ctx.DeclaredPropertyNames = _typedInterop.DeclaredPropertyNames;
        ctx.ReadonlyPropertyNames = _typedInterop.ReadonlyPropertyNames;
        ctx.PropertyTypes = _typedInterop.PropertyTypes;
        ctx.ExtrasFields = _typedInterop.ExtrasFields;
        ctx.UnionGenerator = _unionGenerator;
        // ES2022 Private Class Elements support
        ctx.CurrentClassName = className;
        ctx.CurrentClassBuilder = typeBuilder;
        ctx.EmittingTypeBuilder = typeBuilder;
        ApplyCapturedTopLevelVariableAccess(ctx);
        // Arrow-closure DC field maps — without these, arrow closures created inside
        // the constructor (e.g. `arr.map(v => v < MAX)` referencing a module-level
        // captured var) won't populate their `$entryPointDC`/`$functionDC`/`$arrowDC`
        // fields on the newobj'd display class, and the arrow body's `ldfld $entryPointDC`
        // dereferences null at runtime.
        ctx.ArrowEntryPointDCFields = _closures.ArrowEntryPointDCFields.Count > 0 ? _closures.ArrowEntryPointDCFields : null;
        ctx.ArrowFunctionDCFields = _closures.ArrowFunctionDCFields.Count > 0 ? _closures.ArrowFunctionDCFields : null;
        ctx.ArrowScopeDCFields = _closures.ArrowScopeDCFields.Count > 0 ? _closures.ArrowScopeDCFields : null;
        ctx.ArrowScopeDCExtraFieldsByArrow = _arrowScopeDCExtraFields.Count > 0 ? _arrowScopeDCExtraFields : null;
        // Constructors have a void signature; without this the `return;`
        // inside a ctor body defaults to object and emits `ldnull` before
        // the `ret`, producing an invalid method.
        ctx.CurrentMethodReturnType = typeof(void);
        ConfigureClassConstructorReturns(ctx, constructor, classStmt.SuperclassExpr != null);

        // Add class generic type parameters to context
        if (_classes.GenericParameters.Require(typeBuilder) is { Count: > 0 } classGenericParams)
        {
            foreach (var gp in classGenericParams)
                ctx.GenericTypeParameters[gp.Name] = gp;
        }

        // Dynamic property storage stays absent until a write needs it. Generated
        // SetProperty overrides use $EnsureFields, including when a base constructor
        // dispatches through the derived override before this constructor resumes.
        var ensureFields = _classes.PropertyDispatch.Require(className).EnsureFields;
        var parameterProperties = classStmt.SuperclassExpr != null
            ? constructor?.Body?.Where(statement => IsConstructorParameterProperty(statement, constructor)).ToList() ?? [] : [];
        bool initializeNominalElementsAtSuper = ctx.ClassConstructorThisCell == null && parameterProperties.Count != 0;
        if (ctx.ClassConstructorThisCell != null)
            EmitOnceOnlyConstructorElements(ctx, () =>
            {
                EmitEffectiveClassElements(ctx, classStmt.Fields,
                    _typedInterop.PropertyBackingFields.GetValueOrDefault(className),
                    _typedInterop.PropertyTypes.GetValueOrDefault(className),
                    field => il.Emit(OpCodes.Ldsfld, _classes.DeferredDefinitions.RequireFieldKey(field)), classStmt.AutoAccessors,
                    leadingFields: GetParameterPropertyFieldTokens(constructor));
                var parameterEmitter = new ILEmitter(ctx);
                foreach (var assignment in parameterProperties) parameterEmitter.EmitConstructorParameterProperty(assignment);
            });
        else if (initializeNominalElementsAtSuper)
            EmitOnceOnlyConstructorElements(ctx, () =>
            {
                // Keep nominal fields and their typed accessors synchronized.
                // The callback runs at the successful super expression itself.
                EmitOrderedFieldInitializers();
                var parameterEmitter = new ILEmitter(ctx);
                foreach (var assignment in parameterProperties) parameterEmitter.EmitConstructorParameterProperty(assignment);
            });

        // Initialize @lock decorator fields if present
        if (_locks.SyncLockFields.TryGetValue(className, out var syncLockField))
        {
            // this._syncLock = new object();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Newobj, _types.ObjectDefaultCtor);
            il.Emit(OpCodes.Stfld, syncLockField);
        }

        if (_locks.AsyncLockFields.TryGetValue(className, out var asyncLockField))
        {
            // this._asyncLock = new SemaphoreSlim(1, 1);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_1);  // initialCount = 1
            il.Emit(OpCodes.Ldc_I4_1);  // maxCount = 1
            il.Emit(OpCodes.Newobj, _types.SemaphoreSlimCtor);
            il.Emit(OpCodes.Stfld, asyncLockField);
        }

        if (_locks.ReentrancyFields.TryGetValue(className, out var reentrancyField))
        {
            // this._lockReentrancy = new AsyncLocal<int>();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Newobj, typeof(AsyncLocal<int>).GetConstructor([])!);
            il.Emit(OpCodes.Stfld, reentrancyField);
        }

        // Call parent constructor
        // If the class has an explicit constructor with super(), the super() in body will handle it.
        // If the class has no explicit constructor but has a superclass, we must call the parent constructor.
        // If the class has no superclass, we call Object constructor.
        string? superclassLeaf = Expr.GetSuperclassLeafName(classStmt.SuperclassExpr);
        string? qualifiedSuperclass = superclassLeaf != null ? defCtx.ResolveClassName(superclassLeaf) : null;
        bool isErrorSubclass = classStmt.SuperclassExpr != null
            && Runtime.BuiltIns.BuiltInNames.IsErrorTypeName(Expr.GetSuperclassLeafName(classStmt.SuperclassExpr)!);
        bool isDirectAggregateErrorSubclass = constructor == null
            && Expr.GetSuperclassLeafName(classStmt.SuperclassExpr) == "AggregateError";
        // Direct `extends Array` (#233): base is the emitted $Array, chained
        // via its ctor-args constructor.
        bool isDirectArraySubclass = classStmt.SuperclassExpr != null
            && Expr.GetSuperclassLeafName(classStmt.SuperclassExpr) == "Array"
            && (qualifiedSuperclass == null || !_classes.Builders.ContainsKey(qualifiedSuperclass));
        // Direct `extends Promise` (#242): base is the emitted $Promise,
        // chained via PromiseFromExecutor (which also adopts a raw
        // Task<object?> in place of an executor — the derived-promise
        // construction path).
        bool isDirectPromiseSubclass = classStmt.SuperclassExpr != null
            && Expr.GetSuperclassLeafName(classStmt.SuperclassExpr) == "Promise"
            && (qualifiedSuperclass == null || !_classes.Builders.ContainsKey(qualifiedSuperclass));
        ConstructorBuilder? classExprParentCtor = null;
        if (superclassLeaf != null
            && _classExprs.VarToClassExpr.TryGetValue(superclassLeaf, out var parentClassExpr))
            _classExprs.Constructors.TryGetValue(parentClassExpr, out classExprParentCtor);
        if (constructor == null && isDirectArraySubclass)
        {
            // No explicit constructor, extends Array — forward the complete
            // implicit `constructor(...args) { super(...args) }` argument list.
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, _runtime.ArrayStorage.CtorFromCtorArgs);
        }
        else if (constructor == null && isDirectPromiseSubclass)
        {
            // No explicit constructor, extends Promise — implicit
            // `constructor(executor) { super(executor) }`.
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1); // executor (object?)
            il.Emit(OpCodes.Call, _runtime.RequirePromise().FromExecutor);
            il.Emit(OpCodes.Call, _runtime.RequirePromise().Ctor);
        }
        else if (isDirectAggregateErrorSubclass)
        {
            il.Emit(OpCodes.Ldarg_0);
            CallHandlers.SuperConstructorHandler.EmitAggregateErrorBaseCall(il, _runtime.Errors);
        }
        else if (constructor == null && qualifiedSuperclass != null && isErrorSubclass)
        {
            // No explicit constructor, extends a native Error — the implicit
            // derived constructor forwards the native constructor's arguments.
            var errorMessageLocal = il.DeclareLocal(_types.String);
            var hasErrorMessageLocal = il.DeclareLocal(_types.Boolean);
            var convertErrorMessageLabel = il.DefineLabel();
            var haveErrorMessageLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Isinst, _runtime.Sentinels.UndefinedType);
            il.Emit(OpCodes.Brfalse, convertErrorMessageLabel);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, hasErrorMessageLocal);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Br, haveErrorMessageLabel);
            il.MarkLabel(convertErrorMessageLabel);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stloc, hasErrorMessageLocal);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, _runtime.StringCoercion.ToJsString);
            il.MarkLabel(haveErrorMessageLabel);
            il.Emit(OpCodes.Stloc, errorMessageLocal);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, errorMessageLocal);
            var baseCtor = GetEmittedErrorConstructor(Expr.GetSuperclassLeafName(classStmt.SuperclassExpr)!);
            il.Emit(OpCodes.Call, (System.Reflection.ConstructorInfo)baseCtor);

            var skipMessageDescriptorLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, hasErrorMessageLocal);
            il.Emit(OpCodes.Brfalse, skipMessageDescriptorLabel);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, errorMessageLocal);
            il.Emit(OpCodes.Call, _runtime.Errors.DefineMessageProperty);
            il.MarkLabel(skipMessageDescriptorLabel);
        }
        else if (constructor == null && qualifiedSuperclass != null && _classes.Constructors.TryGetValue(qualifiedSuperclass, out var parentCtor))
        {
            // No explicit constructor but has superclass - forward all arguments to parent constructor
            il.Emit(OpCodes.Ldarg_0);
            var parentParams = parentCtor.GetParameters();
            for (int i = 0; i < parentParams.Length; i++)
            {
                il.Emit(OpCodes.Ldarg, i + 1);  // +1 because arg 0 is 'this'
            }

            // Handle generic superclass with type arguments (e.g., extends Box<string>)
            // We need to call the constructor on the closed generic type, not the open generic
            var bodyConstructor = NewTargetConstructor(parentCtor);
            if (bodyConstructor != parentCtor) EmitForwardedNewTarget(ctx);
            ConstructorInfo ctorToCall = bodyConstructor;
            Type? baseType = typeBuilder.BaseType;
            if (baseType != null && baseType.IsGenericType && baseType.IsConstructedGenericType)
            {
                // Get the constructor for the closed generic type
                ctorToCall = EmitterTypeHelpers.ResolveConstructor(baseType, bodyConstructor);
            }

            il.Emit(OpCodes.Call, ctorToCall);
        }
        else if (constructor == null && classExprParentCtor != null)
        {
            il.Emit(OpCodes.Ldarg_0);
            foreach (var parameter in classExprParentCtor.GetParameters())
                new ILEmitter(ctx).EmitOmittedArgument(parameter.ParameterType);
            var bodyConstructor = NewTargetConstructor(classExprParentCtor);
            if (bodyConstructor != classExprParentCtor) EmitForwardedNewTarget(ctx);
            il.Emit(OpCodes.Call, bodyConstructor);
        }
        else if (constructor != null && qualifiedSuperclass != null && _classes.Constructors.ContainsKey(qualifiedSuperclass))
        {
            // Explicit constructor with a user-class superclass: the super(...)
            // call in the body chains the base constructor via
            // SuperConstructorHandler. Emitting Object..ctor here would call the
            // WRONG base (Object instead of the real parent) and leave the
            // verifier seeing a base-ctor `call` on an already-initialized
            // `this` — ILVerify CallCtor (#287). Emit nothing; super() handles it.
        }
        else if (!isErrorSubclass && !isDirectArraySubclass && !isDirectPromiseSubclass)
        {
            // No superclass (base is Object): initialize via Object..ctor.
            // For Error/Array/Promise subclasses with an explicit constructor, skip this —
            // super() in the constructor body calls the base constructor via
            // SuperConstructorHandler.
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, _types.ObjectDefaultCtor);
        }

        // The base constructor owns allocation. Install newTarget's prototype
        // before either instance fields or the guest constructor body can read it.
        if (classStmt.SuperclassExpr == null)
        {
            EmitConstructedClassPrototype(ctx);
            EmitNativeOwnPrototypeCapture(ctx);
        }

        if (constructor?.Body?.Any(ContainsSuperCall) != true)
        {
            InitializeClassConstructorReceiver(ctx, il);
            ctx.EmitConstructorOwnElements?.Invoke();
        }

        // Emit instance field initializers to backing fields (before constructor body)
        bool deferPrivateInitialization = constructor?.Body != null
            && classStmt.SuperclassExpr != null
            && constructor.Body.Any(ContainsSuperCall);
        bool privateInitializationEmitted = !deferPrivateInitialization;
        if (!deferPrivateInitialization && ctx.ClassConstructorThisCell == null) EmitOrderedFieldInitializers();

        // Emit constructor body
        if (constructor != null)
        {
            ctx.FieldsField = fieldsField;
            ctx.IsInstanceMethod = true;
            SetupSyncMethodFunctionDisplayClass(ctx, il, constructor);

            // Define parameters with types
            var ctorParams = ctorBuilder.GetParameters();
            for (int i = 0; i < constructor.Parameters.Count; i++)
            {
                Type paramType = i < ctorParams.Length ? ctorParams[i].ParameterType : typeof(object);
                ctx.DefineParameter(constructor.Parameters[i].Name.Lexeme, i + 1, paramType);
            }

            var emitter = new ILEmitter(ctx);

            // Apply parameter defaults before the body. Constructors get no OverloadGenerator
            // forwarding, so without this a defaulted constructor argument that is omitted or
            // explicit `undefined` would never fire its default. This must run before the body
            // because parameter-property assignments (`this.x = x`, prepended to the body by the
            // parser) and any default expression referencing the param read the defaulted value.
            // Value-type-defaulted params are widened to object by ParameterTypeResolver so the
            // prologue can observe the `$Undefined` sentinel. (#705)
            var ctorDefaultParamTypes = ctorBuilder.GetParameters().Select(p => p.ParameterType).ToArray();
            EmitFunctionEnvironmentPrologue(
                il,
                ctx,
                emitter,
                constructor.Parameters,
                constructor.Body,
                ctorDefaultParamTypes,
                argumentOffset: 1);
            InitializeSyncMethodCapturedParameters(
                ctx, il, constructor, ctorBuilder, argumentOffset: 1);

            if (constructor.Body != null)
            {
                foreach (var stmt in constructor.Body)
                {
                    if (parameterProperties.Contains(stmt)) continue;
                    emitter.EmitStatement(stmt);
                    if (ctx.ClassConstructorThisCell == null && !initializeNominalElementsAtSuper
                        && !privateInitializationEmitted && ContainsSuperCall(stmt))
                    {
                        EmitOrderedFieldInitializers();
                        privateInitializationEmitted = true;
                    }
                }
            }

            if (ctx.CapturesClassConstructorReturn)
            {
                emitter.EmitClassConstructorFallthrough();
                il.Emit(OpCodes.Ret);
            }
            emitter.FinalizeReturns();
        }

        il.Emit(OpCodes.Ret);

        void EmitOrderedFieldInitializers()
        {
            bool previous = ctx.SuppressNewTarget;
            ctx.SuppressNewTarget = true;
            EmitOrderedFieldInitializersCore();
            ctx.SuppressNewTarget = previous;
        }

        void EmitOrderedFieldInitializersCore()
        {
            var parameterFieldTokens = GetParameterPropertyFieldTokens(constructor);
            if (_observableFieldOwners.Contains(typeBuilder))
            {
                ctx.FieldsField = fieldsField;
                ctx.IsInstanceMethod = true;
                var previousReceiver = ctx.ClassConstructorReceiver;
                if (previousReceiver == null)
                {
                    ctx.ClassConstructorReceiver = il.DeclareLocal(_types.Object);
                    il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Stloc, ctx.ClassConstructorReceiver);
                }
                EmitEffectiveClassElements(ctx, classStmt.Fields,
                    _typedInterop.PropertyBackingFields.GetValueOrDefault(className),
                    _typedInterop.PropertyTypes.GetValueOrDefault(className),
                    field => il.Emit(OpCodes.Ldsfld, _classes.DeferredDefinitions.RequireFieldKey(field)),
                    classStmt.AutoAccessors, leadingFields: parameterFieldTokens);
                ctx.ClassConstructorReceiver = previousReceiver;
                return;
            }
            Label? nativeDone = null;
            if (_nativeOwnAdapters.ContainsKey(typeBuilder))
            {
                var legacy = EmitNativeOwnReceiverGuard(il); nativeDone = il.DefineLabel();
                ctx.FieldsField = fieldsField;
                ctx.IsInstanceMethod = true;
                var previousReceiver = ctx.ClassConstructorReceiver;
                ctx.ClassConstructorReceiver = il.DeclareLocal(_types.Object);
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Stloc, ctx.ClassConstructorReceiver);
                EmitEffectiveClassElements(ctx, classStmt.Fields,
                    _typedInterop.PropertyBackingFields.GetValueOrDefault(className),
                    _typedInterop.PropertyTypes.GetValueOrDefault(className),
                    field => il.Emit(OpCodes.Ldsfld, _classes.DeferredDefinitions.RequireFieldKey(field)),
                    leadingFields: parameterFieldTokens);
                ctx.ClassConstructorReceiver = previousReceiver;
                il.Emit(OpCodes.Br, nativeDone.Value); il.MarkLabel(legacy);
            }
            EmitUninitializedParameterProperties(il, typeBuilder, constructor);
            // Parameter properties already have their leading declaration.
            // Do not reset a write from an earlier initializer.
            var instanceFieldsWithInit = classStmt.Fields.Where(f =>
                !f.IsStatic && !f.IsDeclare &&
                parameterFieldTokens?.Contains(f.Name) != true &&
                (f.IsPrivate || f.Initializer != null || f.ComputedKey != null || f.TypeAnnotation == null
                    || GetClassRegistry().TryGetOwnGuestDataField(typeBuilder, f.Name.Lexeme, out var slot)
                        && ReferenceEquals(slot.Source, f) && slot.BackingField == null)).ToList();
            var instanceAutoAccessors = classStmt.AutoAccessors?.Where(accessor => !accessor.IsStatic) ?? [];
            var elements = instanceFieldsWithInit.Cast<Stmt>().Concat(instanceAutoAccessors)
                .OrderBy(element => element is Stmt.Field field ? field.Name.SourceOrderOffset : ((Stmt.AutoAccessor)element).Name.SourceOrderOffset).ToList();
            if (elements.Count > 0 || _classes.PrivateElements.Require(className).Storage != null)
            {
                ctx.FieldsField = fieldsField;
                ctx.IsInstanceMethod = true;
                var initEmitter = new ILEmitter(ctx);

                var privateStorage = EmitPrivateFieldStorage(il, className);
                foreach (var element in elements)
                {
                    if (element is Stmt.AutoAccessor accessor)
                    {
                        EmitAutoAccessorInitializer(initEmitter, accessor, className, isStatic: false);
                        continue;
                    }
                    var field = (Stmt.Field)element;
                    if (field.IsPrivate)
                    {
                        EmitPrivateFieldInitializer(il, field, privateStorage!, initEmitter);
                        continue;
                    }
                    // Handle computed property names (e.g., [mySymbol]: string = "value")
                    if (field.ComputedKey != null)
                    {
                        // Computed keys use dynamic SetIndex to support Symbol keys
                        // Stack: this
                        il.Emit(OpCodes.Ldarg_0);
                        // Load the key captured when the class definition was evaluated.
                        il.Emit(OpCodes.Ldsfld, _classes.DeferredDefinitions.RequireFieldKey(field));
                        // Emit initializer value; a field with no initializer is still an own
                        // property whose value is undefined.
                        if (field.Initializer != null)
                        {
                            initEmitter.EmitExpression(field.Initializer);
                            initEmitter.EmitBoxIfNeeded(field.Initializer);
                        }
                        else
                        {
                            il.Emit(OpCodes.Ldsfld, _runtime.Sentinels.UndefinedInstance);
                        }
                        // Call Runtime.SetIndex(object, key, value)
                        il.Emit(OpCodes.Call, _runtime.ObjectWrite.Index);
                        continue;
                    }

                    string fieldName = field.Name.Lexeme;
                    string pascalName = GetClassRegistry().OwnGuestFieldPropertyName(typeBuilder, classStmt.Fields, fieldName);

                    // Check if this is a declared property with a backing field (using PascalCase key)
                    if (_typedInterop.PropertyBackingFields.TryGetValue(className, out var backingFields) &&
                        backingFields.TryGetValue(pascalName, out var backingField))
                    {
                        // Store directly in backing field
                        il.Emit(OpCodes.Ldarg_0);  // this

                        // Unannotated omitted fields have object backing storage, not CLR null.
                        if (field.Initializer == null)
                        {
                            il.Emit(OpCodes.Ldsfld, _runtime.Sentinels.UndefinedInstance);
                            il.Emit(OpCodes.Stfld, EmitterTypeHelpers.SelfFieldReference(backingField));
                            continue;
                        }

                        // Emit initializer expression
                        initEmitter.EmitExpression(field.Initializer!);

                        // Convert to proper type if needed
                        Type targetType = _typedInterop.PropertyTypes[className][pascalName];
                        if (GetClassRegistry().TryGetOwnGuestDataField((TypeBuilder)backingField.DeclaringType!, fieldName, out var guestField)
                            && guestField.IsPrimitive)
                        {
                            initEmitter.EmitBoxIfNeeded(field.Initializer!);
                            il.Emit(OpCodes.Call, EmitterTypeHelpers.SelfMethodReference(guestField.GuestSetter));
                        }
                        else
                        {
                            EmitTypeConversion(il, initEmitter, field.Initializer!, targetType);
                            il.Emit(OpCodes.Stfld, backingField);
                        }
                    }
                    else
                    {
                        // Fallback: store in _extras dictionary (for fields without backing fields)
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Call, EmitterTypeHelpers.SelfMethodReference(ensureFields));
                        il.Emit(OpCodes.Ldstr, fieldName);
                        // number[] unboxing: an `arr: number[] = []` field is created as a numeric $Array
                        // (escaping by nature — a field is aliasable), so `this.arr[i]=v` writes unboxed.
                        if (field.Initializer == null)
                            il.Emit(OpCodes.Ldsfld, _runtime.Sentinels.UndefinedInstance);
                        else if (!initEmitter.TryEmitNumericEmptyArrayInit(field.TypeAnnotation, field.Initializer))
                        {
                            initEmitter.EmitExpression(field.Initializer!);
                            initEmitter.EmitBoxIfNeeded(field.Initializer!);
                        }
                        il.Emit(OpCodes.Callvirt, _types.DictionaryStringObjectSetItem);
                    }
                }
            }
            if (nativeDone is { } done) il.MarkLabel(done);
        }
    }

    // Install the method brand before evaluating fields; each field becomes present
    // only after its initializer completes.
    private LocalBuilder? EmitPrivateFieldStorage(ILGenerator il, string className,
        CompilationContext? context = null, ILEmitter? emitter = null)
    {
        var elements = _classes.PrivateElements.Require(className);
        if (elements.Storage is not { } storage) return null;
        var slots = il.DeclareLocal(_types.DictionaryStringObject);
        var table = il.DeclareLocal(storage.FieldType);
        if (context?.CurrentClassExpr != null && context.ClassDefinitionParameterIndex is { } definitionParameter)
        {
            il.Emit(OpCodes.Ldarg, definitionParameter);
            il.Emit(OpCodes.Castclass, _runtime.ClassDefinitions.Type);
            il.Emit(OpCodes.Ldfld, _runtime.ClassDefinitions.PrivateMembers);
            il.Emit(OpCodes.Ldstr, "'instanceStorage");
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "get_Item", _types.String));
            il.Emit(OpCodes.Castclass, storage.FieldType);
        }
        else il.Emit(OpCodes.Ldsfld, GetClassRegistry().ResolvePrivateStorage(className, storage));
        il.Emit(OpCodes.Stloc, table);
        var receiver = il.DeclareLocal(_types.Object);
        if (context?.ClassConstructorReceiver is { } effective) il.Emit(OpCodes.Ldloc, effective);
        else il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Stloc, receiver);
        var fresh = il.DefineLabel();
        var ready = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, table); il.Emit(OpCodes.Ldloc, receiver); il.Emit(OpCodes.Ldloca, slots);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(storage.FieldType, "TryGetValue", _types.Object, _types.DictionaryStringObject.MakeByRefType()));
        il.Emit(OpCodes.Brfalse, fresh);
        if (elements.Methods.Count > 0)
            GuestErrorEmitter.ThrowTypeError(il, _runtime, "Cannot initialize private methods twice on the same object");
        il.Emit(OpCodes.Br, ready);
        il.MarkLabel(fresh);
        il.Emit(OpCodes.Ldc_I4, elements.FieldNames.Count);
        il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.DictionaryStringObject, _types.Int32));
        il.Emit(OpCodes.Stloc, slots);
        il.Emit(OpCodes.Ldloc, table);
        il.Emit(OpCodes.Ldloc, receiver);
        il.Emit(OpCodes.Ldloc, slots);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(storage.FieldType, "Add", typeof(object), _types.DictionaryStringObject));
        il.MarkLabel(ready);
        return slots;
    }

    private void EmitPrivateFieldInitializer(ILGenerator il, Stmt.Field field, LocalBuilder slots, ILEmitter emitter)
    {
        var value = il.DeclareLocal(_types.Object);
        if (field.Initializer is { } initializer)
        {
            emitter.EmitExpression(initializer);
            emitter.EmitBoxIfNeeded(initializer);
        }
        else il.Emit(OpCodes.Ldsfld, _runtime.Sentinels.UndefinedInstance);
        il.Emit(OpCodes.Stloc, value);
        var fresh = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, slots); il.Emit(OpCodes.Ldstr, field.Name.Lexeme.TrimStart('#'));
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "ContainsKey", _types.String));
        il.Emit(OpCodes.Brfalse, fresh);
        GuestErrorEmitter.ThrowTypeError(il, _runtime, "Cannot initialize private field twice on the same object");
        il.MarkLabel(fresh);
        il.Emit(OpCodes.Ldloc, slots);
        il.Emit(OpCodes.Ldstr, field.Name.Lexeme.TrimStart('#'));
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Callvirt, _types.DictionaryStringObjectSetItem);
    }
}
