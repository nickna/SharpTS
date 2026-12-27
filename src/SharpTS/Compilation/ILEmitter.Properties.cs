using System.Reflection.Emit;
using SharpTS.Compilation.Emitters;
using SharpTS.Diagnostics.Exceptions;
using SharpTS.Parsing;
using SharpTS.Runtime.BuiltIns;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

/// <summary>
/// Core property access methods for the IL emitter (get, set, index, direct dispatch, special cases).
/// Literal emission is in ILEmitter.Properties.Literals.cs.
/// External/static member access is in ILEmitter.Properties.External.cs.
/// Private class elements are in ILEmitter.Properties.Private.cs.
/// Built-in type property access is in ILEmitter.Properties.BuiltIns.cs.
/// </summary>
public partial class ILEmitter
{
    protected override void EmitGet(Expr.Get g) => EmitGet(g, numericConsumer: false);

    private void EmitGet(Expr.Get g, bool numericConsumer)
    {
        if (!TryEmitPublicationLength(g, numericConsumer)) EmitOrdinaryGet(g, numericConsumer);
    }

    private void EmitOrdinaryGet(Expr.Get g, bool numericConsumer)
    {
        if (TryEmitProjectedRecordRead(g)) return;
        object? factReceiver = PrimitiveFieldReceiverIdentity(g.Object);
        if (factReceiver is null || !_nativePrimitiveFieldFacts.Any(fact =>
                Equals(fact.Receiver, factReceiver) &&
                fact.Getter.Name == "get_" + NamingConventions.ToPascalCase(g.Name.Lexeme)))
            _nativePrimitiveFieldFacts.Clear();
        if (!g.Optional && TryEmitConstEnumMember(g.Object, g.Name.Lexeme)) return;
        if (TryEmitGuestThisGet(g)) return;
        if (TryEmitEventEmitterFacadeGet(g)) return;
        if (TryEmitStableRecordDestructureGet(g))
            return;

        if (g is { Optional: false, Name.Lexeme: "length", Object: Expr.Variable keys } &&
            _ctx.Locals.TryGetTag(keys.Name.Lexeme, out var tag) && ReferenceEquals(tag, ObjectKeyCountTag) &&
            _ctx.TypeMap?.IsObjectKeyCount(keys.Name) == true)
        {
            IL.Emit(OpCodes.Ldloc, _ctx.Locals.GetLocal(keys.Name.Lexeme)!);
            SetStackType(StackType.Double);
            return;
        }

        // Promoted string-accumulator `.length` (#857): direct StringBuilder.Length. .NET StringBuilder
        // .Length is UTF-16 code units, identical to JS string .length — no materialization.
        if (!g.Optional && g.Name.Lexeme == "length" && g.Object is Expr.Variable accLenVar
            && _ctx.TryGetPromotedStringAccumulator(accLenVar.Name.Lexeme) is { } accLenSb)
        {
            IL.Emit(OpCodes.Ldloc, accLenSb);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetProperty(_ctx.Types.StringBuilder, "Length").GetGetMethod()!);
            IL.Emit(OpCodes.Conv_R8);
            SetStackType(StackType.Double);
            return;
        }

        if (TryEmitGlobalReplacementLengthRead(g) || StringEmitter.TryEmitPrimitiveStringLengthGet(this, g))
            return;

        if (!g.Optional
            && g.Name.Lexeme == "length"
            && g.Object is Expr.Variable restLength
            && _ctx.FlattenedNumericRestParameter is { } flattenedLength
            && restLength.Name.Lexeme == flattenedLength.Name)
        {
            EmitDoubleConstant(flattenedLength.Length);
            SetStackType(StackType.Double);
            return;
        }

        if (!g.Optional
            && g.Name.Lexeme == "length"
            && g.Object is Expr.Variable typedArrayLength
            && _ctx.TryGetHoistedTypedArray(typedArrayLength.Name.Lexeme) is
                { Backing: { } backing })
        {
            IL.Emit(OpCodes.Ldloc, backing.LengthLocal);
            IL.Emit(OpCodes.Conv_R8);
            SetStackType(StackType.Double);
            return;
        }

        // CommonJS: `module.exports` reads → ldsfld $exports
        if (TryEmitCjsGet(g)) return;

        // Built-in module live property reads (cluster.schedulingPolicy, #1170).
        // Must precede the TypeInfo.Record fast path — the namespace object is
        // Record-typed, but these members are live runtime state, not dict entries.
        if (TryEmitBuiltInModuleLivePropertyGet(g)) return;

        // Promoted object-literal shape struct (#862): `o.KEY` reads the typed struct field directly
        // (ldloca + ldfld) — no Dictionary lookup, no string hash, no unbox. Keyed off the slot's CLR
        // type, so it is scope-correct and never misfires for a non-promoted local. The analyzer
        // guarantees KEY is one of the shape's fields. Must precede the TypeInfo.Record fast path below:
        // a promoted local is also Record-typed, but its slot is a struct, not a Dictionary.
        if (!g.Optional && g.Object is Expr.Variable shapeVarGet
            && _ctx.TryGetPromotedObjectLocal(shapeVarGet.Name.Lexeme) is { } poGet
            && poGet.Shape.FieldBuilders.TryGetValue(g.Name.Lexeme, out var fbGet))
        {
            IL.Emit(OpCodes.Ldloca, poGet.Local);
            IL.Emit(OpCodes.Ldfld, fbGet);
            SetStackTypeForFieldType(fbGet.FieldType);
            return;
        }

        // A carrier-typed, immutable parameter remains the exact generated CLR
        // record throughout the function. When flow analysis has also narrowed
        // away null, emit the recursive slot load directly: no isinst, materialized
        // guard, descriptor probe, or general GetProperty fallback is observable.
        if (TryEmitExactCompactRecordParameterGet(g))
            return;

        // The implicit arguments binding has an ordinary length descriptor.
        if (g.Name.Lexeme == "length"
            && g.Object is Expr.Variable { Name.Lexeme: "arguments" }
            && _ctx.Runtime is { } argumentsRuntime)
        {
            EmitExpression(g.Object);
            EmitBoxIfNeeded(g.Object);
            IL.Emit(OpCodes.Ldstr, "length");
            IL.Emit(OpCodes.Call, argumentsRuntime.ObjectRead.Property);
            SetStackUnknown();
            return;
        }

        // Static type property dispatch via registry (Math.PI, Number.MAX_VALUE, Symbol.iterator, etc.)
        if (g.Object is Expr.Variable staticVar
            && CanUseStaticTypeStrategy(staticVar.Name.Lexeme)
            && _ctx.TypeEmitterRegistry != null)
        {
            var staticStrategy = _ctx.TypeEmitterRegistry.GetStaticStrategy(staticVar.Name.Lexeme);
            if (staticStrategy != null && staticStrategy.TryEmitStaticPropertyGet(this, g.Name.Lexeme))
            {
                SetStackUnknown();
                return;
            }
        }

        // Special case: globalThis.Math.PI, globalThis.JSON.parse, etc.
        if (TryEmitGlobalThisChainedProperty(g))
        {
            return;
        }

        if (ResolveBuiltInModuleEmitter(g.Object)?.TryEmitPropertyGet(this, g.Name.Lexeme) == true)
        {
            SetStackUnknown();
            return;
        }

        // EventEmitter.defaultMaxListeners static property
        if (g.Object is Expr.Variable eeVar && g.Name.Lexeme == "defaultMaxListeners" &&
            _ctx.BuiltInModuleMethodBindings?.TryGetValue(eeVar.Name.Lexeme, out var eeBinding) == true &&
            eeBinding.ModuleName == "events" && eeBinding.MethodName == "EventEmitter" &&
            _ctx.Runtime is not null)
        {
            IL.Emit(OpCodes.Ldsfld, _ctx.Runtime.EventEmitter.DefaultMaxListeners);
            IL.Emit(OpCodes.Conv_R8);
            IL.Emit(OpCodes.Box, _ctx.Types.Double);
            SetStackUnknown();
            return;
        }

        if (ResolveEnumReceiver(g.Object) is { } enumReceiver
            && TryEmitEnumMember(g.Object, enumReceiver, g.Name.Lexeme)) return;

        // External read of a namespace-level mutable variable must observe the live binding,
        // not the declaration-time snapshot stored in the namespace object (#623). Redirect
        // `N.x` (and nested `N.M.x`) to the var's static backing field — the same field member
        // functions read and write (#567) — so a mutation made through a member function is
        // visible here. Mirrors the interpreter's live-binding exposure.
        if (TryEmitNamespaceVarGet(g)) return;

        // Handle static member access via 'this' in static context (static blocks, static methods)
        // In static blocks, 'this' refers to the class constructor, so this.property accesses static members
        if (g.Object is Expr.This && !_ctx.IsInstanceMethod && !_ctx.HasGuestReceiver
            && _ctx.GuestThisVariableName == null && _ctx.ClassDefinitionParameterIndex == null && _ctx.CurrentClassBuilder != null)
        {
            // Use cached CurrentClassName instead of linear search
            string? currentClassName = _ctx.CurrentClassName;

            if (currentClassName != null)
            {
                if (EmitStaticMemberAccess(currentClassName, _ctx.CurrentClassBuilder, g.Object, g.Name.Lexeme, g.Optional))
                {
                    return;
                }
            }
        }

        if (TryEmitStaticClassMethodValue(g))
            return;

        // Handle static member access via class name
        if (g.Object is Expr.Variable classVar && !_resolver.HasVariable(classVar.Name.Lexeme))
        {
            string resolvedClassName = _ctx.ResolveClassName(_ctx.TypeMap?.Get(classVar), classVar.Name.Lexeme);
            if (_ctx.Classes.TryGetValue(resolvedClassName, out var classBuilder))
            {
                if (_ctx.ClassRegistry!.IsSourceStaticGetter(resolvedClassName, g.Name.Lexeme))
                {
                    EmitRuntimeStaticMemberRead(g.Object, g.Name.Lexeme);
                    return;
                }

                // Try static getter first (for auto-accessors and explicit static accessors)
                if (_ctx.ClassRegistry!.TryGetCallableStaticGetter(resolvedClassName, g.Name.Lexeme, classBuilder, out var staticGetter))
                {
                    EmitStaticGetterCall(staticGetter!);
                    return;
                }

                // Try to find static field using stored FieldBuilders
                // Use TryGetCallableStaticField to handle generic classes properly
                if (_ctx.ClassRegistry!.TryGetCallableStaticField(resolvedClassName, g.Name.Lexeme, classBuilder, out var callableStaticField))
                {
                    EmitStaticFieldLoadWithShadow(resolvedClassName, classBuilder, g.Name.Lexeme, callableStaticField!);
                    return;
                }

                // Static methods are handled in EmitCall, so just fall through for now
                // If we get here for a method reference (not call), we'll use the generic path
            }
        }

        // Handle static member access via imported class alias (import X = require('./module') where module exports a class)
        if (g.Object is Expr.Variable importedClassVar &&
            _ctx.ImportedClassAliases?.TryGetValue(importedClassVar.Name.Lexeme, out var importedQualifiedClassName) == true &&
            _ctx.Classes.TryGetValue(importedQualifiedClassName, out var importedClassBuilder))
        {
            if (_ctx.ClassRegistry!.IsSourceStaticGetter(importedQualifiedClassName, g.Name.Lexeme))
            {
                EmitRuntimeStaticMemberRead(g.Object, g.Name.Lexeme);
                return;
            }

            // Try static getter first
            if (_ctx.ClassRegistry!.TryGetCallableStaticGetter(importedQualifiedClassName, g.Name.Lexeme, importedClassBuilder, out var importedStaticGetter))
            {
                EmitStaticGetterCall(importedStaticGetter!);
                return;
            }

            // Try static field
            if (_ctx.ClassRegistry!.TryGetCallableStaticField(importedQualifiedClassName, g.Name.Lexeme, importedClassBuilder, out var importedStaticField))
            {
                EmitStaticFieldLoadWithShadow(importedQualifiedClassName, importedClassBuilder, g.Name.Lexeme, importedStaticField!);
                return;
            }
        }



        // Handle static property access on external .NET types (@DotNetType)
        if (g.Object is Expr.Variable extVar && _ctx.TypeMapper.ExternalTypes.TryGetValue(extVar.Name.Lexeme, out var externalType))
        {
            if (TryEmitExternalStaticPropertyGet(externalType, g.Name.Lexeme))
                return;
        }

        if (!g.Optional && g.Name.Lexeme == "length" && g.Object is Expr.Variable queueLength
            && _ctx.TryGetPromotedQueueLocal(queueLength.Name.Lexeme) is { } queueLen)
        {
            IL.Emit(OpCodes.Ldloc, queueLen.Local);
            IL.Emit(OpCodes.Call, queueLen.Queue.Count);
            IL.Emit(OpCodes.Conv_R8);
            SetStackType(StackType.Double);
            return;
        }

        // Promoted typed-array local `.length` (#857): direct List<T>.Count, no GetLength/isinst.
        if (!g.Optional && g.Name.Lexeme == "length" && g.Object is Expr.Variable promVarLen
            && _ctx.TryGetPromotedArrayLocal(promVarLen.Name.Lexeme) is { } promLen)
        {
            var listType = promLen.Descriptor.GetListType(_ctx.Types);
            IL.Emit(OpCodes.Ldloc, promLen.Local);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetProperty(listType, "Count").GetGetMethod()!);
            IL.Emit(OpCodes.Conv_R8);
            SetStackType(StackType.Double);
            return;
        }

        // Promoted numeric Map `.size` (#1482): keep Dictionary.Count as an
        // unboxed TypeScript number. The registry property contract otherwise
        // resets stack tracking to object because ordinary Map properties box.
        if (!g.Optional && g.Name.Lexeme == "size" && g.Object is Expr.Variable mapSizeVar
            && _ctx.TryGetPromotedNumericMapLocal(mapSizeVar.Name.Lexeme) is { } numericMap)
        {
            IL.Emit(OpCodes.Ldloc, numericMap);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetProperty(
                _ctx.Types.DictionaryDoubleDouble, "Count").GetMethod!);
            IL.Emit(OpCodes.Conv_R8);
            SetStackType(StackType.Double);
            return;
        }

        if (!g.Optional && g.Name.Lexeme == "length"
            && ArrayEmitter.TryEmitLengthGet(this, g.Object, numericConsumer: numericConsumer))
            return;

        // Try direct getter dispatch for known class instance types
        TypeInfo? objType = _ctx.TypeMap?.Get(g.Object);
        if (!g.Optional && TryEmitDirectGetterCall(g, objType))
            return;

        // Keep all specialized property routing above (flattened rest,
        // promoted queues/arrays, arguments) before the ordinary array path.
        // Type-first dispatch: Use TypeEmitterRegistry for property getters
        if (objType != null && _ctx.TypeEmitterRegistry != null)
        {
            var strategy = _ctx.TypeEmitterRegistry.GetStrategy(objType);
            if (strategy != null && strategy.TryEmitPropertyGet(this, g.Object, g.Name.Lexeme))
            {
                SetStackUnknown();
                return;
            }
        }

        // Category-based built-in type property dispatch
        if (objType != null && TryEmitBuiltInTypePropertyGet(g, objType))
            return;

        // Phase H fast path: when the receiver's static type is a plain
        // record (`{ x: T, y: U }`), the runtime value is most often a
        // bare `Dictionary<string, object>` produced by EmitObjectLiteral.
        // Bypass GetProperty's isinst chain ($TSNamespace / $Object / Map /
        // Set / Dict / $Array / List / object[] / ...) with a single
        // Isinst Dict + direct TryGetValue. Fall through to GetProperty if
        // the runtime shape doesn't match (function parameters typed as
        // record, class instances assigned to record-typed variables, etc.).
        // Skipped when optional chaining is in play — null-check semantics
        // there are non-trivial and hot-path optionals are rare.
        if (TryEmitInterfaceRecordGet(g, numericConsumer))
            return;

        // Preserve a foreign receiver's actual value for '+' even if all
        // locally constructed carriers have stayed unmaterialized.
        if (!g.Optional
            && objType is TypeInfo.Record recordType
            && (numericConsumer || _ctx.TypeMap?.IsRawNumericResult(g) != true)
            && _ctx.Runtime?.Sentinels.UndefinedInstance != null)
        {
            JsonSerializationShapeAnalyzer.TryAnalyze(recordType, out var analyzed);
            var shape = analyzed as JsonSerializationShape.Record;
            if (TryEmitTypedRecordNumberGet(g, shape, numericConsumer: numericConsumer))
                return;
            EmitTypedRecordPropertyGet(g, shape);
            return;
        }

        // Interface declarations do not define object insertion order. Match an
        // emitted carrier by its field names/types, then use its canonical order.
        // The same runtime type/materialization guards protect class instances,
        // aliases and structurally compatible values with a different layout.
        if (!g.Optional && objType is TypeInfo.Interface interfaceType &&
            TryGetInterfaceReadShape(interfaceType, out var interfaceShape))
        {
            if (TryEmitTypedRecordNumberGet(g, interfaceShape, requireMaterializationGuard: true))
                return;
            EmitTypedRecordPropertyGet(g, interfaceShape, requireMaterializationGuard: true);
            return;
        }

        EmitExpression(g.Object);
        EmitBoxIfNeeded(g.Object);

        if (g.Optional)
        {
            var builder = _ctx.ILBuilder;
            var nullishLabel = builder.DefineLabel("optional_nullish");
            var endLabel = builder.DefineLabel("optional_end");

            // Check for null
            IL.Emit(OpCodes.Dup);
            builder.Emit_Brfalse(nullishLabel);

            // Check for undefined (non-null singleton $Undefined.Instance)
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Isinst, _ctx.Runtime!.Sentinels.UndefinedType);
            builder.Emit_Brtrue(nullishLabel);

            // Not nullish - proceed with property access
            IL.Emit(OpCodes.Ldstr, g.Name.Lexeme);
            IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectRead.Property);
            builder.Emit_Br(endLabel);

            builder.MarkLabel(nullishLabel);
            IL.Emit(OpCodes.Pop);
            // Optional chaining returns undefined (not null) when object is nullish
            IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.Sentinels.UndefinedInstance);

            builder.MarkLabel(endLabel);
        }
        else
        {
            EmitRequiredPropertyGet(g.Name.Lexeme);
        }
    }

    // The boxed receiver is already on the stack. Ordinary member reads and
    // failed record guards must both apply RequireObjectCoercible before [[Get]].
    private void EmitRequiredPropertyGet(string name)
    {
        EmitThrowIfUndefinedReceiverOnStack(name);
        IL.Emit(OpCodes.Ldstr, name);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectRead.Property);
    }

    /// <summary>
    /// Keeps a numeric compact-record slot native through ordinary <c>obj.x</c>
    /// consumers.  The fast arm is guarded by the receiver's exact carrier type
    /// and its own materialization state; the cold arm preserves the general
    /// property lookup and ToNumber semantics.
    /// </summary>
    private bool TryEmitTypedRecordNumberGet(Expr.Get g, JsonSerializationShape.Record? recordShape,
        bool requireMaterializationGuard = false, bool numericConsumer = false)
    {
        if (g.Defaulted || _ctx.ProgramType is null || _ctx.Runtime is not { } runtime ||
            recordShape is null)
        {
            return false;
        }

        int fieldIndex = -1;
        for (int index = 0; index < recordShape.Fields.Count; index++)
        {
            if (recordShape.Fields[index].Key == g.Name.Lexeme)
            {
                fieldIndex = index;
                break;
            }
        }

        string fingerprint = JsonSerializationShapeAnalyzer.Fingerprint(recordShape);
        // General reads retain a materialized slot's actual guest value. Only
        // an unchanged-carrier proof permits an unconditionally numeric result.
        if (!numericConsumer && _ctx.RuntimeFeatures?.CanAssumeCompactObjectRecordIsUnmaterialized(fingerprint) != true)
            return false;
        TypeBuilder? jsonCarrierType = null;
        FieldBuilder? jsonValueField = null;
        TypeBuilder? compactCarrierType = null;
        FieldBuilder? compactValueField = null;
        MethodBuilder? compactIsMaterializedGetter = null;
        bool hasJsonCarrier = fieldIndex >= 0 &&
            runtime.Records.TypedScalarTypes.TryGetValue(
                fingerprint, out jsonCarrierType) &&
            runtime.Records.TypedScalarValueFields.TryGetValue(
                (fingerprint, fieldIndex), out jsonValueField) &&
            jsonValueField.FieldType == _ctx.Types.Double;
        bool hasCompactCarrier = fieldIndex >= 0 &&
            runtime.Records.CompactTypes.TryGetValue(
                fingerprint, out compactCarrierType) &&
            runtime.Records.CompactValueFields.TryGetValue(
                (fingerprint, fieldIndex), out compactValueField) &&
            compactValueField.FieldType == _ctx.Types.Double &&
            runtime.Records.CompactIsMaterializedGetters.TryGetValue(
                fingerprint, out compactIsMaterializedGetter);
        if (!hasJsonCarrier && !hasCompactCarrier)
        {
            return false;
        }

        EmitExpression(g.Object);
        EmitBoxIfNeeded(g.Object);
        var receiver = IL.DeclareLocal(_ctx.Types.Object);
        var result = IL.DeclareLocal(_ctx.Types.Double);
        var tryCompact = IL.DefineLabel();
        var fallback = IL.DefineLabel();
        var end = IL.DefineLabel();
        IL.Emit(OpCodes.Stloc, receiver);

        if (hasJsonCarrier)
        {
            var jsonExact = IL.DeclareLocal(jsonCarrierType!);
            IL.Emit(OpCodes.Ldloc, receiver);
            IL.Emit(OpCodes.Isinst, jsonCarrierType!);
            IL.Emit(OpCodes.Stloc, jsonExact);
            IL.Emit(OpCodes.Ldloc, jsonExact);
            IL.Emit(OpCodes.Brfalse, tryCompact);
            IL.Emit(OpCodes.Ldloc, jsonExact);
            IL.Emit(OpCodes.Callvirt, runtime.Records.RequireScalars().IsMaterializedGetter);
            IL.Emit(OpCodes.Brtrue, fallback);
            if (_ctx.RuntimeFeatures?.UsesDynamicPropertyDescriptors == true)
            {
                IL.Emit(OpCodes.Ldloc, jsonExact);
                IL.Emit(OpCodes.Call, runtime.DescriptorStorage.HasPropertyDescriptors);
                IL.Emit(OpCodes.Brtrue, fallback);
            }
            IL.Emit(OpCodes.Ldloc, jsonExact);
            IL.Emit(OpCodes.Ldfld, jsonValueField!);
            IL.Emit(OpCodes.Stloc, result);
            IL.Emit(OpCodes.Br, end);
        }

        IL.MarkLabel(tryCompact);
        if (hasCompactCarrier)
        {
            var compactExact = IL.DeclareLocal(compactCarrierType!);
            IL.Emit(OpCodes.Ldloc, receiver);
            IL.Emit(OpCodes.Isinst, compactCarrierType!);
            IL.Emit(OpCodes.Stloc, compactExact);
            IL.Emit(OpCodes.Ldloc, compactExact);
            IL.Emit(OpCodes.Brfalse, fallback);
            if (requireMaterializationGuard || !_ctx.RuntimeFeatures!.CanAssumeCompactObjectRecordIsUnmaterialized(
                    fingerprint))
            {
                IL.Emit(OpCodes.Ldloc, compactExact);
                IL.Emit(OpCodes.Call, compactIsMaterializedGetter!);
                IL.Emit(OpCodes.Brtrue, fallback);
            }
            if (_ctx.RuntimeFeatures?.UsesDynamicPropertyDescriptors == true)
            {
                IL.Emit(OpCodes.Ldloc, compactExact);
                IL.Emit(OpCodes.Call, runtime.DescriptorStorage.HasPropertyDescriptors);
                IL.Emit(OpCodes.Brtrue, fallback);
            }
            IL.Emit(OpCodes.Ldloc, compactExact);
            IL.Emit(OpCodes.Ldfld, compactValueField!);
            IL.Emit(OpCodes.Stloc, result);
            IL.Emit(OpCodes.Br, end);
        }
        else
        {
            IL.Emit(OpCodes.Br, fallback);
        }

        IL.MarkLabel(fallback);
        IL.Emit(OpCodes.Ldloc, receiver);
        EmitRequiredPropertyGet(g.Name.Lexeme);
        IL.Emit(OpCodes.Call, runtime.NumericCoercion.ConvertToNumber);
        IL.Emit(OpCodes.Stloc, result);

        IL.MarkLabel(end);
        IL.Emit(OpCodes.Ldloc, result);
        SetStackType(StackType.Double);
        return true;
    }

    /// <summary>
    /// Phase H fast path for <c>obj.x</c> on a record-typed receiver.
    /// Emits a runtime-guarded <c>Dictionary&lt;string, object&gt;.TryGetValue</c>
    /// that bypasses the long isinst chain inside <c>$Runtime.GetProperty</c>
    /// for the common case: object-literal-shaped values produced by
    /// <c>EmitObjectLiteral</c> are bare dictionaries, and the guard
    /// succeeds. On miss (function params typed as record, class
    /// instances downcast to record shape, etc.) we fall through to the
    /// existing dispatch.
    /// </summary>
    private void EmitTypedRecordPropertyGet(Expr.Get g, JsonSerializationShape.Record? recordShape,
        bool requireMaterializationGuard = false)
    {
        EmitExpression(g.Object);
        EmitBoxIfNeeded(g.Object);

        var receiverLocal = IL.DeclareLocal(_ctx.Types.Object);
        bool hasCompactCarrier =
            (_ctx.RuntimeFeatures?.UsesJSON == true ||
             _ctx.RuntimeFeatures?.UsesCompactObjectRecords == true);
        var dictLocal = IL.DeclareLocal(_ctx.Types.DictionaryStringObject);
        var outLocal = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, receiverLocal);

        var fallbackLabel = IL.DefineLabel();
        var endLabel = IL.DefineLabel();
        var notFoundLabel = IL.DefineLabel();
        bool exactCarrierSpecialized = false;

        if (hasCompactCarrier && _ctx.ProgramType is not null &&
            recordShape is not null)
        {
            int scalarIndex = -1;
            for (int index = 0; index < recordShape.Fields.Count; index++)
            {
                if (recordShape.Fields[index].Key == g.Name.Lexeme)
                {
                    scalarIndex = index;
                    break;
                }
            }

            string fingerprint = JsonSerializationShapeAnalyzer.Fingerprint(recordShape);
            if (!g.Defaulted && scalarIndex >= 0 &&
                _ctx.Runtime!.Records.TypedScalarTypes.TryGetValue(
                    fingerprint, out var jsonExactType) &&
                _ctx.Runtime.Records.TypedScalarValueFields.TryGetValue(
                    (fingerprint, scalarIndex), out var jsonExactValueField) &&
                jsonExactValueField.FieldType == _ctx.Types.Double &&
                _ctx.RuntimeFeatures?.CanAssumeCompactObjectRecordIsUnmaterialized(fingerprint) == true)
            {
                // A statically-numbered slot can stay as a native double through
                // the consumer.  The non-carrier fallback applies ToNumber just
                // as the old boxed path's numeric consumer did.
                var jsonExactLocal = IL.DeclareLocal(jsonExactType);
                var numberResult = IL.DeclareLocal(_ctx.Types.Double);
                var jsonFallback = IL.DefineLabel();
                var jsonEnd = IL.DefineLabel();
                IL.Emit(OpCodes.Ldloc, receiverLocal);
                IL.Emit(OpCodes.Isinst, jsonExactType);
                IL.Emit(OpCodes.Stloc, jsonExactLocal);
                IL.Emit(OpCodes.Ldloc, jsonExactLocal);
                IL.Emit(OpCodes.Brfalse, jsonFallback);
                IL.Emit(OpCodes.Ldloc, jsonExactLocal);
                IL.Emit(OpCodes.Callvirt,
                    _ctx.Runtime.Records.RequireScalars().IsMaterializedGetter);
                IL.Emit(OpCodes.Brtrue, jsonFallback);
                if (_ctx.RuntimeFeatures?.UsesDynamicPropertyDescriptors == true)
                {
                    IL.Emit(OpCodes.Ldloc, jsonExactLocal);
                    IL.Emit(OpCodes.Call, _ctx.Runtime.DescriptorStorage.HasPropertyDescriptors);
                    IL.Emit(OpCodes.Brtrue, jsonFallback);
                }
                IL.Emit(OpCodes.Ldloc, jsonExactLocal);
                IL.Emit(OpCodes.Ldfld, jsonExactValueField);
                IL.Emit(OpCodes.Stloc, numberResult);
                IL.Emit(OpCodes.Br, jsonEnd);
                IL.MarkLabel(jsonFallback);
                IL.Emit(OpCodes.Ldloc, receiverLocal);
                EmitRequiredPropertyGet(g.Name.Lexeme);
                IL.Emit(OpCodes.Call, _ctx.Runtime.NumericCoercion.ConvertToNumber);
                IL.Emit(OpCodes.Stloc, numberResult);
                IL.MarkLabel(jsonEnd);
                IL.Emit(OpCodes.Ldloc, numberResult);
                SetStackType(StackType.Double);
                return;
            }
            else if (scalarIndex >= 0 &&
                _ctx.Runtime!.Records.CompactTypes.TryGetValue(
                    fingerprint, out var exactType) &&
                _ctx.Runtime.Records.CompactValueFields.TryGetValue(
                    (fingerprint, scalarIndex), out var exactValueField) &&
                _ctx.Runtime.Records.CompactIsMaterializedGetters.TryGetValue(
                    fingerprint, out var isMaterializedGetter))
            {
                exactCarrierSpecialized = true;
                LocalBuilder exactLocal;
                if (g.Object is Expr.Variable receiverVariable &&
                    _ctx.HoistedCompactRecordParameters.TryGetValue(
                        receiverVariable.Name.Lexeme, out var hoisted) &&
                    hoisted.Fingerprint == fingerprint)
                {
                    exactLocal = hoisted.TypedLocal;
                }
                else
                {
                    exactLocal = IL.DeclareLocal(exactType);
                    IL.Emit(OpCodes.Ldloc, receiverLocal);
                    IL.Emit(OpCodes.Isinst, exactType);
                    IL.Emit(OpCodes.Stloc, exactLocal);
                }
                IL.Emit(OpCodes.Ldloc, exactLocal);
                IL.Emit(OpCodes.Brfalse, fallbackLabel);
                if (requireMaterializationGuard || !_ctx.RuntimeFeatures!.CanAssumeCompactObjectRecordIsUnmaterialized(
                        fingerprint))
                {
                    IL.Emit(OpCodes.Ldloc, exactLocal);
                    IL.Emit(OpCodes.Call, isMaterializedGetter);
                    IL.Emit(OpCodes.Brtrue, fallbackLabel);
                }
                if (_ctx.RuntimeFeatures?.UsesDynamicPropertyDescriptors == true)
                {
                    IL.Emit(OpCodes.Ldloc, exactLocal);
                    IL.Emit(OpCodes.Call, _ctx.Runtime.DescriptorStorage.HasPropertyDescriptors);
                    IL.Emit(OpCodes.Brtrue, fallbackLabel);
                }
                IL.Emit(OpCodes.Ldloc, exactLocal);
                IL.Emit(OpCodes.Ldfld, exactValueField);
                if (exactValueField.FieldType.IsValueType)
                    IL.Emit(OpCodes.Box, exactValueField.FieldType);
                IL.Emit(OpCodes.Br, endLabel);
            }
            else if (scalarIndex >= 0 &&
                _ctx.Runtime!.Records.ScalarInlineTypes.TryGetValue(
                    recordShape.Fields.Count, out var inlineType) &&
                _ctx.Runtime.Records.ScalarInlineGetters.TryGetValue(
                    (recordShape.Fields.Count, scalarIndex), out var directGetter))
            {
                var inlineLocal = IL.DeclareLocal(inlineType);
                var dictionaryLabel = IL.DefineLabel();
                var shapeField = Emitters.JSONStaticEmitter.GetOrDefineShapeField(
                    _ctx, recordShape);
                bool closed = JsonSerializationShapeAnalyzer.IsClosed(recordShape);
                bool carrierTypeIdentifiesShape =
                    _ctx.RuntimeFeatures!.HasUniqueCompactObjectRecordShape(
                        recordShape.Fields.Count,
                        JsonSerializationShapeAnalyzer.Fingerprint(recordShape));
                IL.Emit(OpCodes.Ldloc, receiverLocal);
                IL.Emit(OpCodes.Isinst, inlineType);
                IL.Emit(OpCodes.Stloc, inlineLocal);
                IL.Emit(OpCodes.Ldloc, inlineLocal);
                IL.Emit(OpCodes.Brfalse, dictionaryLabel);
                IL.Emit(OpCodes.Ldloc, inlineLocal);
                IL.Emit(OpCodes.Callvirt, _ctx.Runtime.Records.RequireScalars().IsMaterializedGetter);
                IL.Emit(OpCodes.Brtrue, fallbackLabel);
                // A descriptor can replace an own slot with an accessor, so programs
                // that mention descriptor APIs retain the per-read PDS guard. When
                // the whole-program detector proves those APIs absent, no descriptor
                // entry can exist and the ConditionalWeakTable probe is dead weight.
                if (_ctx.RuntimeFeatures?.UsesDynamicPropertyDescriptors == true)
                {
                    IL.Emit(OpCodes.Ldloc, inlineLocal);
                    IL.Emit(OpCodes.Call, _ctx.Runtime.DescriptorStorage.HasPropertyDescriptors);
                    IL.Emit(OpCodes.Brtrue, fallbackLabel);
                }
                // Prototype mutation cannot shadow this carrier's known own slot.
                // Deletion or any write materializes the record first and is caught
                // by IsMaterialized above, so a separate prototype-table lookup is
                // unnecessary for this exact-shape read.
                if (!carrierTypeIdentifiesShape)
                {
                    IL.Emit(OpCodes.Ldloc, inlineLocal);
                    IL.Emit(OpCodes.Callvirt, _ctx.Runtime.Records.RequireScalars().ShapeGetter);
                    Emitters.JSONStaticEmitter.EmitLazyShapeDescriptor(
                        _ctx, recordShape, shapeField, closed);
                    IL.Emit(OpCodes.Bne_Un, fallbackLabel);
                }
                IL.Emit(OpCodes.Ldloc, inlineLocal);
                IL.Emit(OpCodes.Call, directGetter);
                IL.Emit(OpCodes.Br, endLabel);
                IL.MarkLabel(dictionaryLabel);
            }
        }

        if (!exactCarrierSpecialized)
        {
            // dictLocal = receiver as Dictionary<string, object>
            IL.Emit(OpCodes.Ldloc, receiverLocal);
            IL.Emit(OpCodes.Isinst, _ctx.Types.DictionaryStringObject);
            IL.Emit(OpCodes.Stloc, dictLocal);
            IL.Emit(OpCodes.Ldloc, dictLocal);
            IL.Emit(OpCodes.Brfalse, fallbackLabel);

            // dict.TryGetValue(name, out value) ? value : $Undefined
            IL.Emit(OpCodes.Ldloc, dictLocal);
            IL.Emit(OpCodes.Ldstr, g.Name.Lexeme);
            IL.Emit(OpCodes.Ldloca, outLocal);
            var tryGetValue = _ctx.Types.GetMethod(
                _ctx.Types.DictionaryStringObject,
                "TryGetValue",
                _ctx.Types.String,
                _ctx.Types.Object.MakeByRefType());
            IL.Emit(OpCodes.Callvirt, tryGetValue);
            IL.Emit(OpCodes.Brfalse, notFoundLabel);
            IL.Emit(OpCodes.Ldloc, outLocal);
            IL.Emit(OpCodes.Br, endLabel);

            IL.MarkLabel(notFoundLabel);
            // A record shape describes the field, not whether Receiver owns it.
            // Continue through ordinary [[Get]] so inherited data participates.
            IL.Emit(OpCodes.Br, fallbackLabel);
        }

        IL.MarkLabel(fallbackLabel);
        IL.Emit(OpCodes.Ldloc, receiverLocal);
        EmitRequiredPropertyGet(g.Name.Lexeme);

        IL.MarkLabel(endLabel);
        SetStackUnknown();
    }

    private bool TryEmitExactCompactRecordParameterGet(Expr.Get g)
    {
        if (g.Optional || g.Object is not Expr.Variable receiver ||
            !_ctx.HoistedCompactRecordParameters.TryGetValue(
                receiver.Name.Lexeme, out var hoisted) ||
            !hoisted.IsExact ||
            _ctx.TypeMap?.Get(g.Object) is not { } narrowedRecord ||
            _ctx.RuntimeFeatures is not { } features ||
            (!features.CanAssumeCompactObjectRecordIsUnmaterialized(
                hoisted.Fingerprint) &&
                !_ctx.HoistedCompactRecordMaterializationGuards.Contains(
                    hoisted.Fingerprint)) ||
            features.UsesDynamicPropertyDescriptors ||
            !ILCompiler.TryGetCompactRecordShape(narrowedRecord, out var recordShape) ||
            JsonSerializationShapeAnalyzer.Fingerprint(recordShape) != hoisted.Fingerprint)
            return false;

        int index = -1;
        for (int candidate = 0; candidate < recordShape.Fields.Count; candidate++)
        {
            if (recordShape.Fields[candidate].Key == g.Name.Lexeme)
            {
                index = candidate;
                break;
            }
        }
        if (index < 0 ||
            !_ctx.Runtime!.Records.CompactValueFields.TryGetValue(
                (hoisted.Fingerprint, index), out var field))
            return false;

        IL.Emit(OpCodes.Ldloc, hoisted.TypedLocal);
        IL.Emit(OpCodes.Ldfld, field);
        SetStackTypeForFieldType(field.FieldType);
        return true;
    }

    /// <summary>
    /// Phase I fast path for <c>obj.x = v</c> on a record-typed receiver.
    /// Symmetric to <see cref="EmitTypedRecordPropertyGet"/>, but with
    /// extra guards for the spec-mandated semantics SetProperty handles:
    /// <list type="bullet">
    /// <item>Object.freeze: silent fail in sloppy mode.</item>
    /// <item>Object.seal: existing-property writes succeed, new-property
    /// adds silently fail.</item>
    /// <item>Object.preventExtensions: tracked via PropertyDescriptorStore;
    /// fall back to slow path which calls PDSCanAddProperty.</item>
    /// </list>
    /// We check FrozenObjects/SealedObjects directly; on hit, route to
    /// the slow path. For the non-frozen, non-sealed common case we go
    /// straight to <c>dict.set_Item</c>. Skipping the long isinst chain
    /// inside SetProperty saves ~10 ns/call on hot paths.
    ///
    /// Stack on entry: empty. Stack on exit: <c>[boxedValue]</c> — the
    /// assignment expression's result, matching the slow path.
    /// </summary>
    private void EmitTypedRecordPropertySet(Expr.Set s)
    {
        EmitExpression(s.Object);
        EmitBoxIfNeeded(s.Object);
        var receiverLocal = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, receiverLocal);

        EmitExpression(s.Value);
        EmitBoxIfNeeded(s.Value);
        var valueLocal = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, valueLocal);

        var fallbackLabel = IL.DefineLabel();
        var endLabel = IL.DefineLabel();
        var ignoredLocal = IL.DeclareLocal(_ctx.Types.Object);
        var cwtTryGet = _ctx.Types.GetMethod(
            _ctx.Types.ConditionalWeakTable, "TryGetValue",
            _ctx.Types.Object, _ctx.Types.Object.MakeByRefType());

        // Bail to slow path on Object.freeze/seal — keeps spec semantics
        // intact without having to replicate the property-descriptor
        // dance here. Check FrozenObjects first; then SealedObjects.
        IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.ObjectState.FrozenObjects);
        IL.Emit(OpCodes.Ldloc, receiverLocal);
        IL.Emit(OpCodes.Ldloca, ignoredLocal);
        IL.Emit(OpCodes.Callvirt, cwtTryGet);
        IL.Emit(OpCodes.Brtrue, fallbackLabel);

        IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.ObjectState.SealedObjects);
        IL.Emit(OpCodes.Ldloc, receiverLocal);
        IL.Emit(OpCodes.Ldloca, ignoredLocal);
        IL.Emit(OpCodes.Callvirt, cwtTryGet);
        IL.Emit(OpCodes.Brtrue, fallbackLabel);

        // dictLocal = receiver as Dictionary<string, object>; if null,
        // not the shape we're optimized for → fall back.
        var dictLocal = IL.DeclareLocal(_ctx.Types.DictionaryStringObject);
        IL.Emit(OpCodes.Ldloc, receiverLocal);
        IL.Emit(OpCodes.Isinst, _ctx.Types.DictionaryStringObject);
        IL.Emit(OpCodes.Stloc, dictLocal);
        IL.Emit(OpCodes.Ldloc, dictLocal);
        IL.Emit(OpCodes.Brfalse, fallbackLabel);

        // dict[name] = value
        IL.Emit(OpCodes.Ldloc, dictLocal);
        IL.Emit(OpCodes.Ldstr, s.Name.Lexeme);
        IL.Emit(OpCodes.Ldloc, valueLocal);
        var setItem = _ctx.Types.GetMethod(
            _ctx.Types.DictionaryStringObject, "set_Item",
            _ctx.Types.String, _ctx.Types.Object);
        IL.Emit(OpCodes.Callvirt, setItem);
        IL.Emit(OpCodes.Br, endLabel);

        IL.MarkLabel(fallbackLabel);
        IL.Emit(OpCodes.Ldloc, receiverLocal);
        IL.Emit(OpCodes.Ldstr, s.Name.Lexeme);
        IL.Emit(OpCodes.Ldloc, valueLocal);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectWrite.Property);

        IL.MarkLabel(endLabel);
        IL.Emit(OpCodes.Ldloc, valueLocal);
        SetStackUnknown();
    }

    /// <summary>
    /// Coerces the value currently on the stack to a promoted shape struct field's CLR type (#862).
    /// The analyzer guarantees the value's static kind already matches the field, so the underlying
    /// Ensure* helper is a no-op in practice — it only fixes an unexpected boxed/widened representation.
    /// </summary>
    private void EnsureForFieldType(Type fieldType)
    {
        if (fieldType == _ctx.Types.Double) EnsureDouble();
        else if (fieldType == _ctx.Types.Boolean) EnsureBoolean();
        else EnsureString();
    }

    /// <summary>Sets the stack-type tracker to match a promoted shape struct field's CLR type (#862).</summary>
    private void SetStackTypeForFieldType(Type fieldType)
    {
        if (fieldType == _ctx.Types.Double) SetStackType(StackType.Double);
        else if (fieldType == _ctx.Types.Boolean) SetStackType(StackType.Boolean);
        else SetStackType(StackType.String);
    }

    protected override void EmitSet(Expr.Set s)
    {
        if (TryEmitGuestThisSet(s)) return;
        // CommonJS: `module.exports = X` writes → stsfld $exports
        if (TryEmitCjsSet(s)) return;

        // Built-in module property writes (cluster.schedulingPolicy = x, #1170).
        // Must precede the Record fast path (see EmitGet).
        if (TryEmitBuiltInModulePropertySet(s)) return;

        // Handle globalThis.x = value
        if (s.Object is Expr.Variable gtVar && gtVar.Name.Lexeme == "globalThis")
        {
            EmitExpression(s.Value);
            EnsureBoxed();
            var gtResultTemp = IL.DeclareLocal(_ctx.Types.Object);
            IL.Emit(OpCodes.Stloc, gtResultTemp);
            IL.Emit(OpCodes.Ldstr, s.Name.Lexeme);
            IL.Emit(OpCodes.Ldloc, gtResultTemp);
            EmitGlobalPropertyStore();
            IL.Emit(OpCodes.Ldloc, gtResultTemp); // expression result
            SetStackUnknown();
            return;
        }

        // Handle process.exitCode assignment
        if (s.Object is Expr.Variable processVar && processVar.Name.Lexeme == "process" && s.Name.Lexeme == "exitCode")
        {
            EmitExpression(s.Value);
            // #886: coerce to a native double only when the value isn't already one.
            // An unconditional EmitUnboxToDouble() (Convert.ToDouble(object)) fails IL
            // verification for native-double inputs (e.g. a numeric literal), which arrive
            // unboxed with _stackType == Double.
            EnsureDouble();
            IL.Emit(OpCodes.Conv_I4);
            IL.Emit(OpCodes.Dup); // Keep value for expression result
            IL.Emit(OpCodes.Call, _ctx.Types.GetPropertySetter(_ctx.Types.Environment, "ExitCode"));
            IL.Emit(OpCodes.Conv_R8); // Convert back to double for JS number
            // #886: EmitBoxDouble boxes AND resets _stackType to Unknown. A raw
            // IL.Emit(Box) leaves _stackType == Double stale over a boxed value, so a
            // downstream consumer (e.g. the top-level await-drain wrapper) emits a second
            // box and the IL fails verification.
            EmitBoxDouble();
            return;
        }

        // Other `process.X = value` assignments route through the live
        // $Process object's SetProperty: title, the deprecation flags, and
        // arbitrary expando properties (epic #1078).
        if (s.Object is Expr.Variable processSetVar && processSetVar.Name.Lexeme == "process")
        {
            EmitExpression(s.Value);
            EmitBoxIfNeeded(s.Value);
            var processValueTemp = IL.DeclareLocal(_ctx.Types.Object);
            IL.Emit(OpCodes.Stloc, processValueTemp);
            IL.Emit(OpCodes.Call, _ctx.Runtime!.Process.GetObject);
            IL.Emit(OpCodes.Castclass, _ctx.Runtime!.ObjectFields.Interface);
            IL.Emit(OpCodes.Ldstr, s.Name.Lexeme);
            IL.Emit(OpCodes.Ldloc, processValueTemp);
            IL.Emit(OpCodes.Callvirt, _ctx.Runtime!.ObjectFields.SetProperty);
            IL.Emit(OpCodes.Ldloc, processValueTemp); // expression result
            SetStackUnknown();
            return;
        }

        // Promoted object-literal shape struct (#862): `o.KEY = v` writes the typed struct field
        // directly (ldloca + stfld) — no Dictionary, no freeze/seal probe, no boxing. The expression's
        // result is the assigned value (typed). Keyed off the slot's CLR type (scope-correct). The
        // analyzer guarantees KEY ∈ shape and v's static kind matches the field. Must precede the
        // TypeInfo.Record fast path below (a promoted local is Record-typed but slot is a struct).
        if (s.Object is Expr.Variable shapeVarSet
            && _ctx.TryGetPromotedObjectLocal(shapeVarSet.Name.Lexeme) is { } poSet
            && poSet.Shape.FieldBuilders.TryGetValue(s.Name.Lexeme, out var fbSet))
        {
            EmitExpression(s.Value);
            EnsureForFieldType(fbSet.FieldType);
            var valueTemp = IL.DeclareLocal(fbSet.FieldType);
            IL.Emit(OpCodes.Stloc, valueTemp);
            IL.Emit(OpCodes.Ldloca, poSet.Local);
            IL.Emit(OpCodes.Ldloc, valueTemp);
            IL.Emit(OpCodes.Stfld, fbSet);
            IL.Emit(OpCodes.Ldloc, valueTemp); // expression result: the assigned value
            SetStackTypeForFieldType(fbSet.FieldType);
            return;
        }

        // Handle static property assignment via 'this' in static context (static blocks, static methods)
        if (s.Object is Expr.This && !_ctx.IsInstanceMethod && !_ctx.HasGuestReceiver
            && _ctx.GuestThisVariableName == null && _ctx.ClassDefinitionParameterIndex == null && _ctx.CurrentClassBuilder != null)
        {
            // First check for class expressions
            if (_ctx.CurrentClassExpr != null &&
                _ctx.ClassExprStaticFields != null &&
                _ctx.ClassExprStaticFields.TryGetValue(_ctx.CurrentClassExpr, out var classExprStaticFields) &&
                classExprStaticFields.TryGetValue(s.Name.Lexeme, out var classExprStaticField))
            {
                EmitExpression(s.Value);
                EmitBoxIfNeeded(s.Value);
                IL.Emit(OpCodes.Dup); // Keep value for expression result
                IL.Emit(OpCodes.Stsfld, classExprStaticField);
                return;
            }

            // Use cached CurrentClassName instead of linear search (class declarations)
            string? currentClassName = _ctx.CurrentClassName;

            if (currentClassName != null)
            {
                // Emit as static field assignment on the current class
                if (EmitStaticMemberSet(currentClassName, _ctx.CurrentClassBuilder, s.Object, s.Name.Lexeme, s.Value))
                {
                    return;
                }
            }
        }

        // Handle static property assignment via class name: delegate to EmitStaticMemberSet
        // which handles setters (auto-accessor + explicit), regular static fields, and private
        // static fields with correct signature-driven coercion + return-value handling.
        if (s.Object is Expr.Variable classVar && !_resolver.HasVariable(classVar.Name.Lexeme))
        {
            string resolvedClassName = _ctx.ResolveClassName(_ctx.TypeMap?.Get(classVar), classVar.Name.Lexeme);
            if (_ctx.Classes.TryGetValue(resolvedClassName, out var classBuilder))
            {
                if (EmitStaticMemberSet(resolvedClassName, classBuilder, s.Object, s.Name.Lexeme, s.Value))
                    return;
            }
        }

        // Try direct setter dispatch for known class instance types
        TypeInfo? objType = _ctx.TypeMap?.Get(s.Object);
        if (TryEmitDirectSetterCall(s.Object, objType, s.Name.Lexeme, s.Value))
            return;

        // Type-first dispatch: Use TypeEmitterRegistry for property setters
        if (objType != null && _ctx.TypeEmitterRegistry != null)
        {
            var strategy = _ctx.TypeEmitterRegistry.GetStrategy(objType);
            if (strategy != null && strategy.TryEmitPropertySet(this, s.Object, s.Name.Lexeme, s.Value))
            {
                SetStackUnknown();
                return;
            }
        }

        // Phase I fast path: symmetric to the EmitGet typed-record fast
        // path. When the receiver's static type is `TypeInfo.Record`, the
        // runtime value is most often a bare `Dictionary<string, object>`
        // produced by EmitObjectLiteral. Bypass SetProperty's isinst
        // chain with a direct `Castclass Dictionary; set_Item` on the
        // common case, falling through to SetProperty for non-Dict
        // shapes ($Object with setters, class instances, etc.).
        // Skipped under strict mode — SetPropertyStrict surfaces a
        // TypeError for assignments to read-only properties / sealed
        // objects, which we can't replicate in IL without re-doing the
        // dispatch chain.
        if (!_ctx.IsStrictMode
            && objType is TypeInfo.Record)
        {
            EmitTypedRecordPropertySet(s);
            return;
        }

        // Build stack for SetProperty(obj, name, value) or SetPropertyStrict(obj, name, value, strictMode).
        // The LHS base is evaluated and recorded before the RHS (ECMA-262 §13.15 — the
        // reference's base is captured during LeftHandSideExpression eval), and the RHS
        // value is captured into a local so the coercibility guard below runs AFTER its
        // side effects (PutValue follows RHS evaluation).
        EmitExpression(s.Object);
        EmitBoxIfNeeded(s.Object);
        var setRecvLocal = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, setRecvLocal);

        EmitExpression(s.Value);
        EmitBoxIfNeeded(s.Value);
        var setResultLocal = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, setResultLocal);

        // RequireObjectCoercible (PutValue): a null/undefined base throws a guest
        // TypeError ("Cannot set properties of undefined|null (setting 'X')") instead
        // of silently no-op'ing. Compiled sloppy `this` is the globalThis sentinel, so
        // `this.x = v` in a loose function still routes to GlobalThisSetProperty. (#733)
        // Null-placeholder globals (e.g. `process`) are exempt.
        if (!IsNullPlaceholderGlobal(s.Object))
            EmitThrowIfReceiverUndefined(setRecvLocal, s.Name.Lexeme, isWrite: true);

        // Stack: [obj, name, value] - call SetProperty or SetPropertyStrict
        IL.Emit(OpCodes.Ldloc, setRecvLocal);
        IL.Emit(OpCodes.Ldstr, s.Name.Lexeme);
        IL.Emit(OpCodes.Ldloc, setResultLocal);
        if (_ctx.IsStrictMode)
        {
            IL.Emit(OpCodes.Ldc_I4_1); // true for strict mode
            IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectWrite.PropertyStrict);
        }
        else
        {
            IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectWrite.Property);
        }

        // Put result back on stack
        IL.Emit(OpCodes.Ldloc, setResultLocal);
    }

    private string? ResolveEnumReceiver(Expr receiver)
    {
        if (receiver is not Expr.Variable variable) return null;
        string name = variable.Name.Lexeme;
        var checkedType = _ctx.TypeMap?.Get(variable);
        // Checked aliases and re-exports share the declaring enum's binding.
        string enumName = checkedType is TypeInfo.Enum { IsConst: true }
            && _ctx.TypeMap?.GetValueBinding(variable.Name) is { } binding
            && _ctx.ConstEnumBindingNames?.TryGetValue(binding, out var boundName) == true
            ? boundName : _ctx.ResolveEnumName(name);
        if (_ctx.EnumMembers?.ContainsKey(enumName) != true || _ctx.HasLoopBodyBindingAccess(name)
            || HasClassDefinitionCaptureShadow(name) || TryGetClassDefinitionCaptureSlot(name, out _)
            || _ctx.InnerFunctionMethodsByName?.ContainsKey(name) == true
            || _ctx.CurrentClassExpr?.Name?.Lexeme == name || _ctx.ResolveNamespaceVariableField(name) != null
            || checkedType is not (null or TypeInfo.Any or TypeInfo.Enum)) return null;

        // Imported const enums have a module slot but no runtime value. Keep
        // their checked inlining after ruling out callable-local shadows.
        if (_resolver.HasVariable(name) && !(checkedType is TypeInfo.Enum { IsConst: true }
            && _ctx.CurrentModulePath is { } path
            && _ctx.ModuleImportFields?.GetValueOrDefault(path)?.ContainsKey(name) == true)) return null;
        return enumName;
    }

    private bool TryEmitEnumMember(Expr receiver, string enumName, string name)
    {
        if (_ctx.EnumValueFields?.ContainsKey(enumName) == true)
        {
            EmitExpression(receiver);
            EnsureBoxed();
            IL.Emit(OpCodes.Ldstr, name);
            IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectRead.Property);
            SetStackUnknown();
            return true;
        }

        if (_ctx.EnumMembers is not { } enums || !enums.TryGetValue(enumName, out var members)
            || !members.TryGetValue(name, out var value)) return false;

        if (value is double number)
        {
            IL.Emit(OpCodes.Ldc_R8, number);
            IL.Emit(OpCodes.Box, _ctx.Types.Double);
            SetStackUnknown();
        }
        else if (value is string text)
        {
            IL.Emit(OpCodes.Ldstr, text);
            SetStackType(StackType.String);
        }
        return true;
    }

    protected override void EmitGetIndex(Expr.GetIndex gi)
    {
        if (!TryEmitPublicationIndex(gi)) EmitOrdinaryGetIndex(gi);
    }

    private void EmitOrdinaryGetIndex(Expr.GetIndex gi)
    {
        if (TryEmitProjectedRecordRead(gi)) return;
        if (!gi.Optional && gi.Index is Expr.Literal { Value: string enumMemberName } && TryEmitConstEnumMember(gi.Object, enumMemberName))
            return;

        if (gi.Object is Expr.Super { Method: null })
        {
            EmitComputedSuperGet(gi);
            return;
        }

        if (TryEmitStableArrayDestructureGet(gi))
            return;

        if (TryEmitFlattenedNumericRestIndex(gi))
            return;

        if (TryEmitStableMapEntryIndex(gi))
            return;

        string? enumReceiver = gi.Optional ? null : ResolveEnumReceiver(gi.Object);
        if (enumReceiver != null && gi.Index is Expr.Literal { Value: string enumMember }
            && TryEmitEnumMember(gi.Object, enumReceiver, enumMember))
            return;

        // A literal string key on a built-in constructor/namespace is the
        // computed-property spelling of the same ordinary property access:
        // Number["MAX_VALUE"] === Number.MAX_VALUE, Math["PI"] === Math.PI,
        // Date["prototype"] === Date.prototype, and so on.  The dot form is
        // handled by the static-emitter registry near the top of EmitGet;
        // route the bracket form through that same source of truth instead of
        // evaluating the bare built-in token and hoping the generic runtime
        // Type/namespace dispatch has duplicated every static property.
        if (!gi.Optional
            && gi.Object is Expr.Variable staticIndexVar
            && gi.Index is Expr.Literal { Value: string staticIndexName }
            && (staticIndexVar.Name.Lexeme is not ("Number" or "Math" or "ArrayBuffer" or "globalThis" or "Reflect" or "Iterator")
                || CanUseStaticTypeStrategy(staticIndexVar.Name.Lexeme))
            && _ctx.TypeEmitterRegistry?.GetStaticStrategy(staticIndexVar.Name.Lexeme) is { } staticIndexStrategy
            && staticIndexStrategy.TryEmitStaticPropertyGet(this, staticIndexName))
        {
            SetStackUnknown();
            return;
        }

        // A statically known external CLR instance can expose a real indexer. Emit its getter
        // directly so compiled output remains standalone and matches interpreter reflection.
        if (!gi.Optional &&
            TryResolveExternalReceiverType(gi.Object, out var externalIndexerType) &&
            TryEmitExternalIndexerGet(gi.Object, externalIndexerType, gi.Index))
        {
            return;
        }

        // Optional bracket access: emit nullish check around the entire index operation
        if (gi.Optional)
        {
            EmitExpression(gi.Object);
            EmitBoxIfNeeded(gi.Object);

            var builder = _ctx.ILBuilder;
            var nullishLabel = builder.DefineLabel("optional_idx_nullish");
            var endLabel = builder.DefineLabel("optional_idx_end");

            IL.Emit(OpCodes.Dup);
            builder.Emit_Brfalse(nullishLabel);

            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Isinst, _ctx.Runtime!.Sentinels.UndefinedType);
            builder.Emit_Brtrue(nullishLabel);

            // Not nullish — proceed with index access
            EmitExpression(gi.Index);
            EmitBoxIfNeeded(gi.Index);
            IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectRead.Index);
            builder.Emit_Br(endLabel);

            builder.MarkLabel(nullishLabel);
            IL.Emit(OpCodes.Pop);
            IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.Sentinels.UndefinedInstance);

            builder.MarkLabel(endLabel);
            SetStackUnknown();
            return;
        }

        // globalThis[key] → GlobalThisGetProperty(key)
        if (gi.Object is Expr.Variable gtGetIdx && gtGetIdx.Name.Lexeme == "globalThis"
            && CanUseStaticTypeStrategy(gtGetIdx.Name.Lexeme))
        {
            if (GlobalEvaluatorProvenanceAnalysis.CouldBeEvalKey(gi.Index, _ctx.TypeMap))
                _ctx.Runtime!.Deployment.Require("indirect eval");
            EmitExpression(gi.Index);
            EmitBoxIfNeeded(gi.Index);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(_ctx.Types.Object, "ToString")!);
            IL.Emit(OpCodes.Call, _ctx.Runtime!.GlobalObject.GetProperty);
            SetStackUnknown();
            return;
        }

        // Enum reverse mapping: Direction[0] -> "Up"
        if (enumReceiver != null && _ctx.EnumValueFields?.ContainsKey(enumReceiver) == true)
        {
            EmitExpression(gi.Object);
            EnsureBoxed();
            EmitExpression(gi.Index);
            EnsureBoxed();
            IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectRead.Index);
            SetStackUnknown();
            return;
        }

        if (enumReceiver != null && gi.Object is Expr.Variable enumVar
            && _ctx.EnumReverse?.TryGetValue(enumReceiver, out var reverse) == true)
        {
            // Check if index is a literal we can resolve at compile time
            if (gi.Index is Expr.Literal lit && lit.Value is double d && reverse.TryGetValue(d, out var memberName))
            {
                IL.Emit(OpCodes.Ldstr, memberName);
                SetStackType(StackType.String);
                return;
            }

            // Runtime lookup using cached helper
            var keys = reverse.Keys.ToArray();
            var values = reverse.Values.ToArray();
            IL.Emit(OpCodes.Ldstr, enumVar.Name.Lexeme);
            EmitExpression(gi.Index);
            EmitUnboxToDouble();
            IL.Emit(OpCodes.Ldc_I4, keys.Length);
            IL.Emit(OpCodes.Newarr, _ctx.Types.Double);
            for (int i = 0; i < keys.Length; i++)
            {
                IL.Emit(OpCodes.Dup);
                IL.Emit(OpCodes.Ldc_I4, i);
                IL.Emit(OpCodes.Ldc_R8, keys[i]);
                IL.Emit(OpCodes.Stelem_R8);
            }
            IL.Emit(OpCodes.Ldc_I4, values.Length);
            IL.Emit(OpCodes.Newarr, _ctx.Types.String);
            for (int i = 0; i < values.Length; i++)
            {
                IL.Emit(OpCodes.Dup);
                IL.Emit(OpCodes.Ldc_I4, i);
                IL.Emit(OpCodes.Ldstr, values[i]);
                IL.Emit(OpCodes.Stelem_Ref);
            }
            IL.Emit(OpCodes.Call, _ctx.Runtime!.Enums.GetMemberName);
            SetStackType(StackType.String);
            return;
        }

        // Promoted typed-array local (#857): the slot IS a List<double>/List<bool>, so read
        // directly with no isinst dispatch and no $Array indirection. An out-of-range read must
        // yield `undefined` (JS semantics) — NOT throw, which a bare get_Item would, and which would
        // regress arrays that were previously $Array-backed (e.g. boolean[]). List.get_Item also
        // can't return the undefined sentinel from a value-type slot, so the result is boxed at the
        // OOB/in-range merge (the #860 unboxed-element read is deferred — see plan B3). Even boxed,
        // this still drops the per-access isinst ladder and the $Array virtual dispatch. The
        // `(uint)i >= (uint)Count` compare folds the negative-index case into the OOB branch.
        if (!gi.Optional && gi.Object is Expr.Variable queueRead
            && _ctx.TryGetPromotedQueueLocal(queueRead.Name.Lexeme) is { } queueGet)
        {
            EmitQueueGet(queueGet.Local, queueGet.Queue, gi.Index, numeric: false);
            return;
        }

        if (!gi.Optional && gi.Object is Expr.Variable promVarGet
            && _ctx.TryGetPromotedArrayLocal(promVarGet.Name.Lexeme) is { } promGet
            && _ctx.TypeMap?.Get(gi.Index) is TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER } or TypeInfo.NumberLiteral)
        {
            var listType = promGet.Descriptor.GetListType(_ctx.Types);
            var oobLabel = IL.DefineLabel();
            var endLabel = IL.DefineLabel();

            EmitExpressionAsDouble(gi.Index);
            IL.Emit(OpCodes.Conv_I4);
            var idxLocal = IL.DeclareLocal(_ctx.Types.Int32);
            IL.Emit(OpCodes.Stloc, idxLocal);

            IL.Emit(OpCodes.Ldloc, idxLocal);
            IL.Emit(OpCodes.Ldloc, promGet.Local);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetProperty(listType, "Count").GetGetMethod()!);
            IL.Emit(OpCodes.Bge_Un, oobLabel); // unsigned: i < 0 reads as huge, also branches to OOB

            // In range: box(list[i]) so this branch converges on `object` with the OOB branch.
            IL.Emit(OpCodes.Ldloc, promGet.Local);
            IL.Emit(OpCodes.Ldloc, idxLocal);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(listType, "get_Item", _ctx.Types.Int32));
            IL.Emit(OpCodes.Box, promGet.Descriptor.GetElementType(_ctx.Types));
            IL.Emit(OpCodes.Br, endLabel);

            // Out of range: undefined (matches the interpreter and the $Array path).
            IL.MarkLabel(oobLabel);
            IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.Sentinels.UndefinedInstance);

            IL.MarkLabel(endLabel);
            SetStackUnknown();
            return;
        }

        // Preserve the raw value for value consumers; numeric consumers use the
        // same range guard with an unboxed Number result via EmitExpressionAsDouble.
        if (TryEmitGuardedTypedArrayRead(gi, numericConsumer: false))
            return;

        if (gi.Object is Expr.Variable receiver)
        {
            var binding = _ctx.TypeMap?.GetValueBinding(receiver.Name);
            var cached = _ctx.TryGetHoistedArray(receiver.Name.Lexeme, binding)
                ?? _ctx.TryGetHoistedArray(receiver.Name.Lexeme);
            if (cached is { Descriptor.Kind: ArrayElementsKind.Object } list)
            {
                if (_ctx.RuntimeFeatures is not { UsesDynamicPropertyDescriptors: false, UsesArrayPrototypeMutation: false }
                    || !TryEmitHoistedObjectElement(gi, list.TypedLocal))
                    EmitGenericIndexRead(gi);
                SetStackUnknown();
                return;
            }
        }

        // Descriptor-driven fast path: when receiver is statically known to be an array,
        // emit direct List<T> access — skips runtime type dispatch,
        // index boxing, and Convert.ToInt32(object) overhead.
        if (TryEmitGuardedArrayIndex(gi, boxResult: true))
            return;

        var desc = ArrayElements.Resolve(_ctx.TypeMap?.Get(gi.Object));
        // Object/Reflect descriptor APIs can install indexed accessors on a
        // statically typed array. In those programs, route reads through the
        // descriptor-aware runtime. Array prototype changes need the same lookup.
        if (desc != null
            && _ctx.RuntimeFeatures?.UsesDynamicPropertyDescriptors != true
            && _ctx.RuntimeFeatures?.UsesArrayPrototypeMutation != true
            && _ctx.TypeMap?.Get(gi.Index) is TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER } or TypeInfo.NumberLiteral)
        {
            // Hoisted path: if the array's isinst was hoisted out of a loop,
            // use the cached typed local — no isinst/castclass per access.
            if (gi.Object is Expr.Variable arrVarGi)
            {
                var hoisted = _ctx.TryGetHoistedArray(arrVarGi.Name.Lexeme);
                if (hoisted.HasValue)
                {
                    var h = hoisted.Value;
                    var fallbackLabel = IL.DefineLabel();
                    var endLabel = IL.DefineLabel();

                    if (h.Descriptor.Kind == ArrayElementsKind.Double)
                    {
                        // Hoisted numeric $Array (escaping number[], #927 step 1): the loop-invariant
                        // `isinst $Array` lives in the preamble, so per-access we only null-check the typed
                        // local and call the numeric-aware Get(long) — it reads the unboxed double[] store
                        // and returns a boxed double, with NO deopt (so the array stays numeric across
                        // reads, keeping interleaved read/write on the fast path). The read-site unbox
                        // (GetDouble) is deliberately NOT used here: it needs the type checker to resolve
                        // arr[i] to number, else the raw double mis-feeds the generic Add path (#918).
                        IL.Emit(OpCodes.Ldloc, h.TypedLocal);
                        IL.Emit(OpCodes.Brfalse, fallbackLabel);

                        IL.Emit(OpCodes.Ldloc, h.TypedLocal);
                        EmitExpressionAsDouble(gi.Index);
                        IL.Emit(OpCodes.Conv_I8);
                        IL.Emit(OpCodes.Callvirt, _ctx.Runtime!.ArrayStorage.GetLong);
                        SetStackUnknown();
                        IL.Emit(OpCodes.Br, endLabel);
                    }
                    else
                    {
                        var listType = h.Descriptor.GetListType(_ctx.Types);
                        IL.Emit(OpCodes.Ldloc, h.TypedLocal);
                        IL.Emit(OpCodes.Brfalse, fallbackLabel);

                        // Fast path: typed local is valid
                        IL.Emit(OpCodes.Ldloc, h.TypedLocal);
                        EmitExpressionAsDouble(gi.Index);
                        IL.Emit(OpCodes.Conv_I4);
                        IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(listType, "get_Item", _ctx.Types.Int32));
                        // Box the unboxed element so this branch converges on `object` with the
                        // $Array / List<object?> / fallback paths at endLabel. The typed List<T>
                        // fast path otherwise leaves a native double/bool where the merge point — and
                        // every consumer, which reads the clobbered StackType=Unknown — expects an
                        // object ref. That ran only because the typed branch is dead for $Array-backed
                        // values, but is unverifiable IL (#751).
                        h.Descriptor.EmitBoxElement(IL, _ctx.Types);
                        SetStackUnknown();
                        IL.Emit(OpCodes.Br, endLabel);
                    }

                    // Fallback: type didn't match at loop entry
                    IL.MarkLabel(fallbackLabel);
                    EmitExpression(gi.Object);
                    EmitBoxIfNeeded(gi.Object);
                    EmitExpression(gi.Index);
                    EmitBoxIfNeeded(gi.Index);
                    IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectRead.Index);
                    SetStackUnknown();

                    IL.MarkLabel(endLabel);
                    return;
                }
            }

            // Non-hoisted path: per-access isinst guard
            var fallbackLabelNH = IL.DefineLabel();
            var endLabelNH = IL.DefineLabel();

            EmitExpression(gi.Object);
            EnsureBoxed();

            var objLocal = IL.DeclareLocal(_ctx.Types.Object);
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Stloc, objLocal);

            // Typed fast path: isinst List<T> → direct get_Item with native type on stack
            if (desc.Kind != ArrayElementsKind.Object)
            {
                var listType = desc.GetListType(_ctx.Types);
                var notTypedLabel = IL.DefineLabel();
                IL.Emit(OpCodes.Isinst, listType);
                IL.Emit(OpCodes.Brfalse, notTypedLabel);

                IL.Emit(OpCodes.Ldloc, objLocal);
                IL.Emit(OpCodes.Castclass, listType);
                EmitExpressionAsDouble(gi.Index);
                IL.Emit(OpCodes.Conv_I4);
                IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(listType, "get_Item", _ctx.Types.Int32));
                // Box so this branch converges on `object` with the sibling paths at endLabelNH
                // (see the hoisted get path above for the full rationale, #751).
                desc.EmitBoxElement(IL, _ctx.Types);
                SetStackUnknown();
                IL.Emit(OpCodes.Br, endLabelNH);

                IL.MarkLabel(notTypedLabel);
                IL.Emit(OpCodes.Ldloc, objLocal);
            }

            // $Array first (inherits List<object?>; checking List first
            // truncates large indices via Conv_I4 and would throw or misread
            // for uint32-range writes). TSArrayGetLong handles OOB and holes.
            IL.Emit(OpCodes.Isinst, _ctx.Runtime!.ArrayStorage.Type);
            var notTSArrayGet = IL.DefineLabel();
            IL.Emit(OpCodes.Brfalse, notTSArrayGet);
            IL.Emit(OpCodes.Ldloc, objLocal);
            IL.Emit(OpCodes.Castclass, _ctx.Runtime!.ArrayStorage.Type);
            EmitExpressionAsDouble(gi.Index);
            IL.Emit(OpCodes.Conv_I8);
            IL.Emit(OpCodes.Callvirt, _ctx.Runtime!.ArrayStorage.GetLong);
            SetStackUnknown();
            IL.Emit(OpCodes.Br, endLabelNH);

            IL.MarkLabel(notTSArrayGet);
            // Indirect rest calls can supply a plain List with fewer elements
            // than this read. Use canonical indexing so missing entries return
            // undefined rather than throwing from List.get_Item.
            IL.MarkLabel(fallbackLabelNH);
            IL.Emit(OpCodes.Ldloc, objLocal);
            EmitExpression(gi.Index);
            EmitBoxIfNeeded(gi.Index);
            IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectRead.Index);
            SetStackUnknown();

            IL.MarkLabel(endLabelNH);
            return;
        }

        EmitGenericIndexRead(gi);
    }

    private LocalBuilder CheckIntegralIndex(LocalBuilder index, Label fallback)
    {
        var position = IL.DeclareLocal(_ctx.Types.Int64);
        IL.Emit(OpCodes.Ldloc, index);
        IL.Emit(OpCodes.Isinst, _ctx.Types.Double);
        IL.Emit(OpCodes.Brfalse, fallback);
        IL.Emit(OpCodes.Ldloc, index);
        IL.Emit(OpCodes.Unbox_Any, _ctx.Types.Double);
        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Stloc, position);
        IL.Emit(OpCodes.Ldloc, position);
        IL.Emit(OpCodes.Conv_R8);
        IL.Emit(OpCodes.Bne_Un, fallback);
        return position;
    }

    private void EmitGenericIndexRead(Expr.GetIndex gi)
    {
        // Generic dynamic bracket read. Spill both operands so the
        // RequireObjectCoercible guard can inspect the receiver and splice the key
        // into the TypeError message: `undefined[k]` throws instead of silently
        // yielding undefined (#701), and `null[k]` too now that sloppy `this` is the
        // globalThis sentinel (#735). The optional `o?.[k]` case returned early above.
        var idxRecvLocal = SpillBoxed(gi.Object);
        var idxKeyLocal = SpillBoxed(gi.Index);
        var done = IL.DefineLabel();
        if (_ctx.RuntimeFeatures is { GuardPromiseArrayPush: true } &&
            _ctx.TypeMap?.Get(gi.Object) is TypeInfo.Array { ElementType: TypeInfo.Array { ElementType: TypeInfo.Promise } } &&
            IsNumericType(_ctx.TypeMap.Get(gi.Index)))
        {
            // A computed reset disables ordinary array intrinsics. An actual
            // present element of a dense nested array still wins over any
            // prototype property. Preserve the raw key for every other case.
            var fallback = IL.DefineLabel();
            var index = CheckIntegralIndex(idxKeyLocal, fallback);
            IL.Emit(OpCodes.Ldloc, idxRecvLocal);
            var list = CheckPromiseArrayStorage(fallback);
            EmitPresentObjectElement(list, index, fallback, done);
            IL.MarkLabel(fallback);
        }
        EmitThrowIfUndefinedIndexReceiver(idxRecvLocal, idxKeyLocal);
        IL.Emit(OpCodes.Ldloc, idxRecvLocal);
        IL.Emit(OpCodes.Ldloc, idxKeyLocal);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectRead.Index);
        IL.MarkLabel(done);
        SetStackUnknown();
    }

    private bool TryEmitFlattenedNumericRestIndex(Expr.GetIndex expression)
    {
        if (expression.Optional
            || expression.Object is not Expr.Variable restVariable
            || _ctx.FlattenedNumericRestParameter is not { } flattened
            || restVariable.Name.Lexeme != flattened.Name
            || !flattened.Reads.TryGetValue(expression, out int index))
        {
            return false;
        }

        IL.Emit(OpCodes.Ldarg, flattened.FirstArgumentIndex + index);
        SetStackType(StackType.Double);
        return true;
    }

    /// <summary>
    /// Loads the key/value local for a proven non-escaping Map entry binding.
    /// The analyzer admits only non-optional literal index 0/1 reads, so this
    /// preserves evaluation order while avoiding a per-iteration entry array.
    /// </summary>
    private bool TryEmitStableMapEntryIndex(Expr.GetIndex expression)
    {
        if (expression.Optional
            || expression.Object is not Expr.Variable variable
            || expression.Index is not Expr.Literal { Value: double index }
            || index is not (0d or 1d))
        {
            return false;
        }

        foreach (var binding in _stableMapEntryBindings)
        {
            if (binding.Name != variable.Name.Lexeme)
                continue;

            IL.Emit(OpCodes.Ldloc, index == 0d ? binding.Key : binding.Value);
            SetStackType(StackType.Double);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Emits a native-double numeric-consumer path for a statically-number[] read.
    /// The hot arms accept dense numeric storage or present boxed doubles and an exactly integral,
    /// Int32 index. Every unsupported receiver/index shape takes the ordinary GetIndex
    /// path and then the caller's pre-existing ToNumber coercion, so raw/any consumers
    /// never enter this specialization and continue to observe the original JS value.
    /// </summary>
    private bool TryEmitGuardedArrayIndex(Expr.GetIndex gi, bool boxResult = false)
    {
        if (gi.Optional
            || ArrayElements.Resolve(_ctx.TypeMap?.Get(gi.Object)) is not { } descriptor
            || (!boxResult && descriptor.Kind != ArrayElementsKind.Double)
            || (gi.Object is Expr.Variable promoted &&
                (_ctx.TryGetPromotedArrayLocal(promoted.Name.Lexeme) != null ||
                 _ctx.TryGetPromotedQueueLocal(promoted.Name.Lexeme) != null))
            || !IsNumericType(_ctx.TypeMap?.Get(gi.Index))
            || _ctx.RuntimeFeatures?.UsesDynamicPropertyDescriptors == true
            || _ctx.RuntimeFeatures?.UsesArrayPrototypeMutation == true)
        {
            return false;
        }

        var hoisted = gi.Object is Expr.Variable arrayVariable
            ? _ctx.TryGetHoistedArray(arrayVariable.Name.Lexeme) : null;
        if (hoisted is { Descriptor.Kind: not ArrayElementsKind.Double })
            return false;

        // Capture the receiver before evaluating the key. A hoisted exact-$Array
        // local already captured the stable binding at loop entry; parameters and
        // non-hoisted locals are spilled at this read site.
        var receiverLocal = IL.DeclareLocal(_ctx.Types.Object);
        LocalBuilder? arrayLocal = null;
        var endLabel = IL.DefineLabel();
        bool usedNativeCounter = false;
        if (!boxResult && hoisted is { } dense
            && gi.Index is Expr.Variable index && IsIntegerCounterLocal(index.Name.Lexeme))
        {
            // A packed receiver accepts the native counter without a Number
            // round-trip. A brand, storage or bounds miss still uses normal
            // property lookup, including the original key and its conversion.
            var miss = IL.DefineLabel();
            var value = IL.DeclareLocal(_ctx.Types.Double);
            IL.Emit(OpCodes.Ldloc, dense.TypedLocal);
            IL.Emit(OpCodes.Brfalse, miss);
            IL.Emit(OpCodes.Ldloc, dense.TypedLocal);
            IL.Emit(OpCodes.Ldloc, _ctx.Locals.GetLocal(index.Name.Lexeme)!);
            IL.Emit(OpCodes.Ldloca, value);
            IL.Emit(OpCodes.Callvirt, _ctx.Runtime!.ArrayStorage.TryGetDoubleAtCounter);
            IL.Emit(OpCodes.Brfalse, miss);
            IL.Emit(OpCodes.Ldloc, value);
            IL.Emit(OpCodes.Br, endLabel);
            IL.MarkLabel(miss);
            usedNativeCounter = true;
        }
        if (hoisted is null)
        {
            EmitExpression(gi.Object);
            EmitBoxIfNeeded(gi.Object);
            IL.Emit(OpCodes.Stloc, receiverLocal);

            arrayLocal = IL.DeclareLocal(_ctx.Runtime!.ArrayStorage.Type);
            IL.Emit(OpCodes.Ldloc, receiverLocal);
            IL.Emit(OpCodes.Isinst, _ctx.Runtime.ArrayStorage.Type);
            IL.Emit(OpCodes.Stloc, arrayLocal);
        }
        else
        {
            // Capture the raw receiver before the key even when a hoisted cast
            // failed. Reloading the binding after a side-effecting key is too late.
            var captured = IL.DefineLabel();
            IL.Emit(OpCodes.Ldloc, hoisted.Value.TypedLocal);
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Brtrue, captured);
            IL.Emit(OpCodes.Pop);
            EmitExpression(gi.Object);
            EmitBoxIfNeeded(gi.Object);
            IL.MarkLabel(captured);
            IL.Emit(OpCodes.Stloc, receiverLocal);
        }

        EmitExpressionAsDouble(gi.Index);
        var indexDouble = IL.DeclareLocal(_ctx.Types.Double);
        var indexInt = IL.DeclareLocal(_ctx.Types.Int32);
        IL.Emit(OpCodes.Stloc, indexDouble);
        IL.Emit(OpCodes.Ldloc, indexDouble);
        IL.Emit(OpCodes.Conv_I4);
        IL.Emit(OpCodes.Stloc, indexInt);

        var fallbackLabel = IL.DefineLabel();
        var boxedLabel = IL.DefineLabel();

        // Conv_I4 is used only as a candidate. Round-tripping to double proves
        // exact integrality and Int32 range; Bne_Un also rejects NaN.
        IL.Emit(OpCodes.Ldloc, indexDouble);
        IL.Emit(OpCodes.Ldloc, indexInt);
        IL.Emit(OpCodes.Conv_R8);
        IL.Emit(OpCodes.Bne_Un, fallbackLabel);
        if (boxResult)
        {
            // GetLong addresses elements only. The unboxed guards already
            // reject negative keys. Both signs of zero still select element 0.
            IL.Emit(OpCodes.Ldloc, indexInt);
            IL.Emit(OpCodes.Ldc_I4_0);
            IL.Emit(OpCodes.Blt, fallbackLabel);
        }

        var guardedArray = hoisted?.TypedLocal ?? arrayLocal!;
        if (!usedNativeCounter)
        {
            IL.Emit(OpCodes.Ldloc, guardedArray);
            IL.Emit(OpCodes.Brfalse, boxResult ? fallbackLabel : boxedLabel);
            if (!boxResult)
            {
                IL.Emit(OpCodes.Ldloc, guardedArray);
                IL.Emit(OpCodes.Ldloc, indexInt);
                IL.Emit(OpCodes.Callvirt, _ctx.Runtime!.ArrayStorage.CanGetDouble);
                IL.Emit(OpCodes.Brfalse, boxedLabel);
            }

            IL.Emit(OpCodes.Ldloc, guardedArray);
            IL.Emit(OpCodes.Ldloc, indexInt);
            if (boxResult) IL.Emit(OpCodes.Conv_I8);
            IL.Emit(OpCodes.Callvirt, boxResult ? _ctx.Runtime!.ArrayStorage.GetLong : _ctx.Runtime!.ArrayStorage.GetDouble);
            IL.Emit(OpCodes.Br, endLabel);
        }

        if (!boxResult)
        {
            IL.MarkLabel(boxedLabel);
            var boxedValue = IL.DeclareLocal(_ctx.Types.Double);
            IL.Emit(OpCodes.Ldloc, receiverLocal);
            IL.Emit(OpCodes.Ldloc, indexInt);
            IL.Emit(OpCodes.Ldloca, boxedValue);
            IL.Emit(OpCodes.Call, _ctx.Runtime!.ArrayStorage.TryGetBoxedDouble);
            IL.Emit(OpCodes.Brfalse, fallbackLabel);
            IL.Emit(OpCodes.Ldloc, boxedValue);
            IL.Emit(OpCodes.Br, endLabel);
        }

        // Cold arm: preserve the numeric key exactly (including fractional,
        // negative, and uint32-range values) and use the descriptor/prototype-
        // aware runtime lookup before applying the numeric consumer's ToNumber.
        IL.MarkLabel(fallbackLabel);
        IL.Emit(OpCodes.Ldloc, receiverLocal);
        IL.Emit(OpCodes.Ldloc, indexDouble);
        IL.Emit(OpCodes.Box, _ctx.Types.Double);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectRead.Index);
        SetStackUnknown();
        if (!boxResult) EnsureDouble();

        IL.MarkLabel(endLabel);
        if (boxResult) SetStackUnknown();
        else SetStackType(StackType.Double);
        return true;
    }

    private bool TryEmitHoistedObjectElement(Expr.GetIndex read, LocalBuilder list)
    {
        // These keys are pure: the fallback can read the stable receiver and use the original
        // Number after the list, bounds, or hole check fails. Keep the full width until then.
        if (!ArrayHoistAnalyzer.IsSimpleListIndex(read.Index)) return false;
        if (read.Index is Expr.Literal { Value: double literal })
            IL.Emit(OpCodes.Ldc_I8, (long)literal);
        else if (!TryEmitIntegerCounterValueI8(read.Index))
            return false;

        var index = IL.DeclareLocal(_ctx.Types.Int64);
        var fallback = IL.DefineLabel();
        var done = IL.DefineLabel();
        IL.Emit(OpCodes.Stloc, index);
        IL.Emit(OpCodes.Ldloc, list);
        if (read.Object is Expr.Variable receiver && GetPromiseSnapshot(receiver) != null)
        {
            // Resolve the original snapshot once on the first ordinary read,
            // including a fallback after mid-loop exposure or an invalid key.
            var ready = IL.DefineLabel();
            IL.Emit(OpCodes.Brtrue, ready);
            IL.Emit(OpCodes.Ldloc, _ctx.Locals.GetLocal(receiver.Name.Lexeme)!);
            IL.Emit(OpCodes.Call, _ctx.PublishedPromiseArray!.Read);
            EmitEnsureBoxedArray();
            IL.Emit(OpCodes.Isinst, list.LocalType);
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Stloc, list);
            IL.Emit(OpCodes.Brfalse, fallback);
            IL.MarkLabel(ready);
        }
        else
            IL.Emit(OpCodes.Brfalse, fallback);
        EmitPresentObjectElement(list, index, fallback, done);
        IL.MarkLabel(fallback);
        EmitGenericIndexRead(read);
        IL.MarkLabel(done);
        SetStackUnknown();
        return true;
    }

    private void EmitPresentObjectElement(LocalBuilder list, LocalBuilder index, Label fallback, Label done)
    {
        IL.Emit(OpCodes.Ldloc, index);
        IL.Emit(OpCodes.Ldloc, list);
        IL.Emit(OpCodes.Callvirt, _ctx.Types.GetProperty(list.LocalType, "Count").GetGetMethod()!);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Bge_Un, fallback);
        IL.Emit(OpCodes.Ldloc, list);
        IL.Emit(OpCodes.Ldloc, index);
        IL.Emit(OpCodes.Conv_I4);
        IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(list.LocalType, "get_Item", _ctx.Types.Int32));
        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.ArrayStorage.HoleInstance);
        IL.Emit(OpCodes.Bne_Un, done);
        IL.Emit(OpCodes.Pop);
    }

    // Direct storage writes cannot observe frozen or inherited properties.
    private bool CanWriteArrayStorageDirectly => _ctx.RuntimeFeatures is
        { UsesDynamicPropertyDescriptors: false, UsesObjectIntegrityMutation: false, UsesArrayPrototypeMutation: false };

    /// <summary>
    /// Emits a write through a guarded numeric <c>$Array</c>, optionally leaving
    /// the assigned double as the expression result. Discarded expressions leave
    /// the stack empty. This keeps the fast arm unboxed with a generic fallback
    /// for non-<c>$Array</c> values passed through a cast. Loop-local receivers
    /// reuse the existing hoisted guard; parameters use the same guard per write.
    /// </summary>
    private bool TryEmitDiscardedNumberArraySetIndex(Expr.SetIndex si, bool discardResult = true)
    {
        if (_ctx.TypeMap?.Get(si.Index) is not (TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER } or TypeInfo.NumberLiteral))
            return false;
        if (!CanWriteArrayStorageDirectly)
            return false;

        var hoisted = si.Object is Expr.Variable arrayVariable
            ? _ctx.TryGetHoistedArray(arrayVariable.Name.Lexeme) : null;
        if (hoisted is not { Descriptor.Kind: ArrayElementsKind.Double }
            && ArrayElements.Resolve(_ctx.TypeMap?.Get(si.Object)) is not
                { Kind: ArrayElementsKind.Double })
            return false;

        // Numeric annotations can hide a raw guest value. In particular, '+'
        // on a public rest element can produce a string. Preserve the actual
        // result in the ordinary array and in the assignment expression.
        if (HasRawNumericValue(si.Value) && (si.Object is not Expr.Variable local ||
            (_ctx.TryGetPromotedArrayLocal(local.Name.Lexeme) == null &&
             _ctx.TryGetPromotedQueueLocal(local.Name.Lexeme) == null)))
        {
            EmitGenericIndexWrite(si);
            if (discardResult) IL.Emit(OpCodes.Pop);
            return true;
        }

        // Parameters and captured bindings do not have a local eligible for the
        // loop-preamble hoist. Spill those receivers once per write, preserving
        // receiver-before-index-before-RHS evaluation, then guard the same
        // $Array fast arm the ordinary result-producing emitter uses.
        LocalBuilder? receiverLocal = null;
        if (hoisted is null)
        {
            EmitExpression(si.Object);
            EmitBoxIfNeeded(si.Object);
            receiverLocal = IL.DeclareLocal(_ctx.Types.Object);
            IL.Emit(OpCodes.Stloc, receiverLocal);
        }

        // Preserve reference evaluation order for the remaining operands:
        // index before RHS. Keep the original numeric key as a double for the
        // fallback (3.5 must remain property "3.5" there); only the guarded
        // $Array arm narrows keys after proving they are exact integer indices.
        EmitExpressionAsDouble(si.Index);
        var indexLocal = IL.DeclareLocal(_ctx.Types.Double);
        IL.Emit(OpCodes.Stloc, indexLocal);

        EmitExpression(si.Value);
        EnsureDouble();
        var valueLocal = IL.DeclareLocal(_ctx.Types.Double);
        IL.Emit(OpCodes.Stloc, valueLocal);

        var fallbackLabel = IL.DefineLabel();
        var endLabel = IL.DefineLabel();
        // Narrow only exact non-negative Int32 keys. Other numeric keys are
        // ordinary properties and must retain their original value.
        IL.Emit(OpCodes.Ldloc, indexLocal);
        IL.Emit(OpCodes.Ldc_R8, 0.0);
        IL.Emit(OpCodes.Blt_Un, fallbackLabel);
        IL.Emit(OpCodes.Ldloc, indexLocal);
        IL.Emit(OpCodes.Ldloc, indexLocal);
        IL.Emit(OpCodes.Conv_I4);
        IL.Emit(OpCodes.Conv_R8);
        IL.Emit(OpCodes.Bne_Un, fallbackLabel);
        if (hoisted is { } cached)
        {
            IL.Emit(OpCodes.Ldloc, cached.TypedLocal);
            IL.Emit(OpCodes.Brfalse, fallbackLabel);
            IL.Emit(OpCodes.Ldloc, cached.TypedLocal);
        }
        else
        {
            IL.Emit(OpCodes.Ldloc, receiverLocal!);
            IL.Emit(OpCodes.Isinst, _ctx.Runtime!.ArrayStorage.Type);
            IL.Emit(OpCodes.Brfalse, fallbackLabel);
            IL.Emit(OpCodes.Ldloc, receiverLocal!);
            IL.Emit(OpCodes.Castclass, _ctx.Runtime!.ArrayStorage.Type);
        }
        IL.Emit(OpCodes.Ldloc, indexLocal);
        IL.Emit(OpCodes.Conv_I4);
        IL.Emit(OpCodes.Ldloc, valueLocal);
        IL.Emit(OpCodes.Callvirt, _ctx.Runtime!.ArrayStorage.SetDouble);
        IL.Emit(OpCodes.Br, endLabel);

        // A value asserted to number[] can still be an arbitrary array-like at
        // runtime. Reuse the spec-complete setter on that guarded cold arm.
        IL.MarkLabel(fallbackLabel);
        if (receiverLocal != null)
        {
            IL.Emit(OpCodes.Ldloc, receiverLocal);
        }
        else
        {
            EmitExpression(si.Object);
            EmitBoxIfNeeded(si.Object);
        }
        IL.Emit(OpCodes.Ldloc, indexLocal);
        IL.Emit(OpCodes.Box, _ctx.Types.Double);
        IL.Emit(OpCodes.Ldloc, valueLocal);
        IL.Emit(OpCodes.Box, _ctx.Types.Double);
        if (_ctx.IsStrictMode)
        {
            IL.Emit(OpCodes.Ldc_I4_1);
            IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectWrite.IndexStrict);
        }
        else
        {
            IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectWrite.Index);
        }

        IL.MarkLabel(endLabel);
        if (!discardResult)
        {
            IL.Emit(OpCodes.Ldloc, valueLocal);
            SetStackType(StackType.Double);
        }
        return true;
    }

    protected override void EmitSetIndex(Expr.SetIndex si)
    {
        if (_ctx.TypeMap?.Get(si.Object) is TypeInfo.Array or TypeInfo.Tuple &&
            _ctx.TypeMap?.Get(si.Index) is TypeInfo.Symbol or TypeInfo.UniqueSymbol)
        {
            base.EmitSetIndex(si);
            return;
        }
        if (TryResolveExternalReceiverType(si.Object, out var externalIndexerType) &&
            TryEmitExternalIndexerSet(si.Object, externalIndexerType, si.Index, si.Value))
        {
            return;
        }

        // globalThis[key] = value → GlobalThisSetProperty(key, value)
        if (si.Object is Expr.Variable gtSetIdx && gtSetIdx.Name.Lexeme == "globalThis")
        {
            EmitExpression(si.Index);
            EnsureBoxed();
            var indexTemp = IL.DeclareLocal(_ctx.Types.Object);
            IL.Emit(OpCodes.Stloc, indexTemp);
            EmitExpression(si.Value);
            EmitBoxIfNeeded(si.Value);
            var valueTemp = IL.DeclareLocal(_ctx.Types.Object);
            IL.Emit(OpCodes.Stloc, valueTemp);
            IL.Emit(OpCodes.Ldloc, indexTemp);
            IL.Emit(OpCodes.Call, _ctx.Runtime!.Reflect.ToPropertyKey);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(_ctx.Types.Object, "ToString")!);
            IL.Emit(OpCodes.Ldloc, valueTemp);
            EmitGlobalPropertyStore();
            IL.Emit(OpCodes.Ldloc, valueTemp); // expression result
            SetStackUnknown();
            return;
        }

        // Promoted typed-array local (#857/#860): the slot IS a List<double>/List<bool>. Inline the
        // overwhelmingly common in-range write as List<T>.set_Item and retain the typed auto-extend
        // helper as a cold fallback. The receiver is a side-effect-free local, so evaluating index
        // before value preserves JavaScript assignment order without an observable receiver load.
        if (si.Object is Expr.Variable queueWrite
            && _ctx.TryGetPromotedQueueLocal(queueWrite.Name.Lexeme) is { } queueSet)
        {
            var value = IL.DeclareLocal(queueSet.Queue.Elements.GetElementType(_ctx.Types));
            EmitExpression(si.Value);
            if (queueSet.Queue.Elements.Kind == ArrayElementsKind.Double) EnsureDouble();
            else EnsureBoolean();
            IL.Emit(OpCodes.Stloc, value);
            IL.Emit(OpCodes.Ldloc, queueSet.Local);
            EmitIndexAsInt32(si.Index); // Queue promotion admits only literal write indices.
            IL.Emit(OpCodes.Ldloc, value);
            IL.Emit(OpCodes.Call, queueSet.Queue.Set);
            IL.Emit(OpCodes.Ldloc, value);
            SetStackType(queueSet.Queue.Elements.StackType);
            return;
        }

        if (si.Object is Expr.Variable promVarSet
            && _ctx.TryGetPromotedArrayLocal(promVarSet.Name.Lexeme) is { } promSet)
        {
            EmitIndexAsInt32(si.Index);
            var idxLocal = IL.DeclareLocal(_ctx.Types.Int32);
            IL.Emit(OpCodes.Stloc, idxLocal);

            EmitExpression(si.Value);
            if (promSet.Descriptor.Kind == ArrayElementsKind.Double) EnsureDouble();
            else EnsureBoolean();
            var valLocal = IL.DeclareLocal(promSet.Descriptor.GetElementType(_ctx.Types));
            IL.Emit(OpCodes.Stloc, valLocal);

            Type listType = promSet.Descriptor.GetListType(_ctx.Types);
            var fallbackLabel = IL.DefineLabel();
            var endLabel = IL.DefineLabel();
            var hoistedBoolSpan = promSet.Descriptor.Kind == ArrayElementsKind.Bool
                ? _ctx.TryGetHoistedPromotedBooleanSpan(promVarSet.Name.Lexeme)
                : null;

            IL.Emit(OpCodes.Ldloc, idxLocal);
            if (hoistedBoolSpan is { } spanForLength)
            {
                IL.Emit(OpCodes.Ldloca, spanForLength.SpanLocal);
                IL.Emit(OpCodes.Call, BoolSpanLength);
            }
            else
            {
                IL.Emit(OpCodes.Ldloc, promSet.Local);
                IL.Emit(OpCodes.Callvirt, _ctx.Types.GetProperty(listType, "Count").GetGetMethod()!);
            }
            IL.Emit(OpCodes.Bge_Un, fallbackLabel);

            if (hoistedBoolSpan is { } spanForWrite)
            {
                IL.Emit(OpCodes.Ldloca, spanForWrite.SpanLocal);
                IL.Emit(OpCodes.Ldloc, idxLocal);
                IL.Emit(OpCodes.Call, BoolSpanGetItem);
                IL.Emit(OpCodes.Ldloc, valLocal);
                IL.Emit(OpCodes.Stind_I1);
            }
            else
            {
                IL.Emit(OpCodes.Ldloc, promSet.Local);
                IL.Emit(OpCodes.Ldloc, idxLocal);
                IL.Emit(OpCodes.Ldloc, valLocal);
                IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(
                    listType,
                    "set_Item",
                    _ctx.Types.Int32,
                    promSet.Descriptor.GetElementType(_ctx.Types)));
            }
            IL.Emit(OpCodes.Br, endLabel);

            IL.MarkLabel(fallbackLabel);
            IL.Emit(OpCodes.Ldloc, promSet.Local);
            IL.Emit(OpCodes.Ldloc, idxLocal);
            IL.Emit(OpCodes.Ldloc, valLocal);
            IL.Emit(OpCodes.Call, promSet.Descriptor.GetSetArrayElementMethod(_ctx.Runtime!.ArrayOperations));

            // Auto-extension may replace List<T>'s backing array. Refresh the
            // loop-local span before a later indexed access uses it.
            if (hoistedBoolSpan is { } spanToRefresh)
            {
                IL.Emit(OpCodes.Ldloc, promSet.Local);
                IL.Emit(OpCodes.Call, BoolListAsSpan);
                IL.Emit(OpCodes.Stloc, spanToRefresh.SpanLocal);
            }

            IL.MarkLabel(endLabel);

            // Assignment expression result: the (unboxed) assigned value.
            IL.Emit(OpCodes.Ldloc, valLocal);
            SetStackType(promSet.Descriptor.StackType);
            return;
        }

        if (TryEmitNumericTypedArrayWrite(si))
            return;

        if (TryEmitDiscardedNumberArraySetIndex(si, discardResult: false))
            return;

        // Evaluate the reference (receiver, then key) before the RHS. A
        // dynamic key must keep its original value until PutValue converts it.
        if (!IsNumericType(_ctx.TypeMap?.Get(si.Index)) || HasRawNumericValue(si.Index))
        {
            if (si.Index is not Expr.Literal && TryEmitPromiseArrayClear(si, discardResult: false))
                return;
            EmitGenericIndexWrite(si);
            return;
        }

        // Descriptor-driven fast path: when receiver is statically known to be an array,
        // emit direct List<T> access with auto-extension — skips runtime type dispatch,
        // index boxing, and Convert.ToInt32(object) overhead.
        // Try hoisted path first — works even when TypeMap doesn't have the receiver type
        if (CanWriteArrayStorageDirectly && si.Object is Expr.Variable arrVarSiEarly)
        {
            var hoistedEarly = _ctx.TryGetHoistedArray(arrVarSiEarly.Name.Lexeme);
            if (hoistedEarly.HasValue)
            {
                var h = hoistedEarly.Value;
                var listType = h.Descriptor.GetListType(_ctx.Types);
                var fallbackLabel = IL.DefineLabel();
                var endLabel = IL.DefineLabel();

                var receiver = SpillBoxed(si.Object);
                var index = SpillIndex();
                // Emit and coerce value
                EmitExpression(si.Value);
                if (h.Descriptor.Kind == ArrayElementsKind.Double) EnsureDouble();
                else if (h.Descriptor.Kind == ArrayElementsKind.Bool) EnsureBoolean();
                else EmitBoxIfNeeded(si.Value);
                var typedValueLocal = IL.DeclareLocal(h.Descriptor.GetElementType(_ctx.Types));
                IL.Emit(OpCodes.Stloc, typedValueLocal);

                IL.Emit(OpCodes.Ldloc, h.TypedLocal);
                IL.Emit(OpCodes.Brfalse, fallbackLabel);

                // Fast path: typed local is valid
                IL.Emit(OpCodes.Ldloc, h.TypedLocal);
                IL.Emit(OpCodes.Ldloc, index);
                IL.Emit(OpCodes.Conv_I4);
                IL.Emit(OpCodes.Ldloc, typedValueLocal);
                if (h.Descriptor.Kind == ArrayElementsKind.Double)
                    // Hoisted numeric $Array (#927 step 1): SetDouble stores the unboxed double straight
                    // into the double[] store (mode-checked — a boxed $Array delegates to the boxed setter,
                    // so this is behaviour-identical for both modes). h.TypedLocal is the hoisted $Array.
                    IL.Emit(OpCodes.Callvirt, _ctx.Runtime!.ArrayStorage.SetDouble);
                else
                    IL.Emit(OpCodes.Call, h.Descriptor.GetSetArrayElementMethod(_ctx.Runtime!.ArrayOperations));
                IL.Emit(OpCodes.Ldloc, typedValueLocal);
                // Box the assigned value so this branch leaves `object` like the fallback path at
                // endLabel (the assignment result is consumed via StackType=Unknown), #751.
                h.Descriptor.EmitBoxElement(IL, _ctx.Types);
                SetStackUnknown();
                IL.Emit(OpCodes.Br, endLabel);

                // Fallback: type didn't match at loop entry
                IL.MarkLabel(fallbackLabel);
                IL.Emit(OpCodes.Ldloc, typedValueLocal);
                if (h.Descriptor.NeedsBoxOnGet)
                    IL.Emit(OpCodes.Box, h.Descriptor.GetElementType(_ctx.Types));
                var fallbackValueLocal = IL.DeclareLocal(_ctx.Types.Object);
                IL.Emit(OpCodes.Stloc, fallbackValueLocal);
                IL.Emit(OpCodes.Ldloc, receiver);
                IL.Emit(OpCodes.Ldloc, index);
                IL.Emit(OpCodes.Box, _ctx.Types.Double);
                IL.Emit(OpCodes.Ldloc, fallbackValueLocal);
                if (_ctx.IsStrictMode)
                {
                    IL.Emit(OpCodes.Ldc_I4_1);
                    IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectWrite.IndexStrict);
                }
                else
                {
                    IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectWrite.Index);
                }
                IL.Emit(OpCodes.Ldloc, fallbackValueLocal);
                SetStackUnknown();

                IL.MarkLabel(endLabel);
                return;
            }
        }

        var siTypeInfo = _ctx.TypeMap?.Get(si.Object);
        var desc = ArrayElements.Resolve(siTypeInfo);

        if (desc != null && CanWriteArrayStorageDirectly)
        {
            // Non-hoisted path: per-access isinst guard
            var fallbackLabelNH = IL.DefineLabel();
            var endLabelNH = IL.DefineLabel();

            var objLocal = SpillBoxed(si.Object);
            var index = SpillIndex();
            // Emit and coerce value based on descriptor
            EmitExpression(si.Value);
            if (desc.Kind == ArrayElementsKind.Double) EnsureDouble();
            else if (desc.Kind == ArrayElementsKind.Bool) EnsureBoolean();
            else EmitBoxIfNeeded(si.Value);

            var typedValueLocalNH = IL.DeclareLocal(desc.GetElementType(_ctx.Types));
            IL.Emit(OpCodes.Stloc, typedValueLocalNH);

            IL.Emit(OpCodes.Ldloc, objLocal);

            // Typed fast path: isinst List<T> → direct SetArrayElement{Kind}
            if (desc.Kind != ArrayElementsKind.Object)
            {
                var listType = desc.GetListType(_ctx.Types);
                var notTypedLabel = IL.DefineLabel();
                IL.Emit(OpCodes.Isinst, listType);
                IL.Emit(OpCodes.Brfalse, notTypedLabel);

                IL.Emit(OpCodes.Ldloc, objLocal);
                IL.Emit(OpCodes.Castclass, listType);
                IL.Emit(OpCodes.Ldloc, index);
                IL.Emit(OpCodes.Conv_I4);
                IL.Emit(OpCodes.Ldloc, typedValueLocalNH);
                IL.Emit(OpCodes.Call, desc.GetSetArrayElementMethod(_ctx.Runtime!.ArrayOperations));
                IL.Emit(OpCodes.Ldloc, typedValueLocalNH);
                // Box so this branch converges on `object` with the sibling paths at endLabelNH
                // (see the hoisted set path above for the full rationale, #751).
                desc.EmitBoxElement(IL, _ctx.Types);
                SetStackUnknown();
                IL.Emit(OpCodes.Br, endLabelNH);

                IL.MarkLabel(notTypedLabel);

                // $Array numeric fast path (number[] unboxing): SetDouble takes the
                // UNBOXED double, so a numeric-mode $Array stores it straight into
                // its double[] with no allocation (the write side of the 73x gap).
                // SetDouble is mode-checked — a boxed $Array delegates to Set, so
                // this is behaviour-identical until numeric creation is wired.
                if (desc.Kind == ArrayElementsKind.Double)
                {
                    IL.Emit(OpCodes.Ldloc, objLocal);
                    IL.Emit(OpCodes.Isinst, _ctx.Runtime!.ArrayStorage.Type);
                    var notTSArraySet = IL.DefineLabel();
                    IL.Emit(OpCodes.Brfalse, notTSArraySet);
                    IL.Emit(OpCodes.Ldloc, objLocal);
                    IL.Emit(OpCodes.Castclass, _ctx.Runtime!.ArrayStorage.Type);
                    IL.Emit(OpCodes.Ldloc, index);
                    IL.Emit(OpCodes.Conv_I4);
                    IL.Emit(OpCodes.Ldloc, typedValueLocalNH);
                    IL.Emit(OpCodes.Callvirt, _ctx.Runtime!.ArrayStorage.SetDouble);
                    IL.Emit(OpCodes.Ldloc, typedValueLocalNH);
                    desc.EmitBoxElement(IL, _ctx.Types);
                    SetStackUnknown();
                    IL.Emit(OpCodes.Br, endLabelNH);
                    IL.MarkLabel(notTSArraySet);
                }

                // Not typed list: box value and fall through to List<object?> path
                IL.Emit(OpCodes.Ldloc, objLocal);
                IL.Emit(OpCodes.Ldloc, typedValueLocalNH);
                IL.Emit(OpCodes.Box, desc.GetElementType(_ctx.Types));
                var boxedValueLocal = IL.DeclareLocal(_ctx.Types.Object);
                IL.Emit(OpCodes.Stloc, boxedValueLocal);

                EmitSetIndexListObjectPath(si, objLocal, index, boxedValueLocal, fallbackLabelNH, endLabelNH);
                return;
            }

            // Object descriptor: go straight to List<object?> path
            EmitSetIndexListObjectPath(si, objLocal, index, typedValueLocalNH, fallbackLabelNH, endLabelNH);
            return;
        }

        EmitGenericIndexWrite(si);

        LocalBuilder SpillIndex()
        {
            var local = IL.DeclareLocal(_ctx.Types.Double);
            EmitExpressionAsDouble(si.Index);
            IL.Emit(OpCodes.Stloc, local);
            return local;
        }
    }

    private void EmitGenericIndexWrite(Expr.SetIndex si)
    {
        // Evaluate the complete reference before the RHS.
        EmitExpression(si.Object);
        EmitBoxIfNeeded(si.Object);
        var objLocalGeneric = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, objLocalGeneric);

        EmitExpression(si.Index);
        EmitBoxIfNeeded(si.Index);
        var idxLocalGeneric = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, idxLocalGeneric);

        EmitExpression(si.Value);
        EmitBoxIfNeeded(si.Value);
        var valueLocalGeneric = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, valueLocalGeneric);

        var stored = TryEmitPromiseElementWrite(si, objLocalGeneric, idxLocalGeneric, valueLocalGeneric);

        // RequireObjectCoercible (PutValue): a null/undefined base throws a guest
        // TypeError ("Cannot set properties of undefined|null (setting 'X')") (#733).
        // Null-placeholder globals (e.g. `process`) are exempt.
        if (!IsNullPlaceholderGlobal(si.Object))
            EmitThrowIfUndefinedIndexReceiver(objLocalGeneric, idxLocalGeneric, isWrite: true);

        IL.Emit(OpCodes.Ldloc, objLocalGeneric);
        IL.Emit(OpCodes.Ldloc, idxLocalGeneric);
        IL.Emit(OpCodes.Ldloc, valueLocalGeneric);

        if (_ctx.IsStrictMode)
        {
            IL.Emit(OpCodes.Ldc_I4_1);
            IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectWrite.IndexStrict);
        }
        else
        {
            IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectWrite.Index);
        }

        if (stored is { } done) IL.MarkLabel(done);
        IL.Emit(OpCodes.Ldloc, valueLocalGeneric);
        SetStackUnknown();
    }

    /// <summary>
    /// Emits <c>x.push(args)</c> for a promoted typed-array local (#857/#860): append each
    /// (unboxed) argument directly to the bare <c>List&lt;T&gt;</c> via the typed
    /// <c>ArrayPush{Double,Bool}</c> helper, leaving the final length (a JS number) as the
    /// expression result. No <c>$Array</c> unwrap/copy and no per-element boxing.
    /// </summary>
    private void EmitPromotedArrayPush(LocalBuilder list, ArrayElementsDescriptor desc, List<Expr> arguments)
    {
        var pushMethod = desc.Kind == ArrayElementsKind.Double
            ? _ctx.Runtime!.ArrayOperations.PushDouble
            : _ctx.Runtime!.ArrayOperations.PushBool;

        if (arguments.Count == 0)
        {
            // push() with no args returns the current length.
            var listType = desc.GetListType(_ctx.Types);
            IL.Emit(OpCodes.Ldloc, list);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetProperty(listType, "Count").GetGetMethod()!);
            IL.Emit(OpCodes.Conv_R8);
            SetStackType(StackType.Double);
            return;
        }

        for (int i = 0; i < arguments.Count; i++)
        {
            IL.Emit(OpCodes.Ldloc, list);
            EmitExpression(arguments[i]);
            if (desc.Kind == ArrayElementsKind.Double) EnsureDouble();
            else EnsureBoolean();
            IL.Emit(OpCodes.Call, pushMethod);
            if (i < arguments.Count - 1)
                IL.Emit(OpCodes.Pop); // discard intermediate length; keep only the final one
        }
        SetStackType(StackType.Double);
    }

    private void EmitPromotedArrayShift(LocalBuilder list, ArrayElementsDescriptor desc)
    {
        IL.Emit(OpCodes.Ldloc, list);
        IL.Emit(OpCodes.Call, desc.Kind == ArrayElementsKind.Double
            ? _ctx.Runtime!.ArrayOperations.ShiftDouble
            : _ctx.Runtime!.ArrayOperations.ShiftBool);
        SetStackUnknown();
    }

    private void EmitPromotedArrayUnshift(
        LocalBuilder list,
        ArrayElementsDescriptor desc,
        List<Expr> arguments)
    {
        var listType = desc.GetListType(_ctx.Types);
        if (arguments.Count == 0)
        {
            IL.Emit(OpCodes.Ldloc, list);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetProperty(listType, "Count").GetGetMethod()!);
            IL.Emit(OpCodes.Conv_R8);
            SetStackType(StackType.Double);
            return;
        }

        // ECMAScript evaluates every argument before moving any element. Spill
        // them in source order, then prepend in reverse order so the final array
        // preserves the original argument order without an object[] pack.
        var elementType = desc.GetElementType(_ctx.Types);
        var values = new LocalBuilder[arguments.Count];
        for (int i = 0; i < arguments.Count; i++)
        {
            EmitExpression(arguments[i]);
            if (desc.Kind == ArrayElementsKind.Double) EnsureDouble();
            else EnsureBoolean();
            values[i] = IL.DeclareLocal(elementType);
            IL.Emit(OpCodes.Stloc, values[i]);
        }

        var helper = desc.Kind == ArrayElementsKind.Double
            ? _ctx.Runtime!.ArrayOperations.UnshiftDouble
            : _ctx.Runtime!.ArrayOperations.UnshiftBool;
        for (int i = arguments.Count - 1; i >= 0; i--)
        {
            IL.Emit(OpCodes.Ldloc, list);
            IL.Emit(OpCodes.Ldloc, values[i]);
            IL.Emit(OpCodes.Call, helper);
            if (i != 0)
                IL.Emit(OpCodes.Pop);
        }
        SetStackType(StackType.Double);
    }

    /// <summary>
    /// Emits <c>x.push(args)</c> for an ESCAPING <c>number[]</c> whose runtime value is a <c>$Array</c>
    /// (number[] unboxing project): append each (unboxed) <c>double</c> argument via the mode-checked
    /// <c>$Array.PushDouble</c>, then leave the new length (a JS number) as the result. A numeric-mode
    /// receiver appends straight into its <c>double[]</c> store with no boxing and stays numeric (unlike
    /// the generic dispatcher, which unwraps the array and deopts it); a boxed receiver has PushDouble
    /// delegate to the boxed append, so this is behaviour-identical for both. Caller gates on a statically
    /// <c>number[]</c> receiver with statically <c>number</c> arguments (see EmitMethodCall).
    /// </summary>
    private void EmitEscapingNumberArrayPush(Expr receiver, List<Expr> arguments)
    {
        EmitExpression(receiver);
        EmitBoxIfNeeded(receiver);
        IL.Emit(OpCodes.Castclass, _ctx.Runtime!.ArrayStorage.Type);
        var arrLocal = IL.DeclareLocal(_ctx.Runtime!.ArrayStorage.Type);
        IL.Emit(OpCodes.Stloc, arrLocal);

        for (int i = 0; i < arguments.Count; i++)
        {
            IL.Emit(OpCodes.Ldloc, arrLocal);
            EmitExpressionAsDouble(arguments[i]);
            IL.Emit(OpCodes.Callvirt, _ctx.Runtime!.ArrayStorage.PushDouble);
        }

        // push() returns the new length. _length is authoritative in both modes
        // (PushDouble maintains it numeric; SyncLength reconciles it boxed).
        IL.Emit(OpCodes.Ldloc, arrLocal);
        IL.Emit(OpCodes.Callvirt, _ctx.Runtime!.ArrayStorage.LongLengthGetter);
        IL.Emit(OpCodes.Conv_R8);
        SetStackType(StackType.Double);
    }

    /// <summary>
    /// Emits <c>s.charCodeAt(i)</c> for a promoted string-accumulator (StringBuilder slot): reads the
    /// UTF-16 code unit directly via the <c>this[int]</c> indexer (identical to JS charCodeAt), with an
    /// out-of-range (incl. negative, via unsigned compare) result of NaN. Read-only for loops use a
    /// single contiguous snapshot instead of repeatedly searching builder chunks. Leaves a native double.
    /// </summary>
    private void EmitPromotedStringCharCodeAt(LocalBuilder sb, List<Expr> arguments)
    {
        if (_stringScanSnapshots.TryGetValue(sb, out var snapshot))
        {
            IL.Emit(OpCodes.Ldloc, snapshot);
            if (arguments.Count > 0) EmitExpressionAsDouble(arguments[0]);
            else IL.Emit(OpCodes.Ldc_R8, 0.0);
            IL.Emit(OpCodes.Call, _ctx.Runtime!.Strings.CharCodeAt);
            SetStackType(StackType.Double);
            return;
        }

        var getLength = _ctx.Types.GetProperty(_ctx.Types.StringBuilder, "Length").GetGetMethod()!;
        var getChars = _ctx.Types.GetMethod(_ctx.Types.StringBuilder, "get_Chars", _ctx.Types.Int32);

        var idxLocal = IL.DeclareLocal(_ctx.Types.Int32);
        if (arguments.Count > 0) EmitExpressionAsDouble(arguments[0]);
        else IL.Emit(OpCodes.Ldc_R8, 0.0);
        IL.Emit(OpCodes.Conv_I4);
        IL.Emit(OpCodes.Stloc, idxLocal);

        var oob = IL.DefineLabel();
        var end = IL.DefineLabel();

        // if ((uint)idx >= (uint)sb.Length) -> NaN (unsigned fold catches negative indices too)
        IL.Emit(OpCodes.Ldloc, idxLocal);
        IL.Emit(OpCodes.Ldloc, sb);
        IL.Emit(OpCodes.Callvirt, getLength);
        IL.Emit(OpCodes.Bge_Un, oob);

        IL.Emit(OpCodes.Ldloc, sb);
        IL.Emit(OpCodes.Ldloc, idxLocal);
        IL.Emit(OpCodes.Callvirt, getChars);
        IL.Emit(OpCodes.Conv_R8);
        IL.Emit(OpCodes.Br, end);

        IL.MarkLabel(oob);
        IL.Emit(OpCodes.Ldc_R8, double.NaN);

        // #859: leave a raw float64 (both branches push double) instead of boxing. The result is
        // typically consumed by a numeric op (`sum + s.charCodeAt(i)`), whose EnsureDouble is then a
        // no-op; a boxed-object consumer re-boxes via EmitBoxIfNeeded (which checks StackType). This
        // elides the per-char `box Double` (a heap allocation) plus the consumer's `ConvertToNumber`.
        IL.MarkLabel(end);
        SetStackType(StackType.Double);
    }

    /// <summary>
    /// Emits the common List&lt;object?&gt; / $Array set path with frozen checks and fallback.
    /// Shared by all descriptor-driven SetIndex paths (typed miss fallthrough and object direct).
    /// Stack: obj is on the stack (from the isinst result). objLocal and valueLocal are populated.
    /// </summary>
    private void EmitSetIndexListObjectPath(
        Expr.SetIndex si, LocalBuilder objLocal, LocalBuilder index, LocalBuilder valueLocal,
        Label fallbackLabel, Label endLabel)
    {
        // $Array first — since $Array inherits List<object?>, checking List
        // first would catch $Array via the typed-list fast path and truncate
        // large indices through Conv_I4 (2147483648 → int.MinValue), then
        // SetArrayElement's pad-loop OOMs. The long-indexed TSArraySetLong
        // handles uint32 range and sparse transitions natively.
        IL.Emit(OpCodes.Isinst, _ctx.Runtime!.ArrayStorage.Type);
        var notTSArrayLabel = IL.DefineLabel();
        IL.Emit(OpCodes.Brfalse, notTSArrayLabel);

        IL.Emit(OpCodes.Ldloc, objLocal);
        IL.Emit(OpCodes.Castclass, _ctx.Runtime!.ArrayStorage.Type);
        IL.Emit(OpCodes.Ldloc, index);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Ldloc, valueLocal);
        IL.Emit(OpCodes.Callvirt, _ctx.Runtime!.ArrayStorage.SetLong);
        IL.Emit(OpCodes.Ldloc, valueLocal);
        IL.Emit(OpCodes.Br, endLabel);

        IL.MarkLabel(notTSArrayLabel);

        // Check List<object?>
        IL.Emit(OpCodes.Ldloc, objLocal);
        IL.Emit(OpCodes.Isinst, _ctx.Types.ListOfObject);
        var isListLabel = IL.DefineLabel();
        IL.Emit(OpCodes.Brtrue, isListLabel);
        IL.Emit(OpCodes.Br, fallbackLabel);

        // List path: check frozen, then cast
        IL.MarkLabel(isListLabel);
        var frozenCheckLocal = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.ObjectState.FrozenObjects);
        IL.Emit(OpCodes.Ldloc, objLocal);
        IL.Emit(OpCodes.Ldloca, frozenCheckLocal);
        IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(
            _ctx.Types.ConditionalWeakTable, "TryGetValue",
            _ctx.Types.Object, _ctx.Types.Object.MakeByRefType()));
        IL.Emit(OpCodes.Brtrue, fallbackLabel);
        IL.Emit(OpCodes.Ldloc, objLocal);
        IL.Emit(OpCodes.Castclass, _ctx.Types.ListOfObject);

        // List<object?>: SetArrayElement(list, index, value)
        IL.Emit(OpCodes.Ldloc, index);
        IL.Emit(OpCodes.Conv_I4);
        IL.Emit(OpCodes.Ldloc, valueLocal);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.ArrayOperations.SetElement);
        IL.Emit(OpCodes.Ldloc, valueLocal);
        IL.Emit(OpCodes.Br, endLabel);

        // Fallback: generic dispatch
        IL.MarkLabel(fallbackLabel);
        var idxFallbackLocal = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Ldloc, index);
        IL.Emit(OpCodes.Box, _ctx.Types.Double);
        IL.Emit(OpCodes.Stloc, idxFallbackLocal);
        // RequireObjectCoercible (PutValue): a null/undefined base throws a guest
        // TypeError. Reached when a statically-typed receiver is null/undefined at
        // runtime (typed miss) — its value/index side effects have already run. (#733)
        // Null-placeholder globals (e.g. `process`) are exempt.
        if (!IsNullPlaceholderGlobal(si.Object))
            EmitThrowIfUndefinedIndexReceiver(objLocal, idxFallbackLocal, isWrite: true);
        IL.Emit(OpCodes.Ldloc, objLocal);
        IL.Emit(OpCodes.Ldloc, idxFallbackLocal);
        IL.Emit(OpCodes.Ldloc, valueLocal);
        if (_ctx.IsStrictMode)
        {
            IL.Emit(OpCodes.Ldc_I4_1);
            IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectWrite.IndexStrict);
        }
        else
        {
            IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectWrite.Index);
        }
        IL.Emit(OpCodes.Ldloc, valueLocal);

        IL.MarkLabel(endLabel);
    }

    /// <summary>
    /// Try to emit a direct getter call for known class instance types.
    /// Returns true if direct dispatch was emitted, false to fall back to runtime dispatch.
    /// </summary>
    private bool TryEmitDirectGetterCall(Expr.Get read, TypeInfo? receiverType)
    {
        var receiver = read.Object;
        string propertyName = read.Name.Lexeme;
        // Resolve TypeParameter constraints (e.g., T extends Animal → Instance(Animal))
        if (receiverType is TypeInfo.TypeParameter { Constraint: TypeInfo.Instance } tp)
            receiverType = tp.Constraint;

        if (_ctx.TypeMapper.IsDynamicClassInstance(receiverType)) return false;

        // Only handle Instance types (e.g., let p: Person = ...)
        if (receiverType is not TypeInfo.Instance instance)
            return false;

        // Extract the class name from the instance's class type
        string? simpleClassName = instance.ResolvedClassType switch
        {
            TypeInfo.Class c => c.Name,
            TypeInfo.MutableClass mc => mc.Name,
            _ => null
        };
        if (simpleClassName == null)
            return false;

        if (TryResolveExternalTypeInfo(instance, out var externalType))
        {
            EmitExternalPropertyGet(receiver, externalType, propertyName);
            return true;
        }

        string className = _ctx.ResolveClassName(receiverType, simpleClassName);

        // Convert TypeScript camelCase property name to .NET PascalCase for lookup
        string pascalPropertyName = _ctx.ClassRegistry!.ResolveGuestFieldPropertyName(className, propertyName);

        // Look up the getter in the class hierarchy
        var getterBuilder = _ctx.ResolveInstanceGetter(className, pascalPropertyName);
        if (getterBuilder == null)
            return false;
        if (_ctx.Classes.TryGetValue(className, out var nativeOwnReadOwner)
            && _ctx.ClassRegistry?.NativeOwnProperties?.ContainsOwner(nativeOwnReadOwner) == true)
            return false;

        FieldBuilder? invalidated = null;
        if (_ctx.ClassRegistry!.TryGetPrimitiveGuestField(className, propertyName, out var guestField))
        {
            if (_ctx.RuntimeFeatures?.UsesDynamicPropertyDescriptors != false)
                return false;
            bool nativeRead = _ctx.NativePrimitiveFieldReads ||
                ConsumeNativePrimitiveFieldFact(receiver, guestField.NativeGetter);
            if (!nativeRead)
                getterBuilder = guestField.GuestGetter;
        }
        else
        {
            _nativePrimitiveFieldFacts.Clear();
            // The CLR getter still sees the old backing value after a guest
            // delete or redefinition. Use the same invalidation signal as
            // guarded await reads, including for an inherited field slot.
            if (_ctx.RuntimeFeatures?.MayReplaceClassField(propertyName) == true &&
                getterBuilder.DeclaringType is TypeBuilder owner &&
                _ctx.ClassRegistry.TryGetOwnGuestDataField(owner, propertyName, out var field) &&
                field.NativeGetter == getterBuilder && field.NativeType == _ctx.Types.Object)
            {
                invalidated = _ctx.Runtime!.GuestOwnProperties?.InvalidatedFieldReads;
                if (invalidated == null) return false;
            }
        }

        // Get the class type builder to cast the receiver
        if (!_ctx.Classes.TryGetValue(className, out var classType))
            return false;

        // CLR dispatch inherits getters and setters independently. A subclass
        // with only a setter masks the entire guest accessor, so even a nominal
        // receiver needs an exact type check before calling a source getter.
        bool sourceGetter = _ctx.ClassRegistry.IsSourceInstanceGetter(getterBuilder);
        if (sourceGetter && (GuardClassMethodPrototype ||
            _ctx.TypeMap?.Get(read) is not TypeInfo.Array { ElementType: TypeInfo.Promise } ||
            instance.ResolvedClassType is not TypeInfo.Class cls ||
            _ctx.RuntimeFeatures?.PromiseArrayGetterOwners.Contains(cls.Core.DeclarationId) != true ||
            _ctx.RuntimeFeatures.NeedsDynamicMethodLookup(propertyName) ||
            getterBuilder.DeclaringType != classType ||
            _ctx.ClassRegistry.GetSourceInstanceGetterName(getterBuilder) != propertyName ||
            _ctx.ClassRegistry.TryGetOwnGuestDataField(classType, propertyName, out _)))
            return false;

        // Generic classes need instantiated tokens (Stack<!T>), only expressible inside
        // the class's own bodies; otherwise fall back to runtime dispatch (#178)
        if (!EmitterTypeHelpers.TryResolveInstanceDispatch(
                classType, getterBuilder, _ctx.EmittingTypeBuilder, out var castType, out var getterTarget))
            return false;

        bool mayObservePrototype = _ctx.RuntimeFeatures?.UsesClassPrototypeMutation != false;
        if (!sourceGetter && invalidated == null && !mayObservePrototype && HasNominalClassCarrier(receiver))
        {
            if (receiver is Expr.This && _ctx.GuardedNumericFields?.Contains(propertyName) == true)
            {
                // A nonvirtual call to a virtual getter requires the original
                // this pointer (without a cast) for verifiable IL.
                IL.Emit(OpCodes.Ldarg_0);
                if (guestField is not null && guestField.DeclaringType == _ctx.EmittingTypeBuilder)
                    IL.Emit(OpCodes.Ldfld, guestField.BackingField);
                else
                    IL.Emit(OpCodes.Call, getterTarget);
            }
            else
            {
                EmitExpression(receiver);
                EnsureBoxed();
                IL.Emit(OpCodes.Castclass, castType);
                IL.Emit(OpCodes.Callvirt, getterTarget);
            }
            SetClassGetterStackType(getterBuilder.ReturnType);
            return true;
        }

        // A public class annotation admits structurally compatible objects. Keep
        // direct dispatch for actual CLR instances, and read the original carrier
        // through guest property dispatch for other compatible values.
        EmitExpression(receiver);
        EmitBoxIfNeeded(receiver);
        var savedReceiver = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, savedReceiver);
        var nominal = IL.DefineLabel();
        var completed = IL.DefineLabel();
        var getterReturnType = getterBuilder.ReturnType;
        var result = IL.DeclareLocal(_ctx.Types.Object);
        var guestProperty = IL.DefineLabel();
        if (invalidated != null)
        {
            IL.Emit(OpCodes.Volatile);
            IL.Emit(OpCodes.Ldsfld, invalidated);
            IL.Emit(OpCodes.Brtrue, guestProperty);
        }
        if (mayObservePrototype)
        {
            // A class prototype shares its CLR instance carrier, but its public
            // properties belong to guest storage rather than instance fields.
            IL.Emit(OpCodes.Ldloc, savedReceiver);
            IL.Emit(OpCodes.Call, _ctx.Runtime!.ClassPrototypes.IsPrototype);
            IL.Emit(OpCodes.Brtrue, guestProperty);
        }
        IL.Emit(OpCodes.Ldloc, savedReceiver);
        if (sourceGetter)
        {
            IL.Emit(OpCodes.Brfalse, guestProperty);
            IL.Emit(OpCodes.Ldloc, savedReceiver);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethodNoParams(_ctx.Types.Object, "GetType"));
            IL.Emit(OpCodes.Ldtoken, castType);
            IL.Emit(OpCodes.Call, _ctx.Types.TypeGetTypeFromHandle);
            IL.Emit(OpCodes.Beq, nominal);
        }
        else
        {
            IL.Emit(OpCodes.Isinst, castType);
            IL.Emit(OpCodes.Brtrue, nominal);
        }
        IL.MarkLabel(guestProperty);
        EmitThrowIfReceiverUndefined(savedReceiver, propertyName);
        IL.Emit(OpCodes.Ldloc, savedReceiver);
        IL.Emit(OpCodes.Ldstr, propertyName);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectRead.Property);
        IL.Emit(OpCodes.Stloc, result);
        IL.Emit(OpCodes.Br, completed);
        IL.MarkLabel(nominal);
        IL.Emit(OpCodes.Ldloc, savedReceiver);
        IL.Emit(OpCodes.Castclass, castType);
        IL.Emit(OpCodes.Callvirt, getterTarget);
        if (getterReturnType.IsValueType || getterReturnType.IsGenericParameter)
            IL.Emit(OpCodes.Box, getterReturnType);
        IL.Emit(OpCodes.Stloc, result);
        IL.MarkLabel(completed);
        IL.Emit(OpCodes.Ldloc, result);

        // A structural field retains its raw guest value, including values
        // supplied through any, rather than coercing it to the class annotation.
        SetStackUnknown();
        return true;
    }

    private void SetClassGetterStackType(Type returnType)
    {
        if (_ctx.Types.IsDouble(returnType)) SetStackType(StackType.Double);
        else if (_ctx.Types.IsBoolean(returnType)) SetStackType(StackType.Boolean);
        else if (_ctx.Types.IsString(returnType)) SetStackType(StackType.String);
        else
        {
            if (returnType.IsValueType || returnType.IsGenericParameter) IL.Emit(OpCodes.Box, returnType);
            SetStackUnknown();
        }
    }

    /// <summary>
    /// Try to emit a direct setter call for known class instance types.
    /// Returns true if direct dispatch was emitted, false to fall back to runtime dispatch.
    /// </summary>
    private bool TryEmitDirectSetterCall(Expr receiver, TypeInfo? receiverType, string propertyName, Expr value)
    {
        if (_ctx.TypeMapper.IsDynamicClassInstance(receiverType)) return false;
        // Only handle Instance types (e.g., let p: Person = ...)
        if (receiverType is not TypeInfo.Instance instance)
            return false;

        // Extract the class name from the instance's class type
        string? simpleClassName = instance.ResolvedClassType switch
        {
            TypeInfo.Class c => c.Name,
            TypeInfo.MutableClass mc => mc.Name,
            _ => null
        };
        if (simpleClassName == null)
            return false;

        if (TryResolveExternalTypeInfo(instance, out var externalType))
        {
            EmitExternalPropertySet(receiver, externalType, propertyName, value);
            return true;
        }

        string className = _ctx.ResolveClassName(receiverType, simpleClassName);

        // Convert TypeScript camelCase property name to .NET PascalCase for lookup
        string pascalPropertyName = _ctx.ClassRegistry!.ResolveGuestFieldPropertyName(className, propertyName);

        // Look up the setter in the class hierarchy
        var setterBuilder = _ctx.ResolveInstanceSetter(className, pascalPropertyName);
        if (setterBuilder == null)
            return false;
        if (_ctx.Classes.TryGetValue(className, out var nativeOwnWriteOwner)
            && _ctx.ClassRegistry?.NativeOwnProperties?.ContainsOwner(nativeOwnWriteOwner) == true)
            return false;

        FieldBuilder? invalidated = null;
        if (_ctx.RuntimeFeatures?.MayRedefineClassFields == true &&
            setterBuilder.DeclaringType is TypeBuilder owner &&
            _ctx.ClassRegistry!.TryGetOwnGuestDataField(owner, propertyName, out var field) &&
            field.NativeSetter == setterBuilder && field.NativeType == _ctx.Types.Object)
        {
            invalidated = _ctx.Runtime!.GuestOwnProperties?.InvalidatedFieldReads;
            if (invalidated == null) return false;
        }

        if (_ctx.ClassRegistry!.TryGetPrimitiveGuestField(className, propertyName, out var guestField))
        {
            if (_ctx.RuntimeFeatures?.UsesDynamicPropertyDescriptors != false ||
                !_ctx.Classes.TryGetValue(className, out var guestClassType) ||
                !EmitterTypeHelpers.TryResolveInstanceDispatch(guestClassType, guestField.NativeSetter,
                    _ctx.EmittingTypeBuilder, out var nativeCast, out var nativeSetter) ||
                !EmitterTypeHelpers.TryResolveInstanceDispatch(guestClassType, guestField.GuestSetter,
                    _ctx.EmittingTypeBuilder, out var guestCast, out var guestSetter))
                return false;

            EmitExpression(receiver);
            EnsureBoxed();
            var savedReceiver = IL.DeclareLocal(_ctx.Types.Object);
            IL.Emit(OpCodes.Stloc, savedReceiver);
            EmitExpression(value);
            bool nativeValue = (_stackType == StackType.Double && _ctx.Types.IsDouble(guestField.NativeType)) ||
                (_stackType == StackType.Boolean && _ctx.Types.IsBoolean(guestField.NativeType)) ||
                (_stackType == StackType.String && _ctx.Types.IsString(guestField.NativeType));
            bool nativeStore = nativeValue && _ctx.ClassRegistry.CanUseNativePrimitiveField(guestField);
            StackType valueStack = nativeValue ? _stackType : StackType.Unknown;
            if (!nativeValue) EnsureBoxed();
            var savedValue = IL.DeclareLocal(nativeValue ? guestField.NativeType : _ctx.Types.Object);
            IL.Emit(OpCodes.Stloc, savedValue);

            var done = IL.DefineLabel();
            if (!HasNominalClassCarrier(receiver))
            {
                var nominal = IL.DefineLabel();
                IL.Emit(OpCodes.Ldloc, savedReceiver);
                IL.Emit(OpCodes.Isinst, nativeStore ? nativeCast : guestCast);
                IL.Emit(OpCodes.Brtrue, nominal);
                EmitStructuralClassPropertyWrite(savedReceiver, propertyName, savedValue);
                IL.Emit(OpCodes.Br, done);
                IL.MarkLabel(nominal);
            }
            if (_ctx.RuntimeFeatures?.UsesObjectIntegrityMutation != false)
            {
                var frozen = IL.DeclareLocal(_ctx.Types.Object);
                IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.ObjectState.FrozenObjects);
                IL.Emit(OpCodes.Ldloc, savedReceiver);
                IL.Emit(OpCodes.Ldloca, frozen);
                IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(_ctx.Types.ConditionalWeakTable,
                    "TryGetValue", _ctx.Types.Object, _ctx.Types.Object.MakeByRefType()));
                IL.Emit(OpCodes.Brtrue, done);
            }
            IL.Emit(OpCodes.Ldloc, savedReceiver);
            IL.Emit(OpCodes.Castclass, nativeStore ? nativeCast : guestCast);
            IL.Emit(OpCodes.Ldloc, savedValue);
            if (nativeValue && !nativeStore && guestField.NativeType.IsValueType)
                IL.Emit(OpCodes.Box, guestField.NativeType);
            if (nativeStore && receiver is Expr.This && _ctx.GuardedNumericFields?.Contains(propertyName) == true)
                IL.Emit(OpCodes.Call, _ctx.ClassRegistry.GuardedStore(guestField));
            else
                IL.Emit(OpCodes.Callvirt, nativeStore ? nativeSetter : guestSetter);
            IL.MarkLabel(done);
            IL.Emit(OpCodes.Ldloc, savedValue);
            SetStackType(valueStack);
            if (nativeStore)
                RecordNativePrimitiveFieldFact(receiver, value, guestField.NativeGetter);
            return true;
        }

        // Get the class type builder to cast the receiver
        if (!_ctx.Classes.TryGetValue(className, out var classType))
            return false;

        // Generic classes need instantiated tokens (Stack<!T>), only expressible inside
        // the class's own bodies; otherwise fall back to runtime dispatch (#178)
        if (!EmitterTypeHelpers.TryResolveInstanceDispatch(
                classType, setterBuilder, _ctx.EmittingTypeBuilder, out var castType, out var setterTarget))
            return false;

        // Get the actual parameter type of the setter method
        // Field properties have typed setters, but explicit accessors take object
        var setterParams = setterTarget.GetParameters();
        var setterParamType = setterParams.Length > 0
            ? EmitterTypeHelpers.ResolveMethodParameterType(setterTarget, 0) : _ctx.Types.Object;

        // Emit: ((ClassName)receiver).set_PropertyName(value), while retaining the value as the
        // assignment expression result. Primitive field values stay in typed locals across the
        // frozen-object branch so the common path does not box merely to duplicate a value.

        // Emit receiver and save for freeze check and potential setter call
        EmitExpression(receiver);
        EmitBoxIfNeeded(receiver);
        var receiverTemp = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, receiverTemp);

        if (TryEmitTypedDirectSetter(
                receiverTemp, castType, setterBuilder, setterTarget, setterParamType, propertyName, value,
                HasNominalClassCarrier(receiver)))
            return true;

        EmitExpression(value);
        EnsureBoxed();
        var assignedValue = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, assignedValue);

        var nominalSetter = IL.DefineLabel();
        var endLabel = IL.DefineLabel();
        var guestSetterPath = IL.DefineLabel();
        if (invalidated != null)
        {
            // Evaluate the RHS first. It can install a setter through an alias.
            IL.Emit(OpCodes.Volatile);
            IL.Emit(OpCodes.Ldsfld, invalidated);
            IL.Emit(OpCodes.Brtrue, guestSetterPath);
        }
        IL.Emit(OpCodes.Ldloc, receiverTemp);
        IL.Emit(OpCodes.Isinst, castType);
        IL.Emit(OpCodes.Brtrue, nominalSetter);
        IL.MarkLabel(guestSetterPath);
        EmitStructuralClassPropertyWrite(receiverTemp, propertyName, assignedValue);
        IL.Emit(OpCodes.Br, endLabel);
        IL.MarkLabel(nominalSetter);

        // Preserve the nominal setter's object-integrity check after RHS effects.
        var frozenCheckLocal = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.ObjectState.FrozenObjects);
        IL.Emit(OpCodes.Ldloc, receiverTemp);
        IL.Emit(OpCodes.Ldloca, frozenCheckLocal);
        IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(_ctx.Types.ConditionalWeakTable, "TryGetValue", _ctx.Types.Object, _ctx.Types.Object.MakeByRefType()));
        IL.Emit(OpCodes.Brtrue, endLabel);

        // Load receiver and cast to class type
        IL.Emit(OpCodes.Ldloc, receiverTemp);
        IL.Emit(OpCodes.Castclass, castType);

        IL.Emit(OpCodes.Ldloc, assignedValue);

        // Check if setter returns void (field properties) or object (explicit accessors)
        var setterReturnsVoid = _ctx.Types.IsVoid(setterBuilder.ReturnType);

        if (setterParamType.IsValueType || setterParamType.IsGenericParameter)
        {
            IL.Emit(OpCodes.Unbox_Any, setterParamType);
            IL.Emit(OpCodes.Callvirt, setterTarget);
            // Pop setter return value if not void (explicit accessors return object)
            if (!setterReturnsVoid)
            {
                IL.Emit(OpCodes.Pop);
            }
        }
        else
        {
            if (!_ctx.Types.IsObject(setterParamType))
            {
                IL.Emit(OpCodes.Castclass, setterParamType);
            }
            IL.Emit(OpCodes.Callvirt, setterTarget);
            // Pop setter return value if not void (explicit accessors return object)
            if (!setterReturnsVoid)
            {
                IL.Emit(OpCodes.Pop);
            }
        }

        IL.MarkLabel(endLabel);
        IL.Emit(OpCodes.Ldloc, assignedValue);
        SetStackUnknown();  // Result is boxed object
        return true;
    }

    private void EmitStructuralClassPropertyWrite(LocalBuilder receiver, string name, LocalBuilder value)
    {
        EmitThrowIfReceiverUndefined(receiver, name, isWrite: true);
        IL.Emit(OpCodes.Ldloc, receiver);
        IL.Emit(OpCodes.Ldstr, name);
        IL.Emit(OpCodes.Ldloc, value);
        if (value.LocalType.IsValueType || value.LocalType.IsGenericParameter)
            IL.Emit(OpCodes.Box, value.LocalType);
        if (_ctx.IsStrictMode)
        {
            IL.Emit(OpCodes.Ldc_I4_1);
            IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectWrite.PropertyStrict);
        }
        else
            IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectWrite.Property);
    }

    /// <summary>
    /// Emits a direct class-field setter without erasing a statically matching primitive value.
    /// The frozen-object check and setter invocation semantics are identical to the boxed path;
    /// only the temporary/result representation differs.
    /// </summary>
    private bool TryEmitTypedDirectSetter(
        LocalBuilder receiverTemp,
        Type castType,
        MethodBuilder setterBuilder,
        System.Reflection.MethodInfo setterTarget,
        Type setterParamType,
        string propertyName,
        Expr value,
        bool nominalCarrier)
    {
        StackType resultStackType;
        if (_ctx.Types.IsDouble(setterParamType) && IsNumericType(_ctx.TypeMap?.Get(value)))
            resultStackType = StackType.Double;
        else if (_ctx.Types.IsBoolean(setterParamType)
                 && _ctx.TypeMap?.Get(value) is TypeInfo.Primitive { Type: TokenType.TYPE_BOOLEAN })
            resultStackType = StackType.Boolean;
        else
            return false;

        EmitExpression(value);
        switch (resultStackType)
        {
            case StackType.Double: EnsureDouble(); break;
            case StackType.Boolean: EnsureBoolean(); break;
        }

        var valueTemp = IL.DeclareLocal(setterParamType);
        IL.Emit(OpCodes.Stloc, valueTemp);

        var completed = IL.DefineLabel();
        if (!nominalCarrier)
        {
            var nominal = IL.DefineLabel();
            IL.Emit(OpCodes.Ldloc, receiverTemp);
            IL.Emit(OpCodes.Isinst, castType);
            IL.Emit(OpCodes.Brtrue, nominal);
            EmitStructuralClassPropertyWrite(receiverTemp, propertyName, valueTemp);
            IL.Emit(OpCodes.Br, completed);
            IL.MarkLabel(nominal);
        }

        if (_ctx.RuntimeFeatures?.UsesObjectIntegrityMutation == false)
        {
            EmitTypedDirectSetterCall(
                receiverTemp, castType, setterBuilder, setterTarget, valueTemp);
            IL.MarkLabel(completed);
            IL.Emit(OpCodes.Ldloc, valueTemp);
            SetStackType(resultStackType);
            return true;
        }

        var endLabel = IL.DefineLabel();
        var frozenCheckLocal = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.ObjectState.FrozenObjects);
        IL.Emit(OpCodes.Ldloc, receiverTemp);
        IL.Emit(OpCodes.Ldloca, frozenCheckLocal);
        IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(
            _ctx.Types.ConditionalWeakTable, "TryGetValue",
            _ctx.Types.Object, _ctx.Types.Object.MakeByRefType()));
        IL.Emit(OpCodes.Brtrue, endLabel);

        EmitTypedDirectSetterCall(
            receiverTemp, castType, setterBuilder, setterTarget, valueTemp);

        IL.MarkLabel(endLabel);
        IL.MarkLabel(completed);
        IL.Emit(OpCodes.Ldloc, valueTemp);
        SetStackType(resultStackType);
        return true;
    }

    private void EmitTypedDirectSetterCall(
        LocalBuilder receiverTemp,
        Type castType,
        MethodBuilder setterBuilder,
        System.Reflection.MethodInfo setterTarget,
        LocalBuilder valueTemp)
    {
        IL.Emit(OpCodes.Ldloc, receiverTemp);
        IL.Emit(OpCodes.Castclass, castType);
        IL.Emit(OpCodes.Ldloc, valueTemp);
        IL.Emit(OpCodes.Callvirt, setterTarget);
        if (!_ctx.Types.IsVoid(setterBuilder.ReturnType))
            IL.Emit(OpCodes.Pop);
    }

    /// <summary>
    /// Returns true if the expression statically resolves to globalThis.
    /// Handles Var("globalThis") and any chain of globalThis.globalThis.globalThis...
    /// </summary>
    private bool IsGlobalThisExpression(Expr expr) => expr switch
    {
        Expr.Variable v when v.Name.Lexeme == "globalThis" => CanUseStaticTypeStrategy(v.Name.Lexeme),
        Expr.Get g when g.Name.Lexeme == "globalThis" => IsGlobalThisExpression(g.Object),
        _ => false
    };

    /// <summary>
    /// Tries to emit IL for globalThis chained property access like globalThis.Math.PI, globalThis.console.log, etc.
    /// Returns true if the property was handled.
    /// </summary>
    private bool TryEmitGlobalThisChainedProperty(Expr.Get g)
    {
        // Pattern: globalThis.Math.PI, globalThis.globalThis.Math.PI, etc.
        // g.Object is Expr.Get { Object: <globalThis-expression>, Name: "Math/JSON/console/etc" }
        // g.Name.Lexeme is "PI/parse/log/etc"

        if (g.Object is not Expr.Get innerGet)
            return false;

        if (!IsGlobalThisExpression(innerGet.Object))
            return false;

        string namespaceName = innerGet.Name.Lexeme;
        string propertyName = g.Name.Lexeme;
        if (namespaceName == "Array" && _ctx.RuntimeFeatures?.UsesArrayConstructorMutation == true)
            return false;

        // Handle globalThis.globalThis.X case (self-reference chain)
        if (namespaceName == "globalThis")
        {
            var selfStrategy = _ctx.TypeEmitterRegistry?.GetStaticStrategy("globalThis");
            if (selfStrategy != null && selfStrategy.TryEmitStaticPropertyGet(this, propertyName))
            {
                SetStackUnknown();
                return true;
            }
        }

        // Try to use the static emitter for the inner namespace
        var staticStrategy = _ctx.TypeEmitterRegistry?.GetStaticStrategy(namespaceName);
        if (staticStrategy != null && staticStrategy.TryEmitStaticPropertyGet(this, propertyName))
        {
            SetStackUnknown();
            return true;
        }

        return false;
    }
}
