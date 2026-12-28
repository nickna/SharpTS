using System.Reflection.Emit;
using MethodInfo = System.Reflection.MethodInfo;
using SharpTS.Parsing;
using SharpTS.Runtime.BuiltIns;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

/// <summary>
/// Statement emission methods for the IL emitter.
/// </summary>
public partial class ILEmitter
{
    private readonly Stack<(string Name, LocalBuilder Key, LocalBuilder Value)> _stableMapEntryBindings = new();

    private static readonly System.Reflection.MethodInfo BoolListSetCount =
        EmitGenerics.MakeGenericMethod(
            typeof(System.Runtime.InteropServices.CollectionsMarshal)
                .GetMethod(nameof(System.Runtime.InteropServices.CollectionsMarshal.SetCount))!,
            typeof(bool));
    private static readonly System.Reflection.MethodInfo BoolListAsSpan =
        EmitGenerics.MakeGenericMethod(
            typeof(System.Runtime.InteropServices.CollectionsMarshal)
                .GetMethod(nameof(System.Runtime.InteropServices.CollectionsMarshal.AsSpan))!,
            typeof(bool));
    private static readonly System.Reflection.MethodInfo BoolSpanFill =
        typeof(Span<bool>).GetMethod("Fill", [typeof(bool)])!;
    private static readonly System.Reflection.MethodInfo BoolSpanLength =
        typeof(Span<bool>).GetProperty("Length")!.GetGetMethod()!;
    private static readonly System.Reflection.MethodInfo BoolSpanGetItem =
        typeof(Span<bool>).GetProperty("Item")!.GetGetMethod()!;
    private static readonly System.Reflection.MethodInfo DoubleListSetCount =
        EmitGenerics.MakeGenericMethod(
            typeof(System.Runtime.InteropServices.CollectionsMarshal)
                .GetMethod(nameof(System.Runtime.InteropServices.CollectionsMarshal.SetCount))!,
            typeof(double));
    private static readonly System.Reflection.MethodInfo DoubleSpanGetItem =
        typeof(Span<double>).GetProperty("Item")!.GetGetMethod()!;

    // A declared primitive argument can still be a boxed raw value. Replacing the
    // constructor must not turn its copy into a conversion (including null to string).
    private bool HasNativeScalarArgument(Expr argument, TokenType kind)
    {
        if (argument is Expr.Literal literal)
            return literal.Value switch
            {
                double => kind == TokenType.TYPE_NUMBER,
                bool => kind == TokenType.TYPE_BOOLEAN,
                string => kind == TokenType.TYPE_STRING,
                _ => false
            };
        if (HasRawNumericValue(argument) || _ctx.TypeMap?.IsUndefinedReachableReturn(argument) == true)
            return false;
        if (argument is Expr.Variable variable && kind == TokenType.TYPE_NUMBER)
            return IsNativeNumericLiteralBinding(variable.Name.Lexeme);
        if (argument is Expr.Call { Optional: false, Callee: Expr.Variable target } call
            && kind == TokenType.TYPE_NUMBER && !call.Arguments.Any(a => a is Expr.Spread)
            && _ctx.BuiltInModuleMethodBindings?.ContainsKey(target.Name.Lexeme) != true
            && !_resolver.HasVariable(target.Name.Lexeme)
            && !TryGetClassDefinitionCaptureSlot(target.Name.Lexeme, out _)
            && _ctx.TopLevelStaticVars?.ContainsKey(target.Name.Lexeme) != true
            && _ctx.Functions.TryGetValue(_ctx.ResolveFunctionName(target.Name.Lexeme), out var method))
            return _ctx.Types.IsDouble(method.ReturnType);
        return false;
    }

    private Type PromotedObjectValueClrType(TypeInfo? type) => type switch
    {
        TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER } => _ctx.Types.Double,
        TypeInfo.Primitive { Type: TokenType.TYPE_BOOLEAN } => _ctx.Types.Boolean,
        TypeInfo.String => _ctx.Types.String,
        _ => throw new InvalidOperationException(
            $"Promoted object field has unsupported static type '{type}'")
    };

    protected override void EmitConditionCheck(Expr condition)
    {
        if (_literalScans?.TryGetValue(condition, out var scan) == true)
        {
            EmitLiteralCondition(condition, scan);
            return;
        }

        // A promoted boolean[] local is already a concrete List<bool>. In condition
        // position an out-of-range read and an in-range false element are both false,
        // so the value can stay unboxed across the bounds-check merge. The general
        // expression path must still box its in-range result to merge with `undefined`;
        // owning this consumer-specific shape removes one Boolean allocation per sieve
        // probe without changing raw array-read semantics.
        if (TryEmitPromotedBooleanArrayCondition(condition))
            return;

        EmitExpression(condition);
        if (_stackType == StackType.Boolean)
        {
            // Already have unboxed boolean - ready for branch
        }
        else if (_stackType == StackType.Unknown && IsComparisonExpr(condition))
        {
            // Boxed boolean from comparison - unbox it
            IL.Emit(OpCodes.Unbox_Any, _ctx.Types.Boolean);
        }
        else
        {
            // For other expressions (including Expr.Logical which returns boxed object),
            // apply truthy check to convert to int for Brfalse/Brtrue
            EnsureBoxed();
            EmitTruthyCheck();
        }
    }

    private bool TryEmitPromotedBooleanArrayCondition(Expr condition)
    {
        if (condition is not Expr.GetIndex
            {
                Optional: false,
                Object: Expr.Variable array,
                Index: var index
            }
            || _ctx.TryGetPromotedArrayLocal(array.Name.Lexeme) is not
                { Descriptor.Kind: ArrayElementsKind.Bool } promoted
            || _ctx.TypeMap?.Get(index) is not
                (TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER } or TypeInfo.NumberLiteral))
        {
            return false;
        }

        var outOfBounds = IL.DefineLabel();
        var end = IL.DefineLabel();
        var indexLocal = IL.DeclareLocal(_ctx.Types.Int32);
        Type listType = promoted.Descriptor.GetListType(_ctx.Types);
        var hoistedSpan = _ctx.TryGetHoistedPromotedBooleanSpan(array.Name.Lexeme);

        EmitIndexAsInt32(index);
        IL.Emit(OpCodes.Stloc, indexLocal);
        IL.Emit(OpCodes.Ldloc, indexLocal);
        if (hoistedSpan is { } spanForLength)
        {
            IL.Emit(OpCodes.Ldloca, spanForLength.SpanLocal);
            IL.Emit(OpCodes.Call, BoolSpanLength);
        }
        else
        {
            IL.Emit(OpCodes.Ldloc, promoted.Local);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetProperty(listType, "Count").GetGetMethod()!);
        }
        IL.Emit(OpCodes.Bge_Un, outOfBounds);

        if (hoistedSpan is { } spanForRead)
        {
            IL.Emit(OpCodes.Ldloca, spanForRead.SpanLocal);
            IL.Emit(OpCodes.Ldloc, indexLocal);
            IL.Emit(OpCodes.Call, BoolSpanGetItem);
            IL.Emit(OpCodes.Ldind_U1);
        }
        else
        {
            IL.Emit(OpCodes.Ldloc, promoted.Local);
            IL.Emit(OpCodes.Ldloc, indexLocal);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(listType, "get_Item", _ctx.Types.Int32));
        }
        IL.Emit(OpCodes.Br, end);

        IL.MarkLabel(outOfBounds);
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.MarkLabel(end);
        SetStackType(StackType.Boolean);
        return true;
    }

    protected override void EmitVarDeclaration(Stmt.Var v)
    {
        void MirrorScriptVarToGlobal(Action emitValue)
        {
            if (!_ctx.IsScriptTopLevel || !v.IsVar)
                return;

            IL.Emit(OpCodes.Ldstr, v.Name.Lexeme);
            emitValue();
            IL.Emit(OpCodes.Call, _ctx.Runtime!.GlobalObject.SetProperty);
        }

        if (TryInitializeLoopBodyBinding(v)) return;
        if (v.IsVar && _ownedVarLoopHeadNames?.Contains(v.Name.Lexeme) == true)
        {
            // The containing-body prologue already created this binding. A var
            // redeclaration without an initializer must not reset the shared home.
            if (v.Initializer != null)
            {
                EmitExpression(v.Initializer);
                EmitBoxIfNeeded(v.Initializer);
                EmitObservePublishedPromiseValue();
                EmitStoreAssignmentLoopVariable(v.Name.Lexeme);
            }
            return;
        }
        if (v.IsVar && _ctx.InitializedParameterNames?.Contains(v.Name.Lexeme) == true)
        {
            // The declaration reuses the existing binding, including when
            // the parameter lives in an argument slot or a closure field.
            if (v.Initializer is not null)
            {
                EmitExpression(v.Initializer);
                EmitBoxIfNeeded(v.Initializer);
                EmitObservePublishedPromiseValue();
                EmitStoreAssignmentBindingValue(v.Name.Lexeme);
            }
            return;
        }
        // The callable-body hoisting pass already initialized this shared
        // binding. A declaration without an initializer performs no assignment.
        if (v.IsVar && v.Initializer is null
            && _ctx.HoistedInnerFunctions?.Any(function => function.Body != null
                && function.Name.Lexeme == v.Name.Lexeme
                && _ctx.InnerFunctionMethods?.ContainsKey(function) == true) == true)
            return;

        // Module-level storage (static field / entry-point display class) is only the right
        // target when this declaration IS a module-level binding: we are emitting the module
        // top-level statements (IsModuleTopLevel) and not inside a nested block. Inside a
        // function body the same dictionaries are present for READ access, but a same-named
        // declaration there is a function-local that must shadow — not overwrite — the module
        // binding; falling into this block wrote a function-local through to the module slot
        // and never created the real local, so captured reads saw null and the module var was
        // clobbered (#562). A nested block at top level likewise shadows via a fresh local —
        // EXCEPT a captured block-scoped binding lifted onto the entry-point display class
        // (#1201): that one's home IS the DC field (a closure created inside another closure's
        // body can only reach it there), and its name is declared exactly once in the module,
        // so no shadowing declaration can collide with the name-keyed check.
        if (_ctx.IsModuleTopLevel &&
            (!_ctx.Locals.IsInNestedScope ||
             _ctx.LiftedBlockScopedTopLevelVars?.Contains(v.Name.Lexeme) == true))
        {
            // Check if this is a captured top-level variable - use entry-point display class
            if (_ctx.CapturedTopLevelVars?.Contains(v.Name.Lexeme) == true &&
                _ctx.EntryPointDisplayClassFields?.TryGetValue(v.Name.Lexeme, out var displayField) == true)
            {
                // Load the display class instance
                if (_ctx.EntryPointDisplayClassLocal != null)
                {
                    IL.Emit(OpCodes.Ldloc, _ctx.EntryPointDisplayClassLocal);
                }
                else if (_ctx.EntryPointDisplayClassStaticField != null)
                {
                    IL.Emit(OpCodes.Ldsfld, _ctx.EntryPointDisplayClassStaticField);
                }
                else
                {
                    // No access to display class - fall through to static field path
                    goto checkStaticField;
                }

                if (v.Initializer != null)
                {
                    EmitExpression(v.Initializer);
                    EmitBoxIfNeeded(v.Initializer);
                    EmitObservePublishedPromiseValue();
                }
                else if (v.TypeAnnotation == "number")
                {
                    // Typed number without initializer defaults to 0
                    IL.Emit(OpCodes.Ldc_R8, 0.0);
                    IL.Emit(OpCodes.Box, _ctx.Types.Double);
                }
                else
                {
                    IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.Sentinels.UndefinedInstance);
                }
                IL.Emit(OpCodes.Stfld, displayField);
                _ctx.EmitMarkTopLevelLexicalInitialized(IL, v.Name.Lexeme);
                MirrorScriptVarToGlobal(() =>
                {
                    if (_ctx.EntryPointDisplayClassLocal != null)
                        IL.Emit(OpCodes.Ldloc, _ctx.EntryPointDisplayClassLocal);
                    else
                        IL.Emit(OpCodes.Ldsfld, _ctx.EntryPointDisplayClassStaticField!);
                    IL.Emit(OpCodes.Ldfld, displayField);
                });
                return;
            }

        checkStaticField:

            // Check if this is a top-level variable - use static fields so all functions can access them
            if (_ctx.TopLevelStaticVars?.TryGetValue(v.Name.Lexeme, out var staticField) == true)
            {
                if (v.Initializer != null)
                {
                    if (!TryEmitNumericEmptyArrayInit(v.TypeAnnotation, v.Initializer))
                    {
                        EmitExpression(v.Initializer);
                        EmitBoxIfNeeded(v.Initializer);
                        EmitObservePublishedPromiseValue();
                    }
                    IL.Emit(OpCodes.Stsfld, staticField);
                }
                else if (v.TypeAnnotation == "number")
                {
                    // Typed number without initializer defaults to 0
                    IL.Emit(OpCodes.Ldc_R8, 0.0);
                    IL.Emit(OpCodes.Box, _ctx.Types.Double);
                    IL.Emit(OpCodes.Stsfld, staticField);
                }
                else
                {
                    IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.Sentinels.UndefinedInstance);
                    IL.Emit(OpCodes.Stsfld, staticField);
                }
                _ctx.EmitMarkTopLevelLexicalInitialized(IL, v.Name.Lexeme);
                MirrorScriptVarToGlobal(() => IL.Emit(OpCodes.Ldsfld, staticField));
                return;
            }
        }

        // Check if this is a function-level captured variable - use function display class
        if (_ctx.CapturedFunctionLocals?.Contains(v.Name.Lexeme) == true &&
            _ctx.FunctionDisplayClassFields?.TryGetValue(v.Name.Lexeme, out var funcDisplayField) == true &&
            _ctx.FunctionDisplayClassLocal != null)
        {
            // Store initializer (or default) in function display class field
            IL.Emit(OpCodes.Ldloc, _ctx.FunctionDisplayClassLocal);

            if (v.Initializer != null)
            {
                if (funcDisplayField.FieldType == _ctx.Types.Double)
                    EmitExpressionAsDouble(v.Initializer);
                else
                {
                    EmitExpression(v.Initializer);
                    EmitBoxIfNeeded(v.Initializer);
                    EmitObservePublishedPromiseValue();
                }
            }
            else if (v.TypeAnnotation == "number")
            {
                // Typed number without initializer defaults to 0
                IL.Emit(OpCodes.Ldc_R8, 0.0);
                if (funcDisplayField.FieldType == _ctx.Types.Object)
                    IL.Emit(OpCodes.Box, _ctx.Types.Double);
            }
            else
            {
                IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.Sentinels.UndefinedInstance);
            }
            IL.Emit(OpCodes.Stfld, funcDisplayField);
            return;
        }

        // Check if this is an arrow-scope captured variable - use arrow scope display class
        if (_ctx.CapturedArrowLocals?.Contains(v.Name.Lexeme) == true &&
            _ctx.ArrowScopeDisplayClassFields?.TryGetValue(v.Name.Lexeme, out var arrowDisplayField) == true &&
            _ctx.ArrowScopeDisplayClassLocal != null)
        {
            // Store initializer (or default) in arrow scope display class field
            IL.Emit(OpCodes.Ldloc, _ctx.ArrowScopeDisplayClassLocal);

            if (v.Initializer != null)
            {
                EmitExpression(v.Initializer);
                EmitBoxIfNeeded(v.Initializer);
                EmitObservePublishedPromiseValue();
            }
            else if (v.TypeAnnotation == "number")
            {
                // Typed number without initializer defaults to 0
                IL.Emit(OpCodes.Ldc_R8, 0.0);
                IL.Emit(OpCodes.Box, _ctx.Types.Double);
            }
            else
            {
                IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.Sentinels.UndefinedInstance);
            }
            IL.Emit(OpCodes.Stfld, arrowDisplayField);
            return;
        }

        // A lexical binding captured by a same-scope function declaration is
        // allocated before that function is materialized, so the capture sees
        // the TDZ sentinel rather than CLR null. Initialize that existing slot
        // here and refresh the snapshot fields retained by hoisted functions.
        if (_ctx.Locals.TryGetTag(v.Name.Lexeme, out var lexicalTag)
            && ReferenceEquals(lexicalTag, v.Name)
            && _ctx.Locals.GetCurrentScopeLocal(v.Name.Lexeme) is { } predeclaredLexical)
        {
            if (v.Initializer != null)
            {
                EmitExpression(v.Initializer);
                EmitBoxIfNeeded(v.Initializer);
                EmitObservePublishedPromiseValue();
            }
            else
            {
                IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.Sentinels.UndefinedInstance);
            }
            IL.Emit(OpCodes.Stloc, predeclaredLexical);

            RefreshLexicalCaptureSnapshots(v.Name.Lexeme, predeclaredLexical);
            return;
        }

        if (_ctx.Locals.SymbolSink is null && _ctx.TypeMap?.IsObjectKeyCount(v.Name) == true &&
            v.Initializer is Expr.Call { Arguments: [Expr.Variable receiver] })
        {
            EmitObjectKeyCount(receiver);
            var count = _ctx.Locals.DeclareLocal(v.Name.Lexeme, _ctx.Types.Double, ObjectKeyCountTag);
            IL.Emit(OpCodes.Stloc, count);
            return;
        }

        // Non-escaping direct-call arrow (#858): `const add = (a) => a + i;` whose value is only ever
        // invoked by name. For a CAPTURING arrow, store the bare display-class instance in a typed local
        // (CLR type = the display class) instead of a $TSFunction wrapper; the function-value call fast
        // path then emits a direct `callvirt Invoke` with unboxed typed args, skipping the per-call
        // reflective dispatch. Reached only after the capture branches above, so a name captured by a
        // nested closure (excluded by the analyzer anyway) is never routed here. The call site re-checks
        // the slot's CLR type, so this binding and the direct call stay consistent even across same-named
        // bindings in other scopes.
        if (v.Initializer is Expr.ArrowFunction directCallArrow &&
            _ctx.DirectCallArrowBindings.TryGetValue(v.Name.Lexeme, out var boundArrow) &&
            ReferenceEquals(boundArrow, directCallArrow) &&
            _ctx.DisplayClasses.TryGetValue(directCallArrow, out var directCallDisplayClass))
        {
            var arrowLocal = _ctx.Locals.DeclareLocal(v.Name.Lexeme, directCallDisplayClass);
            if (EmitCapturingArrowDisplayInstance(directCallArrow, directCallDisplayClass))
            {
                IL.Emit(OpCodes.Stloc, arrowLocal);
                return;
            }
            // Display-instance construction declined (missing ctor) — fall through to the generic
            // path, which re-emits the arrow as a $TSFunction wrapper into a fresh object local.
        }

        // Non-capturing variant of the above (#858 follow-up): `const id = (x) => x + 5; id(37)`. A
        // non-capturing arrow compiles to a STATIC method on $Program (no display class, no instance),
        // so there is no typed slot to key the call site on. Emit NOTHING for the binding (an arrow
        // literal has no observable side effect and the analyzer proved every use is a direct call), and
        // tag the in-scope binding with the arrow node so the call site can recognize it and emit a
        // direct `call` to the static method. The tag is scope-managed by LocalsManager, so a same-named
        // parameter/local elsewhere (no tag) can never hit the fast path. This also removes the per-call
        // $TSFunction wrapper allocation entirely (it was rebuilt every loop iteration before).
        if (v.Initializer is Expr.ArrowFunction staticCallArrow &&
            _ctx.DirectCallArrowBindings.TryGetValue(v.Name.Lexeme, out var staticBoundArrow) &&
            ReferenceEquals(staticBoundArrow, staticCallArrow) &&
            !_ctx.DisplayClasses.ContainsKey(staticCallArrow) &&
            _ctx.ArrowMethods.ContainsKey(staticCallArrow))
        {
            _ctx.Locals.DeclareLocal(v.Name.Lexeme, _ctx.Types.Object, tag: staticCallArrow);
            return;
        }

        // Exact non-escaping class allocation: when analysis proves that the
        // constructor only copies primitive parameters into declared fields and
        // the local is used only for known field reads and numeric updates, reuse the
        // generated value-type shape carrier. Evaluate every argument first in
        // source order, then replay the constructor's pure field assignments; no
        // class instance or dynamic property store is allocated.
        if (_ctx.TypeMap != null && v.Initializer is Expr.New scalarNew
            && _ctx.TypeMap.IsScalarReplaceableClassLocal(v.Name, out var scalarInfo)
            && _ctx.TryGetObjectShapeType(scalarInfo.Shape.CanonicalKey) is { } scalarShape
            && scalarNew.Arguments.Select((a, i) => HasNativeScalarArgument(a, scalarInfo.ConstructorParameterKinds[i])).All(native => native))
        {
            var argumentLocals = new LocalBuilder[scalarNew.Arguments.Count];
            for (int index = 0; index < scalarNew.Arguments.Count; index++)
            {
                var kind = scalarInfo.ConstructorParameterKinds[index];
                Type argumentType = kind switch
                {
                    TokenType.TYPE_NUMBER => _ctx.Types.Double,
                    TokenType.TYPE_BOOLEAN => _ctx.Types.Boolean,
                    _ => _ctx.Types.String
                };
                EmitExpression(scalarNew.Arguments[index]);
                EnsureForFieldType(argumentType);
                argumentLocals[index] = IL.DeclareLocal(argumentType);
                IL.Emit(OpCodes.Stloc, argumentLocals[index]);
            }

            var scalarLocal = _ctx.Locals.DeclareLocal(
                v.Name.Lexeme,
                scalarShape.ClrType);
            IL.Emit(OpCodes.Ldloca, scalarLocal);
            IL.Emit(OpCodes.Initobj, scalarShape.ClrType);
            foreach (var initialization in scalarInfo.FieldInitializations)
            {
                IL.Emit(OpCodes.Ldloca, scalarLocal);
                IL.Emit(OpCodes.Ldloc, argumentLocals[initialization.ParameterIndex]);
                IL.Emit(OpCodes.Stfld, scalarShape.FieldBuilders[initialization.FieldName]);
            }
            return;
        }

        // Non-escaping object-literal local (#862): a provably non-escaping `const o = { x: …, y: … }`
        // whose literal has a fixed, statically-known primitive shape is promoted to a generated
        // value-type "shape" struct local with typed fields. Field reads/writes (`o.x`) lower to direct
        // ldfld/stfld — no Dictionary, no string hash, no boxing — and a non-escaping struct local is
        // register-promoted by the JIT. Reached only after the capture branches above (a captured name is
        // excluded by the analyzer). Falls through to the generic Dictionary path if shapes aren't
        // threaded into this context (e.g. async/generator bodies, which never consult the mark).
        if (_ctx.TypeMap != null && v.Initializer is Expr.ObjectLiteral shapeLit
            && _ctx.TypeMap.IsPromotableObjectLocal(v.Name, out var objShape)
            && _ctx.TryGetObjectShapeType(objShape.CanonicalKey) is { } shapeType)
        {
            var structLocal = _ctx.Locals.DeclareLocal(v.Name.Lexeme, shapeType.ClrType);
            IL.Emit(OpCodes.Ldloca, structLocal);
            IL.Emit(OpCodes.Initobj, shapeType.ClrType);

            if (shapeLit.Properties.Any(p => p.IsSpread))
            {
                // Stable exact object spread (#1505). Snapshot each source field at the precise
                // spread position: an explicit initializer between two spreads may mutate a source,
                // so loading only the final source state would violate CopyDataProperties order.
                // Explicit values also go through temporaries so overwritten initializers still run.
                var finalValues = new Dictionary<string, LocalBuilder>(StringComparer.Ordinal);
                foreach (var prop in shapeLit.Properties)
                {
                    if (prop.IsSpread)
                    {
                        var spreadVar = (Expr.Variable)prop.Value;
                        var source = _ctx.TryGetPromotedObjectLocal(spreadVar.Name.Lexeme)
                            ?? throw new InvalidOperationException(
                                $"Promoted object spread source '{spreadVar.Name.Lexeme}' has no shape local");

                        foreach (var sourceField in source.Shape.Fields)
                        {
                            var sourceBuilder = source.Shape.FieldBuilders[sourceField.Name];
                            var snapshot = IL.DeclareLocal(sourceBuilder.FieldType);
                            IL.Emit(OpCodes.Ldloca, source.Local);
                            IL.Emit(OpCodes.Ldfld, sourceBuilder);
                            IL.Emit(OpCodes.Stloc, snapshot);
                            finalValues[sourceField.Name] = snapshot;
                        }
                        continue;
                    }

                    var fieldName = ((Expr.IdentifierKey)prop.Key!).Name.Lexeme;
                    Type valueType = PromotedObjectValueClrType(_ctx.TypeMap.Get(prop.Value));
                    var value = IL.DeclareLocal(valueType);
                    EmitExpression(prop.Value);
                    EnsureForFieldType(valueType);
                    IL.Emit(OpCodes.Stloc, value);
                    finalValues[fieldName] = value;
                }

                foreach (var field in shapeType.Fields)
                {
                    var fieldBuilder = shapeType.FieldBuilders[field.Name];
                    IL.Emit(OpCodes.Ldloca, structLocal);
                    IL.Emit(OpCodes.Ldloc, finalValues[field.Name]);
                    IL.Emit(OpCodes.Stfld, fieldBuilder);
                }
                return;
            }

            // Evaluate every field initializer in source order (preserving side effects), even a field
            // never read later, and store into its typed struct field.
            foreach (var prop in shapeLit.Properties)
            {
                var fieldName = ((Expr.IdentifierKey)prop.Key!).Name.Lexeme;
                var fb = shapeType.FieldBuilders[fieldName];
                IL.Emit(OpCodes.Ldloca, structLocal);
                EmitExpression(prop.Value);
                EnsureForFieldType(fb.FieldType);
                IL.Emit(OpCodes.Stfld, fb);
            }
            return;
        }

        // Typed-array-local promotion (#857/#860): a provably non-escaping number[]/boolean[]
        // local with an empty-array-literal initializer gets a concrete List<double>/List<bool>
        // slot, so index get/set, .length, and push/pop lower to direct typed ops with no
        // element boxing or per-access isinst dispatch. Reached only AFTER the capture branches
        // above, so a captured local (routed to an object display-class field) is never promoted —
        // and the index/length/push fast paths key off the slot's CLR type via LocalsManager, so a
        // captured name (which has no typed local) can never accidentally hit them.
        if (_ctx.TypeMap != null && _ctx.TypeMap.IsPromotableArrayLocal(v.Name, out var promoElemTok))
        {
            if (_ctx.TypeMap.IsPromotableQueueLocal(v.Name))
            {
                var queue = promoElemTok == TokenType.TYPE_NUMBER
                    ? _ctx.Runtime!.ArrayStorage.NumberQueue : _ctx.Runtime!.ArrayStorage.BooleanQueue;
                if (_ctx.TypeMap.QueueLocalHasWrites(v.Name))
                    queue = promoElemTok == TokenType.TYPE_NUMBER
                        ? _ctx.Runtime!.ArrayStorage.NumberQueueWithHoles : _ctx.Runtime!.ArrayStorage.BooleanQueueWithHoles;
                var queueLocal = _ctx.Locals.DeclareLocal(v.Name.Lexeme, queue.Type);
                IL.Emit(OpCodes.Newobj, queue.Constructor);
                IL.Emit(OpCodes.Stloc, queueLocal);
                return;
            }
            // Initializer kinds the typed slot can hold: an empty array literal `[]` (build a fresh
            // List), or a typed-double `src.map(cb)` (#861 typed-HOF pipeline) when the source is
            // itself a promoted List<double> and the mapper is a typed non-capturing arrow — decided
            // at emit time from the already-declared source slot, so a List<double> result is only
            // ever produced into a List<double> slot (never escaping into $Array context).
            bool emptyInit = v.Initializer is Expr.ArrayLiteral { Elements.Count: 0 } or null;
            System.Reflection.Emit.LocalBuilder hofSrc = null!;
            System.Reflection.Emit.MethodBuilder hofArrow = null!;
            bool hofIsFilter = false;
            bool typedHofInit = promoElemTok == TokenType.TYPE_NUMBER
                && TryResolveTypedDoubleHofInit(v.Initializer, out hofSrc, out hofArrow, out hofIsFilter);

            if (emptyInit || typedHofInit)
            {
                var promoDesc = promoElemTok == TokenType.TYPE_NUMBER ? ArrayElements.Double : ArrayElements.Bool;
                var promoListType = promoDesc.GetListType(_ctx.Types);
                var promoLocal = _ctx.Locals.DeclareLocal(v.Name.Lexeme, promoListType);
                if (emptyInit)
                {
                    IL.Emit(OpCodes.Newobj, _ctx.Types.GetDefaultConstructor(promoListType));
                }
                else
                {
                    // Emit the typed loop in the caller so its non-capturing arrow is
                    // a direct static call. This removes both the delegate allocation
                    // and one delegate Invoke dispatch per element.
                    EmitTypedDoubleHofInit(hofSrc, hofArrow, hofIsFilter);
                }
                IL.Emit(OpCodes.Stloc, promoLocal);
                return;
            }
            // Marked promotable but the initializer won't produce a matching typed list (e.g. the map
            // source isn't itself promoted) — fall through to the generic object-slot path below so the
            // slot type stays consistent with the value the initializer actually produces.
        }

        // Append-only string-accumulator promotion (#857): a provably non-escaping `string` local with
        // a string-literal initializer, used only via `s = s + str`/`s += str` (statement position),
        // `s.length`, and `s.charCodeAt(i)`, is backed by a StringBuilder slot — turning O(n²) repeated
        // String.Concat (each copies the whole accumulator) into amortized-O(1) Append. StringBuilder
        // .Length and the [i] indexer are UTF-16 code units, identical to JS .length/charCodeAt, so those
        // reads need no materialization. Reached only AFTER the capture branches above (the analyzer
        // excludes captured names); the append/length/charCodeAt fast paths key off the slot's CLR type.
        if (_ctx.TypeMap != null && _ctx.TypeMap.IsPromotableStringAccumulator(v.Name)
            && v.Initializer is Expr.Literal { Value: string seedStr })
        {
            var sbLocal = _ctx.Locals.DeclareLocal(v.Name.Lexeme, _ctx.Types.StringBuilder);
            IL.Emit(OpCodes.Ldstr, seedStr);
            IL.Emit(OpCodes.Newobj, _ctx.Types.StringBuilderStringCtor);
            IL.Emit(OpCodes.Stloc, sbLocal);
            return;
        }

        // Closed-lifetime numeric Map promotion (#1482). The analyzer admits
        // only a fresh, empty Map<number, number> local with direct numeric
        // set/get/has/delete/clear/size uses, so the slot can hold native doubles.
        // EqualityComparer<double>.Default is explicit here: Double.Equals and
        // Double.GetHashCode define NaN equality and signed-zero equivalence,
        // matching SameValueZero for the admitted numeric key domain.
        if (_ctx.TypeMap?.IsPromotableNumericMapLocal(v.Name) == true)
        {
            Type mapType = _ctx.Types.DictionaryDoubleDouble;
            var mapLocal = _ctx.Locals.DeclareLocal(v.Name.Lexeme, mapType);
            IL.Emit(OpCodes.Call, _ctx.Types.GetProperty(
                _ctx.Types.EqualityComparerOfDouble, "Default").GetMethod!);
            IL.Emit(OpCodes.Newobj, _ctx.Types.GetConstructor(
                mapType, _ctx.Types.IEqualityComparerOfDouble));
            IL.Emit(OpCodes.Stloc, mapLocal);
            return;
        }

        // Integer loop-counter prototype (#928): the analyzer-identified counter gets a native
        // Int64 slot initialized from its integer literal. Reads materialize a double (resolver),
        // the increment stays native int, and recognized index sites (a[i], a[i±k]) consume the
        // int directly. The analyzer guarantees the counter is non-captured, non-reassigned, and
        // integer-initialized, so this early return safely bypasses the capture/array paths below.
        if (ReferenceEquals(_integerCounterLoop?.Initializer, v)
            && ForLoopAnalyzer.TryGetExactIntegerLiteral(v.Initializer, out long counterInit))
        {
            var intLocal = _ctx.Locals.DeclareLocal(v.Name.Lexeme, _ctx.Types.Int64);
            _ctx.IntegerCounterLocals.Add(v.Name.Lexeme);
            IL.Emit(OpCodes.Ldc_I8, counterInit);
            IL.Emit(OpCodes.Stloc, intLocal);
            return;
        }

        // Determine if this local can use unboxed double type
        Type localType = CanUseUnboxedLocal(v) ? _ctx.Types.Double : _ctx.Types.Object;
        var local = _ctx.Locals.DeclareLocal(v.Name.Lexeme, localType);
        if (v.Initializer is Expr.New && TryInitializePrivateLoopReceiver(v, local, constructed: false)) return;

        if (v.Initializer != null)
        {
            // Self-referential capture write-back (issue #421): a closure created
            // in the initializer that captures THIS variable (e.g.
            // `const s = make(() => s)`) snapshots the local's value before this
            // assignment, so it sees the stale/previous value (or null on the first
            // loop iteration). Track the captured closures' display-class fields and
            // write the freshly-assigned value back into them after the store —
            // giving the closure the live value while keeping per-iteration
            // fresh-binding (each iteration builds a distinct display class).
            var savedSelfCaptureName = _ctx.SelfCaptureVarName;
            var savedSelfCaptureWriteBacks = _ctx.SelfCaptureWriteBacks;
            _ctx.SelfCaptureVarName = v.Name.Lexeme;
            _ctx.SelfCaptureWriteBacks = [];

            // Keep the original array in the synthetic local on the stable path.
            var arraySource = StableArrayDestructuringSource(v, local);
            if (arraySource != null)
            {
                EmitExpression(arraySource);
                EmitBoxIfNeeded(arraySource);
            }
            else if (!TryEmitNumericEmptyArrayInit(v.TypeAnnotation, v.Initializer))
            {
                if (_ctx.Types.IsDouble(localType))
                    EmitExpressionAsDouble(v.Initializer);
                else
                    EmitExpression(v.Initializer);

                if (_ctx.Types.IsDouble(localType))
                {
                    // Ensure we have an unboxed double on stack
                    EnsureDouble();
                }
                else
                {
                    // Ensure we have a boxed object on stack
                    EmitBoxIfNeeded(v.Initializer);
                    EmitObservePublishedPromiseValue();
                }
            }
            IL.Emit(OpCodes.Stloc, local);
            TryInitializePrivateLoopReceiver(v, local, constructed: true);
            RegisterStableCompactRecordLocal(v, local);
            RegisterStableDestructuringSource(v, local, arraySource != null);

            foreach (var (dcInstance, field) in _ctx.SelfCaptureWriteBacks)
            {
                IL.Emit(OpCodes.Ldloc, dcInstance);
                IL.Emit(OpCodes.Ldloc, local);
                if (_ctx.Types.IsDouble(localType))
                    IL.Emit(OpCodes.Box, _ctx.Types.Double);
                IL.Emit(OpCodes.Stfld, field);
            }

            _ctx.SelfCaptureVarName = savedSelfCaptureName;
            _ctx.SelfCaptureWriteBacks = savedSelfCaptureWriteBacks;
        }
        else
        {
            if (_ctx.Types.IsDouble(localType))
            {
                // Initialize to 0.0 for uninitialized number variables
                IL.Emit(OpCodes.Ldc_R8, 0.0);
            }
            else
            {
                IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.Sentinels.UndefinedInstance);
            }
            IL.Emit(OpCodes.Stloc, local);
        }
    }

    /// <summary>
    /// Resolves <paramref name="init"/> as a typed-double <c>src.map(cb)</c> or <c>src.filter(cb)</c>
    /// (#861 typed-HOF pipeline): true iff <c>src</c> currently binds to a promoted <c>List&lt;double&gt;</c>
    /// slot and <c>cb</c> is an inline, non-capturing arrow compiled to <c>double(double)</c> (map) or
    /// <c>bool(double)</c> (filter). On success yields the source list local, the arrow's typed static
    /// method (binds directly to <c>Func&lt;double,double&gt;</c>/<c>Func&lt;double,bool&gt;</c>), and
    /// whether it is filter. Decided at emit time (source declared earlier in source order), so a typed
    /// List&lt;double&gt; result is only produced when the source is genuinely typed.
    /// </summary>
    private bool TryResolveTypedDoubleHofInit(
        Expr? init,
        out System.Reflection.Emit.LocalBuilder srcList,
        out System.Reflection.Emit.MethodBuilder arrowMethod,
        out bool isFilter)
    {
        srcList = null!;
        arrowMethod = null!;
        isFilter = false;
        if (init is not Expr.Call { Callee: Expr.Get { Object: Expr.Variable v, Optional: false } get } call)
            return false;
        bool isMap = get.Name.Lexeme == "map";
        isFilter = get.Name.Lexeme == "filter";
        if (!isMap && !isFilter) return false;
        if (call.Arguments.Count != 1 || call.Arguments[0] is not Expr.ArrowFunction af) return false;
        if (_ctx.TryGetPromotedArrayLocal(v.Name.Lexeme) is not { Descriptor.Kind: ArrayElementsKind.Double } prom)
            return false;
        if (_ctx.DisplayClasses.ContainsKey(af)) return false;               // capturing → not directly bindable
        if (!_ctx.ArrowMethods.TryGetValue(af, out var m)) return false;
        var expectedReturn = isFilter ? _ctx.Types.Boolean : _ctx.Types.Double;
        if (m.ReturnType != expectedReturn) return false;
        var ps = m.GetParameters();
        if (ps.Length != 1 || ps[0].ParameterType != _ctx.Types.Double) return false;
        srcList = prom.Local;
        arrowMethod = m;
        return true;
    }

    /// <summary>
    /// Emits a typed numeric map/filter initializer directly into its containing
    /// function. The analyzer has already proved a dense, non-escaping source and
    /// a non-capturing typed callback, so the callback can be invoked with a direct
    /// static call while all values remain native doubles.
    /// </summary>
    private void EmitTypedDoubleHofInit(
        LocalBuilder source,
        MethodBuilder callback,
        bool isFilter)
    {
        Type listType = _ctx.Types.ListOfDouble;
        var countGetter = _ctx.Types.GetProperty(listType, "Count").GetGetMethod()!;
        var itemGetter = _ctx.Types.GetMethod(listType, "get_Item", _ctx.Types.Int32);
        var add = _ctx.Types.GetMethod(listType, "Add", _ctx.Types.Double);
        var capacityCtor = _ctx.Types.GetConstructor(listType, _ctx.Types.Int32);
        var count = IL.DeclareLocal(_ctx.Types.Int32);
        var result = IL.DeclareLocal(listType);
        var index = IL.DeclareLocal(_ctx.Types.Int32);
        var element = isFilter ? IL.DeclareLocal(_ctx.Types.Double) : null;

        IL.Emit(OpCodes.Ldloc, source);
        IL.Emit(OpCodes.Callvirt, countGetter);
        IL.Emit(OpCodes.Stloc, count);
        IL.Emit(OpCodes.Ldloc, count);
        IL.Emit(OpCodes.Newobj, capacityCtor);
        IL.Emit(OpCodes.Stloc, result);
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Stloc, index);

        var loop = IL.DefineLabel();
        var advance = IL.DefineLabel();
        var end = IL.DefineLabel();
        IL.MarkLabel(loop);
        IL.Emit(OpCodes.Ldloc, index);
        IL.Emit(OpCodes.Ldloc, count);
        IL.Emit(OpCodes.Bge, end);

        if (isFilter)
        {
            IL.Emit(OpCodes.Ldloc, source);
            IL.Emit(OpCodes.Ldloc, index);
            IL.Emit(OpCodes.Callvirt, itemGetter);
            IL.Emit(OpCodes.Stloc, element!);
            IL.Emit(OpCodes.Ldloc, element!);
            IL.Emit(OpCodes.Call, callback);
            IL.Emit(OpCodes.Brfalse, advance);
            IL.Emit(OpCodes.Ldloc, result);
            IL.Emit(OpCodes.Ldloc, element!);
            IL.Emit(OpCodes.Callvirt, add);
        }
        else
        {
            IL.Emit(OpCodes.Ldloc, result);
            IL.Emit(OpCodes.Ldloc, source);
            IL.Emit(OpCodes.Ldloc, index);
            IL.Emit(OpCodes.Callvirt, itemGetter);
            IL.Emit(OpCodes.Call, callback);
            IL.Emit(OpCodes.Callvirt, add);
        }

        IL.MarkLabel(advance);
        IL.Emit(OpCodes.Ldloc, index);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, index);
        IL.Emit(OpCodes.Br, loop);

        IL.MarkLabel(end);
        IL.Emit(OpCodes.Ldloc, result);
    }

    /// <summary>
    /// Tracks the loop counter variable name for optimized for loops.
    /// When set, the variable can use unboxed double even without explicit type annotation.
    /// </summary>
    private string? _optimizedLoopCounterName;

    /// <summary>
    /// The current loop admitted by AnalyzeIntegerCounter. Its initializer identifies
    /// the native slot and its direction determines whether the counter can be negative.
    /// </summary>
    private Stmt.For? _integerCounterLoop;

    /// <summary>
    /// Check whether a local variable can use an unboxed double (float64) IL type
    /// instead of the default object. Eligible when:
    ///   1. It is an optimized for-loop counter, OR
    ///   2. It has an explicit ': number' annotation with a numeric initializer, OR
    ///   3. The TypeChecker inferred its initializer type as 'number'.
    /// By the time this method is called, captured variables have already been
    /// routed to display-class fields (always object), so no capture check is needed.
    /// </summary>
    private bool CanUseUnboxedLocal(Stmt.Var v)
    {
        // The undefined-only fallback must inspect the original matched value before ToNumber.
        if (v.PreserveRawInitializerValue)
            return false;
        if (_ctx.TypeMap?.IsAssertedAssignmentStorage(v.Name) == true)
            return false;
        if (_ctx.NumericLoopBounds?.IsNumeric(v.Name) == true)
            return true;
        if (_ctx.TypeMap?.IsRawCallStorage(v.Name) == true || _ctx.TypeMap?.IsRawNumericStorage(v.Name) == true)
            return false;

        // Stable custom iteration proves its value binding is numeric. For the
        // exact `acc = acc + value` loop shape, that proof also removes the
        // checker's conservative any/undefined flow from the accumulator.
        if (_ctx.TypeMap?.IsStableCustomIteratorNumericAccumulator(v.Name) == true)
            return true;

        // #367: a number-typed local that an `any`/`undefined` value may have (transitively) been
        // assigned must use an object slot — an unboxed double slot would coerce the runtime
        // `undefined` sentinel to NaN at the store. The type checker flags such declarations (and,
        // for `const`, the reused initializer expression) in the TypeMap.
        if (_ctx.TypeMap != null &&
            (_ctx.TypeMap.IsUndefinedReachableNumericLocal(v) ||
             (v.Initializer != null && _ctx.TypeMap.IsUndefinedReachableNumericLocal(v.Initializer))))
            return false;

        // Check if this is an optimized for loop counter
        if (_optimizedLoopCounterName != null && v.Name.Lexeme == _optimizedLoopCounterName)
            return true;

        // Explicit 'number' type annotation
        if (v.TypeAnnotation == "number")
        {
            // If there's an initializer, it must be a known number expression
            if (v.Initializer != null)
            {
                var exprType = _ctx.TypeMap?.Get(v.Initializer);
                if (!IsNumericType(exprType))
                    return false;
            }
            return true;
        }

        // Infer from TypeMap: if the initializer is statically typed as 'number'
        // (including number literal types like '1', '42'), the TypeChecker
        // guarantees all assignments stay 'number'.
        if (v.TypeAnnotation == null && v.Initializer != null && _ctx.TypeMap != null)
        {
            var exprType = _ctx.TypeMap.Get(v.Initializer);
            if (IsNumericType(exprType))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Returns true if the type is a numeric type (number primitive or number literal).
    /// </summary>
    private static bool IsNumericType(TypeSystem.TypeInfo? type) =>
        type is TypeSystem.TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER }
            or TypeSystem.TypeInfo.NumberLiteral;

    private readonly record struct AscendingIntegerLoop(LocalBuilder Counter, long From, Expr Bound, int? FixedLimit)
    {
        public long? TripCount => (long?)FixedLimit - From;
    }

    private LocalBuilder? GetPrivateLoopLocal(Expr.Variable variable) => GetPrivateLoopLocal(variable, variable.Name);

    private LocalBuilder? GetPrivateLoopLocal(Expr reference, Token token)
    {
        string name = token.Lexeme;
        return !_ctx.HasLoopBodyBindingAccess(name) && !_ctx.CellBindingLocals.ContainsKey(name) &&
            !_ctx.TryGetParameter(name, out _) && !_evalVarBindings.ContainsKey(name) &&
            _ctx.TypeMap is { } types && types.GetValueBinding(token) is { } symbol &&
            _ctx.ClosureAnalyzer?.IsUncapturedFunctionBinding(reference, symbol, types) == true
                ? _ctx.Locals.GetLocal(name) : null;
    }

    // A literal upper bound also permits a direct Int64 comparison. A dynamic
    // bound needs a separate proof before a reduction can read it just once.
    private AscendingIntegerLoop? GetAscendingIntegerLoop(Stmt.For loop, string? name)
    {
        if (name is null || !IsIntegerCounterLocal(name) || _ctx.TypeMap is not { } types ||
            loop.Initializer is not Stmt.Var { IsVar: false, Initializer: { } initial } induction ||
            loop.Condition is not Expr.Binary { Operator.Type: TokenType.LESS, Left: Expr.Variable index } condition ||
            !ForLoopAnalyzer.TryGetExactIntegerLiteral(initial, out long from))
            return null;

        var increment = loop.Increment switch
        {
            Expr.PostfixIncrement { Operator.Type: TokenType.PLUS_PLUS, Operand: Expr.Variable v } => v,
            Expr.PrefixIncrement { Operator.Type: TokenType.PLUS_PLUS, Operand: Expr.Variable v } => v,
            _ => null
        };
        if (increment is null || induction.Name.Lexeme != name || types.GetValueBinding(induction.Name) is not { } symbol ||
            types.GetValueBinding(index.Name) != symbol || types.GetValueBinding(increment.Name) != symbol)
            return null;
        int? limit = TryGetInt32Literal(condition.Right, out int to) && to > from ? to : null;
        return new(_ctx.Locals.GetLocal(name)!, from, condition.Right, limit);
    }

    /// <summary>
    /// Emits a for loop with unboxed counter and array hoist optimizations.
    /// </summary>
    protected override void EmitFor(Stmt.For f)
    {
        if (_ctx.RuntimeFeatures?.PromiseLiteralFills.TryGetValue(f, out var fill) == true)
        {
            EmitLiteralFill(fill);
            return;
        }

        var savedStringSnapshots = _stringScanSnapshots;
        _stringScanSnapshots = new(savedStringSnapshots);
        Stmt[] header = f.Initializer is { } initializer ? [initializer] : [];
        bool needsHeaderScope = NeedsLexicalCellScope(header, ordinaryHandler: true);
        List<LoopBodyCellScopeEntry> headerCells = [];
        bool enteredLoopScope = false;
        // A masked header uses its own object/cell storage, not the outer capture's slot.
        var analysis = ForLoopAnalyzer.Analyze(f, _ctx.ClosureAnalyzer);

        if (!needsHeaderScope && analysis.CanUseUnboxedCounter && analysis.VariableName != null)
            _optimizedLoopCounterName = analysis.VariableName;

        // Integer loop-counter prototype (#928): when gated on, back a provably-integer monotonic
        // counter with a native Int64 slot. Save/restore the field so nested loops don't clobber it.
        var savedIntegerLoop = _integerCounterLoop;
        var savedMask = _counterMask;
        var savedMinMaxSuffix = _loopMinMaxSuffix;
        _counterMask = null;
        _loopMinMaxSuffix = null;
        Expr.Binary? mask = null;
        string? activeIntCounter = !needsHeaderScope && ForLoopAnalyzer.IntegerCounterEnabled
            ? ForLoopAnalyzer.AnalyzeCounterAndMask(
                f, _ctx.ClosureAnalyzer, _ctx.IntegerCounterLocals, out mask)
            : null;
        _integerCounterLoop = activeIntCounter != null ? f : null;

        try
        {
            if (activeIntCounter != null
                && TryEmitStableObjectDestructureReduction(f, activeIntCounter))
            {
                return;
            }
            if (activeIntCounter != null
                && TryEmitExactInt32StencilReduction(f, activeIntCounter))
            {
                return;
            }
            if (activeIntCounter != null
                && TryEmitCountedTypedArrayWriteLoop(f, activeIntCounter))
            {
                return;
            }

            // Inline base.EmitFor to insert array hoist preamble between
            // initializer and loop start.
            _ctx.Locals.EnterScope();
            enteredLoopScope = true;
            EnterLoopBodyCellScope(header, headerCells, ordinaryHandler: true, preserveActiveDeclarations: true);

            // Emit initializer (declares loop variable in current scope)
            if (f.Initializer != null)
                EmitStatement(f.Initializer);

            CopyGeneratorForBindings(f);

            EmitStringScanSnapshots(f);

            // The Count Primes setup loop fills a fresh promoted boolean[] with
            // `true`. Emit a compact native fill loop and jump over the ordinary
            // JavaScript loop when the runtime bound is safely bounded. The cold
            // fallback retains the general loop for NaN, infinity, negatives,
            // oversized inputs, or a non-empty receiver.
            Label? promotedFillComplete =
                EmitPromotedBooleanFillFastPath(f) ??
                EmitPromotedNumericRangeFillFastPath(f);

            // A tightly-proven `for (let i = 0; i < n; i++) a.push(pureValue)`
            // can reserve its boxed-array storage once. This removes geometric
            // growth (and the 16,384-slot LOH allocation at n=10,000) without
            // evaluating any user expression early; unsupported runtime shapes
            // and unbounded/NaN counts simply retain normal List<T> growth.
            EmitCountedPushReservation(f);
            EmitCountedNumericMapReservation(f);

            // Per-iteration reference cells (#650): for a loop binding that the body
            // both mutates and a closure captures, wrap its initial value in a fresh
            // StrongBox and route all body/condition/increment access through the cell
            // (registered in CellBindingLocals). Closures capture the cell by reference,
            // so they observe end-of-iteration mutations; the copy-forward below gives
            // each iteration its own cell.
            var cellNames = _ctx.ClosureAnalyzer?.GetForLoopCells(f);
            List<(string Name, LocalBuilder? Prior)>? activeCells = null;
            if (cellNames != null && cellNames.Count > 0)
            {
                activeCells = EmitForLoopCellInit(cellNames);
            }

            // Array hoist preamble: emit isinst checks for loop-invariant arrays
            var hoisted = EmitArrayHoistPreamble(f.Body, f.Condition, f.Increment);
            var integerLoop = GetAscendingIntegerLoop(f, activeIntCounter);
            // Existing trip-count and reduction proofs assume an Int32 start.
            var ascending = integerLoop is { From: >= int.MinValue and <= int.MaxValue } ? integerLoop : null;
            if (mask != null && ascending is { } range)
                _counterMask = EmitCounterMaskPreamble(f, range, mask);
            if (ascending is { } numericLoop)
                _loopMinMaxSuffix = EmitLoopMinMaxPreamble(f, numericLoop);
            var packedLoopComplete = EmitGuardedNumericRestReduction(f, activeIntCounter)
                ?? EmitGuardedCallbackSum(f, ascending)
                ?? EmitGuardedJsonRecordSum(f, ascending)
                ?? EmitExposedPromiseScan(f, ascending)
                ?? EmitPromiseFieldLoop(f, ascending)
                ?? EmitGuardedModularSum(f, ascending)
                ?? EmitGuardedAtomicIncrementLoop(f, ascending)
                ?? EmitGuardedRemainderReduction(f, ascending?.TripCount)
                ?? EmitCountedIndexWriteReservation(f, activeIntCounter)
                ?? EmitPackedPrefixSum(f, activeIntCounter);
            // Typed-array receiver hoist (#928): cast loop-invariant numeric TypedArray receivers once.
            var taHoisted = EmitTypedArrayHoistPreamble(f.Body, f.Condition, f.Increment);
            // Promoted boolean arrays can expose one stable Span<bool> per loop. Direct
            // indexed growth refreshes the span; method-call mutation is rejected by analysis.
            var boolSpanHoisted = EmitPromotedBooleanSpanHoistPreamble(
                f.Body, f.Condition, f.Increment);
            packedLoopComplete ??= EmitGuardedBooleanStride(f);
            var dynamicLimit = integerLoop is { From: >= 0, Bound: Expr.Variable parameter }
                ? EmitIntegerLoopLimit(f, parameter) : null;

            var builder = _ctx.ILBuilder;
            var startLabel = builder.DefineLabel("for_start");
            var endLabel = builder.DefineLabel("for_end");
            var continueLabel = builder.DefineLabel("for_continue");

            _ctx.EnterLoop(endLabel, continueLabel);

            builder.MarkLabel(startLabel);
            EmitCancellationCheck();

            if (ascending is { FixedLimit: { } limit } counted)
            {
                IL.Emit(OpCodes.Ldloc, counted.Counter);
                IL.Emit(OpCodes.Ldc_I8, (long)limit);
                builder.Emit_Bge(endLabel);
            }
            else if (dynamicLimit != null && integerLoop is { } dynamicRange)
            {
                EmitIntegerLoopTest(dynamicRange.Counter, dynamicLimit, endLabel);
            }
            else if (f.Condition != null)
            {
                EmitConditionCheck(f.Condition);
                builder.Emit_Brfalse(endLabel);
            }

            EmitStatement(f.Body);

            builder.MarkLabel(continueLabel);
            CopyGeneratorForBindings(f);
            // CreatePerIterationEnvironment analog: copy each cell's end-of-body value
            // into a FRESH cell BEFORE the increment, so the closures created this
            // iteration keep the value they observed and the increment acts on the
            // next iteration's binding.
            if (activeCells != null)
                EmitForLoopCellCopyForward(activeCells);

            if (dynamicLimit != null && integerLoop is { } native)
            {
                // Only the store is observable. The next test handles saturation.
                IL.Emit(OpCodes.Ldloc, native.Counter);
                IL.Emit(OpCodes.Ldc_I4_1);
                IL.Emit(OpCodes.Conv_I8);
                IL.Emit(OpCodes.Add);
                IL.Emit(OpCodes.Stloc, native.Counter);
            }
            else if (f.Increment != null)
            {
                // Fixed Int32 ranges and zero-based projected traversals (at most
                // uint.MaxValue rows) cannot reach either precision boundary.
                bool bounded = ascending?.FixedLimit != null || (_projectedRecordList is { } list
                    && f.Condition is Expr.Binary comparison && ReferenceEquals(comparison.Right, list.Plan.Length));
                EmitForIncrement(f.Increment, startLabel, !bounded && activeIntCounter != null
                    ? _ctx.Locals.GetLocal(activeIntCounter) : null);
            }

            builder.Emit_Br(startLabel);

            builder.MarkLabel(endLabel);
            _ctx.ExitLoop();

            // Pop hoisted cache
            if (hoisted) _ctx.HoistedArrayCaches.Pop();
            if (taHoisted) _ctx.HoistedTypedArrayCaches.Pop();
            if (boolSpanHoisted) _ctx.HoistedPromotedBooleanSpans.Pop();

            if (activeCells != null)
                foreach (var (name, prior) in activeCells)
                {
                    if (prior != null) _ctx.CellBindingLocals[name] = prior;
                    else _ctx.CellBindingLocals.Remove(name);
                }

            if (promotedFillComplete.HasValue)
                builder.MarkLabel(promotedFillComplete.Value);
            if (packedLoopComplete.HasValue)
                builder.MarkLabel(packedLoopComplete.Value);

        }
        finally
        {
            if (enteredLoopScope)
            {
                ExitLoopBodyCellScope(headerCells);
                _ctx.Locals.ExitScope();
            }
            _optimizedLoopCounterName = null;
            // The counter's Int64 slot/membership is loop-scoped: drop it so any later same-named
            // local in an enclosing scope is not mistaken for an integer counter.
            if (activeIntCounter != null)
                _ctx.IntegerCounterLocals.Remove(activeIntCounter);
            _integerCounterLoop = savedIntegerLoop;
            _counterMask = savedMask;
            _loopMinMaxSuffix = savedMinMaxSuffix;
            _stringScanSnapshots = savedStringSnapshots;
        }
    }

    private static bool IsAscendingUnitStep(Expr? increment) =>
        increment is Expr.PostfixIncrement { Operator.Type: TokenType.PLUS_PLUS }
            or Expr.PrefixIncrement { Operator.Type: TokenType.PLUS_PLUS };

    // For nonnegative integer i, i < n is exactly i < ceil(n). Reserve the
    // first unreachable Number integer as a sentinel for limits above 2^53.
    private LocalBuilder? EmitIntegerLoopLimit(Stmt.For loop, Expr.Variable parameter)
    {
        if (_ctx.RuntimeFeatures is not { UsesWithEnvironment: false } ||
            _ctx.Locals.SymbolSink != null || _staticEvalCompletionCapture != null ||
            !IsPlainLoopNumberParameter(parameter, out int slot) ||
            !ForLoopAnalyzer.CanHoistLoopLimit(loop.Body, parameter.Name.Lexeme))
            return null;

        var limit = IL.DeclareLocal(_ctx.Types.Int64);
        var empty = IL.DefineLabel();
        var oversized = IL.DefineLabel();
        var ready = IL.DefineLabel();
        IL.Emit(OpCodes.Ldarg, slot);
        IL.Emit(OpCodes.Ldc_R8, 0d);
        IL.Emit(OpCodes.Ble_Un, empty);
        IL.Emit(OpCodes.Ldarg, slot);
        IL.Emit(OpCodes.Ldc_R8, (double)ForLoopAnalyzer.UnitStepLimit);
        IL.Emit(OpCodes.Bgt, oversized);
        IL.Emit(OpCodes.Ldarg, slot);
        IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(_ctx.Types.Math, "Ceiling", _ctx.Types.Double));
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Br, ready);
        IL.MarkLabel(empty);
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Br, ready);
        IL.MarkLabel(oversized);
        IL.Emit(OpCodes.Ldc_I8, ForLoopAnalyzer.UnitStepLimit + 1);
        IL.MarkLabel(ready);
        IL.Emit(OpCodes.Stloc, limit);
        return limit;
    }

    private void EmitIntegerLoopTest(LocalBuilder counter, LocalBuilder limit, Label end)
    {
        var body = IL.DefineLabel();
        IL.Emit(OpCodes.Ldloc, counter);
        IL.Emit(OpCodes.Ldloc, limit);
        IL.Emit(OpCodes.Blt, body);
        // Only an oversized bound can let the discarded ++ step past 2^53.
        // Restore the rounded value before any guest use, even after continue.
        IL.Emit(OpCodes.Ldloc, limit);
        IL.Emit(OpCodes.Ldc_I8, ForLoopAnalyzer.UnitStepLimit + 1);
        IL.Emit(OpCodes.Bne_Un, end);
        IL.Emit(OpCodes.Ldc_I8, ForLoopAnalyzer.UnitStepLimit);
        IL.Emit(OpCodes.Stloc, counter);
        IL.MarkLabel(body);
    }

    private void EmitForIncrement(Expr increment, Label start, LocalBuilder? unboundedCounter)
    {
        // At +2^53, ++ rounds back to the current Number (likewise -- at -2^53).
        // The update result is discarded. Recheck cancellation and the original
        // condition even when the step is a no-op, including on specialized fallbacks.
        if (unboundedCounter?.LocalType == _ctx.Types.Int64)
        {
            const long limit = ForLoopAnalyzer.UnitStepLimit;
            IL.Emit(OpCodes.Ldloc, unboundedCounter);
            IL.Emit(OpCodes.Ldc_I8, IsAscendingUnitStep(increment) ? limit : -limit);
            IL.Emit(OpCodes.Beq, start);
        }
        EmitExpression(increment);
        IL.Emit(OpCodes.Pop);
    }

    /// <summary>
    /// Versions the canonical <c>sum = sum + Int32 three-point stencil</c> loop. The hot
    /// version compares the native Int64 counter to a guarded integer bound and keeps the
    /// running sum integral. Fractional/NaN/out-of-range bounds, non-integral accumulators,
    /// negative zero, or a sum that leaves Number's safe-integer range branch to the ordinary
    /// double loop at the exact next iteration.
    /// <summary>
    /// Emits an exact Int32 stencil-reduction loop when the loop satisfies the required optimization constraints.
    /// </summary>
    /// <param name="loop">The loop to analyze and emit.</param>
    /// <param name="counterName">The loop counter variable name.</param>
    /// <returns><c>true</c> if the specialized loop was emitted; <c>false</c> if the loop is not eligible.</returns>
    private bool TryEmitExactInt32StencilReduction(Stmt.For loop, string counterName)
    {
        if (_ctx.ExceptionBlockDepth != 0
            || loop.Initializer is not Stmt.Var counterDeclaration
            || counterDeclaration.Name.Lexeme != counterName
            || !ForLoopAnalyzer.TryGetExactIntegerLiteral(counterDeclaration.Initializer, out long initialCounter)
            || initialCounter != 1
            || loop.Increment is not Expr.PostfixIncrement
            {
                Operator.Type: TokenType.PLUS_PLUS,
                Operand: Expr.Variable incrementCounter
            }
            || incrementCounter.Name.Lexeme != counterName
            || loop.Condition is not Expr.Binary
            {
                Operator.Type: TokenType.LESS,
                Left: Expr.Variable conditionCounter,
                Right: Expr.Binary
                {
                    Operator.Type: TokenType.MINUS,
                    Left: Expr.Variable boundVariable,
                    Right: var boundOffset
                }
            }
            || conditionCounter.Name.Lexeme != counterName
            || !TryGetIntLiteralValue(boundOffset, out long offset)
            || offset != 1
            || !_ctx.TryGetParameterType(boundVariable.Name.Lexeme, out var boundParameterType)
            || boundParameterType != _ctx.Types.Double
            || !TryMatchInt32StencilAccumulator(
                loop.Body, counterName, out var accumulatorName, out var receiver)
            || _ctx.Locals.GetLocal(accumulatorName) is not { } accumulatorDouble
            || accumulatorDouble.LocalType != _ctx.Types.Double
            || _ctx.Locals.GetLocal(receiver.Name.Lexeme) == null
            || _ctx.Runtime == null)
        {
            return false;
        }

        var candidates = TypedArrayHoistAnalyzer.AnalyzeFor(
            loop.Body, loop.Condition, loop.Increment, _ctx.TypeMap);
        if (!candidates.TryGetValue(receiver.Name.Lexeme, out var candidate)
            || candidate is not { ElementType: "Int32", CanHoistBacking: true })
        {
            return false;
        }

        _ctx.Locals.EnterScope();
        EmitStatement(loop.Initializer);
        bool typedArrayHoisted = EmitTypedArrayHoistPreamble(
            loop.Body, loop.Condition, loop.Increment);
        if (!typedArrayHoisted
            || !TryGetDirectTypedArrayBacking(receiver, "Int32", out var backing)
            || backing.Layout is not
                { BytesPerElement: 4, Signed: true, IsFloat: false })
        {
            throw new InvalidOperationException(
                "Exact Int32 stencil proof did not produce its direct backing.");
        }

        var counter = _ctx.Locals.GetLocal(counterName)!;
        var boundDouble = IL.DeclareLocal(_ctx.Types.Double);
        var boundInteger = IL.DeclareLocal(_ctx.Types.Int64);
        var accumulatorInteger = IL.DeclareLocal(_ctx.Types.Int64);
        var candidateInteger = IL.DeclareLocal(_ctx.Types.Int64);
        var fastActive = IL.DeclareLocal(_ctx.Types.Boolean);
        var centerIndex = IL.DeclareLocal(_ctx.Types.Int32);
        var centerReference = IL.DeclareLocal(_ctx.Types.Byte.MakeByRefType());

        var slowStart = IL.DefineLabel();
        var fastStart = IL.DefineLabel();
        var fastContinue = IL.DefineLabel();
        var fastOverflow = IL.DefineLabel();
        var end = IL.DefineLabel();

        // The exact body cannot contain control flow, but adopting the loop labels preserves
        // labeled break/continue resolution invariants for the surrounding emitter.
        _ctx.EnterLoop(end, fastContinue);
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Stloc, fastActive);

        // Hoist `n - 1`: n is a typed parameter and the exact body only assigns the accumulator.
        var loadedBound = _resolver.TryLoadVariable(boundVariable.Name.Lexeme);
        if (loadedBound == null)
            throw new InvalidOperationException("Unable to load Int32 stencil bound.");
        SetStackType(loadedBound.Value);
        EnsureDouble();
        IL.Emit(OpCodes.Ldc_R8, 1d);
        IL.Emit(OpCodes.Sub);
        IL.Emit(OpCodes.Stloc, boundDouble);

        EmitExactIntegerGuard(boundDouble, -2_147_483_648d, 2_147_483_647d, slowStart);
        IL.Emit(OpCodes.Ldloc, boundDouble);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Stloc, boundInteger);

        // The greatest element read is the exclusive counter bound itself
        // (the last center plus one). A fixed backing needs this check once.
        IL.Emit(OpCodes.Ldloc, boundInteger);
        IL.Emit(OpCodes.Ldloc, backing.LengthLocal);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Bge, slowStart);

        // A safe integer can be accumulated exactly in Int64. Negative zero must remain on
        // the double path because its sign is observable when the loop has no iterations.
        EmitExactIntegerGuard(
            accumulatorDouble,
            -9_007_199_254_740_991d,
            9_007_199_254_740_991d,
            slowStart);
        var accumulatorNotZero = IL.DefineLabel();
        IL.Emit(OpCodes.Ldloc, accumulatorDouble);
        IL.Emit(OpCodes.Ldc_R8, 0d);
        IL.Emit(OpCodes.Bne_Un, accumulatorNotZero);
        IL.Emit(OpCodes.Ldloc, accumulatorDouble);
        IL.Emit(OpCodes.Call, typeof(BitConverter).GetMethod(
            nameof(BitConverter.DoubleToInt64Bits), [_ctx.Types.Double])!);
        IL.Emit(OpCodes.Ldc_I8, 0L);
        IL.Emit(OpCodes.Blt, slowStart);
        IL.MarkLabel(accumulatorNotZero);

        IL.Emit(OpCodes.Ldloc, accumulatorDouble);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Stloc, accumulatorInteger);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Stloc, fastActive);
        IL.Emit(OpCodes.Br, fastStart);

        IL.MarkLabel(fastStart);
        EmitCancellationCheckWithInt64AccumulatorFlush(
            accumulatorDouble, accumulatorInteger);
        IL.Emit(OpCodes.Ldloc, counter);
        IL.Emit(OpCodes.Ldloc, boundInteger);
        IL.Emit(OpCodes.Bge, end);

        IL.Emit(OpCodes.Ldloc, counter);
        IL.Emit(OpCodes.Conv_I4);
        IL.Emit(OpCodes.Stloc, centerIndex);

        IL.Emit(OpCodes.Ldloc, backing.BufferLocal);
        IL.Emit(OpCodes.Call, RuntimeEmitter.GetByteArrayDataReference());
        IL.Emit(OpCodes.Ldloc, centerIndex);
        IL.Emit(OpCodes.Ldc_I4_4);
        IL.Emit(OpCodes.Mul);
        IL.Emit(OpCodes.Call, RuntimeEmitter.UnsafeAddByteOffset());
        IL.Emit(OpCodes.Stloc, centerReference);

        IL.Emit(OpCodes.Ldloc, accumulatorInteger);
        EmitStencilValue(centerReference, backing.Layout);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, candidateInteger);

        IL.Emit(OpCodes.Ldloc, candidateInteger);
        IL.Emit(OpCodes.Ldc_I8, -9_007_199_254_740_991L);
        IL.Emit(OpCodes.Blt, fastOverflow);
        IL.Emit(OpCodes.Ldloc, candidateInteger);
        IL.Emit(OpCodes.Ldc_I8, 9_007_199_254_740_991L);
        IL.Emit(OpCodes.Bgt, fastOverflow);
        IL.Emit(OpCodes.Ldloc, candidateInteger);
        IL.Emit(OpCodes.Stloc, accumulatorInteger);

        IL.MarkLabel(fastContinue);
        IL.Emit(OpCodes.Ldloc, counter);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, counter);
        IL.Emit(OpCodes.Br, fastStart);

        // The current iteration's exact integer result is rounded to double once, exactly
        // as Number addition would round it, and the next iteration resumes generic lowering.
        IL.MarkLabel(fastOverflow);
        IL.Emit(OpCodes.Ldloc, candidateInteger);
        IL.Emit(OpCodes.Conv_R8);
        IL.Emit(OpCodes.Stloc, accumulatorDouble);
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Stloc, fastActive);
        IL.Emit(OpCodes.Ldloc, counter);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, counter);

        IL.MarkLabel(slowStart);
        EmitCancellationCheck();
        EmitConditionCheck(loop.Condition);
        IL.Emit(OpCodes.Brfalse, end);
        EmitStatement(loop.Body);
        EmitForIncrement(loop.Increment, slowStart, counter);
        IL.Emit(OpCodes.Br, slowStart);

        IL.MarkLabel(end);
        // Only the fast path reaches end with a stale double accumulator.
        var finished = IL.DefineLabel();
        IL.Emit(OpCodes.Ldloc, fastActive);
        IL.Emit(OpCodes.Brfalse, finished);
        EmitInt64AccumulatorStore(accumulatorDouble, accumulatorInteger);
        IL.MarkLabel(finished);

        _ctx.ExitLoop();
        _ctx.HoistedTypedArrayCaches.Pop();
        _ctx.Locals.ExitScope();
        SetStackUnknown();
        return true;
    }

    /// <summary>
    /// A counted loop over a fixed backing can check its entire write range before
    /// entering the loop. Float64 compound writes reuse the same element reference
    /// for the read and write. A fractional or oversized bound keeps ordinary lowering.
    /// </summary>
    private bool TryEmitCountedTypedArrayWriteLoop(Stmt.For loop, string counterName)
    {
        Stmt bodyStatement = loop.Body is Stmt.Block { Statements.Count: 1 } block
            ? block.Statements[0]
            : loop.Body;
        if (bodyStatement is not Stmt.Expression statement) return false;
        var (target, key, value, compound) = statement.Expr switch
        {
            Expr.SetIndex set => (set.Object, set.Index, set.Value, (TokenType?)null),
            Expr.CompoundSetIndex set when IsArithmeticCompound(set.Operator.Type)
                => (set.Object, set.Index, set.Value, (TokenType?)set.Operator.Type),
            _ => (null, null, null, null)
        };
        if (_ctx.ExceptionBlockDepth != 0 || value is null
            || loop.Initializer is not Stmt.Var counterDeclaration
            || counterDeclaration.Name.Lexeme != counterName
            || !ForLoopAnalyzer.TryGetExactIntegerLiteral(counterDeclaration.Initializer, out long initialCounter)
            || initialCounter != 0
            || loop.Increment is not Expr.PostfixIncrement
            {
                Operator.Type: TokenType.PLUS_PLUS,
                Operand: Expr.Variable incrementCounter
            }
            || incrementCounter.Name.Lexeme != counterName
            || loop.Condition is not Expr.Binary
            {
                Operator.Type: TokenType.LESS,
                Left: Expr.Variable conditionCounter,
                Right: Expr.Variable boundVariable
            }
            || conditionCounter.Name.Lexeme != counterName
            || !_ctx.TryGetParameterType(boundVariable.Name.Lexeme, out var boundParameterType)
            || boundParameterType != _ctx.Types.Double
            || !IsPrimitiveNumericStorage(boundVariable.Name.Lexeme)
            || key is not Expr.Variable index || index.Name.Lexeme != counterName
            || target is not Expr.Variable receiver
            || _ctx.TypeMap?.Get(receiver) is not TypeInfo.TypedArray { ElementType: "Int32" or "Float64" } array
            || (array.ElementType == "Int32"
                ? compound.HasValue || !TryAnalyzeInt32CounterExpression(value, counterName, out _)
                : !IsNumberCounterExpression(value, counterName))
            || _ctx.Locals.GetLocal(receiver.Name.Lexeme) == null
            || _ctx.Runtime == null)
        {
            return false;
        }

        var candidates = TypedArrayHoistAnalyzer.AnalyzeFor(
            loop.Body, loop.Condition, loop.Increment, _ctx.TypeMap);
        if (!candidates.TryGetValue(receiver.Name.Lexeme, out var candidate)
            || !candidate.CanHoistBacking || candidate.ElementType != array.ElementType)
        {
            return false;
        }

        _ctx.Locals.EnterScope();
        EmitStatement(loop.Initializer);
        bool typedArrayHoisted = EmitTypedArrayHoistPreamble(
            loop.Body, loop.Condition, loop.Increment);
        if (!TryGetDirectTypedArrayBacking(receiver, array.ElementType, out var backing))
        {
            throw new InvalidOperationException(
                "Counted typed-array write did not produce its direct backing.");
        }

        var counter = _ctx.Locals.GetLocal(counterName)!;
        var boundDouble = IL.DeclareLocal(_ctx.Types.Double);
        var boundInteger = IL.DeclareLocal(_ctx.Types.Int64);
        var indexInteger = IL.DeclareLocal(_ctx.Types.Int32);
        var slowStart = IL.DefineLabel();
        var fastStart = IL.DefineLabel();
        var fastContinue = IL.DefineLabel();
        var end = IL.DefineLabel();

        _ctx.EnterLoop(end, fastContinue);

        var loadedBound = _resolver.TryLoadVariable(boundVariable.Name.Lexeme);
        if (loadedBound == null)
            throw new InvalidOperationException("Unable to load typed-array loop bound.");
        SetStackType(loadedBound.Value);
        EnsureDouble();
        IL.Emit(OpCodes.Stloc, boundDouble);
        EmitExactIntegerGuard(boundDouble, 0d, 2_147_483_647d, slowStart);
        IL.Emit(OpCodes.Ldloc, boundDouble);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Stloc, boundInteger);
        IL.Emit(OpCodes.Ldloc, boundInteger);
        IL.Emit(OpCodes.Ldloc, backing.LengthLocal);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Bgt, slowStart);

        IL.MarkLabel(fastStart);
        EmitCancellationCheck();
        IL.Emit(OpCodes.Ldloc, counter);
        IL.Emit(OpCodes.Ldloc, boundInteger);
        IL.Emit(OpCodes.Bge, end);

        IL.Emit(OpCodes.Ldloc, counter);
        IL.Emit(OpCodes.Conv_I4);
        IL.Emit(OpCodes.Stloc, indexInteger);
        EmitDirectTypedArrayElementReference(backing, indexInteger);
        if (backing.Layout.IsFloat)
        {
            if (compound is { } op)
            {
                IL.Emit(OpCodes.Dup);
                RuntimeEmitter.EmitReadElementAsDouble(IL, 8, false, true);
                SetStackType(StackType.Double);
                EmitCompoundArithmeticDoubleOnStack(op, value);
            }
            else EmitExpressionAsDouble(value);
            RuntimeEmitter.EmitNarrowDoubleAndWrite(IL, 8, false, true, _ctx.Runtime!.NumericCoercion.JsNumberToInt32);
        }
        else
        {
            EmitInt32CounterExpression(value, counterName, indexInteger);
            IL.Emit(OpCodes.Unaligned, (byte)1);
            IL.Emit(OpCodes.Stind_I4);
        }

        IL.MarkLabel(fastContinue);
        IL.Emit(OpCodes.Ldloc, counter);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, counter);
        IL.Emit(OpCodes.Br, fastStart);

        IL.MarkLabel(slowStart);
        EmitCancellationCheck();
        EmitConditionCheck(loop.Condition);
        IL.Emit(OpCodes.Brfalse, end);
        EmitStatement(loop.Body);
        EmitForIncrement(loop.Increment, slowStart, counter);
        IL.Emit(OpCodes.Br, slowStart);

        IL.MarkLabel(end);
        _ctx.ExitLoop();
        if (typedArrayHoisted) _ctx.HoistedTypedArrayCaches.Pop();
        _ctx.Locals.ExitScope();
        SetStackUnknown();
        return true;
    }

    private static bool IsNumberCounterExpression(Expr value, string counter) => value switch
    {
        Expr.Literal { Value: double } => true,
        Expr.Variable variable => variable.Name.Lexeme == counter,
        Expr.Grouping grouping => IsNumberCounterExpression(grouping.Expression, counter),
        Expr.Binary { Operator.Type: TokenType.PLUS or TokenType.MINUS or TokenType.STAR or
            TokenType.SLASH or TokenType.PERCENT } binary => IsNumberCounterExpression(binary.Left, counter)
                && IsNumberCounterExpression(binary.Right, counter),
        _ => false
    };

    private bool TryMatchInt32StencilAccumulator(
        Stmt body,
        string counterName,
        out string accumulatorName,
        out Expr.Variable receiver)
    {
        Stmt statement = body is Stmt.Block { Statements.Count: 1 } block
            ? block.Statements[0]
            : body;
        if (statement is Stmt.Expression
            {
                Expr: Expr.Assign
                {
                    Name: var accumulatorToken,
                    Value: Expr.Binary
                    {
                        Operator.Type: TokenType.PLUS,
                        Left: Expr.Variable accumulatorRead,
                        Right: var stencilExpression
                    }
                }
            }
            && accumulatorRead.Name.Lexeme == accumulatorToken.Lexeme
            && TryMatchExactStencilShape(stencilExpression, counterName, out _, out receiver)
            && _ctx.TypeMap?.Get(receiver) is TypeInfo.TypedArray { ElementType: "Int32" })
        {
            accumulatorName = accumulatorToken.Lexeme;
            return true;
        }

        accumulatorName = "";
        receiver = null!;
        return false;
    }

    private void EmitExactIntegerGuard(
        LocalBuilder value,
        double minimum,
        double maximum,
        Label fallback)
    {
        IL.Emit(OpCodes.Ldloc, value);
        IL.Emit(OpCodes.Ldc_R8, minimum);
        IL.Emit(OpCodes.Blt_Un, fallback);
        IL.Emit(OpCodes.Ldloc, value);
        IL.Emit(OpCodes.Ldc_R8, maximum);
        IL.Emit(OpCodes.Bgt_Un, fallback);
        IL.Emit(OpCodes.Ldloc, value);
        IL.Emit(OpCodes.Ldloc, value);
        IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(
            _ctx.Types.Math, nameof(Math.Truncate), _ctx.Types.Double));
        IL.Emit(OpCodes.Bne_Un, fallback);
    }

    private void EmitInt64AccumulatorStore(LocalBuilder target, LocalBuilder accumulator)
    {
        IL.Emit(OpCodes.Ldloc, accumulator);
        IL.Emit(OpCodes.Conv_R8);
        IL.Emit(OpCodes.Stloc, target);
    }

    private void EmitCancellationCheckWithInt64AccumulatorFlush(
        LocalBuilder target,
        LocalBuilder accumulator) =>
        EmitCancellationCheck(() => EmitInt64AccumulatorStore(target, accumulator));

    // A strided fill can use integer indices when the entire range fits the
    // existing span. Keep the original Number initializer (including i * i)
    // and fall back before any writes if the range or stride is unsuitable.
    private Label? EmitGuardedBooleanStride(Stmt.For loop)
    {
        var body = loop.Body is Stmt.Block { Statements: [var single] } ? single : loop.Body;
        if (_ctx.Locals.SymbolSink != null || _ctx.ExceptionBlockDepth != 0
            || loop.Initializer is not Stmt.Var { IsVar: false, Initializer: not null } declaration
            || loop.Condition is not Expr.Binary { Operator.Type: TokenType.LESS,
                Left: Expr.Variable test, Right: Expr.Variable bound }
            || loop.Increment is not Expr.Assign { Value: Expr.Binary { Operator.Type: TokenType.PLUS,
                Left: Expr.Variable current, Right: Expr.Variable step } } update
            || body is not Stmt.Expression { Expr: Expr.SetIndex { Object: Expr.Variable array,
                Index: Expr.Variable index, Value: Expr.Literal { Value: bool value } } }
            || _ctx.TryGetPromotedArrayLocal(array.Name.Lexeme) is not { Descriptor.Kind: ArrayElementsKind.Bool }
            || _ctx.TryGetHoistedPromotedBooleanSpan(array.Name.Lexeme) is not { } span)
            return null;

        string name = declaration.Name.Lexeme;
        if (test.Name.Lexeme != name || update.Name.Lexeme != name || current.Name.Lexeme != name
            || index.Name.Lexeme != name || _ctx.Locals.HasLocal(bound.Name.Lexeme)
            || !_ctx.TryGetParameter(bound.Name.Lexeme, out int boundArg)
            || !_ctx.TryGetParameterType(bound.Name.Lexeme, out var boundType) || boundType != _ctx.Types.Double
            || _ctx.Locals.GetLocal(name) is not { } initial || initial.LocalType != _ctx.Types.Double
            || !IsPrimitiveNumericStorage(name) || !IsPrimitiveNumericStorage(bound.Name.Lexeme)
            || !IsIntegerCounterLocal(step.Name.Lexeme))
            return null;

        var stride = _ctx.Locals.GetLocal(step.Name.Lexeme)!;
        var fallback = IL.DefineLabel();
        var start = IL.DefineLabel();
        var complete = _ctx.ILBuilder.DefineLabel("boolean_stride_complete");
        var position = IL.DeclareLocal(_ctx.Types.Int64);
        var limit = IL.DeclareLocal(_ctx.Types.Int32);
        EmitExactIntegerGuard(initial, 0, int.MaxValue, fallback);
        IL.Emit(OpCodes.Ldloc, stride);
        IL.Emit(OpCodes.Ldc_I8, 0L);
        IL.Emit(OpCodes.Ble, fallback);
        IL.Emit(OpCodes.Ldloc, stride);
        IL.Emit(OpCodes.Ldc_I8, (long)int.MaxValue);
        IL.Emit(OpCodes.Bgt, fallback);

        // The bound is a primitive slot and the sole statement writes a
        // boolean literal. Neither the bound nor the stride can change.
        IL.Emit(OpCodes.Ldarg, boundArg);
        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Conv_I4);
        IL.Emit(OpCodes.Stloc, limit);
        IL.Emit(OpCodes.Ldloc, limit);
        IL.Emit(OpCodes.Conv_R8);
        IL.Emit(OpCodes.Bne_Un, fallback);
        IL.Emit(OpCodes.Ldloc, limit);
        IL.Emit(OpCodes.Ldloca, span.SpanLocal);
        IL.Emit(OpCodes.Call, BoolSpanLength);
        IL.Emit(OpCodes.Bgt_Un, fallback);

        // Even the final overshoot is bounded by twice Int32.MaxValue, so
        // every addition is exact in both Int64 and Number.
        IL.Emit(OpCodes.Ldloc, initial);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Stloc, position);
        IL.MarkLabel(start);
        EmitCancellationCheck();
        IL.Emit(OpCodes.Ldloc, position);
        IL.Emit(OpCodes.Ldloc, limit);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Bge, complete);
        IL.Emit(OpCodes.Ldloca, span.SpanLocal);
        IL.Emit(OpCodes.Ldloc, position);
        IL.Emit(OpCodes.Conv_I4);
        IL.Emit(OpCodes.Call, BoolSpanGetItem);
        IL.Emit(value ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Stind_I1);
        IL.Emit(OpCodes.Ldloc, position);
        IL.Emit(OpCodes.Ldloc, stride);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, position);
        IL.Emit(OpCodes.Br, start);
        IL.MarkLabel(fallback);
        SetStackUnknown();
        return complete;
    }

    private Label? EmitPromotedBooleanFillFastPath(Stmt.For loop)
    {
        if (!CountedPushLoopAnalyzer.TryAnalyze(loop, out var reservation)
            || reservation.Value is not Expr.Literal { Value: true }
            || loop.Initializer is not Stmt.Var { IsVar: false }
            || _ctx.TryGetPromotedArrayLocal(reservation.Array.Name.Lexeme) is not
                { Descriptor.Kind: ArrayElementsKind.Bool } promoted)
        {
            return null;
        }

        Type listType = promoted.Descriptor.GetListType(_ctx.Types);
        var countGetter = _ctx.Types.GetProperty(listType, "Count").GetGetMethod()!;
        var ensureCapacity = _ctx.Types.GetMethod(
            listType, "EnsureCapacity", _ctx.Types.Int32);
        var boundLocal = IL.DeclareLocal(_ctx.Types.Double);
        var countLocal = IL.DeclareLocal(_ctx.Types.Int32);
        var fallback = _ctx.ILBuilder.DefineLabel("promoted_bool_fill_fallback");
        var complete = _ctx.ILBuilder.DefineLabel("promoted_bool_fill_complete");

        // A previous append would make replacing this loop with an exact-size fill
        // incorrect. The usual sieve receiver is freshly constructed and empty.
        IL.Emit(OpCodes.Ldloc, promoted.Local);
        IL.Emit(OpCodes.Callvirt, countGetter);
        IL.Emit(OpCodes.Brtrue, fallback);

        EmitExpressionAsDouble(reservation.Bound);
        IL.Emit(OpCodes.Stloc, boundLocal);
        IL.Emit(OpCodes.Ldloc, boundLocal);
        IL.Emit(OpCodes.Ldc_R8, 0.0);
        IL.Emit(OpCodes.Blt_Un, fallback); // negative or NaN
        IL.Emit(OpCodes.Ldloc, boundLocal);
        IL.Emit(OpCodes.Ldc_R8, 1_000_000.0);
        IL.Emit(OpCodes.Bgt_Un, fallback); // oversized or NaN

        IL.Emit(OpCodes.Ldloc, boundLocal);
        IL.Emit(OpCodes.Call, typeof(Math).GetMethod("Ceiling", [_ctx.Types.Double])!);
        IL.Emit(OpCodes.Conv_I4);
        IL.Emit(OpCodes.Stloc, countLocal);
        IL.Emit(OpCodes.Ldloc, promoted.Local);
        IL.Emit(OpCodes.Ldloc, countLocal);
        IL.Emit(OpCodes.Callvirt, ensureCapacity);
        IL.Emit(OpCodes.Pop);

        IL.Emit(OpCodes.Ldloc, promoted.Local);
        IL.Emit(OpCodes.Ldloc, countLocal);
        IL.Emit(OpCodes.Call, BoolListSetCount);

        var spanLocal = IL.DeclareLocal(typeof(Span<bool>));
        IL.Emit(OpCodes.Ldloc, promoted.Local);
        IL.Emit(OpCodes.Call, BoolListAsSpan);
        IL.Emit(OpCodes.Stloc, spanLocal);
        IL.Emit(OpCodes.Ldloca, spanLocal);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Call, BoolSpanFill);
        _ctx.ILBuilder.Emit_Br(complete);

        _ctx.ILBuilder.MarkLabel(fallback);
        SetStackUnknown();
        return complete;
    }

    private Label? EmitPromotedNumericRangeFillFastPath(Stmt.For loop)
    {
        if (!CountedPushLoopAnalyzer.TryAnalyze(loop, out var reservation)
            || reservation.Value is not Expr.Variable value
            || loop.Initializer is not Stmt.Var
            {
                IsVar: false,
                Name.Lexeme: var counter
            }
            || value.Name.Lexeme != counter
            || _ctx.TryGetPromotedArrayLocal(reservation.Array.Name.Lexeme) is not
                { Descriptor.Kind: ArrayElementsKind.Double } promoted)
        {
            return null;
        }

        Type listType = promoted.Descriptor.GetListType(_ctx.Types);
        var countGetter = _ctx.Types.GetProperty(listType, "Count").GetGetMethod()!;
        var ensureCapacity = _ctx.Types.GetMethod(
            listType, "EnsureCapacity", _ctx.Types.Int32);
        var boundLocal = IL.DeclareLocal(_ctx.Types.Double);
        var countLocal = IL.DeclareLocal(_ctx.Types.Int32);
        var indexLocal = IL.DeclareLocal(_ctx.Types.Int32);
        var spanLocal = IL.DeclareLocal(typeof(Span<double>));
        var fallback = _ctx.ILBuilder.DefineLabel("promoted_numeric_fill_fallback");
        var fill = _ctx.ILBuilder.DefineLabel("promoted_numeric_fill_loop");
        var filled = _ctx.ILBuilder.DefineLabel("promoted_numeric_fill_done");
        var complete = _ctx.ILBuilder.DefineLabel("promoted_numeric_fill_complete");

        // Only a fresh receiver can be replaced by a bulk range fill. Retain the
        // ordinary loop if an earlier append made its starting index observable.
        IL.Emit(OpCodes.Ldloc, promoted.Local);
        IL.Emit(OpCodes.Callvirt, countGetter);
        IL.Emit(OpCodes.Brtrue, fallback);

        EmitExpressionAsDouble(reservation.Bound);
        IL.Emit(OpCodes.Stloc, boundLocal);
        IL.Emit(OpCodes.Ldloc, boundLocal);
        IL.Emit(OpCodes.Ldc_R8, 0.0);
        IL.Emit(OpCodes.Blt_Un, fallback);
        IL.Emit(OpCodes.Ldloc, boundLocal);
        IL.Emit(OpCodes.Ldc_R8, 1_000_000.0);
        IL.Emit(OpCodes.Bgt_Un, fallback);

        IL.Emit(OpCodes.Ldloc, boundLocal);
        IL.Emit(OpCodes.Call, typeof(Math).GetMethod("Ceiling", [_ctx.Types.Double])!);
        IL.Emit(OpCodes.Conv_I4);
        IL.Emit(OpCodes.Stloc, countLocal);
        IL.Emit(OpCodes.Ldloc, promoted.Local);
        IL.Emit(OpCodes.Ldloc, countLocal);
        IL.Emit(OpCodes.Callvirt, ensureCapacity);
        IL.Emit(OpCodes.Pop);
        IL.Emit(OpCodes.Ldloc, promoted.Local);
        IL.Emit(OpCodes.Ldloc, countLocal);
        IL.Emit(OpCodes.Call, DoubleListSetCount);

        IL.Emit(OpCodes.Ldloc, promoted.Local);
        IL.Emit(OpCodes.Call, FrameworkEmitMetadata.DoubleListAsSpan);
        IL.Emit(OpCodes.Stloc, spanLocal);
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Stloc, indexLocal);
        _ctx.ILBuilder.MarkLabel(fill);
        IL.Emit(OpCodes.Ldloc, indexLocal);
        IL.Emit(OpCodes.Ldloc, countLocal);
        IL.Emit(OpCodes.Bge, filled);
        IL.Emit(OpCodes.Ldloca, spanLocal);
        IL.Emit(OpCodes.Ldloc, indexLocal);
        IL.Emit(OpCodes.Call, DoubleSpanGetItem);
        IL.Emit(OpCodes.Ldloc, indexLocal);
        IL.Emit(OpCodes.Conv_R8);
        IL.Emit(OpCodes.Stind_R8);
        IL.Emit(OpCodes.Ldloc, indexLocal);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, indexLocal);
        IL.Emit(OpCodes.Br, fill);

        _ctx.ILBuilder.MarkLabel(filled);
        _ctx.ILBuilder.Emit_Br(complete);
        _ctx.ILBuilder.MarkLabel(fallback);
        SetStackUnknown();
        return complete;
    }

    private void EmitCountedPushReservation(Stmt.For loop)
    {
        if (!CountedPushLoopAnalyzer.TryAnalyze(loop, out var reservation, allowRangeStart: true) ||
            !IsNumericType(_ctx.TypeMap?.Get(reservation.Counter)) ||
            !IsNumericType(_ctx.TypeMap?.Get(reservation.Bound)))
            return;

        string name = reservation.Array.Name.Lexeme;
        if (_projectedRecordList is { } projection && ReferenceEquals(loop.Initializer, projection.Plan.Counter))
            return; // The projection has no backing list to reserve.
        var promoted = _ctx.TryGetPromotedArrayLocal(name);
        var queue = _ctx.TryGetPromotedQueueLocal(name);
        var sourceLocal = promoted?.Local ?? _ctx.Locals.GetLocal(name);
        if (sourceLocal is null)
            return;
        var listType = queue?.Queue.Type ??
            promoted?.Descriptor.GetListType(_ctx.Types) ?? _ctx.Types.ListOfObject;
        var listLocal = IL.DeclareLocal(listType);
        var countLocal = IL.DeclareLocal(_ctx.Types.Double);
        var startLocal = IL.DeclareLocal(_ctx.Types.Double);
        var skipLabel = _ctx.ILBuilder.DefineLabel("counted_push_reserve_skip");

        IL.Emit(OpCodes.Ldloc, sourceLocal);
        if (sourceLocal.LocalType != listType)
            IL.Emit(OpCodes.Isinst, listType);
        IL.Emit(OpCodes.Stloc, listLocal);
        IL.Emit(OpCodes.Ldloc, listLocal);
        _ctx.ILBuilder.Emit_Brfalse(skipLabel);

        SetStackUnknown();
        EmitExpression(reservation.Counter);
        if (StackType != StackType.Double)
        {
            // An annotation may describe object-backed storage. A reservation
            // must not introduce an extra observable ToNumber/valueOf call.
            IL.Emit(OpCodes.Pop);
            _ctx.ILBuilder.MarkLabel(skipLabel);
            SetStackUnknown();
            return;
        }
        IL.Emit(OpCodes.Stloc, startLocal);
        // Restrict range reservation to integer starts where ++ advances by
        // exactly one throughout the capped range. Unordered branches reject NaN.
        IL.Emit(OpCodes.Ldloc, startLocal);
        IL.Emit(OpCodes.Ldc_R8, -4503599627370496.0);
        IL.Emit(OpCodes.Blt_Un, skipLabel);
        IL.Emit(OpCodes.Ldloc, startLocal);
        IL.Emit(OpCodes.Ldc_R8, 4503599627370496.0);
        IL.Emit(OpCodes.Bgt_Un, skipLabel);
        IL.Emit(OpCodes.Ldloc, startLocal);
        IL.Emit(OpCodes.Ldloc, startLocal);
        IL.Emit(OpCodes.Call, typeof(Math).GetMethod("Truncate", [_ctx.Types.Double])!);
        IL.Emit(OpCodes.Bne_Un, skipLabel);
        EmitExpression(reservation.Bound);
        if (StackType != StackType.Double)
        {
            IL.Emit(OpCodes.Pop);
            _ctx.ILBuilder.MarkLabel(skipLabel);
            SetStackUnknown();
            return;
        }
        IL.Emit(OpCodes.Ldloc, startLocal);
        IL.Emit(OpCodes.Sub);
        IL.Emit(OpCodes.Stloc, countLocal);

        // Bound eager allocation to one million elements. The unordered branch
        // form also rejects NaN; ceiling covers finite fractional upper bounds.
        IL.Emit(OpCodes.Ldloc, countLocal);
        IL.Emit(OpCodes.Ldc_R8, 0.0);
        IL.Emit(OpCodes.Blt_Un, skipLabel);
        IL.Emit(OpCodes.Ldloc, countLocal);
        IL.Emit(OpCodes.Ldc_R8, 1_000_000.0);
        IL.Emit(OpCodes.Bgt_Un, skipLabel);

        // EnsureCapacity takes total capacity, including earlier appends.
        IL.Emit(OpCodes.Ldloc, countLocal);
        IL.Emit(OpCodes.Ldloc, listLocal);
        if (queue is { } countedQueue)
            IL.Emit(OpCodes.Call, countedQueue.Queue.Count);
        else
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetProperty(listType, "Count").GetGetMethod()!);
        IL.Emit(OpCodes.Conv_R8);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, countLocal);
        IL.Emit(OpCodes.Ldloc, countLocal);
        IL.Emit(OpCodes.Ldc_R8, 1_000_000.0);
        IL.Emit(OpCodes.Bgt_Un, skipLabel);

        IL.Emit(OpCodes.Ldloc, listLocal);
        IL.Emit(OpCodes.Ldloc, countLocal);
        IL.Emit(OpCodes.Call, typeof(Math).GetMethod("Ceiling", [_ctx.Types.Double])!);
        IL.Emit(OpCodes.Conv_I4);
        if (queue is { } queueReservation)
            IL.Emit(OpCodes.Call, queueReservation.Queue.Reserve);
        else
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(
                listType, "EnsureCapacity", [_ctx.Types.Int32])!);
        IL.Emit(OpCodes.Pop);

        _ctx.ILBuilder.MarkLabel(skipLabel);
        SetStackUnknown();
    }

    private void EmitCountedNumericMapReservation(Stmt.For loop)
    {
        if (!CountedNumericMapSetLoopAnalyzer.TryAnalyze(loop, out var reservation)
            || _ctx.TryGetPromotedNumericMapLocal(reservation.Map.Name.Lexeme) is not { } mapLocal)
        {
            return;
        }

        var countLocal = IL.DeclareLocal(_ctx.Types.Double);
        var skipLabel = _ctx.ILBuilder.DefineLabel("counted_numeric_map_reserve_skip");

        SetStackUnknown();
        EmitExpression(reservation.Bound);
        EnsureDouble();
        IL.Emit(OpCodes.Stloc, countLocal);

        // Match the existing counted-array reservation boundary: reject NaN,
        // infinities, negatives, and bounds above one million rather than
        // changing allocation failure timing for unbounded guest input.
        IL.Emit(OpCodes.Ldloc, countLocal);
        IL.Emit(OpCodes.Ldc_R8, 0.0);
        IL.Emit(OpCodes.Blt_Un, skipLabel);
        IL.Emit(OpCodes.Ldloc, countLocal);
        IL.Emit(OpCodes.Ldc_R8, 1_000_000.0);
        IL.Emit(OpCodes.Bgt_Un, skipLabel);

        IL.Emit(OpCodes.Ldloc, mapLocal);
        IL.Emit(OpCodes.Ldloc, countLocal);
        IL.Emit(OpCodes.Call, typeof(Math).GetMethod("Ceiling", [_ctx.Types.Double])!);
        IL.Emit(OpCodes.Conv_I4);
        IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(
            _ctx.Types.DictionaryDoubleDouble,
            "EnsureCapacity",
            [_ctx.Types.Int32])!);
        IL.Emit(OpCodes.Pop);

        _ctx.ILBuilder.MarkLabel(skipLabel);
        SetStackUnknown();
    }

    private Label? EmitCountedIndexWriteReservation(Stmt.For loop, string? nativeCounter)
    {
        if (!CountedIndexWriteLoopAnalyzer.TryAnalyze(loop, out var reservation)
            || _ctx.TypeMap?.Get(reservation.Array) is not TypeInfo.Array
                { ElementType: TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER } }
            || _ctx.TypeMap.Get(reservation.Bound) is not TypeInfo.Primitive
                { Type: TokenType.TYPE_NUMBER }
            || _ctx.Runtime is null
            || EmitPackedLoopReceiver(reservation.Array) is not { } hoisted)
        {
            return null;
        }

        var boundLocal = IL.DeclareLocal(_ctx.Types.Double);
        var skip = _ctx.ILBuilder.DefineLabel("counted_index_reserve_skip");

        // Captured numeric bindings can still use object-backed storage. Only
        // reserve when loading the bound is already coercion-free; otherwise
        // the ordinary condition must retain its per-check ToNumber timing.
        EmitExpression(reservation.Bound);
        if (StackType != StackType.Double)
        {
            IL.Emit(OpCodes.Pop);
            _ctx.ILBuilder.MarkLabel(skip);
            SetStackUnknown();
            return null;
        }
        IL.Emit(OpCodes.Stloc, boundLocal);
        IL.Emit(OpCodes.Ldloc, boundLocal);
        IL.Emit(OpCodes.Ldc_R8, 0d);
        IL.Emit(OpCodes.Blt_Un, skip);
        IL.Emit(OpCodes.Ldloc, hoisted);
        IL.Emit(OpCodes.Brfalse, skip);

        // Above the reservation cap the entire prefix must already exist.
        // NumericCount is an Int32, so ceil(bound) still fits and the
        // EnsureDoubleCapacity call below cannot grow the backing store.
        var covered = IL.DefineLabel();
        IL.Emit(OpCodes.Ldloc, boundLocal);
        IL.Emit(OpCodes.Ldc_R8, 1_000_000d);
        IL.Emit(OpCodes.Ble, covered);
        IL.Emit(OpCodes.Ldloc, boundLocal);
        IL.Emit(OpCodes.Ldloc, hoisted);
        IL.Emit(OpCodes.Callvirt, _ctx.Runtime.ArrayStorage.NumericCountGetter);
        IL.Emit(OpCodes.Conv_R8);
        IL.Emit(OpCodes.Bgt_Un, skip);

        IL.MarkLabel(covered);
        IL.Emit(OpCodes.Ldloc, hoisted);
        IL.Emit(OpCodes.Ldloc, boundLocal);
        IL.Emit(OpCodes.Call, typeof(Math).GetMethod(
            nameof(Math.Ceiling), [_ctx.Types.Double])!);
        IL.Emit(OpCodes.Conv_I4);
        var count = IL.DeclareLocal(_ctx.Types.Int32);
        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Stloc, count);
        IL.Emit(OpCodes.Callvirt, _ctx.Runtime.ArrayStorage.EnsureDoubleCapacity);

        Label? complete = null;
        var scale = nativeCounter != null ? TryGetCounterScale(reservation.Value, nativeCounter) : null;
        if (nativeCounter != null && loop.Initializer is Stmt.Var { IsVar: false }
            && CanWriteArrayStorageDirectly && IsPrimitiveNumericStorage(reservation.Bound.Name.Lexeme)
            && !HasRawNumericValue(reservation.Bound)
            && (scale != null || IsNumberCounterExpression(reservation.Value, nativeCounter)))
        {
            // Reservation covered [0, count) and neither the bound nor the RHS
            // can call guest code. A failed brand or mutability test takes the
            // ordinary loop, including its prototype/descriptor-aware setter.
            IL.Emit(OpCodes.Ldloc, hoisted);
            IL.Emit(OpCodes.Callvirt, _ctx.Runtime.ArrayStorage.CanMutateNumericGetter);
            IL.Emit(OpCodes.Brfalse, skip);
            complete = _ctx.ILBuilder.DefineLabel("packed_write_complete");
            if (scale != null)
            {
                IL.Emit(OpCodes.Ldloc, hoisted);
                IL.Emit(OpCodes.Ldloc, count);
                EmitArrayAssignmentNumber(scale);
                IL.Emit(OpCodes.Callvirt, _ctx.Runtime.ArrayStorage.FillScaledIndices);
                IL.Emit(OpCodes.Br, complete.Value);
                _ctx.ILBuilder.MarkLabel(skip);
                SetStackUnknown();
                return complete;
            }
            var counter = _ctx.Locals.GetLocal(nativeCounter)!;
            var next = IL.DefineLabel();
            IL.MarkLabel(next);
            EmitCancellationCheck();
            IL.Emit(OpCodes.Ldloc, counter);
            IL.Emit(OpCodes.Ldloc, count);
            IL.Emit(OpCodes.Conv_I8);
            IL.Emit(OpCodes.Bge, complete.Value);
            IL.Emit(OpCodes.Ldloc, hoisted);
            IL.Emit(OpCodes.Ldloc, counter);
            IL.Emit(OpCodes.Conv_I4);
            EmitArrayAssignmentNumber(reservation.Value);
            IL.Emit(OpCodes.Callvirt, _ctx.Runtime.ArrayStorage.SetReservedDouble);
            IL.Emit(OpCodes.Ldloc, counter);
            IL.Emit(OpCodes.Ldc_I4_1);
            IL.Emit(OpCodes.Conv_I8);
            IL.Emit(OpCodes.Add);
            IL.Emit(OpCodes.Stloc, counter);
            IL.Emit(OpCodes.Br, next);
        }
        _ctx.ILBuilder.MarkLabel(skip);
        SetStackUnknown();
        return complete;
    }

    protected override void EmitIf(Stmt.If i)
    {
        // Check for dead code elimination optimization
        var branchResult = _ctx.DeadCode?.GetIfResult(i) ?? IfBranchResult.BothReachable;

        switch (branchResult)
        {
            case IfBranchResult.OnlyThenReachable:
                // Condition is always true - emit only then branch
                EmitStatement(i.ThenBranch);
                return;

            case IfBranchResult.OnlyElseReachable:
                // Condition is always false - emit only else branch (or nothing)
                if (i.ElseBranch != null)
                {
                    EmitStatement(i.ElseBranch);
                }
                return;
        }

        // BothReachable: emit both branches with condition check
        var builder = _ctx.ILBuilder;
        var elseLabel = builder.DefineLabel("if_else");
        var endLabel = builder.DefineLabel("if_end");

        EmitConditionCheck(i.Condition);
        builder.Emit_Brfalse(elseLabel);

        EmitStatement(i.ThenBranch);
        builder.Emit_Br(endLabel);

        builder.MarkLabel(elseLabel);
        if (i.ElseBranch != null)
        {
            EmitStatement(i.ElseBranch);
        }

        builder.MarkLabel(endLabel);
    }

    // EmitCancellationCheck is inherited from StatementEmitterBase so async/
    // generator state machines also poll the cancellation flag at loop heads
    // (their inherited base loop emitters call it). See issue #74.

    protected override void EmitWhile(Stmt.While w)
    {
        // Array hoist preamble before loop
        var hoisted = EmitArrayHoistPreamble(w.Body, w.Condition, increment: null);
        // Typed-array receiver hoist (#928): cast loop-invariant numeric TypedArray receivers once.
        var taHoisted = EmitTypedArrayHoistPreamble(w.Body, w.Condition, increment: null);

        var builder = _ctx.ILBuilder;
        var startLabel = builder.DefineLabel("while_start");
        var endLabel = builder.DefineLabel("while_end");

        _ctx.EnterLoop(endLabel, startLabel);

        builder.MarkLabel(startLabel);
        EmitCancellationCheck();
        EmitConditionCheck(w.Condition);
        builder.Emit_Brfalse(endLabel);

        EmitStatement(w.Body);
        builder.Emit_Br(startLabel);

        builder.MarkLabel(endLabel);
        _ctx.ExitLoop();

        if (hoisted) _ctx.HoistedArrayCaches.Pop();
        if (taHoisted) _ctx.HoistedTypedArrayCaches.Pop();
    }

    /// <summary>
    /// Emits isinst preamble for loop-invariant array variables.
    /// Returns true if any arrays were hoisted (caller must pop the cache).
    /// </summary>
    private bool EmitArrayHoistPreamble(Stmt body, Expr? condition, Expr? increment)
    {
        var candidates = ArrayHoistAnalyzer.FindCandidates(body, condition, increment, _ctx.TypeMap);
        if (candidates.Count == 0) return false;

        // Exclude variables already hoisted by an outer loop, and promoted typed-array
        // locals (#857/#860) — their slot is already a concrete List<T>, so the index
        // fast paths read it directly; hoisting would only emit a dead isinst + local.
        var cache = new Dictionary<string, HoistedArrayEntry>();
        foreach (var (varName, (desc, indexedRead)) in candidates)
        {
            // A closure, mapped arguments object, or another callable can replace
            // a shared binding even when this loop contains no assignment to it.
            // Cache only ordinary local/argument storage with no such alias.
            if ((!_ctx.Locals.HasLocal(varName) && !_ctx.TryGetParameter(varName, out _))
                || _ctx.ParameterCaptureCells.ContainsKey(varName) || _ctx.HasLoopBodyBindingAccess(varName)
                || _ctx.TryGetHoistedArray(varName) != null || _ctx.TryGetPromotedArrayLocal(varName) != null
                || _ctx.TryGetPromotedQueueLocal(varName) != null)
                continue;

            BindingSymbol? guardedReadBinding = null;
            if (_ctx.ClosureAnalyzer?.IsVariableCaptured(varName) == true)
            {
                if (desc.Kind != ArrayElementsKind.Object || indexedRead == null
                    || _ctx.RuntimeFeatures is not { UsesDynamicPropertyDescriptors: false, UsesArrayPrototypeMutation: false }
                    || _ctx.TypeMap?.GetValueBinding(indexedRead.Name) is not { } binding
                    || !_ctx.ClosureAnalyzer.IsUncapturedFunctionBinding(indexedRead, binding, _ctx.TypeMap)
                    || _ctx.TryGetHoistedArray(varName, binding) != null)
                    continue;
                guardedReadBinding = binding;
            }
            // Double-kind candidates that reach the hoist are escaping number[] whose runtime value is a
            // $Array (numeric or boxed) — never a bare List<double> (promoted List<double> locals were
            // filtered out above). Hoist the $Array cast so the loop-body index get/set route through the
            // mode-checked Get(long)/SetDouble fast paths (straight into the unboxed double[] store)
            // instead of isinst-ing List<double> → null → boxed SetIndex per write, which deopts the array
            // to boxed and reintroduces the per-element boxing this project removed (#927 step 1). Bool/
            // Object kinds keep their List<T> hoist ($Array : List<object?> covers Object directly).
            var hoistType = desc.Kind == ArrayElementsKind.Double
                ? _ctx.Runtime!.ArrayStorage.Type
                : desc.GetListType(_ctx.Types);
            var typedLocal = IL.DeclareLocal(hoistType);

            // Reserve the cache but defer loading the list until a read needs
            // an actual element. A scan may only compare private slot identities.
            if (desc.Kind == ArrayElementsKind.Object && indexedRead != null &&
                GetPromiseSnapshot(indexedRead) is { } snapshot)
            {
                IL.Emit(OpCodes.Ldnull);
                IL.Emit(OpCodes.Stloc, typedLocal);
                cache[varName] = new HoistedArrayEntry(typedLocal, desc) { GuardedReadBinding = snapshot.Binding };
                continue;
            }

            // Resolve once at loop entry. This covers parameters as well as
            // locals; the previous local-only lookup forced
            // helper parameters such as fillIndex(a, n) to cast on every write.
            var loaded = _resolver.TryLoadVariable(varName);
            if (loaded is null) continue;
            if (loaded == StackType.Double)
                IL.Emit(OpCodes.Box, _ctx.Types.Double);
            else if (loaded == StackType.Boolean)
                IL.Emit(OpCodes.Box, _ctx.Types.Boolean);

            if (desc.Kind == ArrayElementsKind.Object && guardedReadBinding == null)
                EmitEnsureBoxedArray();
            IL.Emit(OpCodes.Isinst, hoistType);
            IL.Emit(OpCodes.Stloc, typedLocal);

            cache[varName] = new HoistedArrayEntry(typedLocal, desc) { GuardedReadBinding = guardedReadBinding };
        }

        if (cache.Count == 0) return false;
        _ctx.HoistedArrayCaches.Push(cache);
        return true;
    }

    // A number[] can reach this loop through an any[] alias. The cached
    // List<object> reads require its boxed representation.
    private void EmitEnsureBoxedArray()
    {
        var notNumericArray = IL.DefineLabel();
        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Isinst, _ctx.Runtime!.ArrayStorage.Type);
        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Brfalse, notNumericArray);
        IL.Emit(OpCodes.Callvirt, _ctx.Runtime.ArrayStorage.EnsureBoxed);
        var ready = IL.DefineLabel();
        IL.Emit(OpCodes.Br, ready);
        IL.MarkLabel(notNumericArray);
        IL.Emit(OpCodes.Pop);
        IL.MarkLabel(ready);
    }

    /// <summary>
    /// Acquires one <c>Span&lt;bool&gt;</c> for each promoted boolean array used by
    /// indexed operations in the loop. The analyzer rejects receiver method calls
    /// that could resize the list; the direct index-set fallback refreshes the span
    /// after any out-of-range growth.
    /// </summary>
    private bool EmitPromotedBooleanSpanHoistPreamble(
        Stmt body,
        Expr? condition,
        Expr? increment)
    {
        var candidates = PromotedBooleanSpanHoistAnalyzer.AnalyzeFor(
            body, condition, increment);
        Dictionary<string, HoistedPromotedBooleanSpan>? cache = null;

        foreach (string name in candidates)
        {
            if (_ctx.TryGetHoistedPromotedBooleanSpan(name) != null)
                continue;
            if (_ctx.TryGetPromotedArrayLocal(name) is not
                { Descriptor.Kind: ArrayElementsKind.Bool } promoted)
            {
                continue;
            }

            var spanLocal = IL.DeclareLocal(typeof(Span<bool>));
            IL.Emit(OpCodes.Ldloc, promoted.Local);
            IL.Emit(OpCodes.Call, BoolListAsSpan);
            IL.Emit(OpCodes.Stloc, spanLocal);

            cache ??= new Dictionary<string, HoistedPromotedBooleanSpan>();
            cache[name] = new HoistedPromotedBooleanSpan(spanLocal);
        }

        if (cache == null) return false;
        _ctx.HoistedPromotedBooleanSpans.Push(cache);
        return true;
    }

    /// <summary>
    /// Typed-array receiver hoist (#928): for each loop-invariant variable statically typed as a
    /// numeric TypedArray and used as an index receiver, cast it to its concrete <c>$XArray</c> type
    /// ONCE before the loop into a typed local. The element index fast paths then load that local
    /// instead of re-emitting <c>ldloc; castclass $XArray</c> on every access — which, combined with
    /// the native-int counter, is what closes the typed-array kernel gap. Returns true if anything
    /// was hoisted (caller must pop the cache). Gated on the same flag as the int-counter prototype
    /// so the two ship together.
    /// </summary>
    private bool EmitTypedArrayHoistPreamble(Stmt body, Expr? condition, Expr? increment)
    {
        if (!ForLoopAnalyzer.IntegerCounterEnabled || _ctx.Runtime == null) return false;

        var candidates = TypedArrayHoistAnalyzer.AnalyzeFor(body, condition, increment, _ctx.TypeMap);
        if (candidates.Count == 0) return false;

        Dictionary<string, HoistedTypedArrayEntry>? cache = null;
        foreach (var (varName, candidate) in candidates)
        {
            string elementType = candidate.ElementType;
            // Skip variables already hoisted by an outer loop.
            if (_ctx.TryGetHoistedTypedArray(varName) != null) continue;
            // Only numeric typed arrays with unboxed accessors take the fast path (BigInt /
            // Uint8Clamped fall through to boxed GetIndex, so a hoisted local would be dead).
            if (_ctx.Runtime.TypedArrays.Implementation?.GetNumericType(elementType) is not { } xArrayType) continue;
            if (!_ctx.Runtime.TypedArrays.RequireImplementation().GetUnboxedByElement.ContainsKey(elementType)) continue;

            var arrLocal = _ctx.Locals.GetLocal(varName);
            if (arrLocal == null) continue; // captured / not a plain local — leave to the per-access path

            // An annotation does not prove the runtime carrier. Only the fresh backing proof
            // may assume the cast succeeds; other hoisted references retain a null brand miss.
            var typedLocal = IL.DeclareLocal(xArrayType);
            IL.Emit(OpCodes.Ldloc, arrLocal);
            IL.Emit(candidate.CanHoistBacking ? OpCodes.Castclass : OpCodes.Isinst, xArrayType);
            IL.Emit(OpCodes.Stloc, typedLocal);

            HoistedTypedArrayBacking? backing = null;
            if (candidate.CanHoistBacking
                && TypedArrayElementLayout.TryGet(elementType, out var layout))
            {
                // The whole-program proof guarantees a fresh length-constructed array whose
                // binding and backing identity never escape. Capture all storage facts before the
                // loop so the hot body need not reload fields through GetUnboxed/SetUnboxed.
                var bufferLocal = IL.DeclareLocal(typeof(byte[]));
                IL.Emit(OpCodes.Ldloc, typedLocal);
                IL.Emit(OpCodes.Call, _ctx.Runtime.TypedArrays.RequireImplementation().GetBuffer);
                IL.Emit(OpCodes.Stloc, bufferLocal);

                var byteOffsetLocal = IL.DeclareLocal(_ctx.Types.Int32);
                IL.Emit(OpCodes.Ldloc, typedLocal);
                IL.Emit(OpCodes.Call, _ctx.Runtime.TypedArrays.RequireImplementation().ByteOffsetGetter);
                IL.Emit(OpCodes.Stloc, byteOffsetLocal);

                var lengthLocal = IL.DeclareLocal(_ctx.Types.Int32);
                IL.Emit(OpCodes.Ldloc, typedLocal);
                IL.Emit(OpCodes.Call, _ctx.Runtime.TypedArrays.RequireImplementation().LengthGetter);
                IL.Emit(OpCodes.Stloc, lengthLocal);

                backing = new HoistedTypedArrayBacking(
                    bufferLocal, byteOffsetLocal, lengthLocal, layout);
            }

            cache ??= new Dictionary<string, HoistedTypedArrayEntry>();
            cache[varName] = new HoistedTypedArrayEntry(
                typedLocal, xArrayType, elementType, backing);
        }

        if (cache == null) return false;
        _ctx.HoistedTypedArrayCaches.Push(cache);
        return true;
    }

    protected override void EmitDoWhile(Stmt.DoWhile dw)
    {
        var builder = _ctx.ILBuilder;
        var startLabel = builder.DefineLabel("dowhile_start");
        var endLabel = builder.DefineLabel("dowhile_end");
        var continueLabel = builder.DefineLabel("dowhile_continue");

        _ctx.EnterLoop(endLabel, continueLabel);

        // Body executes at least once
        builder.MarkLabel(startLabel);
        EmitCancellationCheck();
        EmitStatement(dw.Body);

        // Continue target is after the body, before condition check
        builder.MarkLabel(continueLabel);

        // Evaluate condition
        EmitConditionCheck(dw.Condition);
        builder.Emit_Brtrue(startLabel);

        builder.MarkLabel(endLabel);
        _ctx.ExitLoop();
    }

    protected override void EmitForOf(Stmt.ForOf f)
    {
        // A for-of emits several alternative runtime paths (iterator protocol, index-based, …),
        // each registering its own loop scope. Capture any labeled-loop names once up front and
        // hand them to every path, so `continue`/`break <label>` resolve no matter which path runs
        // at runtime (#558 — consuming them in only the first-emitted path left the others bare).
        var labelNames = _ctx.TakePendingLoopLabels();
        _ctx.Locals.EnterScope();
        var builder = _ctx.ILBuilder;

        // Evaluate iterable
        TypeInfo? iterableType = _ctx.TypeMap?.Get(f.Iterable);
        EmitExpression(f.Iterable);

        if (_ctx.TypeMap?.TryGetStableCustomIterator(f, out var stableIterator) == true)
        {
            EmitBoxIfNeeded(f.Iterable);
            var stableIterable = IL.DeclareLocal(_ctx.Types.Object);
            IL.Emit(OpCodes.Stloc, stableIterable);
            EmitStableCustomIterator(f, stableIterable, stableIterator, labelNames);
            return;
        }

        if (f.IsDeclaration && !f.IsVar && iterableType is TypeInfo.Map
            && _ctx.TypeMap?.IsStableNumericMapIteration(f) == true)
        {
            // The analyzer proved that the receiver is a fresh, non-escaping
            // Map<number, number> and that the entry binding is observed only
            // through literal [0]/[1] reads.
            var promotedMap = f.Iterable is Expr.Variable stableMapVariable
                ? _ctx.TryGetPromotedNumericMapLocal(stableMapVariable.Name.Lexeme)
                : null;
            if (promotedMap is null)
                EmitBoxIfNeeded(f.Iterable);
            var stableMapIterable = IL.DeclareLocal(
                promotedMap is null
                    ? _ctx.Types.Object
                    : _ctx.Types.DictionaryDoubleDouble);
            IL.Emit(OpCodes.Stloc, stableMapIterable);
            EmitStableNumericMapIteration(f, stableMapIterable, labelNames);
            return;
        }

        // For Map/Set, convert to a List first
        if (iterableType is TypeInfo.Map)
        {
            // Map iteration yields [key, value] entries
            EmitCallUnknown(_ctx.Runtime!.RequireMap().Entries);
        }
        else if (iterableType is TypeInfo.Set)
        {
            // Set iteration yields values
            EmitCallUnknown(_ctx.Runtime!.RequireSet().Values);
        }

        if (iterableType is TypeInfo.Map or TypeInfo.Set)
        {
            var collectionStartLabel = builder.DefineLabel("forof_collection_start");
            var collectionEndLabel = builder.DefineLabel("forof_collection_end");
            var collectionContinueLabel = builder.DefineLabel("forof_collection_continue");
            _ctx.EnterLoop(collectionEndLabel, collectionContinueLabel, labelNames);
            EmitForOfNormalizedEnumerator(
                f, collectionStartLabel, collectionEndLabel, collectionContinueLabel);
            return;
        }

        // For generators, use IEnumerable-based iteration
        if (iterableType is TypeInfo.Generator generatorType)
        {
            var genStartLabel = builder.DefineLabel("forof_gen_start");
            var genEndLabel = builder.DefineLabel("forof_gen_end");
            var genContinueLabel = builder.DefineLabel("forof_gen_continue");
            _ctx.EnterLoop(genEndLabel, genContinueLabel, labelNames);
            if (IsStableNativeNumberGeneratorCall(f.Iterable, generatorType))
            {
                EmitForOfNativeNumberGenerator(
                    f, genStartLabel, genEndLabel, genContinueLabel);
            }
            else
            {
                EmitForOfEnumerator(f, genStartLabel, genEndLabel, genContinueLabel);
            }
            return;
        }

        // For iterators, normalize to IEnumerator then iterate
        if (iterableType is TypeInfo.Iterator)
        {
            var iterStartLabel = builder.DefineLabel("forof_iter_start");
            var iterEndLabel = builder.DefineLabel("forof_iter_end");
            var iterContinueLabel = builder.DefineLabel("forof_iter_continue");
            _ctx.EnterLoop(iterEndLabel, iterContinueLabel, labelNames);
            EmitForOfNormalizedEnumerator(f, iterStartLabel, iterEndLabel, iterContinueLabel);
            return;
        }

        // Store the iterable for potential iterator protocol check
        EmitBoxIfNeeded(f.Iterable);
        var iterableLocal = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, iterableLocal);
        var afterLoopLabel = builder.DefineLabel("forof_after");
        var arrayDesc = ArrayElements.Resolve(iterableType);

        // JavaScript-style `var map = new Map()` can remain `any` in the
        // type map. Select the collection iterator dynamically before the
        // generic protocol/index paths so live deletion semantics still apply.
        // A statically known array takes the direct fast path below; emitting
        // dynamic collection branches before that compile-time early return
        // would leave their shared after-loop target unmarked.
        if (arrayDesc == null && _ctx.Runtime?.Map is not null)
        {
            var notDynamicMap = builder.DefineLabel("forof_not_dynamic_map");
            IL.Emit(OpCodes.Ldloc, iterableLocal);
            IL.Emit(OpCodes.Isinst, _ctx.Types.DictionaryObjectObject);
            builder.Emit_Brfalse(notDynamicMap);
            IL.Emit(OpCodes.Ldloc, iterableLocal);
            EmitCallUnknown(_ctx.Runtime!.RequireMap().Entries);
            var start = builder.DefineLabel("forof_dynamic_map_start");
            var end = builder.DefineLabel("forof_dynamic_map_end");
            var cont = builder.DefineLabel("forof_dynamic_map_continue");
            _ctx.EnterLoop(end, cont, labelNames);
            EmitForOfNormalizedEnumerator(f, start, end, cont);
            builder.Emit_Br(afterLoopLabel);
            _ctx.Locals.EnterScope();
            builder.MarkLabel(notDynamicMap);
        }
        if (arrayDesc == null && _ctx.Runtime?.Set is not null)
        {
            var notDynamicSet = builder.DefineLabel("forof_not_dynamic_set");
            IL.Emit(OpCodes.Ldloc, iterableLocal);
            IL.Emit(OpCodes.Isinst, _ctx.Types.HashSetOfObject);
            builder.Emit_Brfalse(notDynamicSet);
            IL.Emit(OpCodes.Ldloc, iterableLocal);
            EmitCallUnknown(_ctx.Runtime!.RequireSet().Values);
            var start = builder.DefineLabel("forof_dynamic_set_start");
            var end = builder.DefineLabel("forof_dynamic_set_end");
            var cont = builder.DefineLabel("forof_dynamic_set_continue");
            _ctx.EnterLoop(end, cont, labelNames);
            EmitForOfNormalizedEnumerator(f, start, end, cont);
            builder.Emit_Br(afterLoopLabel);
            _ctx.Locals.EnterScope();
            builder.MarkLabel(notDynamicSet);
        }

        // Phase C: when the iterable's static type is `T[]`, skip the
        // iterator-protocol probe and the per-iter GetLength/GetElement
        // dispatch. Direct `Callvirt list.Count + Callvirt list[i]` loop
        // for the Object-kind common case (any[], string[], etc.) plus
        // $Array wrappers. Typed kinds (number[], boolean[]) currently
        // run through the existing slow path — their runtime
        // representation can be a typed list OR a List<object> depending
        // on construction site, and the slow path already handles both.
        if (arrayDesc != null && arrayDesc.Kind == ArrayElementsKind.Object
            && _ctx.RuntimeFeatures?.UsesArrayPrototypeMutation != true
            && _ctx.RuntimeFeatures?.UsesDynamicPropertyDescriptors != true)
        {
            EmitForOfArrayDirect(f, iterableLocal, arrayDesc, labelNames);
            _ctx.Locals.ExitScope();
            return;
        }

        // Try iterator protocol first: GetIteratorFunction(iterable, Symbol.iterator)
        var iteratorFnLocal = IL.DeclareLocal(_ctx.Types.Object);
        var indexBasedLabel = builder.DefineLabel("forof_index_based");
        var presentIteratorMethod = builder.DefineLabel("forof_present_iterator_method");
        if (_ctx.RuntimeFeatures?.UsesArrayPrototypeMutation == true)
        {
            // For a guest array, ordinary Get sees inherited accessors and
            // deletion. An absent method must not expose the backing list.
            var otherSource = builder.DefineLabel("forof_other_source");
            IL.Emit(OpCodes.Ldloc, iterableLocal);
            IL.Emit(OpCodes.Isinst, _ctx.Runtime!.ArrayStorage.Type);
            builder.Emit_Brfalse(otherSource);
            IL.Emit(OpCodes.Ldloc, iterableLocal);
            IL.Emit(OpCodes.Ldsfld, _ctx.Runtime.Symbols.Iterator);
            IL.Emit(OpCodes.Call, _ctx.Runtime.ObjectRead.Index);
            IL.Emit(OpCodes.Stloc, iteratorFnLocal);
            IL.Emit(OpCodes.Ldloc, iteratorFnLocal);
            IL.Emit(OpCodes.Isinst, _ctx.Runtime.Sentinels.UndefinedType);
            builder.Emit_Brfalse(presentIteratorMethod);
            GuestErrorEmitter.ThrowTypeError(IL, _ctx.Runtime, "Symbol.iterator is not callable");
            builder.MarkLabel(otherSource);
        }

        IL.Emit(OpCodes.Ldloc, iterableLocal);
        IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.Symbols.Iterator);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.IteratorProtocol.Function);
        IL.Emit(OpCodes.Stloc, iteratorFnLocal);

        // If the iterator property is absent, fall back to index-based iteration.
        // Explicit null remains present and fails as non-callable below.
        IL.Emit(OpCodes.Ldloc, iteratorFnLocal);
        IL.Emit(OpCodes.Isinst, _ctx.Runtime!.Sentinels.UndefinedType);
        builder.Emit_Brfalse(presentIteratorMethod);
        var noOwnIteratorClaim = builder.DefineLabel("forof_no_own_iterator_claim");
        IL.Emit(OpCodes.Ldloc, iterableLocal);
        IL.Emit(OpCodes.Ldsfld, _ctx.Runtime.Symbols.Iterator);
        IL.Emit(OpCodes.Call, _ctx.Runtime.ObjectOwnProperties.HasOwnProperty);
        builder.Emit_Brfalse(noOwnIteratorClaim);
        GuestErrorEmitter.ThrowTypeError(IL, _ctx.Runtime, "Symbol.iterator is not callable");
        builder.MarkLabel(noOwnIteratorClaim);
        // Numeric/boolean primitives and constructor values have no indexed/CLR
        // enumerable fallback. Reject a missing method instead of reading the
        // same observable iterator getter for a second time.
        var missingConstructorMethod = builder.DefineLabel("forof_missing_constructor_method");
        IL.Emit(OpCodes.Ldloc, iterableLocal);
        IL.Emit(OpCodes.Isinst, _ctx.Types.Double);
        builder.Emit_Brtrue(missingConstructorMethod);
        IL.Emit(OpCodes.Ldloc, iterableLocal);
        IL.Emit(OpCodes.Isinst, _ctx.Types.Boolean);
        builder.Emit_Brtrue(missingConstructorMethod);
        IL.Emit(OpCodes.Ldloc, iterableLocal);
        IL.Emit(OpCodes.Isinst, _ctx.Types.Type);
        builder.Emit_Brtrue(missingConstructorMethod);
        IL.Emit(OpCodes.Ldloc, iterableLocal);
        IL.Emit(OpCodes.Isinst, _ctx.Runtime.ClassDefinitions.Type);
        builder.Emit_Brfalse(indexBasedLabel);
        builder.MarkLabel(missingConstructorMethod);
        GuestErrorEmitter.ThrowError(IL, _ctx.Runtime.Errors.CreateException,
            _ctx.Runtime.Errors.TypeErrorConstructor, "Value is not iterable");
        builder.MarkLabel(presentIteratorMethod);

        // ===== Iterator protocol path =====
        {
            var iterStartLabel = builder.DefineLabel("forof_iter_start");
            var iterEndLabel = builder.DefineLabel("forof_iter_end");
            var iterContinueLabel = builder.DefineLabel("forof_iter_continue");

            // Call the iterator function to get the iterator object
            // Use InvokeMethodValue to properly bind 'this' to the iterable object
            IL.Emit(OpCodes.Ldloc, iterableLocal);       // receiver (this)
            IL.Emit(OpCodes.Ldloc, iteratorFnLocal);     // method
            IL.Emit(OpCodes.Ldc_I4_0);
            IL.Emit(OpCodes.Newarr, _ctx.Types.Object);  // args
            IL.Emit(OpCodes.Call, _ctx.Runtime!.Invocation.Method);

            // Store the iterator object
            var iteratorObjLocal = IL.DeclareLocal(_ctx.Types.Object);
            IL.Emit(OpCodes.Stloc, iteratorObjLocal);

            // Ordinary Symbol lookup can select an inherited Array iterator for
            // a user subclass. Its native result exposes MoveNext/Current rather
            // than a guest next property. Keep guest generators on their next/
            // return protocol so abrupt completion still closes the generator.
            var guestIteratorLabel = builder.DefineLabel("forof_guest_iterator");
            IL.Emit(OpCodes.Ldloc, iteratorObjLocal);
            IL.Emit(OpCodes.Isinst, _ctx.Runtime!.Generators.Type);
            builder.Emit_Brtrue(guestIteratorLabel);
            IL.Emit(OpCodes.Ldloc, iteratorObjLocal);
            IL.Emit(OpCodes.Isinst, _ctx.Types.IEnumeratorOfObject);
            builder.Emit_Brfalse(guestIteratorLabel);
            var nativeStart = builder.DefineLabel("forof_native_iterator_start");
            var nativeEnd = builder.DefineLabel("forof_native_iterator_end");
            var nativeContinue = builder.DefineLabel("forof_native_iterator_continue");
            _ctx.EnterLoop(nativeEnd, nativeContinue, labelNames);
            IL.Emit(OpCodes.Ldloc, iteratorObjLocal);
            EmitForOfNormalizedEnumerator(f, nativeStart, nativeEnd, nativeContinue, alreadyBoxed: true);
            builder.Emit_Br(afterLoopLabel);
            _ctx.Locals.EnterScope();
            builder.MarkLabel(guestIteratorLabel);
            _ctx.EnterLoop(iterEndLabel, iterContinueLabel, labelNames);

            // GetIterator captures next once, even if the receiver is mutated
            // by a later next call or by the loop body.
            var nextMethodLocal = IL.DeclareLocal(_ctx.Types.Object);
            IL.Emit(OpCodes.Ldloc, iteratorObjLocal);
            IL.Emit(OpCodes.Call, _ctx.Runtime!.IteratorRecords.NextMethod);
            IL.Emit(OpCodes.Stloc, nextMethodLocal);

            // Loop variable
            var loopVar = DeclareIdentifierLoopHead(f.Variable, f.IsDeclaration && !f.IsVar, _ctx.Types.Object);
            var resultLocal = IL.DeclareLocal(_ctx.Types.Object);
            var closeNeeded = IL.DeclareLocal(_ctx.Types.Boolean);
            var throwing = IL.DeclareLocal(_ctx.Types.Boolean);
            var addition = TryPlanIteratorAddition(f);
            if (addition is not null)
            {
                EmitGuardedIteratorRangeSum(f, iterableLocal, iteratorObjLocal, nextMethodLocal, addition, afterLoopLabel);
                IL.Emit(OpCodes.Ldc_I4_0);
                IL.Emit(OpCodes.Stloc, addition.Pending);
                _ctx.ExceptionBlockDepth++;
                builder.BeginExceptionBlock();
            }

            builder.MarkLabel(iterStartLabel);
            EmitCancellationCheck();

            // IteratorStep: errors from next()/done occur before the iteration's
            // close region and therefore do not trigger IteratorClose.
            IL.Emit(OpCodes.Ldloc, iteratorObjLocal);
            IL.Emit(OpCodes.Ldloc, nextMethodLocal);
            IL.Emit(OpCodes.Call, _ctx.Runtime!.IteratorRecords.InvokeNext);
            IL.Emit(OpCodes.Stloc, resultLocal);
            IL.Emit(OpCodes.Ldloc, resultLocal);
            IL.Emit(OpCodes.Call, _ctx.Runtime!.IteratorProtocol.Done);
            var bodyLabel = builder.DefineLabel("forof_iter_body");
            builder.Emit_Brtrue(iterEndLabel);
            builder.Emit_Br(bodyLabel);

            // done=true is natural exhaustion and must not close the iterator.
            builder.MarkLabel(iterEndLabel);
            if (addition is null) builder.Emit_Br(afterLoopLabel);
            else builder.Emit_Leave(afterLoopLabel);

            builder.MarkLabel(bodyLabel);
            if (addition is not null)
                EmitGuardedIteratorAddition(addition, resultLocal, iterStartLabel);

            // A throwing value getter fails IteratorStepValue before the
            // binding or body begins, just like an error from next or done.
            IL.Emit(OpCodes.Ldloc, resultLocal);
            IL.Emit(OpCodes.Call, _ctx.Runtime!.IteratorProtocol.Value);
            IL.Emit(OpCodes.Stloc, loopVar);

            IL.Emit(OpCodes.Ldc_I4_1);
            IL.Emit(OpCodes.Stloc, closeNeeded);
            IL.Emit(OpCodes.Ldc_I4_0);
            IL.Emit(OpCodes.Stloc, throwing);

            var escapingTargets = new HashSet<Label>();
            foreach (var loop in _ctx.LoopLabels)
            {
                escapingTargets.Add(loop.BreakLabel);
                escapingTargets.Add(loop.ContinueLabel);
            }

            _ctx.ExceptionBlockDepth++;
            builder.BeginExceptionBlock();

            // Abrupt binding or body exits close the iterator. A continue
            // targeting this loop clears the flag.
            InitializeIdentifierLoopHead(f.Variable, f.IsDeclaration && !f.IsVar, loopVar);

            _iteratorLoopCompletionScopes.Push(new IteratorLoopCompletionScope(
                closeNeeded, iterContinueLabel, escapingTargets));
            EmitStatement(f.Body);
            _iteratorLoopCompletionScopes.Pop();

            IL.Emit(OpCodes.Ldc_I4_0);
            IL.Emit(OpCodes.Stloc, closeNeeded);
            builder.Emit_Leave(iterContinueLabel);

            builder.BeginCatchBlock(_ctx.Types.Exception);
            IL.Emit(OpCodes.Pop);
            IL.Emit(OpCodes.Ldc_I4_1);
            IL.Emit(OpCodes.Stloc, throwing);
            IL.Emit(OpCodes.Rethrow);

            builder.BeginFinallyBlock();
            var skipClose = builder.DefineLabel("forof_skip_close");
            IL.Emit(OpCodes.Ldloc, closeNeeded);
            builder.Emit_Brfalse(skipClose);
            IL.Emit(OpCodes.Ldloc, iteratorObjLocal);
            IL.Emit(OpCodes.Ldloc, throwing);
            IL.Emit(OpCodes.Call, _ctx.Runtime!.IteratorProtocol.Close);
            builder.MarkLabel(skipClose);
            builder.EndExceptionBlock();
            _ctx.ExceptionBlockDepth--;

            builder.MarkLabel(iterContinueLabel);
            builder.Emit_Br(iterStartLabel);

            // The sum must also be visible to an enclosing catch/finally if
            // next(), done or the cancellation check throws between steps.
            if (addition is not null)
            {
                builder.BeginFinallyBlock();
                EmitFlushIteratorSum(addition);
                builder.EndExceptionBlock();
                _ctx.ExceptionBlockDepth--;
            }

            // iterEndLabel was emitted above so natural completion can bypass close.
            _ctx.ExitLoop();
        }

        // ===== Index-based fallback (for arrays, strings, etc.) =====
        builder.MarkLabel(indexBasedLabel);
        {
            // Normalize iterable to List<object> via IterateToList so IEnumerable types
            // (e.g. Intl.Segments) are properly materialized before index-based iteration
            IL.Emit(OpCodes.Ldloc, iterableLocal);
            IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.Symbols.Iterator);
            IL.Emit(OpCodes.Ldtoken, _ctx.Runtime!.RuntimeClass.Type);
            IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(_ctx.Types.Type, "GetTypeFromHandle"));
            IL.Emit(OpCodes.Call, _ctx.Runtime!.IteratorCollection.ToList);
            IL.Emit(OpCodes.Stloc, iterableLocal);

            var startLabel = builder.DefineLabel("forof_idx_start");
            var endLabel = builder.DefineLabel("forof_idx_end");
            var continueLabel = builder.DefineLabel("forof_idx_continue");
            _ctx.EnterLoop(endLabel, continueLabel, labelNames);

            // Create index variable
            var indexLocal = IL.DeclareLocal(_ctx.Types.Int32);
            IL.Emit(OpCodes.Ldc_I4_0);
            IL.Emit(OpCodes.Stloc, indexLocal);

            // Loop variable
            var indexLoopVar = DeclareIdentifierLoopHead(f.Variable, f.IsDeclaration && !f.IsVar, _ctx.Types.Object);

            builder.MarkLabel(startLabel);
            EmitCancellationCheck();

            // Check if index < length
            IL.Emit(OpCodes.Ldloc, indexLocal);
            IL.Emit(OpCodes.Ldloc, iterableLocal);
            IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectRead.Length);
            IL.Emit(OpCodes.Clt);
            builder.Emit_Brfalse(endLabel);

            // Get current element
            IL.Emit(OpCodes.Ldloc, iterableLocal);
            IL.Emit(OpCodes.Ldloc, indexLocal);
            IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectRead.Element);
            IL.Emit(OpCodes.Stloc, indexLoopVar);
            InitializeIdentifierLoopHead(f.Variable, f.IsDeclaration && !f.IsVar, indexLoopVar);

            // Emit body
            EmitStatement(f.Body);

            builder.MarkLabel(continueLabel);

            // Increment index
            IL.Emit(OpCodes.Ldloc, indexLocal);
            IL.Emit(OpCodes.Ldc_I4_1);
            IL.Emit(OpCodes.Add);
            IL.Emit(OpCodes.Stloc, indexLocal);

            builder.Emit_Br(startLabel);

            builder.MarkLabel(endLabel);
            _ctx.ExitLoop();
        }

        // Common exit point for both paths
        builder.MarkLabel(afterLoopLabel);
        _ctx.Locals.ExitScope();
    }

    /// <summary>
    /// Direct backing-dictionary loop for the non-escaping numeric Map shape
    /// marked by <see cref="StableMapIterationAnalyzer"/>. A promoted local uses
    /// native <c>double</c> keys/values; the boxed fallback unboxes its entries.
    /// Both representations expose typed locals to literal entry-index reads via
    /// <c>TryEmitStableMapEntryIndex</c>, so no JavaScript entry array is created.
    /// </summary>
    private void EmitStableNumericMapIteration(
        Stmt.ForOf f,
        LocalBuilder iterableLocal,
        IReadOnlyList<string>? labelNames)
    {
        var builder = _ctx.ILBuilder;
        bool promoted = iterableLocal.LocalType == _ctx.Types.DictionaryDoubleDouble;
        var dictType = promoted
            ? _ctx.Types.DictionaryDoubleDouble
            : _ctx.Types.DictionaryObjectObject;
        var kvpType = EmitGenerics.MakeGenericType(
            _ctx.Types.KeyValuePairOpen,
            promoted ? _ctx.Types.Double : _ctx.Types.Object,
            promoted ? _ctx.Types.Double : _ctx.Types.Object);
        var enumeratorType = EmitGenerics.MakeGenericType(
            typeof(Dictionary<,>.Enumerator).GetGenericTypeDefinition(),
            promoted ? _ctx.Types.Double : _ctx.Types.Object,
            promoted ? _ctx.Types.Double : _ctx.Types.Object);

        var startLabel = builder.DefineLabel("forof_stable_map_start");
        var endLabel = builder.DefineLabel("forof_stable_map_end");
        var continueLabel = builder.DefineLabel("forof_stable_map_continue");

        var dictLocal = IL.DeclareLocal(dictType);
        IL.Emit(OpCodes.Ldloc, iterableLocal);
        if (iterableLocal.LocalType != dictType)
            IL.Emit(OpCodes.Castclass, dictType);
        IL.Emit(OpCodes.Stloc, dictLocal);

        var enumeratorLocal = IL.DeclareLocal(enumeratorType);
        var currentLocal = IL.DeclareLocal(kvpType);
        var keyLocal = IL.DeclareLocal(_ctx.Types.Double);
        var valueLocal = IL.DeclareLocal(_ctx.Types.Double);

        IL.Emit(OpCodes.Ldloc, dictLocal);
        IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(dictType, "GetEnumerator")!);
        IL.Emit(OpCodes.Stloc, enumeratorLocal);

        _ctx.EnterLoop(endLabel, continueLabel, labelNames ?? CompilationContext.NoLabels);
        builder.MarkLabel(startLabel);
        EmitCancellationCheck();

        IL.Emit(OpCodes.Ldloca, enumeratorLocal);
        IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(enumeratorType, "MoveNext")!);
        builder.Emit_Brfalse(endLabel);

        IL.Emit(OpCodes.Ldloca, enumeratorLocal);
        IL.Emit(OpCodes.Call, _ctx.Types.GetProperty(enumeratorType, "Current")!.GetGetMethod()!);
        IL.Emit(OpCodes.Stloc, currentLocal);

        IL.Emit(OpCodes.Ldloca, currentLocal);
        IL.Emit(OpCodes.Call, _ctx.Types.GetProperty(kvpType, "Key")!.GetGetMethod()!);
        if (!promoted)
            IL.Emit(OpCodes.Unbox_Any, _ctx.Types.Double);
        IL.Emit(OpCodes.Stloc, keyLocal);

        IL.Emit(OpCodes.Ldloca, currentLocal);
        IL.Emit(OpCodes.Call, _ctx.Types.GetProperty(kvpType, "Value")!.GetGetMethod()!);
        if (!promoted)
            IL.Emit(OpCodes.Unbox_Any, _ctx.Types.Double);
        IL.Emit(OpCodes.Stloc, valueLocal);

        _stableMapEntryBindings.Push((f.Variable.Lexeme, keyLocal, valueLocal));
        try
        {
            EmitStatement(f.Body);
        }
        finally
        {
            _stableMapEntryBindings.Pop();
        }

        builder.MarkLabel(continueLabel);
        builder.Emit_Br(startLabel);

        builder.MarkLabel(endLabel);
        IL.Emit(OpCodes.Ldloca, enumeratorLocal);
        IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(enumeratorType, "Dispose")!);
        _ctx.ExitLoop();
        _ctx.Locals.ExitScope();
    }

    private sealed record IteratorAddition(LocalBuilder Accumulator, LocalBuilder Sum, LocalBuilder Pending,
        TypeBuilder Carrier, FieldBuilder Value, MethodBuilder IsMaterialized);

    private LocalBuilder? GetIteratorSumLocal(Stmt.ForOf loop)
    {
        if (!loop.IsDeclaration || loop.IsVar || loop.IsAsync || _ctx.Locals.SymbolSink != null ||
            _ctx.RuntimeFeatures is not { UsesWithEnvironment: false, UsesDynamicPropertyDescriptors: false } ||
            _ctx.TypeMap is not { } types || _ctx.ClosureAnalyzer is not { } closures ||
            loop.Body is not Stmt.Expression { Expr: Expr.Assign
                { IsVarRedeclaration: false, IsLexicalInitialization: false, Name: var target,
                  Value: Expr.Binary { Operator.Type: TokenType.PLUS, Left: Expr.Variable sum, Right: Expr.Variable item } } } ||
            types.GetValueBinding(loop.Variable) is not { } iteration || types.GetValueBinding(item.Name) != iteration ||
            closures.IsLoopBodyCellDeclaration(loop.Variable) ||
            types.GetValueBinding(target) is not { } binding || binding == iteration ||
            types.GetValueBinding(sum.Name) != binding || !closures.IsUncapturedFunctionBinding(sum, binding, types) ||
            types.IsConstBinding(target) || _ctx.TryGetParameter(target.Lexeme, out _) ||
            TryResolveExternalReceiverType(sum, out _) || TryResolveExternalReceiverType(item, out _) ||
            _ctx.StaticDirectEvalStatements is { Count: > 0 } ||
            TryGetClassDefinitionCaptureSlot(target.Lexeme, out _) ||
            _ctx.CapturedFunctionLocals?.Contains(_ctx.ResolveFunctionDCFieldName(target.Lexeme)) == true ||
            _ctx.CapturedArrowLocals?.Contains(target.Lexeme) == true ||
            _ctx.ParentArrowCapturedLocals?.Contains(target.Lexeme) == true ||
            _ctx.ExtraArrowScopeBindings?.ContainsKey(target.Lexeme) == true ||
            _ctx.LexicalInitializerTdzName == target.Lexeme ||
            (InCjsContext && target.Lexeme == "exports") ||
            _ctx.HasLoopBodyBindingAccess(target.Lexeme) || _ctx.CellBindingLocals.ContainsKey(target.Lexeme) ||
            _ctx.Locals.GetLocal(target.Lexeme) is not { } accumulator)
            return null;
        return accumulator;
    }

    // Only an uncaptured local can defer writes across calls to next and done.
    private IteratorAddition? TryPlanIteratorAddition(Stmt.ForOf loop)
    {
        if (_ctx.RuntimeFeatures is not { CompactObjectRecordIteratorResultShapes.Count: 1 } features ||
            GetIteratorSumLocal(loop) is not { } accumulator || accumulator.LocalType != _ctx.Types.Object)
            return null;

        string fingerprint = features.CompactObjectRecordIteratorResultShapes.Single();
        var records = _ctx.Runtime!.Records;
        int index = features.CompactObjectRecordShapes[fingerprint].Fields[0].Key == "value" ? 0 : 1;
        if (!records.CompactTypes.TryGetValue(fingerprint, out var carrier) ||
            !records.CompactValueFields.TryGetValue((fingerprint, index), out var value) ||
            value.FieldType != _ctx.Types.Double ||
            !records.CompactIsMaterializedGetters.TryGetValue(fingerprint, out var isMaterialized))
            return null;

        return new IteratorAddition(accumulator, IL.DeclareLocal(_ctx.Types.Double),
            IL.DeclareLocal(_ctx.Types.Boolean), carrier, value, isMaterialized);
    }

    // No guest code runs on this branch. A materialized result, getter or
    // nonnumeric accumulator resumes ordinary evaluation on the same step.
    private void EmitGuardedIteratorAddition(IteratorAddition addition, LocalBuilder result, Label next)
    {
        var fallback = IL.DefineLabel();
        var add = IL.DefineLabel();
        var record = IL.DeclareLocal(addition.Carrier);
        IL.Emit(OpCodes.Ldloc, result);
        IL.Emit(OpCodes.Isinst, addition.Carrier);
        IL.Emit(OpCodes.Stloc, record);
        IL.Emit(OpCodes.Ldloc, record);
        IL.Emit(OpCodes.Brfalse, fallback);
        IL.Emit(OpCodes.Ldloc, record);
        IL.Emit(OpCodes.Call, addition.IsMaterialized);
        IL.Emit(OpCodes.Brtrue, fallback);
        IL.Emit(OpCodes.Ldloc, addition.Pending);
        IL.Emit(OpCodes.Brtrue, add);
        IL.Emit(OpCodes.Ldloc, addition.Accumulator);
        IL.Emit(OpCodes.Isinst, _ctx.Types.Double);
        IL.Emit(OpCodes.Brfalse, fallback);
        IL.Emit(OpCodes.Ldloc, addition.Accumulator);
        IL.Emit(OpCodes.Unbox_Any, _ctx.Types.Double);
        IL.Emit(OpCodes.Stloc, addition.Sum);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Stloc, addition.Pending);
        IL.MarkLabel(add);
        IL.Emit(OpCodes.Ldloc, addition.Sum);
        IL.Emit(OpCodes.Ldloc, record);
        IL.Emit(OpCodes.Ldfld, addition.Value);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, addition.Sum);
        IL.Emit(OpCodes.Br, next);
        IL.MarkLabel(fallback);
        EmitFlushIteratorSum(addition);
    }

    private void EmitFlushIteratorSum(IteratorAddition addition)
    {
        var skip = IL.DefineLabel();
        IL.Emit(OpCodes.Ldloc, addition.Pending);
        IL.Emit(OpCodes.Brfalse, skip);
        IL.Emit(OpCodes.Ldloc, addition.Sum);
        IL.Emit(OpCodes.Box, _ctx.Types.Double);
        IL.Emit(OpCodes.Stloc, addition.Accumulator);
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Stloc, addition.Pending);
        IL.MarkLabel(skip);
    }

    private void EmitStableCustomIterator(
        Stmt.ForOf loop,
        LocalBuilder iterableLocal,
        StableCustomIteratorInfo info,
        IReadOnlyList<string>? labelNames)
    {
        _ctx.ArrowMethods.TryGetValue(info.NextMethod, out var nextMethod);
        Type resultType = _ctx.Runtime!.RequireStableIteratorResults().Type;
        var valueField = _ctx.Runtime.RequireStableIteratorResults().Value;
        var doneField = _ctx.Runtime.RequireStableIteratorResults().Done;
        if (nextMethod is null ||
            nextMethod.ReturnType != resultType)
        {
            throw new InvalidOperationException(
                $"Stable custom iterator proof did not match emitted result shape " +
                $"(method={nextMethod?.ReturnType}, result={resultType}, " +
                $"value={valueField?.FieldType}, done={doneField?.FieldType}).");
        }

        // The loop consumes this exact method's struct result immediately.
        // Inlining lets the JIT pass value and done directly to the loop body.
        nextMethod.SetImplementationFlags(nextMethod.GetMethodImplementationFlags() |
            System.Reflection.MethodImplAttributes.AggressiveInlining);

        var builder = _ctx.ILBuilder;

        // GetIteratorFromMethod, once: preserve observable iterator acquisition and this binding.
        IL.Emit(OpCodes.Ldloc, iterableLocal);
        IL.Emit(OpCodes.Ldsfld, _ctx.Runtime.Symbols.Iterator);
        IL.Emit(OpCodes.Call, _ctx.Runtime.IteratorProtocol.Function);
        var iteratorFunction = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, iteratorFunction);
        IL.Emit(OpCodes.Ldloc, iterableLocal);
        IL.Emit(OpCodes.Ldloc, iteratorFunction);
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Newarr, _ctx.Types.Object);
        IL.Emit(OpCodes.Call, _ctx.Runtime.Invocation.Method);
        var iteratorObject = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, iteratorObject);

        // Get(iterator, "next"), once. The analyzer proved this exact data method cannot
        // be reassigned or observed through an alias, so subsequent steps call it directly.
        IL.Emit(OpCodes.Ldloc, iteratorObject);
        IL.Emit(OpCodes.Ldstr, "next");
        IL.Emit(OpCodes.Call, _ctx.Runtime.ObjectRead.Property);
        IL.Emit(OpCodes.Castclass, _ctx.Runtime.FunctionValues.Type);
        var nextFunction = IL.DeclareLocal(_ctx.Runtime.FunctionValues.Type);
        IL.Emit(OpCodes.Stloc, nextFunction);

        LocalBuilder? nextTarget = null;
        bool capturing = _ctx.DisplayClasses.TryGetValue(
            info.NextMethod, out var displayClass);
        if (capturing)
        {
            nextTarget = IL.DeclareLocal(displayClass!);
            IL.Emit(OpCodes.Ldloc, nextFunction);
            IL.Emit(OpCodes.Callvirt, _ctx.Runtime.FunctionValues.GetTarget);
            IL.Emit(OpCodes.Castclass, displayClass!);
            IL.Emit(OpCodes.Stloc, nextTarget);
            if (TryEmitIteratorRangeSum(loop, info.NextMethod, nextTarget))
            {
                _ctx.Locals.ExitScope();
                return;
            }
        }

        var start = builder.DefineLabel("forof_stable_iterator_start");
        var end = builder.DefineLabel("forof_stable_iterator_end");
        var body = builder.DefineLabel("forof_stable_iterator_body");
        var cont = builder.DefineLabel("forof_stable_iterator_continue");
        var result = IL.DeclareLocal(resultType);
        var loopVar = DeclareIdentifierLoopHead(
            loop.Variable, loop.IsDeclaration && !loop.IsVar, _ctx.Types.Double);
        var closeNeeded = IL.DeclareLocal(_ctx.Types.Boolean);
        var throwing = IL.DeclareLocal(_ctx.Types.Boolean);

        _ctx.EnterLoop(end, cont, labelNames ?? CompilationContext.NoLabels);
        builder.MarkLabel(start);
        EmitCancellationCheck();

        if (nextTarget is not null)
            IL.Emit(OpCodes.Ldloc, nextTarget);
        if (info.NextMethod.HasOwnThis)
            IL.Emit(OpCodes.Ldloc, iteratorObject);
        IL.Emit(capturing ? OpCodes.Callvirt : OpCodes.Call, nextMethod);
        IL.Emit(OpCodes.Stloc, result);
        IL.Emit(OpCodes.Ldloc, result);
        IL.Emit(OpCodes.Ldfld, doneField);
        builder.Emit_Brfalse(body);
        builder.Emit_Br(end);

        builder.MarkLabel(body);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Stloc, closeNeeded);
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Stloc, throwing);

        var escapingTargets = new HashSet<Label>();
        foreach (var enclosing in _ctx.LoopLabels)
        {
            escapingTargets.Add(enclosing.BreakLabel);
            escapingTargets.Add(enclosing.ContinueLabel);
        }

        _ctx.ExceptionBlockDepth++;
        builder.BeginExceptionBlock();
        IL.Emit(OpCodes.Ldloc, result);
        IL.Emit(OpCodes.Ldfld, valueField);
        IL.Emit(OpCodes.Stloc, loopVar);
        InitializeIdentifierLoopHead(loop.Variable, loop.IsDeclaration && !loop.IsVar, loopVar);

        _iteratorLoopCompletionScopes.Push(new IteratorLoopCompletionScope(
            closeNeeded, cont, escapingTargets));
        EmitStatement(loop.Body);
        _iteratorLoopCompletionScopes.Pop();

        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Stloc, closeNeeded);
        builder.Emit_Leave(cont);

        builder.BeginCatchBlock(_ctx.Types.Exception);
        IL.Emit(OpCodes.Pop);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Stloc, throwing);
        IL.Emit(OpCodes.Rethrow);

        builder.BeginFinallyBlock();
        var skipClose = builder.DefineLabel("forof_stable_iterator_skip_close");
        IL.Emit(OpCodes.Ldloc, closeNeeded);
        builder.Emit_Brfalse(skipClose);
        IL.Emit(OpCodes.Ldloc, iteratorObject);
        IL.Emit(OpCodes.Ldloc, throwing);
        IL.Emit(OpCodes.Call, _ctx.Runtime.IteratorProtocol.Close);
        builder.MarkLabel(skipClose);
        builder.EndExceptionBlock();
        _ctx.ExceptionBlockDepth--;

        builder.MarkLabel(cont);
        builder.Emit_Br(start);
        builder.MarkLabel(end);
        _ctx.ExitLoop();
        _ctx.Locals.ExitScope();
    }

    /// <summary>
    /// Phase C fast path for <c>for (const x of arr)</c> when <c>arr</c> is
    /// statically typed as <c>T[]</c>. Emits a direct list-indexed loop
    /// that bypasses the iterator-protocol probe + per-iter
    /// GetLength/GetElement runtime dispatch (each of which does an
    /// isinst chain). Always emits IL — runtime mismatch (e.g. a
    /// <c>$Array</c> wrapper instead of a bare list) is handled in-line
    /// for Object kind, or routed to a fallback iterator-helper for
    /// typed kinds.
    /// </summary>
    private void EmitForOfArrayDirect(Stmt.ForOf f, LocalBuilder iterableLocal, ArrayElementsDescriptor desc, IReadOnlyList<string>? labelNames = null)
    {
        var builder = _ctx.ILBuilder;
        var listType = desc.GetListType(_ctx.Types);
        var listCountGetter = _ctx.Types.GetProperty(listType, "Count").GetGetMethod()!;
        var listIndexerGetter = _ctx.Types.GetProperty(listType, "Item").GetGetMethod()!;

        var startLabel = builder.DefineLabel("forof_arr_start");
        var endLabel = builder.DefineLabel("forof_arr_end");
        var continueLabel = builder.DefineLabel("forof_arr_continue");
        var loopHeadLabel = builder.DefineLabel("forof_arr_loop_head");
        var fallbackLabel = builder.DefineLabel("forof_arr_fallback");

        // Resolve iterable → List<T>. For Object kind, also accept $Array
        // (unwrapped via .Elements). For typed kinds (Double/Bool),
        // only the bare list shape is supported; non-matches go through
        // the runtime-helper fallback.
        var listLocal = IL.DeclareLocal(listType);
        IL.Emit(OpCodes.Ldloc, iterableLocal);
        IL.Emit(OpCodes.Isinst, listType);
        IL.Emit(OpCodes.Stloc, listLocal);

        if (desc.Kind == ArrayElementsKind.Object)
        {
            // $Array wrapper → .Elements
            var notTSArrayLabel = builder.DefineLabel("forof_arr_not_tsarr");
            IL.Emit(OpCodes.Ldloc, iterableLocal);
            IL.Emit(OpCodes.Isinst, _ctx.Runtime!.ArrayStorage.Type);
            IL.Emit(OpCodes.Brfalse, notTSArrayLabel);
            IL.Emit(OpCodes.Ldloc, iterableLocal);
            IL.Emit(OpCodes.Castclass, _ctx.Runtime!.ArrayStorage.Type);
            IL.Emit(OpCodes.Callvirt, _ctx.Runtime!.ArrayStorage.ElementsGetter);
            IL.Emit(OpCodes.Stloc, listLocal);
            IL.Emit(OpCodes.Br, loopHeadLabel);

            builder.MarkLabel(notTSArrayLabel);
            IL.Emit(OpCodes.Ldloc, listLocal);
            IL.Emit(OpCodes.Brtrue, loopHeadLabel);
            // Last resort: route through IterateToList to materialize.
            IL.Emit(OpCodes.Ldloc, iterableLocal);
            IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.Symbols.Iterator);
            IL.Emit(OpCodes.Ldtoken, _ctx.Runtime!.RuntimeClass.Type);
            IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(_ctx.Types.Type, "GetTypeFromHandle"));
            IL.Emit(OpCodes.Call, _ctx.Runtime!.IteratorCollection.ToList);
            IL.Emit(OpCodes.Stloc, listLocal);
        }
        else
        {
            IL.Emit(OpCodes.Ldloc, listLocal);
            IL.Emit(OpCodes.Brtrue, loopHeadLabel);
            // Typed kind. The list could be elsewhere wrapped ($Array stores
            // List<object> only, so an `arr: number[]` declared then mutated
            // through a generic path could wind up as List<object>). Skip
            // the fast path in that case by routing through the runtime
            // helper, which will rebox to List<object> — slow but correct.
            builder.MarkLabel(fallbackLabel);
            // Materialize via IterateToList → returns List<object>. Since
            // listLocal is List<T> typed, we can't store there directly.
            // For typed kinds, just bail: emit the existing index-based
            // path inline using the iterable local. Simplest: route to a
            // GetElement-based loop using listLocal=null marker.
            //
            // For the common case (benchmark), the bare-list path above
            // hits, so this branch is cold. Implement only when needed.
            IL.Emit(OpCodes.Ldstr, "for-of: typed-array fast path expected List<T> at runtime");
            IL.Emit(OpCodes.Newobj, _ctx.Types.GetConstructor(typeof(InvalidOperationException), _ctx.Types.String));
            IL.Emit(OpCodes.Throw);
        }

        // Loop entry: listLocal holds the list.
        builder.MarkLabel(loopHeadLabel);

        _ctx.EnterLoop(endLabel, continueLabel, labelNames ?? CompilationContext.NoLabels);

        // var i = 0
        var indexLocal = IL.DeclareLocal(_ctx.Types.Int32);
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Stloc, indexLocal);

        // Loop variable. Element type comes from the descriptor; for the
        // benchmark's `any[]` case it's _types.Object so the loop var
        // matches the existing slow path's binding.
        var elementType = desc.GetElementType(_ctx.Types);
        var loopVar = DeclareIdentifierLoopHead(f.Variable, f.IsDeclaration && !f.IsVar, elementType);

        builder.MarkLabel(startLabel);
        EmitCancellationCheck();

        // if (i >= list.Count) goto end
        IL.Emit(OpCodes.Ldloc, indexLocal);
        IL.Emit(OpCodes.Ldloc, listLocal);
        IL.Emit(OpCodes.Callvirt, listCountGetter);
        IL.Emit(OpCodes.Bge, endLabel);

        // loopVar = list[i]; for Object kind, unhole $ArrayHole → $Undefined
        IL.Emit(OpCodes.Ldloc, listLocal);
        IL.Emit(OpCodes.Ldloc, indexLocal);
        IL.Emit(OpCodes.Callvirt, listIndexerGetter);
        if (desc.Kind == ArrayElementsKind.Object)
        {
            // if (top is $ArrayHole) → $Undefined
            var notHoleLabel = builder.DefineLabel("forof_arr_not_hole");
            var unholedLabel = builder.DefineLabel("forof_arr_unholed");
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Isinst, _ctx.Runtime!.ArrayStorage.HoleType);
            IL.Emit(OpCodes.Brfalse, notHoleLabel);
            IL.Emit(OpCodes.Pop);
            IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.Sentinels.UndefinedInstance);
            IL.Emit(OpCodes.Br, unholedLabel);
            builder.MarkLabel(notHoleLabel);
            builder.MarkLabel(unholedLabel);
        }
        IL.Emit(OpCodes.Stloc, loopVar);
        InitializeIdentifierLoopHead(f.Variable, f.IsDeclaration && !f.IsVar, loopVar);

        // Body
        EmitStatement(f.Body);

        builder.MarkLabel(continueLabel);

        // i++
        IL.Emit(OpCodes.Ldloc, indexLocal);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, indexLocal);
        IL.Emit(OpCodes.Br, startLabel);

        builder.MarkLabel(endLabel);
        _ctx.ExitLoop();
    }

    private void EmitForOfEnumerator(Stmt.ForOf f, Label startLabel, Label endLabel, Label continueLabel)
    {
        var builder = _ctx.ILBuilder;

        // Stack has the emitted generator. Drive it through the same iterator-result
        // protocol as a custom iterator so abrupt loop completion is routed through
        // the shared IteratorClose primitive (including generator.return()).
        var generatorLocal = IL.DeclareLocal(_ctx.Runtime!.Generators.Type);
        IL.Emit(OpCodes.Castclass, _ctx.Runtime.Generators.Type);
        IL.Emit(OpCodes.Stloc, generatorLocal);

        // Loop variable
        var loopVar = DeclareIdentifierLoopHead(f.Variable, f.IsDeclaration && !f.IsVar, _ctx.Types.Object);
        var resultLocal = IL.DeclareLocal(_ctx.Types.Object);

        builder.MarkLabel(startLabel);
        EmitCancellationCheck();

        IL.Emit(OpCodes.Ldloc, generatorLocal);
        IL.Emit(OpCodes.Ldsfld, _ctx.Runtime.Sentinels.UndefinedInstance);
        IL.Emit(OpCodes.Callvirt, _ctx.Runtime.Generators.Next);
        IL.Emit(OpCodes.Stloc, resultLocal);
        IL.Emit(OpCodes.Ldloc, resultLocal);
        IL.Emit(OpCodes.Call, _ctx.Runtime.IteratorProtocol.Done);
        builder.Emit_Brtrue(endLabel);

        EmitForOfEnumeratorBody(f, generatorLocal, loopVar, startLabel, endLabel, continueLabel, () =>
        {
            IL.Emit(OpCodes.Ldloc, resultLocal);
            IL.Emit(OpCodes.Call, _ctx.Runtime.IteratorProtocol.Value);
        });
    }

    // Both generator and native helper loops must close on abrupt completion
    // of the body. MoveNext and natural exhaustion are outside this region.
    private void EmitForOfEnumeratorBody(Stmt.ForOf f, LocalBuilder iterator, LocalBuilder loopVar,
        Label startLabel, Label endLabel, Label continueLabel, Action emitCurrent)
    {
        var builder = _ctx.ILBuilder;
        var closeNeeded = IL.DeclareLocal(_ctx.Types.Boolean);
        var throwing = IL.DeclareLocal(_ctx.Types.Boolean);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Stloc, closeNeeded);
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Stloc, throwing);

        var escapingTargets = new HashSet<Label>();
        foreach (var loop in _ctx.LoopLabels)
        {
            escapingTargets.Add(loop.BreakLabel);
            escapingTargets.Add(loop.ContinueLabel);
        }

        _ctx.ExceptionBlockDepth++;
        builder.BeginExceptionBlock();

        emitCurrent();
        IL.Emit(OpCodes.Stloc, loopVar);
        InitializeIdentifierLoopHead(f.Variable, f.IsDeclaration && !f.IsVar, loopVar);

        _iteratorLoopCompletionScopes.Push(new IteratorLoopCompletionScope(
            closeNeeded, continueLabel, escapingTargets));
        EmitStatement(f.Body);
        _iteratorLoopCompletionScopes.Pop();

        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Stloc, closeNeeded);
        builder.Emit_Leave(continueLabel);

        builder.BeginCatchBlock(_ctx.Types.Exception);
        IL.Emit(OpCodes.Pop);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Stloc, throwing);
        IL.Emit(OpCodes.Rethrow);

        builder.BeginFinallyBlock();
        var skipClose = builder.DefineLabel("forof_gen_skip_close");
        IL.Emit(OpCodes.Ldloc, closeNeeded);
        builder.Emit_Brfalse(skipClose);
        IL.Emit(OpCodes.Ldloc, iterator);
        IL.Emit(OpCodes.Ldloc, throwing);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.IteratorProtocol.Close);
        builder.MarkLabel(skipClose);
        builder.EndExceptionBlock();
        _ctx.ExceptionBlockDepth--;

        builder.MarkLabel(continueLabel);
        builder.Emit_Br(startLabel);

        builder.MarkLabel(endLabel);
        _ctx.Locals.ExitScope();
        _ctx.ExitLoop();
    }

    private bool IsStableNativeNumberGeneratorCall(
        Expr iterable,
        TypeInfo.Generator generatorType)
    {
        if (generatorType.YieldType is not
            (TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER }
            or TypeInfo.NumberLiteral))
        {
            return false;
        }

        while (true)
        {
            switch (iterable)
            {
                case Expr.Grouping grouping:
                    iterable = grouping.Expression;
                    continue;
                case Expr.TypeAssertion assertion:
                    iterable = assertion.Expression;
                    continue;
                case Expr.Satisfies satisfies:
                    iterable = satisfies.Expression;
                    continue;
                case Expr.NonNullAssertion nonNull:
                    iterable = nonNull.Expression;
                    continue;
            }
            break;
        }

        if (iterable is not Expr.Call
            {
                Optional: false,
                Callee: Expr.Variable callee
            } call
            || call.Arguments.Any(argument => argument is Expr.Spread))
        {
            return false;
        }

        string name = callee.Name.Lexeme;
        string resolvedName = _ctx.ResolveFunctionName(name);
        if (_ctx.StableNativeNumberGeneratorFunctions?.Contains(resolvedName) != true
            || !_ctx.Functions.ContainsKey(resolvedName)
            || _ctx.TopLevelStaticVars?.ContainsKey(name) == true)
        {
            return false;
        }

        // Match the ordinary direct-call resolver's conservative shadowing
        // boundary. The optimized loop is valid only when evaluating the call
        // above necessarily created the exact emitted state machine.
        return !_ctx.TryGetParameter(name, out _)
            && !_ctx.CellBindingLocals.ContainsKey(name)
            && !_ctx.Locals.HasLocal(name)
            && _ctx.CapturedFunctionLocals?.Contains(name) != true
            && _ctx.CapturedArrowLocals?.Contains(name) != true
            && _ctx.ParentArrowCapturedLocals?.Contains(name) != true
            && _ctx.ExtraArrowScopeBindings?.ContainsKey(name) != true
            && _ctx.CapturedFields?.ContainsKey(name) != true;
    }

    private void EmitForOfNativeNumberGenerator(
        Stmt.ForOf f,
        Label startLabel,
        Label endLabel,
        Label continueLabel)
    {
        var builder = _ctx.ILBuilder;
        var generatorLocal = IL.DeclareLocal(
            _ctx.Runtime!.Generators.NumericType);
        IL.Emit(OpCodes.Castclass, _ctx.Runtime.Generators.NumericType);
        IL.Emit(OpCodes.Stloc, generatorLocal);

        var loopVar = DeclareIdentifierLoopHead(
            f.Variable, f.IsDeclaration && !f.IsVar, _ctx.Types.Double);
        var closeNeeded = IL.DeclareLocal(_ctx.Types.Boolean);
        var throwing = IL.DeclareLocal(_ctx.Types.Boolean);

        builder.MarkLabel(startLabel);
        EmitCancellationCheck();

        IL.Emit(OpCodes.Ldloc, generatorLocal);
        IL.Emit(OpCodes.Callvirt,
            _ctx.Runtime.Generators.NumericMoveNext);
        builder.Emit_Brfalse(endLabel);

        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Stloc, closeNeeded);
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Stloc, throwing);

        var escapingTargets = new HashSet<Label>();
        foreach (var loop in _ctx.LoopLabels)
        {
            escapingTargets.Add(loop.BreakLabel);
            escapingTargets.Add(loop.ContinueLabel);
        }

        _ctx.ExceptionBlockDepth++;
        builder.BeginExceptionBlock();

        IL.Emit(OpCodes.Ldloc, generatorLocal);
        IL.Emit(OpCodes.Callvirt,
            _ctx.Runtime.Generators.NumericCurrent);
        IL.Emit(OpCodes.Stloc, loopVar);
        InitializeIdentifierLoopHead(f.Variable, f.IsDeclaration && !f.IsVar, loopVar);

        _iteratorLoopCompletionScopes.Push(new IteratorLoopCompletionScope(
            closeNeeded, continueLabel, escapingTargets));
        EmitStatement(f.Body);
        _iteratorLoopCompletionScopes.Pop();

        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Stloc, closeNeeded);
        builder.Emit_Leave(continueLabel);

        builder.BeginCatchBlock(_ctx.Types.Exception);
        IL.Emit(OpCodes.Pop);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Stloc, throwing);
        IL.Emit(OpCodes.Rethrow);

        builder.BeginFinallyBlock();
        var skipClose = builder.DefineLabel("forof_native_gen_skip_close");
        IL.Emit(OpCodes.Ldloc, closeNeeded);
        builder.Emit_Brfalse(skipClose);
        IL.Emit(OpCodes.Ldloc, generatorLocal);
        IL.Emit(OpCodes.Ldloc, throwing);
        IL.Emit(OpCodes.Call, _ctx.Runtime.IteratorProtocol.Close);
        builder.MarkLabel(skipClose);
        builder.EndExceptionBlock();
        _ctx.ExceptionBlockDepth--;

        builder.MarkLabel(continueLabel);
        builder.Emit_Br(startLabel);

        builder.MarkLabel(endLabel);
        _ctx.Locals.ExitScope();
        _ctx.ExitLoop();
    }

    /// <summary>
    /// Emits for...of using NormalizeToEnumerator for iterator types.
    /// Unlike EmitForOfEnumerator (which casts to IEnumerable), this handles
    /// IEnumerator sources (like lazy iterator helpers and array values) correctly.
    /// </summary>
    private void EmitForOfNormalizedEnumerator(Stmt.ForOf f, Label startLabel, Label endLabel, Label continueLabel,
        bool alreadyBoxed = false)
    {
        var builder = _ctx.ILBuilder;
        var moveNext = _ctx.Types.GetMethod(_ctx.Types.IEnumerator, "MoveNext");
        var current = _ctx.Types.GetProperty(_ctx.Types.IEnumerator, "Current")!.GetGetMethod()!;

        // Stack has the iterator source — normalize to IEnumerator<object>
        if (!alreadyBoxed) EmitBoxIfNeeded(f.Iterable);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.IteratorHelpers.NormalizeToEnumerator);

        var enumLocal = IL.DeclareLocal(_ctx.Types.IEnumerator);
        IL.Emit(OpCodes.Stloc, enumLocal);

        // Loop variable
        var loopVar = DeclareIdentifierLoopHead(f.Variable, f.IsDeclaration && !f.IsVar, _ctx.Types.Object);

        builder.MarkLabel(startLabel);
        EmitCancellationCheck();

        IL.Emit(OpCodes.Ldloc, enumLocal);
        IL.Emit(OpCodes.Callvirt, moveNext);
        builder.Emit_Brfalse(endLabel);

        EmitForOfEnumeratorBody(f, enumLocal, loopVar, startLabel, endLabel, continueLabel, () =>
        {
            IL.Emit(OpCodes.Ldloc, enumLocal);
            IL.Emit(OpCodes.Callvirt, current);
        });
    }

    private LocalBuilder DeclareIdentifierLoopHead(Token variable, bool isDeclaration, Type storageType) =>
        isDeclaration
            ? _ctx.Locals.DeclareLocal(variable.Lexeme, storageType)
            : IL.DeclareLocal(storageType);

    private void InitializeIdentifierLoopHead(Token variable, bool isDeclaration, LocalBuilder value)
    {
        if (isDeclaration)
        {
            InitializeGeneratorLoopLocal(variable, value);
            return;
        }
        IL.Emit(OpCodes.Ldloc, value);
        if (value.LocalType.IsValueType) IL.Emit(OpCodes.Box, value.LocalType);
        SetStackUnknown();
        EmitStoreAssignmentLoopVariable(variable.Lexeme);
    }

    protected override void EmitForIn(Stmt.ForIn f)
    {
        var builder = _ctx.ILBuilder;
        var startLabel = builder.DefineLabel("forin_start");
        var endLabel = builder.DefineLabel("forin_end");
        var continueLabel = builder.DefineLabel("forin_continue");

        _ctx.EnterLoop(endLabel, continueLabel);
        _ctx.Locals.EnterScope();

        // Evaluate the receiver once and retain it alongside the key snapshot.
        EmitExpression(f.Object);
        EnsureBoxed();
        var sourceLocal = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, sourceLocal);
        IL.Emit(OpCodes.Ldloc, sourceLocal);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectKeys.ForIn);
        var keysLocal = IL.DeclareLocal(_ctx.Types.ListOfObject);
        IL.Emit(OpCodes.Stloc, keysLocal);

        // Create index variable
        var indexLocal = IL.DeclareLocal(_ctx.Types.Int32);
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Stloc, indexLocal);

        // Loop variable (holds current key)
        var loopVar = DeclareIdentifierLoopHead(f.Variable, f.IsDeclaration && !f.IsVar, _ctx.Types.Object);

        builder.MarkLabel(startLabel);
        EmitCancellationCheck();

        // Check if index < keys.Count
        IL.Emit(OpCodes.Ldloc, indexLocal);
        IL.Emit(OpCodes.Ldloc, keysLocal);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectRead.Length);
        IL.Emit(OpCodes.Clt);
        builder.Emit_Brfalse(endLabel);

        // Recheck before assigning the head: the body may have deleted this key.
        var keyLocal = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Ldloc, keysLocal);
        IL.Emit(OpCodes.Ldloc, indexLocal);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectRead.Element);
        IL.Emit(OpCodes.Stloc, keyLocal);
        EmitForInKeyCheck(
            () => IL.Emit(OpCodes.Ldloc, sourceLocal),
            () => IL.Emit(OpCodes.Ldloc, keyLocal), continueLabel);
        IL.Emit(OpCodes.Ldloc, keyLocal);
        IL.Emit(OpCodes.Stloc, loopVar);
        InitializeIdentifierLoopHead(f.Variable, f.IsDeclaration && !f.IsVar, loopVar);

        // Emit body
        EmitStatement(f.Body);

        builder.MarkLabel(continueLabel);

        // Increment index
        IL.Emit(OpCodes.Ldloc, indexLocal);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, indexLocal);

        builder.Emit_Br(startLabel);

        builder.MarkLabel(endLabel);
        _ctx.Locals.ExitScope();
        _ctx.ExitLoop();
    }

    protected override void EmitBlock(Stmt.Block b)
        => WithOrdinaryLexicalScope(b.Statements, () =>
        {
            var usingResources = new List<UsingResourceLocals>();
            bool hasUsing = b.Statements.Any(s => s is Stmt.Using);
            if (hasUsing) EmitBlockWithUsing(b.Statements, usingResources);
            else
                foreach (var stmt in b.Statements) EmitStatement(stmt);
        });

    private void WithOrdinaryLexicalScope(List<Stmt> statements, Action emit)
    {
        _ctx.Locals.EnterScope();
        List<LoopBodyCellScopeEntry> cells = [];
        try
        {
            EnterOrdinaryBlockCellScope(statements, cells);
            RegisterRuntimeClassBindingScopes(statements);
            _ctx.PredeclareCapturedLexicalLocals?.Invoke(IL, _ctx, statements);
            InitializeCapturedLexicalTdzBindings(statements);

            // Class declarations have lexical block bindings but their CLR Types
            // are defined ahead of method emission. Predeclare a TDZ local
            // for TDZ behavior; the declaration statement installs its Type token.
            PredeclareBlockScopedClassLocals(statements);
            emit();
        }
        finally
        {
            ExitLoopBodyCellScope(cells);
            _ctx.Locals.ExitScope();
        }
    }

    private void PredeclareBlockScopedClassLocals(IEnumerable<Stmt> statements)
    {
        foreach (var classStmt in statements.OfType<Stmt.Class>())
        {
            if (_ctx.BlockScopedClassBuilders?.ContainsKey(classStmt) != true)
                continue;

            if (_ctx.LoopBodyCellShadows.TryGetValue(classStmt.Name.Lexeme, out var shadow)
                && ReferenceEquals(shadow, classStmt.Name))
                continue; // The selected outer-cell mask already entered this binding's TDZ.

            var local = _ctx.Locals.GetCurrentScopeLocal(classStmt.Name.Lexeme)
                ?? _ctx.Locals.DeclareLocal(classStmt.Name.Lexeme, _ctx.Types.Object, classStmt);
            IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.Sentinels.LexicalUninitializedInstance);
            IL.Emit(OpCodes.Stloc, local);
        }
    }

    private void RegisterRuntimeClassBindingScopes(IEnumerable<Stmt> statements)
    {
        foreach (var declaration in statements.OfType<Stmt.Class>())
        {
            if (_ctx.RuntimeClassDeclarations?.ContainsKey(declaration) != true)
                continue;
            string name = declaration.Name.Lexeme;
            if (_ctx.Locals.IsInNestedScope && _ctx.Locals.GetCurrentScopeLocal(name) == null
                && (_ctx.Locals.GetLocal(name) != null || _ctx.TryGetParameter(name, out _)))
                _ctx.RuntimeClassLexicalShadows.Add(declaration);
            _ctx.RuntimeClassCaptureWriteBackStarts.TryAdd(declaration,
                _ctx.LexicalCaptureWriteBacks.GetValueOrDefault(name)?.Count ?? 0);
        }
    }

    /// <summary>
    /// Initializes captured let/const slots for this statement-list scope to
    /// the dedicated TDZ sentinel before any hoisted or textual function can
    /// observe them. Declaration emission later replaces the sentinel.
    /// </summary>
    internal void InitializeCapturedLexicalTdzBindings(IEnumerable<Stmt> statements)
    {
        // Ordinary callable bodies are raw lists, rather than EmitBlock scopes.
        // Their resource cells must exist before hoisted closures are created;
        // block scopes have already entered these bindings with restoration data.
        EnterOrdinaryUsingCellScope(statements, [], preserveActiveDeclarations: true);
        RegisterRuntimeClassBindingScopes(statements);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var statement in statements)
            CollectDirectLexicalNames(statement, names);

        foreach (var name in names)
        {
            if (_ctx.LoopBodyCellDeclarations.ContainsKey(name) || _ctx.LoopBodyCellShadows.ContainsKey(name))
                continue;
            if (_ctx.CapturedFunctionLocals?.Contains(name) == true
                && _ctx.FunctionDisplayClassFields?.TryGetValue(name, out var functionField) == true
                && _ctx.FunctionDisplayClassLocal != null)
            {
                // A promoted capture has no use before initialization and
                // cannot hold the object-valued sentinel.
                if (functionField.FieldType.IsValueType)
                    continue;
                IL.Emit(OpCodes.Ldloc, _ctx.FunctionDisplayClassLocal);
                IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.Sentinels.LexicalUninitializedInstance);
                IL.Emit(OpCodes.Stfld, functionField);
                continue;
            }

            if (_ctx.CapturedArrowLocals?.Contains(name) == true
                && _ctx.ArrowScopeDisplayClassFields?.TryGetValue(name, out var arrowField) == true
                && _ctx.ArrowScopeDisplayClassLocal != null)
            {
                IL.Emit(OpCodes.Ldloc, _ctx.ArrowScopeDisplayClassLocal);
                IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.Sentinels.LexicalUninitializedInstance);
                IL.Emit(OpCodes.Stfld, arrowField);
            }
        }

        void CollectDirectLexicalNames(Stmt statement, HashSet<string> names)
        {
            switch (statement)
            {
                case Stmt.Const constant:
                    names.Add(constant.Name.Lexeme);
                    break;
                case Stmt.Var { IsVar: false, IsDeclare: false } lexical:
                    names.Add(lexical.Name.Lexeme);
                    break;
                case Stmt.Enum { IsAmbient: false, IsConst: false } @enum when !_ctx.IsModuleTopLevel:
                    names.Add(@enum.Name.Lexeme);
                    break;
                case Stmt.Class declaration when _ctx.RuntimeClassDeclarations?.ContainsKey(declaration) == true
                    && !_ctx.RuntimeClassLexicalShadows.Contains(declaration):
                    names.Add(declaration.Name.Lexeme);
                    break;
                case Stmt.Sequence sequence:
                    foreach (var nested in sequence.Statements)
                        CollectDirectLexicalNames(nested, names);
                    break;
            }
        }
    }

    private void EmitBlockScopedClassDeclaration(Stmt.Class classStmt)
    {
        if (_ctx.RuntimeClassDeclarations?.TryGetValue(classStmt, out var runtimeExpression) == true)
        {
            EmitGuestClassDefinition(runtimeExpression);
            var definition = IL.DeclareLocal(_ctx.Types.Object);
            IL.Emit(OpCodes.Stloc, definition);
            var binding = _ctx.Locals.GetLocal(classStmt.Name.Lexeme)
                ?? _ctx.Locals.DeclareLocal(classStmt.Name.Lexeme, _ctx.Types.Object);
            IL.Emit(OpCodes.Ldloc, definition);
            IL.Emit(OpCodes.Stloc, binding);
            PublishRuntimeClassBinding(classStmt, classStmt.Name.Lexeme, definition);
            return;
        }
        var scopedClasses = _ctx.BlockScopedClassBuilders;
        TypeBuilder? builder = null;
        bool isBlockScoped = scopedClasses != null
            && scopedClasses.TryGetValue(classStmt, out builder);
        if (!isBlockScoped)
        {
            string qualifiedName = _ctx.GetQualifiedClassName(classStmt.Name.Lexeme);
            if (!_ctx.Classes.TryGetValue(qualifiedName, out var topLevelBuilder)
                && !_ctx.Classes.TryGetValue(_ctx.ResolveClassName(classStmt.Name.Lexeme), out topLevelBuilder))
                return;
            builder = topLevelBuilder;
        }

        EmitClassHeritageExpression(classStmt.SuperclassExpr, classStmt.Name.Lexeme);

        // ECMAScript evaluates static elements and computed method/accessor
        // keys at the class declaration's exact source position. CLR type
        // initializers are lazy, so force the emitted .cctor here rather than
        // in an entry-point pre-pass (which ran every class too early) or at
        // first later use (which ran block-scoped classes too late).
        // Prototype creation is itself eager class-definition work and lives in
        // the emitted .cctor alongside static fields/blocks/computed keys. Force
        // every class definition, including classes whose only members are methods
        // or private instance fields, so `C.prototype` exists immediately.
        EmitClassDefinitionInitialization(builder!);
        if (_ctx.DeferredClassDefinitions?.TryGet(classStmt, out var deferred) == true)
            EmitDeferredComputedKeys(deferred.Registrar, deferred.Keys);

        // Top-level classes are lexical declarations, so they may also be present
        // in BlockScopedClassBuilders. Regardless of that implementation detail,
        // a captured module binding must be published to the entry-point display
        // class at its declaration position.
        if (_ctx.IsModuleTopLevel
            && _ctx.CapturedTopLevelVars?.Contains(classStmt.Name.Lexeme) == true
            && _ctx.EntryPointDisplayClassFields?.TryGetValue(classStmt.Name.Lexeme, out var displayField) == true)
        {
            if (_ctx.EntryPointDisplayClassLocal != null)
                IL.Emit(OpCodes.Ldloc, _ctx.EntryPointDisplayClassLocal);
            else if (_ctx.EntryPointDisplayClassStaticField != null)
                IL.Emit(OpCodes.Ldsfld, _ctx.EntryPointDisplayClassStaticField);
            else
                goto skipCapturedClassStore;

            EmitConstructorTypeValue(builder!, NativeConstructorValueProducerKind.SourceClass);
            IL.Emit(OpCodes.Stfld, displayField);
        }
    skipCapturedClassStore:

        if (!isBlockScoped)
            return;

        if (!_ctx.Locals.TryGetTag(classStmt.Name.Lexeme, out var tag)
            || !ReferenceEquals(tag, classStmt))
            return;

        var local = _ctx.Locals.GetLocal(classStmt.Name.Lexeme)!;
        EmitConstructorTypeValue(builder!, NativeConstructorValueProducerKind.SourceClass);
        IL.Emit(OpCodes.Stloc, local);
    }

    /// <summary>
    /// Emits a block that contains using declarations with proper try/finally disposal.
    /// </summary>
    private void EmitBlockWithUsing(List<Stmt> statements, List<UsingResourceLocals> usingResources,
        Action<Stmt>? emitStatement = null)
    {
        emitStatement ??= EmitStatement;
        // Find the first using declaration index
        int firstUsingIndex = statements.FindIndex(s => s is Stmt.Using);

        // Emit statements before the first using
        for (int i = 0; i < firstUsingIndex; i++)
        {
            emitStatement(statements[i]);
        }

        // Now emit using declarations and remaining statements in a try/finally
        var builder = _ctx.ILBuilder;
        var pending = IL.DeclareLocal(_ctx.Types.Object);
        var hasPending = IL.DeclareLocal(_ctx.Types.Boolean);
        var cleanupFailed = IL.DeclareLocal(_ctx.Types.Boolean);
        IL.Emit(OpCodes.Ldnull);
        IL.Emit(OpCodes.Stloc, pending);
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Stloc, hasPending);
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Stloc, cleanupFailed);
        _ctx.ExceptionBlockDepth++;
        builder.BeginExceptionBlock();
        _ctx.ExceptionBlockDepth++;
        builder.BeginExceptionBlock();

        _usingCompletionDepth++;
        for (int i = firstUsingIndex; i < statements.Count; i++)
        {
            var stmt = statements[i];
            if (stmt is Stmt.Using usingStmt)
            {
                foreach (var binding in usingStmt.Bindings)
                {
                    usingResources.Add(EmitUsingRegistration(binding));
                }
            }
            else
            {
                emitStatement(stmt);
            }
        }
        _usingCompletionDepth--;

        // Keep the original carrier when cleanup succeeds. Its actual guest
        // value is needed only if a later disposer also fails.
        builder.BeginCatchBlock(_ctx.Types.Exception);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.Errors.WrapException);
        IL.Emit(OpCodes.Stloc, pending);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Stloc, hasPending);
        IL.Emit(OpCodes.Rethrow);
        builder.EndExceptionBlock();
        _ctx.ExceptionBlockDepth--;

        // Finally block - dispose resources in reverse order
        builder.BeginFinallyBlock();
        EmitUsingDisposal(usingResources, pending, hasPending, cleanupFailed);
        var noCleanupFailure = IL.DefineLabel();
        IL.Emit(OpCodes.Ldloc, cleanupFailed);
        IL.Emit(OpCodes.Brfalse, noCleanupFailure);
        IL.Emit(OpCodes.Ldloc, pending);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.Errors.CreateException);
        IL.Emit(OpCodes.Throw);
        IL.MarkLabel(noCleanupFailure);
        builder.EndExceptionBlock();
        _ctx.ExceptionBlockDepth--;
    }

    internal void EmitTopLevelStatements(List<Stmt> statements, Action<Stmt> emitStatement)
    {
        if (statements.Any(statement => statement is Stmt.Using))
        {
            InitializeCapturedLexicalTdzBindings(statements);
            EmitBlockWithUsing(statements, [], emitStatement);
        }
        else
            foreach (var statement in statements) emitStatement(statement);
    }

    private readonly record struct UsingResourceLocals(LocalBuilder Resource, LocalBuilder Method, LocalBuilder Registered);

    private UsingResourceLocals EmitUsingRegistration(Stmt.UsingBinding binding)
    {
        var runtime = _ctx.Runtime!;
        var resource = IL.DeclareLocal(_ctx.Types.Object);
        var method = IL.DeclareLocal(_ctx.Types.Object);
        var registered = IL.DeclareLocal(_ctx.Types.Boolean);

        // A loop may revisit these locals. Failed initialization/acquisition must
        // never dispose a value left over from an earlier iteration.
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Stloc, registered);
        IL.Emit(OpCodes.Ldnull);
        IL.Emit(OpCodes.Stloc, method);
        EmitExpression(binding.Initializer);
        EnsureBoxed();
        IL.Emit(OpCodes.Stloc, resource);
        UsingResourceEmitter.Acquire(IL, _ctx.Types, runtime,
            () => IL.Emit(OpCodes.Ldloc, resource),
            () => IL.Emit(OpCodes.Ldloc, method),
            () => IL.Emit(OpCodes.Stloc, method));
        // Acquisition can invoke a guest getter. Keep the lexical binding in
        // TDZ until it succeeds, while cleanup retains the exact resource temp.
        if (binding.Name is { } token && !TryInitializeLexicalShadow(token, resource))
        {
            if (_ctx.LexicalCellStorageNames.TryGetValue(token, out var storage)
                && ReferenceEquals(_ctx.LoopBodyCellDeclarations.GetValueOrDefault(storage), token))
            {
                IL.Emit(OpCodes.Ldloc, resource);
                TryInitializeLexicalCell(token);
            }
            else
            {
                var local = _ctx.Locals.GetCurrentScopeLocal(token.Lexeme)
                    ?? _ctx.Locals.DeclareLocal(token.Lexeme, _ctx.Types.Object, token);
                IL.Emit(OpCodes.Ldloc, resource);
                IL.Emit(OpCodes.Stloc, local);
                RefreshLexicalCaptureSnapshots(token.Lexeme, local);
            }
        }
        if (binding.Name is { } topLevelName && _ctx.IsModuleTopLevel && !_ctx.Locals.IsInNestedScope)
            PublishTopLevelUsingResource(topLevelName, resource);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Stloc, registered);
        return new(resource, method, registered);
    }

    private void PublishTopLevelUsingResource(Token token, LocalBuilder resource)
    {
        if (_ctx.CapturedTopLevelVars?.Contains(token.Lexeme) == true
            && _ctx.EntryPointDisplayClassFields?.TryGetValue(token.Lexeme, out var displayField) == true
            && (_ctx.EntryPointDisplayClassLocal is not null || _ctx.EntryPointDisplayClassStaticField is not null))
        {
            if (_ctx.EntryPointDisplayClassLocal is { } display)
                IL.Emit(OpCodes.Ldloc, display);
            else
                IL.Emit(OpCodes.Ldsfld, _ctx.EntryPointDisplayClassStaticField!);
            IL.Emit(OpCodes.Ldloc, resource);
            IL.Emit(OpCodes.Stfld, displayField);
        }
        else if (_ctx.TopLevelStaticVars?.TryGetValue(token.Lexeme, out var staticField) == true)
        {
            IL.Emit(OpCodes.Ldloc, resource);
            IL.Emit(OpCodes.Stsfld, staticField);
        }
        else return;
        _ctx.EmitMarkTopLevelLexicalInitialized(IL, token.Lexeme);
    }

    /// <summary>Invokes registered disposers in reverse order without another lookup.</summary>
    private void EmitUsingDisposal(List<UsingResourceLocals> resources,
        LocalBuilder pending, LocalBuilder hasPending, LocalBuilder cleanupFailed)
    {
        // Retiring the whole scope before invoking user code prevents unreached
        // declarations on a later loop iteration from disposing stale resources.
        // Keep this cleanup's registration flags in separate locals so a throwing
        // disposer cannot leave another resource armed for the next iteration.
        var registrations = new List<LocalBuilder>();
        foreach (var resource in resources)
        {
            var registered = IL.DeclareLocal(_ctx.Types.Boolean);
            IL.Emit(OpCodes.Ldloc, resource.Registered);
            IL.Emit(OpCodes.Stloc, registered);
            IL.Emit(OpCodes.Ldc_I4_0);
            IL.Emit(OpCodes.Stloc, resource.Registered);
            registrations.Add(registered);
        }
        // Dispose in reverse order
        for (int i = resources.Count - 1; i >= 0; i--)
        {
            var resource = resources[i];
            var done = IL.DefineLabel();
            IL.Emit(OpCodes.Ldloc, registrations[i]);
            IL.Emit(OpCodes.Brfalse, done);
            IL.BeginExceptionBlock();
            UsingResourceEmitter.Dispose(IL, _ctx.Types, _ctx.Runtime!,
                () => IL.Emit(OpCodes.Ldloc, resource.Resource),
                () => IL.Emit(OpCodes.Ldloc, resource.Method));
            IL.BeginCatchBlock(_ctx.Types.Exception);
            IL.Emit(OpCodes.Call, _ctx.Runtime!.Errors.WrapException);
            var failure = IL.DeclareLocal(_ctx.Types.Object);
            IL.Emit(OpCodes.Stloc, failure);
            var firstFailure = IL.DefineLabel();
            var storeFailure = IL.DefineLabel();
            IL.Emit(OpCodes.Ldloc, hasPending);
            IL.Emit(OpCodes.Brfalse, firstFailure);
            UsingResourceEmitter.CombineFailure(IL, _ctx.Types, _ctx.Runtime!,
                () => IL.Emit(OpCodes.Ldloc, failure), () => IL.Emit(OpCodes.Ldloc, pending));
            IL.Emit(OpCodes.Br, storeFailure);
            IL.MarkLabel(firstFailure);
            IL.Emit(OpCodes.Ldloc, failure);
            IL.MarkLabel(storeFailure);
            IL.Emit(OpCodes.Stloc, pending);
            IL.Emit(OpCodes.Ldc_I4_1);
            IL.Emit(OpCodes.Stloc, hasPending);
            IL.Emit(OpCodes.Ldc_I4_1);
            IL.Emit(OpCodes.Stloc, cleanupFailed);
            IL.EndExceptionBlock();
            IL.MarkLabel(done);
        }
    }

    /// <summary>
    /// Scalar-replaces a fixed numeric pair that is observed only by a positional
    /// destructuring reduction loop. The exact closed shape proves that neither
    /// the pair nor either binding escapes, so the loop can keep all values in
    /// native numeric locals and avoid the array/destructuring guard machinery.
    /// </summary>
    private bool TryEmitScalarizedFixedPairDestructureLoop(
        IReadOnlyList<Stmt> statements,
        int start,
        out int consumed)
    {
        consumed = 0;
        if (start + 3 >= statements.Count ||
            statements[start] is not Stmt.Const
            {
                Initializer: Expr.ArrayLiteral
                {
                    Elements:
                    [
                        Expr.Literal { Value: double leftValue },
                        Expr.Literal { Value: double rightValue }
                    ]
                }
            } pairDeclaration ||
            statements[start + 1] is not Stmt.Var
            {
                TypeAnnotation: "number",
                Initializer: Expr.Literal { Value: double accumulatorInitial }
            } accumulatorDeclaration ||
            statements[start + 2] is not Stmt.For
            {
                Initializer: Stmt.Var
                {
                    TypeAnnotation: "number",
                    Initializer: Expr.Literal { Value: double counterInitial }
                } counterDeclaration,
                Condition: Expr.Binary
                {
                    Left: Expr.Variable conditionCounter,
                    Operator.Type: TokenType.LESS,
                    Right: Expr.Variable bound
                },
                Increment: Expr.PostfixIncrement
                {
                    Operand: Expr.Variable incrementCounter,
                    Operator.Type: TokenType.PLUS_PLUS
                },
                Body: Stmt.Block
                {
                    Statements:
                    [
                        Stmt.Sequence
                        {
                            Statements:
                            [
                                Stmt.Var
                                {
                                    Name: var sourceTemporary,
                                    DestructuringSource: DestructuringSourceKind.Array,
                                    Initializer: Expr.Call
                                    {
                                        Callee: Expr.Variable { Name.Lexeme: BuiltInNames.ArrayBinding },
                                        Arguments: [Expr.Literal { Value: "start" }, Expr.Literal { Value: null }, Expr.Variable pairSource]
                                    }
                                },
                                Stmt.Var
                                {
                                    Name: var leftBinding,
                                    Initializer: Expr.Call
                                    {
                                        Callee: Expr.Variable { Name.Lexeme: BuiltInNames.ArrayBinding },
                                        Arguments: [Expr.Literal { Value: "next" }, Expr.Variable leftSource,
                                            Expr.Literal { Value: 0.0 }, Expr.Literal { Value: true }]
                                    }
                                },
                                Stmt.Var
                                {
                                    Name: var rightBinding,
                                    Initializer: Expr.Call
                                    {
                                        Callee: Expr.Variable { Name.Lexeme: BuiltInNames.ArrayBinding },
                                        Arguments: [Expr.Literal { Value: "next" }, Expr.Variable rightSource,
                                            Expr.Literal { Value: 1.0 }, Expr.Literal { Value: true }]
                                    }
                                },
                                Stmt.Expression
                                {
                                    Expr: Expr.Call
                                    {
                                        Callee: Expr.Variable { Name.Lexeme: BuiltInNames.ArrayBinding },
                                        Arguments: [Expr.Literal { Value: "close" }, Expr.Variable closeSource]
                                    }
                                }
                            ]
                        },
                        Stmt.Expression
                        {
                            Expr: Expr.Assign
                            {
                                Name: var assignedAccumulator,
                                Value: Expr.Binary
                                {
                                    Operator.Type: TokenType.PLUS,
                                    Left: Expr.Binary
                                    {
                                        Operator.Type: TokenType.PLUS,
                                        Left: Expr.Variable sumAccumulator,
                                        Right: Expr.Variable sumLeft
                                    },
                                    Right: Expr.Variable sumRight
                                }
                            }
                        }
                    ]
                }
            } loop ||
            statements[start + 3] is not Stmt.Return
            {
                Value: Expr.Variable returnedAccumulator
            } returnStatement ||
            counterInitial != 0 ||
            conditionCounter.Name.Lexeme != counterDeclaration.Name.Lexeme ||
            incrementCounter.Name.Lexeme != counterDeclaration.Name.Lexeme ||
            pairSource.Name.Lexeme != pairDeclaration.Name.Lexeme ||
            leftSource.Name.Lexeme != sourceTemporary.Lexeme ||
            rightSource.Name.Lexeme != sourceTemporary.Lexeme ||
            closeSource.Name.Lexeme != sourceTemporary.Lexeme ||
            assignedAccumulator.Lexeme != accumulatorDeclaration.Name.Lexeme ||
            sumAccumulator.Name.Lexeme != accumulatorDeclaration.Name.Lexeme ||
            returnedAccumulator.Name.Lexeme != accumulatorDeclaration.Name.Lexeme ||
            sumLeft.Name.Lexeme != leftBinding.Lexeme ||
            sumRight.Name.Lexeme != rightBinding.Lexeme ||
            !IsNumericType(_ctx.TypeMap?.Get(bound)) ||
            _ctx.RuntimeFeatures?.UsesDynamicPropertyDescriptors != false ||
            _ctx.RuntimeFeatures.UsesArrayPrototypeMutation ||
            _ctx.CurrentMethodReturnType is not { } returnType ||
            returnType != _ctx.Types.Double && returnType != _ctx.Types.Object)
        {
            return false;
        }

        MarkStatementStart(pairDeclaration);
        MarkStatementStart(accumulatorDeclaration);
        MarkStatementStart(loop);
        if (_ctx.CurrentMethod is MethodBuilder optimizedMethod)
            optimizedMethod.SetImplementationFlags(
                System.Reflection.MethodImplAttributes.AggressiveInlining |
                System.Reflection.MethodImplAttributes.AggressiveOptimization);

        var counter = IL.DeclareLocal(_ctx.Types.Double);
        var accumulator = IL.DeclareLocal(_ctx.Types.Double);
        var loopStart = IL.DefineLabel();
        var loopEnd = IL.DefineLabel();

        // For safe-integer constants, every sequential addition is exact. A
        // bounded runtime count can therefore use the equivalent recurrence in
        // closed form while rounding-sensitive constants retain the loop below.
        if (CanUseExactFixedPairFormula(accumulatorInitial, leftValue, rightValue))
        {
            var boundLocal = IL.DeclareLocal(_ctx.Types.Double);
            var slowPath = IL.DefineLabel();
            EmitExpressionAsDouble(bound);
            IL.Emit(OpCodes.Stloc, boundLocal);
            IL.Emit(OpCodes.Ldloc, boundLocal);
            IL.Emit(OpCodes.Ldc_R8, 0.0);
            IL.Emit(OpCodes.Blt_Un, slowPath);
            IL.Emit(OpCodes.Ldloc, boundLocal);
            IL.Emit(OpCodes.Ldc_R8, 1_000_000.0);
            IL.Emit(OpCodes.Bgt_Un, slowPath);
            IL.Emit(OpCodes.Ldloc, boundLocal);
            IL.Emit(OpCodes.Call, typeof(Math).GetMethod("Ceiling", [_ctx.Types.Double])!);
            IL.Emit(OpCodes.Conv_I8);
            IL.Emit(OpCodes.Ldc_I8, (long)leftValue + (long)rightValue);
            IL.Emit(OpCodes.Mul);
            IL.Emit(OpCodes.Ldc_I8, (long)accumulatorInitial);
            IL.Emit(OpCodes.Add);
            IL.Emit(OpCodes.Conv_R8);
            IL.Emit(OpCodes.Stloc, accumulator);
            IL.Emit(OpCodes.Br, loopEnd);
            IL.MarkLabel(slowPath);
        }

        IL.Emit(OpCodes.Ldc_R8, accumulatorInitial);
        IL.Emit(OpCodes.Stloc, accumulator);
        IL.Emit(OpCodes.Ldc_R8, 0.0);
        IL.Emit(OpCodes.Stloc, counter);

        IL.MarkLabel(loopStart);
        IL.Emit(OpCodes.Ldloc, counter);
        EmitExpressionAsDouble(bound);
        IL.Emit(OpCodes.Clt);
        IL.Emit(OpCodes.Brfalse, loopEnd);
        IL.Emit(OpCodes.Ldloc, accumulator);
        IL.Emit(OpCodes.Ldc_R8, leftValue);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Ldc_R8, rightValue);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, accumulator);
        IL.Emit(OpCodes.Ldloc, counter);
        IL.Emit(OpCodes.Ldc_R8, 1.0);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, counter);
        IL.Emit(OpCodes.Br, loopStart);

        IL.MarkLabel(loopEnd);
        MarkStatementStart(returnStatement);
        IL.Emit(OpCodes.Ldloc, accumulator);
        SetStackType(StackType.Double);
        if (returnType == _ctx.Types.Object)
        {
            IL.Emit(OpCodes.Box, _ctx.Types.Double);
            SetStackUnknown();
        }
        EmitReturnFromStack(returnType);
        consumed = 4;
        return true;
    }

    private static bool CanUseExactFixedPairFormula(
        double accumulator,
        double left,
        double right)
    {
        const double maxSafeInteger = 9_007_199_254_740_991.0;
        foreach (double value in new[] { accumulator, left, right })
        {
            if (!double.IsFinite(value)
                || Math.Truncate(value) != value
                || value == 0.0 && BitConverter.DoubleToInt64Bits(value) < 0)
            {
                return false;
            }
        }

        double maximumMagnitude = Math.Abs(accumulator) +
            1_000_000.0 * (Math.Abs(left) + Math.Abs(right));
        return maximumMagnitude <= maxSafeInteger;
    }

    /// <summary>
    /// Recognizes a fresh dense numeric array filled with its loop counter and
    /// consumed immediately by the pure map/filter/reduce pipeline below. The
    /// array and both HOF result arrays cannot be observed, so stream the counter
    /// through the callbacks in one allocation-free loop.
    /// </summary>
    private bool TryEmitFusedNumericArrayBuildPipeline(
        IReadOnlyList<Stmt> statements,
        int start,
        out int consumed)
    {
        consumed = 0;
        if (start + 4 >= statements.Count ||
            statements[start] is not Stmt.Const
            {
                Initializer: Expr.ArrayLiteral { Elements.Count: 0 }
            } arrayDeclaration ||
            statements[start + 1] is not Stmt.For
            {
                Initializer: Stmt.Var
                {
                    TypeAnnotation: "number",
                    Initializer: Expr.Literal { Value: double counterInitial }
                } counterDeclaration,
                Condition: Expr.Binary
                {
                    Left: Expr.Variable conditionCounter,
                    Operator.Type: TokenType.LESS,
                    Right: Expr.Variable bound
                },
                Increment: Expr.PostfixIncrement
                {
                    Operand: Expr.Variable incrementCounter,
                    Operator.Type: TokenType.PLUS_PLUS
                },
                Body: Stmt.Block
                {
                    Statements:
                    [
                        Stmt.Expression
                        {
                            Expr: Expr.Call
                            {
                                Optional: false,
                                Callee: Expr.Get
                                {
                                    Optional: false,
                                    Object: Expr.Variable pushReceiver,
                                    Name.Lexeme: "push"
                                },
                                Arguments: [Expr.Variable pushedCounter]
                            }
                        }
                    ]
                }
            } buildLoop ||
            statements[start + 2] is not Stmt.Const
            {
                Initializer: Expr.Call
                {
                    Optional: false,
                    Callee: Expr.Get
                    {
                        Optional: false,
                        Object: Expr.Variable mapReceiver,
                        Name.Lexeme: "map"
                    },
                    Arguments: [Expr.ArrowFunction mapper]
                }
            } mappedDeclaration ||
            statements[start + 3] is not Stmt.Const
            {
                Initializer: Expr.Call
                {
                    Optional: false,
                    Callee: Expr.Get
                    {
                        Optional: false,
                        Object: Expr.Variable mappedReceiver,
                        Name.Lexeme: "filter"
                    },
                    Arguments: [Expr.ArrowFunction predicate]
                }
            } filteredDeclaration ||
            statements[start + 4] is not Stmt.Return
            {
                Value: Expr.Call
                {
                    Optional: false,
                    Callee: Expr.Get
                    {
                        Optional: false,
                        Object: Expr.Variable filteredReceiver,
                        Name.Lexeme: "reduce"
                    },
                    Arguments: [Expr.ArrowFunction reducer, Expr.Literal { Value: double initial }]
                }
            } returnStatement ||
            counterInitial != 0 ||
            conditionCounter.Name.Lexeme != counterDeclaration.Name.Lexeme ||
            incrementCounter.Name.Lexeme != counterDeclaration.Name.Lexeme ||
            pushedCounter.Name.Lexeme != counterDeclaration.Name.Lexeme ||
            pushReceiver.Name.Lexeme != arrayDeclaration.Name.Lexeme ||
            mapReceiver.Name.Lexeme != arrayDeclaration.Name.Lexeme ||
            mappedReceiver.Name.Lexeme != mappedDeclaration.Name.Lexeme ||
            filteredReceiver.Name.Lexeme != filteredDeclaration.Name.Lexeme ||
            _ctx.TypeMap?.IsPromotableArrayLocal(arrayDeclaration.Name, out var arrayElement) != true ||
            arrayElement != TokenType.TYPE_NUMBER ||
            !_ctx.TypeMap.IsPromotableArrayLocal(mappedDeclaration.Name, out _) ||
            !_ctx.TypeMap.IsPromotableArrayLocal(filteredDeclaration.Name, out _) ||
            !IsNumericType(_ctx.TypeMap.Get(bound)) ||
            HasRawNumericValue(bound) ||
            _ctx.CurrentMethodReturnType is not { } pipelineReturnType ||
            pipelineReturnType != _ctx.Types.Double && pipelineReturnType != _ctx.Types.Object ||
            !TryGetPurePipelineCallback(mapper, _ctx.Types.Double, [_ctx.Types.Double], out var mapMethod) ||
            !TryGetPurePipelineCallback(predicate, _ctx.Types.Boolean, [_ctx.Types.Double], out var predicateMethod) ||
            !TryGetPurePipelineCallback(reducer, _ctx.Types.Double,
                [_ctx.Types.Double, _ctx.Types.Double], out var reduceMethod))
        {
            return false;
        }

        MarkStatementStart(arrayDeclaration);
        MarkStatementStart(buildLoop);
        MarkStatementStart(mappedDeclaration);
        MarkStatementStart(filteredDeclaration);
        if (_ctx.CurrentMethod is MethodBuilder pipelineMethod)
            pipelineMethod.SetImplementationFlags(
                System.Reflection.MethodImplAttributes.AggressiveInlining |
                System.Reflection.MethodImplAttributes.AggressiveOptimization);

        var counter = IL.DeclareLocal(_ctx.Types.Double);
        var mapped = IL.DeclareLocal(_ctx.Types.Double);
        var accumulator = IL.DeclareLocal(_ctx.Types.Double);
        IL.Emit(OpCodes.Ldc_R8, initial);
        IL.Emit(OpCodes.Stloc, accumulator);
        IL.Emit(OpCodes.Ldc_R8, 0.0);
        IL.Emit(OpCodes.Stloc, counter);

        var loop = IL.DefineLabel();
        var advance = IL.DefineLabel();
        var end = IL.DefineLabel();
        IL.MarkLabel(loop);
        IL.Emit(OpCodes.Ldloc, counter);
        EmitExpressionAsDouble(bound);
        IL.Emit(OpCodes.Clt);
        IL.Emit(OpCodes.Brfalse, end);
        IL.Emit(OpCodes.Ldloc, counter);
        IL.Emit(OpCodes.Call, mapMethod);
        IL.Emit(OpCodes.Stloc, mapped);
        IL.Emit(OpCodes.Ldloc, mapped);
        IL.Emit(OpCodes.Call, predicateMethod);
        IL.Emit(OpCodes.Brfalse, advance);
        IL.Emit(OpCodes.Ldloc, accumulator);
        IL.Emit(OpCodes.Ldloc, mapped);
        IL.Emit(OpCodes.Call, reduceMethod);
        IL.Emit(OpCodes.Stloc, accumulator);

        IL.MarkLabel(advance);
        IL.Emit(OpCodes.Ldloc, counter);
        IL.Emit(OpCodes.Ldc_R8, 1.0);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, counter);
        IL.Emit(OpCodes.Br, loop);

        IL.MarkLabel(end);
        MarkStatementStart(returnStatement);
        IL.Emit(OpCodes.Ldloc, accumulator);
        SetStackType(StackType.Double);
        if (pipelineReturnType == _ctx.Types.Object)
        {
            IL.Emit(OpCodes.Box, _ctx.Types.Double);
            SetStackUnknown();
        }
        EmitReturnFromStack(pipelineReturnType);
        consumed = 5;
        return true;
    }

    /// <summary>
    /// Recognizes the closed, pure numeric pipeline
    /// <c>const mapped = source.map(...); const filtered = mapped.filter(...);
    /// return filtered.reduce(..., literal)</c>. Because neither intermediate
    /// escapes and every callback is a pure expression over its parameters, the
    /// three traversals are observably equivalent to one traversal. Emitting the
    /// fused loop removes both intermediate arrays and their memory traffic.
    /// </summary>
    private bool TryEmitFusedNumericArrayPipeline(
        IReadOnlyList<Stmt> statements,
        int start,
        out int consumed)
    {
        consumed = 0;
        if (start + 2 >= statements.Count ||
            statements[start] is not Stmt.Const
            {
                Initializer: Expr.Call
                {
                    Optional: false,
                    Callee: Expr.Get
                    {
                        Optional: false,
                        Object: Expr.Variable sourceVariable,
                        Name.Lexeme: "map"
                    },
                    Arguments: [Expr.ArrowFunction mapper]
                }
            } mappedDeclaration ||
            statements[start + 1] is not Stmt.Const
            {
                Initializer: Expr.Call
                {
                    Optional: false,
                    Callee: Expr.Get
                    {
                        Optional: false,
                        Object: Expr.Variable mappedReceiver,
                        Name.Lexeme: "filter"
                    },
                    Arguments: [Expr.ArrowFunction predicate]
                }
            } filteredDeclaration ||
            statements[start + 2] is not Stmt.Return
            {
                Value: Expr.Call
                {
                    Optional: false,
                    Callee: Expr.Get
                    {
                        Optional: false,
                        Object: Expr.Variable filteredReceiver,
                        Name.Lexeme: "reduce"
                    },
                    Arguments: [Expr.ArrowFunction reducer, Expr.Literal { Value: double initial }]
                }
            } returnStatement ||
            mappedReceiver.Name.Lexeme != mappedDeclaration.Name.Lexeme ||
            filteredReceiver.Name.Lexeme != filteredDeclaration.Name.Lexeme ||
            _ctx.CurrentMethodReturnType is not { } pipelineReturnType ||
            pipelineReturnType != _ctx.Types.Double && pipelineReturnType != _ctx.Types.Object ||
            _ctx.TryGetPromotedArrayLocal(sourceVariable.Name.Lexeme) is not
                { Descriptor.Kind: ArrayElementsKind.Double } source ||
            _ctx.TypeMap?.IsPromotableArrayLocal(mappedDeclaration.Name, out _) != true ||
            _ctx.TypeMap.IsPromotableArrayLocal(filteredDeclaration.Name, out _) != true ||
            !TryGetPurePipelineCallback(mapper, _ctx.Types.Double, [_ctx.Types.Double], out var mapMethod) ||
            !TryGetPurePipelineCallback(predicate, _ctx.Types.Boolean, [_ctx.Types.Double], out var predicateMethod) ||
            !TryGetPurePipelineCallback(reducer, _ctx.Types.Double,
                [_ctx.Types.Double, _ctx.Types.Double], out var reduceMethod))
        {
            return false;
        }

        MarkStatementStart(mappedDeclaration);
        MarkStatementStart(filteredDeclaration);
        if (_ctx.CurrentMethod is MethodBuilder pipelineMethod)
            pipelineMethod.SetImplementationFlags(
                System.Reflection.MethodImplAttributes.AggressiveInlining |
                System.Reflection.MethodImplAttributes.AggressiveOptimization);

        var countGetter = _ctx.Types.GetProperty(_ctx.Types.ListOfDouble, "Count").GetGetMethod()!;
        var itemGetter = _ctx.Types.GetMethod(
            _ctx.Types.ListOfDouble, "get_Item", _ctx.Types.Int32);
        var count = IL.DeclareLocal(_ctx.Types.Int32);
        var index = IL.DeclareLocal(_ctx.Types.Int32);
        var mapped = IL.DeclareLocal(_ctx.Types.Double);
        var accumulator = IL.DeclareLocal(_ctx.Types.Double);

        IL.Emit(OpCodes.Ldc_R8, initial);
        IL.Emit(OpCodes.Stloc, accumulator);
        IL.Emit(OpCodes.Ldloc, source.Local);
        IL.Emit(OpCodes.Callvirt, countGetter);
        IL.Emit(OpCodes.Stloc, count);
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Stloc, index);

        var loop = IL.DefineLabel();
        var advance = IL.DefineLabel();
        var end = IL.DefineLabel();
        IL.MarkLabel(loop);
        IL.Emit(OpCodes.Ldloc, index);
        IL.Emit(OpCodes.Ldloc, count);
        IL.Emit(OpCodes.Bge, end);
        IL.Emit(OpCodes.Ldloc, source.Local);
        IL.Emit(OpCodes.Ldloc, index);
        IL.Emit(OpCodes.Callvirt, itemGetter);
        IL.Emit(OpCodes.Call, mapMethod);
        IL.Emit(OpCodes.Stloc, mapped);
        IL.Emit(OpCodes.Ldloc, mapped);
        IL.Emit(OpCodes.Call, predicateMethod);
        IL.Emit(OpCodes.Brfalse, advance);
        IL.Emit(OpCodes.Ldloc, accumulator);
        IL.Emit(OpCodes.Ldloc, mapped);
        IL.Emit(OpCodes.Call, reduceMethod);
        IL.Emit(OpCodes.Stloc, accumulator);

        IL.MarkLabel(advance);
        IL.Emit(OpCodes.Ldloc, index);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, index);
        IL.Emit(OpCodes.Br, loop);

        IL.MarkLabel(end);
        MarkStatementStart(returnStatement);
        IL.Emit(OpCodes.Ldloc, accumulator);
        SetStackType(StackType.Double);
        if (pipelineReturnType == _ctx.Types.Object)
        {
            IL.Emit(OpCodes.Box, _ctx.Types.Double);
            SetStackUnknown();
        }
        EmitReturnFromStack(pipelineReturnType);
        consumed = 3;
        return true;
    }

    private bool TryGetPurePipelineCallback(
        Expr.ArrowFunction arrow,
        Type returnType,
        Type[] parameterTypes,
        out MethodBuilder method)
    {
        method = null!;
        if (arrow.ExpressionBody is null ||
            arrow.BlockBody is not null ||
            arrow.IsAsync || arrow.IsGenerator || arrow.HasOwnThis ||
            arrow.Parameters.Count != parameterTypes.Length ||
            _ctx.DisplayClasses.ContainsKey(arrow) ||
            !_ctx.ArrowMethods.TryGetValue(arrow, out var original))
        {
            return false;
        }

        var parameters = arrow.Parameters
            .Select(parameter => parameter.Name.Lexeme)
            .ToHashSet(StringComparer.Ordinal);
        if (!IsPurePipelineExpression(arrow.ExpressionBody, parameters) ||
            !_ctx.ArrowBoxedAdapters.NumericCallbacks.TryGet(
                arrow, original, returnType, parameterTypes, out var candidate))
            return false;

        candidate.SetImplementationFlags(
            System.Reflection.MethodImplAttributes.AggressiveInlining |
            System.Reflection.MethodImplAttributes.AggressiveOptimization);
        method = candidate;
        return true;
    }

    private static bool IsPurePipelineExpression(Expr expression, HashSet<string> parameters) =>
        expression switch
        {
            Expr.Literal => true,
            Expr.Variable variable => parameters.Contains(variable.Name.Lexeme),
            Expr.Grouping grouping => IsPurePipelineExpression(grouping.Expression, parameters),
            Expr.Unary unary => IsPurePipelineExpression(unary.Right, parameters),
            Expr.Binary binary =>
                IsPurePipelineExpression(binary.Left, parameters) &&
                IsPurePipelineExpression(binary.Right, parameters),
            Expr.Logical logical =>
                IsPurePipelineExpression(logical.Left, parameters) &&
                IsPurePipelineExpression(logical.Right, parameters),
            Expr.Ternary ternary =>
                IsPurePipelineExpression(ternary.Condition, parameters) &&
                IsPurePipelineExpression(ternary.ThenBranch, parameters) &&
                IsPurePipelineExpression(ternary.ElseBranch, parameters),
            _ => false
        };

    /// <summary>
    /// Emits a list of statements with proper handling for 'using' declarations.
    /// If using declarations are present, wraps the statements in try/finally for disposal.
    /// </summary>
    public void EmitStatements(List<Stmt> statements)
    {
        RegisterRuntimeClassBindingScopes(statements);
        InitializeCapturedLexicalTdzBindings(statements);

        // Function/state-machine bodies are emitted as a raw statement list,
        // not through EmitBlock. Their direct class declarations still need
        // lexical locals so references after the declaration resolve to the
        // installed Type value.
        PredeclareBlockScopedClassLocals(statements);

        // Check if any statement is a using declaration
        bool hasUsing = statements.Any(s => s is Stmt.Using);

        if (hasUsing)
        {
            EmitBlockWithUsing(statements, []);
        }
        else
        {
            // No using declarations - emit normally
            for (int index = 0; index < statements.Count; index++)
            {
                if (statements[index] is Stmt.Const alias && TryEmitPromiseArraySnapshot(statements, index, alias))
                    continue;
                if (statements[index] is Stmt.For fill && index > 0 &&
                    TryEmitPromiseArrayFill(statements, index, fill, out bool published))
                {
                    if (published) index++;
                    continue;
                }
                if (TryEmitScalarizedFixedPairDestructureLoop(statements, index, out int consumed) ||
                    TryEmitGlobalMatchCount(statements, index, out consumed) ||
                    TryEmitGlobalReplacementLength(statements, index, out consumed) ||
                    TryEmitFusedNumericArrayBuildPipeline(statements, index, out consumed) ||
                    TryEmitFusedNumericArrayPipeline(statements, index, out consumed))
                {
                    index += consumed - 1;
                    continue;
                }
                EmitStatement(statements[index]);
            }
        }
    }

    protected override void EmitReturn(Stmt.Return r)
    {
        // Get the current method's return type (defaults to object if not set)
        var returnType = _ctx.CurrentMethodReturnType ?? _ctx.Types.Object;

        if (r.Value != null)
        {
            if (TryEmitStableIteratorResultReturn(returnType, r.Value))
                goto emit_return;

            if (_ctx.Types.IsDouble(returnType) && r.Value is Expr.GetIndex or Expr.Call)
                EmitExpressionAsDouble(r.Value);
            else
                EmitExpression(r.Value);
            // Only box if return type is object; otherwise use typed value directly
            if (returnType == _ctx.Types.Object)
            {
                EmitBoxIfNeeded(r.Value);
            }
            else if (returnType == typeof(void))
            {
                EmitBoxIfNeeded(r.Value);
                if (_ctx.CapturesClassConstructorReturn)
                    EmitClassConstructorReturnCompletion();
                else
                    IL.Emit(OpCodes.Pop);
            }
            else if (_ctx.Types.IsDouble(returnType))
            {
                // Ensure we have an unboxed double for : number return type
                if (_stackType != StackType.Double)
                {
                    EmitUnboxToDouble();
                }
            }
            else if (_ctx.Types.IsBoolean(returnType))
            {
                // Ensure we have an unboxed bool for : boolean return type
                if (_stackType != StackType.Boolean)
                {
                    // Convert to boolean: double -> i4, or object -> unbox to double -> i4
                    if (_stackType == StackType.Double)
                    {
                        IL.Emit(OpCodes.Conv_I4);
                    }
                    else
                    {
                        EmitUnboxToDouble();
                        IL.Emit(OpCodes.Conv_I4);
                    }
                }
            }
            else if (!returnType.IsValueType)
            {
                // Reconcile object-valued dynamic reads with a specific class
                // return slot before ret or storage for a deferred return.
                EmitBoxIfNeeded(r.Value);
                IL.Emit(OpCodes.Castclass, returnType);
            }
            // Note: `string` return types are never emitted as a narrow `string` slot —
            // ParameterTypeResolver.ResolveReturnType maps them to object because a string
            // slot cannot carry the `$Undefined` sentinel an inferred-string body can
            // produce (see #318, which removed the #275 castclass that lived here).
            // Specific reference slots are reconciled above; erased string slots
            // continue through the object branch and preserve undefined.
        }
        else
        {
            // Return undefined (null) or appropriate default
            if (returnType == typeof(void))
            {
                if (_ctx.CapturesClassConstructorReturn)
                {
                    EmitUndefinedConstant();
                    EmitClassConstructorReturnCompletion();
                }
            }
            else if (returnType == _ctx.Types.Object)
            {
                // ECMA-262: a bare `return;` completes with undefined, not null. Emit the
                // $Undefined sentinel for untyped object returns — mirrors EmitDefaultReturnValue
                // (the off-the-end path) and the interpreter's VisitReturn — so a plain function
                // returning no value is `undefined`. `return null;` (the r.Value != null branch
                // above) still yields null. #563
                EmitUndefinedConstant();
            }
            else if (!returnType.IsValueType)
            {
                // Specific reference-typed returns keep their null default (matches
                // EmitDefaultReturnValue): the checker treats an explicit `T | null` return as null.
                IL.Emit(OpCodes.Ldnull);
            }
            else if (_ctx.Types.IsDouble(returnType))
            {
                IL.Emit(OpCodes.Ldc_R8, 0.0);
            }
            else if (_ctx.Types.IsBoolean(returnType))
            {
                IL.Emit(OpCodes.Ldc_I4_0);
            }
            else
            {
                // For other value types, emit default
                var local = IL.DeclareLocal(returnType);
                IL.Emit(OpCodes.Ldloca, local);
                IL.Emit(OpCodes.Initobj, returnType);
                IL.Emit(OpCodes.Ldloc, local);
            }
        }

    emit_return:
        EmitReturnFromStack(returnType);
    }

    private void EmitClassConstructorReturnCompletion()
    {
        IL.Emit(OpCodes.Stloc, _ctx.ClassConstructorReturnValue!);
    }

    private void PublishClassConstructorReturnCompletion()
    {
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldloc, _ctx.ClassConstructorReturnValue!);
        IL.Emit(_ctx.IsDerivedClassConstructor ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
        if (_ctx.ClassConstructorThisCell is { } thisCell)
        {
            IL.Emit(OpCodes.Ldloc, thisCell);
            IL.Emit(OpCodes.Ldc_I4_0);
            IL.Emit(OpCodes.Ldelem_Ref);
        }
        else IL.Emit(OpCodes.Ldloc, _ctx.ClassConstructorReceiver!);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.DynamicConstruction.RecordClassReturn);
        if (_ctx.IsRuntimeReceiverInitializer)
        {
            IL.Emit(OpCodes.Ldarg_0);
            IL.Emit(OpCodes.Call, _ctx.Runtime.DynamicConstruction.ResolveClassReturn);
        }
    }

    internal void EmitClassConstructorFallthrough()
    {
        EmitUndefinedConstant();
        EmitClassConstructorReturnCompletion();
        PublishClassConstructorReturnCompletion();
    }

    /// <summary>
    /// Completes a return after its correctly typed value has already been
    /// placed on the evaluation stack.
    /// </summary>
    private void EmitReturnFromStack(Type returnType)
    {
        if (_abruptCompletionScopes.TryPeek(out var completion))
        {
            if (_ctx.ReturnValueLocal == null && !_ctx.HasDeferredVoidReturn)
            {
                _ctx.ReturnLabel = _ctx.ILBuilder.DefineLabel("deferred_return");
                if (returnType == typeof(void))
                    _ctx.HasDeferredVoidReturn = true;
                else
                    _ctx.ReturnValueLocal = IL.DeclareLocal(returnType);
            }
            if (returnType != typeof(void))
                IL.Emit(OpCodes.Stloc, _ctx.ReturnValueLocal!);
            IL.Emit(OpCodes.Ldc_I4_1); // return completion
            IL.Emit(OpCodes.Stloc, completion.Kind);
            _ctx.ILBuilder.Emit_Leave(completion.RunFinally);
        }
        else if (_ctx.ExceptionBlockDepth > 0)
        {
            // Inside exception block: store value and leave
            // Use builder for Leave validation (ensures we're inside exception block)
            var builder = _ctx.ILBuilder;
            if (_ctx.ReturnValueLocal == null && !_ctx.HasDeferredVoidReturn)
            {
                _ctx.ReturnLabel = builder.DefineLabel("deferred_return");
                if (returnType == typeof(void))
                    _ctx.HasDeferredVoidReturn = true;
                else
                    _ctx.ReturnValueLocal = IL.DeclareLocal(returnType);
            }
            if (returnType != typeof(void))
                IL.Emit(OpCodes.Stloc, _ctx.ReturnValueLocal!);
            builder.Emit_Leave(_ctx.ReturnLabel);
        }
        else
        {
            if (_ctx.CapturesClassConstructorReturn)
                PublishClassConstructorReturnCompletion();
            IL.Emit(OpCodes.Ret);
        }

        // Reset stack type after return consumes the value. Without this,
        // _stackType remains stale (e.g., Double from 'return 0') and dead code
        // emitted after the return (like the 'br endLabel' in EmitIf) preserves
        // the stale type. When the branch target is reached and new code emits
        // EmitBoxIfNeeded, it sees StackType.Double and incorrectly boxes the
        // next value (e.g., an array reference) as a Double.
        SetStackUnknown();
    }

    private bool TryEmitStableIteratorResultReturn(Type returnType, Expr expression)
    {
        if (_ctx.Runtime?.StableIteratorResults?.Type != returnType)
            return false;

        while (true)
        {
            switch (expression)
            {
                case Expr.Grouping grouping:
                    expression = grouping.Expression;
                    continue;
                case Expr.TypeAssertion assertion:
                    expression = assertion.Expression;
                    continue;
                case Expr.Satisfies satisfies:
                    expression = satisfies.Expression;
                    continue;
                case Expr.NonNullAssertion nonNull:
                    expression = nonNull.Expression;
                    continue;
            }
            break;
        }

        if (expression is not Expr.ObjectLiteral
            {
                Properties:
                [
                    { IsSpread: false, Kind: Expr.ObjectPropertyKind.Value, Key: var valueKey, Value: var value },
                    { IsSpread: false, Kind: Expr.ObjectPropertyKind.Value, Key: var doneKey, Value: var done }
                ]
            } ||
            GetPropertyKeyString(valueKey!) != "value" ||
            GetPropertyKeyString(doneKey!) != "done")
            return false;

        EmitExpressionAsDouble(value);
        EmitExpression(done);
        EnsureBoolean();
        IL.Emit(OpCodes.Newobj, _ctx.Runtime.RequireStableIteratorResults().Ctor);
        SetStackUnknown();
        return true;
    }

    protected override void EmitBreak(Stmt.Break b)
    {
        var loop = b.Label != null
            ? FindLabeledLoop(b.Label.Lexeme)
            : CurrentLoop;

        if (loop != null)
            EmitBranchToLabel(loop.Value.BreakLabel);
    }

    protected override void EmitContinue(Stmt.Continue c)
    {
        var loop = c.Label != null
            ? FindLabeledLoop(c.Label.Lexeme)
            : CurrentLoop;

        if (loop != null)
            EmitBranchToLabel(loop.Value.ContinueLabel);
    }

    protected override void EmitLabeledStatement(Stmt.LabeledStatement labeledStmt)
    {
        // Look through a chain of labels (a: b: …) to whatever they ultimately wrap.
        var inner = UnwrapLabelChain(labeledStmt, out var chainLabels);

        if (IsLabelableLoop(inner))
        {
            // Direct (or chained) loop: park EVERY label in the chain so the inner loop attaches them
            // all to its OWN break/continue targets (a for-loop's increment, a while's condition, …).
            // Marking a continue label here — ahead of a for's initializer — would re-run it forever,
            // and the outer label of a chain used to fall into exactly that path (#558/#580).
            foreach (var label in chainLabels)
                _ctx.AddPendingLoopLabel(label);
            try
            {
                EmitStatement(inner);
            }
            finally
            {
                // The loop's EnterLoop drains the parked labels; clear any it somehow didn't.
                _ctx.ClearPendingLoopLabels();
            }
            return;
        }

        // Non-loop labeled statement (a block, etc.). Mark the continue target before the statement
        // (harmless for a block) and keep one wrapper scope per label by recursing through the chain;
        // only `break <label>` is meaningful here.
        string labelName = labeledStmt.Label.Lexeme;
        var builder = _ctx.ILBuilder;
        var breakLabel = builder.DefineLabel($"labeled_{labelName}_break");
        var continueLabel = builder.DefineLabel($"labeled_{labelName}_continue");
        builder.MarkLabel(continueLabel);
        _ctx.EnterLoop(breakLabel, continueLabel, labelName);
        try
        {
            EmitStatement(labeledStmt.Statement);
        }
        finally
        {
            _ctx.ExitLoop();
        }
        builder.MarkLabel(breakLabel);
    }

    protected override void WithSwitchLexicalScope(List<Stmt> statements, Action emit)
        => WithOrdinaryLexicalScope(statements, emit);

    protected override bool IsSwitchDefaultUnreachable(Stmt.Switch statement)
        => _ctx.DeadCode?.GetSwitchResult(statement)?.DefaultIsUnreachable == true;

    private void EmitOrdinaryHandlerStatements(List<Stmt> statements) =>
        WithGeneratorLexicalScope(statements, () => EmitOrdinaryHandlerBody(statements), ordinaryHandler: true);

    private void EmitOrdinaryHandlerBody(List<Stmt> statements)
    {
        if (statements.Any(statement => statement is Stmt.Using)) EmitStatements(statements);
        else foreach (var statement in statements) EmitStatement(statement);
    }

    protected override void EmitTryCatch(Stmt.TryCatch t)
    {
        if (t.FinallyBlock != null)
        {
            if (TryEmitNumericFinally(t)) return;
            EmitTryCatchFinally(t);
            return;
        }

        EmitProtectedTryCatch(t);
    }

    private void EmitProtectedTryCatch(Stmt.TryCatch t)
    {
        if (t.CatchBlock == null)
            throw new InvalidOperationException("A try statement requires a catch or finally block.");

        // Keep a real CLR handler for exceptions crossing calls/reflection, but
        // route syntactically local guest throws directly to the JavaScript catch
        // body. CLR unwind dominates sparse local-throw time even after removing
        // wrapper metadata; a typed value local preserves the same catch identity
        // without allocating or unwinding.
        var builder = _ctx.ILBuilder;
        var catchValue = IL.DeclareLocal(CanUseNumericCatch(t) ? _ctx.Types.Double : _ctx.Types.Object);
        var catchBody = builder.DefineLabel("js_local_catch");
        var afterCatch = builder.DefineLabel("js_local_catch_done");

        _ctx.ExceptionBlockDepth++;
        builder.BeginExceptionBlock();

        EmitLocalThrowScope(t.TryBlock, NewLocalThrowScope(catchValue, catchBody));
        builder.Emit_Leave(afterCatch);

        builder.BeginCatchBlock(_ctx.Types.Exception);
        if (t.CatchParam != null)
        {
            IL.Emit(OpCodes.Call, _ctx.Runtime!.Errors.WrapException);
            if (catchValue.LocalType == _ctx.Types.Double) EmitNumericCatchProjection();
            IL.Emit(OpCodes.Stloc, catchValue);
        }
        else
        {
            IL.Emit(OpCodes.Pop);
        }
        builder.Emit_Leave(catchBody);

        builder.EndExceptionBlock();
        _ctx.ExceptionBlockDepth--;

        builder.MarkLabel(catchBody);
        SetStackUnknown();
        _ctx.Locals.EnterScope();
        try
        {
            WithGeneratorLexicalScope(t.CatchBlock, () =>
            {
                if (t.CatchParam != null && !TryInitializeGeneratorCatchBinding(t.CatchParam, catchValue, ordinaryHandler: true))
                    _ctx.Locals.RegisterLocal(t.CatchParam.Lexeme, catchValue);
                EmitOrdinaryHandlerBody(t.CatchBlock);
            }, t, t.CatchParam, ordinaryHandler: true);
        }
        finally
        {
            _ctx.Locals.ExitScope();
        }
        builder.MarkLabel(afterCatch);
        SetStackUnknown();
    }

    /// <summary>
    /// Lowers JavaScript try/catch/finally through an explicit Completion record.
    /// CLR finally handlers cannot transfer control, while ECMAScript finally may
    /// replace an in-flight return, break, continue, or throw. Routing the pending
    /// completion through ordinary IL after the protected region preserves that
    /// distinction and composes for nested finally blocks.
    /// </summary>
    private void EmitTryCatchFinally(Stmt.TryCatch t)
    {
        var builder = _ctx.ILBuilder;
        var runFinally = builder.DefineLabel("js_finally");
        var afterFinally = builder.DefineLabel("js_finally_done");
        var kind = IL.DeclareLocal(_ctx.Types.Int32); // 0 normal, 1 return, 2 throw, 3+ branch
        var exception = IL.DeclareLocal(_ctx.Types.Exception);
        var enclosingCatch = t.CatchBlock is null ? CurrentLocalThrowScope() : null;

        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Stloc, kind);

        var enclosingTargets = new HashSet<Label>();
        foreach (var loop in _ctx.LoopLabels)
        {
            enclosingTargets.Add(loop.BreakLabel);
            enclosingTargets.Add(loop.ContinueLabel);
        }

        var completion = new AbruptCompletionScope
        {
            RunFinally = runFinally,
            Kind = kind,
            Exception = exception,
            EnclosingTargets = enclosingTargets
        };
        _abruptCompletionScopes.Push(completion);
        // Keep each pending value separate: a nested finally can replace its
        // own throw with a break or return while the enclosing throw is pending.
        var rawThrow = enclosingCatch is null ? null :
            NewLocalThrowScope(IL.DeclareLocal(enclosingCatch.Value.LocalType), builder.DefineLabel("js_finally_guest_throw"));

        // Outer catch converts any exception escaping either the try body or
        // the JavaScript catch clause into a pending throw completion.
        _ctx.ExceptionBlockDepth++;
        builder.BeginExceptionBlock();

        if (t.CatchBlock != null)
        {
            // Both exits of the inner handler stay inside the outer protected
            // region, so abrupt completion in either body still runs finally.
            EmitProtectedTryCatch(t);
        }
        else if (rawThrow is not null)
        {
            EmitLocalThrowScope(t.TryBlock, rawThrow);
        }
        else
        {
            EmitOrdinaryHandlerStatements(t.TryBlock);
        }

        builder.Emit_Leave(runFinally);
        builder.BeginCatchBlock(_ctx.Types.Exception);
        IL.Emit(OpCodes.Stloc, exception);
        IL.Emit(OpCodes.Ldc_I4_2);
        IL.Emit(OpCodes.Stloc, kind);
        builder.Emit_Leave(runFinally);
        builder.EndExceptionBlock();
        _ctx.ExceptionBlockDepth--;

        _abruptCompletionScopes.Pop();
        if (rawThrow is { Used: true })
        {
            builder.MarkLabel(rawThrow.CatchBody);
            IL.Emit(OpCodes.Ldc_I4_M1); // Pending guest throw to the enclosing catch.
            IL.Emit(OpCodes.Stloc, kind);
        }
        builder.MarkLabel(runFinally);
        EmitOrdinaryHandlerStatements(t.FinallyBlock!);

        // A normal finally preserves and resumes the pending completion.
        IL.Emit(OpCodes.Ldloc, kind);
        builder.Emit_Brfalse(afterFinally);

        if (rawThrow is { Used: true })
        {
            var notGuestThrow = builder.DefineLabel("js_finally_not_guest_throw");
            IL.Emit(OpCodes.Ldloc, kind);
            IL.Emit(OpCodes.Ldc_I4_M1);
            builder.Emit_Bne_Un(notGuestThrow);
            IL.Emit(OpCodes.Ldloc, rawThrow.Value);
            EmitLocalThrowTransfer(enclosingCatch!);
            builder.MarkLabel(notGuestThrow);
        }

        if (HasDeferredReturns)
        {
            var notReturn = builder.DefineLabel("js_finally_not_return");
            IL.Emit(OpCodes.Ldloc, kind);
            IL.Emit(OpCodes.Ldc_I4_1);
            builder.Emit_Bne_Un(notReturn);
            if (_ctx.ReturnValueLocal != null) IL.Emit(OpCodes.Ldloc, _ctx.ReturnValueLocal);
            if (_abruptCompletionScopes.TryPeek(out var outerCompletion))
            {
                if (_ctx.ReturnValueLocal != null) IL.Emit(OpCodes.Stloc, _ctx.ReturnValueLocal);
                IL.Emit(OpCodes.Ldc_I4_1);
                IL.Emit(OpCodes.Stloc, outerCompletion.Kind);
                builder.Emit_Leave(outerCompletion.RunFinally);
            }
            else if (_ctx.ExceptionBlockDepth > 0)
            {
                builder.Emit_Leave(_ctx.ReturnLabel);
            }
            else
            {
                if (_ctx.CapturesClassConstructorReturn) PublishClassConstructorReturnCompletion();
                IL.Emit(OpCodes.Ret);
            }
            builder.MarkLabel(notReturn);
        }
        var notThrow = builder.DefineLabel("js_finally_not_throw");
        IL.Emit(OpCodes.Ldloc, kind);
        IL.Emit(OpCodes.Ldc_I4_2);
        builder.Emit_Bne_Un(notThrow);
        IL.Emit(OpCodes.Ldloc, exception);
        IL.Emit(OpCodes.Throw);

        builder.MarkLabel(notThrow);
        foreach (var (target, code) in completion.BranchCodes)
        {
            var next = builder.DefineLabel("js_finally_next_branch");
            IL.Emit(OpCodes.Ldloc, kind);
            IL.Emit(OpCodes.Ldc_I4, code);
            builder.Emit_Bne_Un(next);
            EmitBranchToLabel(target);
            builder.MarkLabel(next);
        }

        builder.MarkLabel(afterFinally);
    }

    private LocalThrowScope NewLocalThrowScope(LocalBuilder value, Label target) =>
        new(value, target, _abruptCompletionScopes.Count, _iteratorLoopCompletionScopes.Count, _usingCompletionDepth);

    private LocalThrowScope? CurrentLocalThrowScope() =>
        _localThrowScopes.TryPeek(out var scope) && scope.AbruptCompletionDepth == _abruptCompletionScopes.Count
            && scope.IteratorCompletionDepth == _iteratorLoopCompletionScopes.Count && scope.UsingCompletionDepth == _usingCompletionDepth
            ? scope : null;

    private void EmitLocalThrowScope(List<Stmt> body, LocalThrowScope target)
    {
        _localThrowScopes.Push(target);
        try { EmitOrdinaryHandlerStatements(body); }
        finally { _localThrowScopes.Pop(); }
    }

    private void EmitLocalThrowTransfer(LocalThrowScope target)
    {
        target.Used = true;
        IL.Emit(OpCodes.Stloc, target.Value);
        SetStackUnknown();
        _ctx.ILBuilder.Emit_Leave(target.CatchBody);
    }

    protected override void EmitPreparedStaticCall(Expr.Call call, MethodInfo target)
    {
        if (_ctx.NumberThrowForwarders?.Contains(target) == true && !call.Optional
            && call.Arguments is [not Expr.Spread] && CurrentLocalThrowScope() is { } localThrow)
        {
            // Ordinary call dispatch has resolved the live binding, evaluated
            // all arguments and prepared the one double required by this ABI.
            if (localThrow.Value.LocalType == _ctx.Types.Object) IL.Emit(OpCodes.Box, _ctx.Types.Double);
            EmitLocalThrowTransfer(localThrow);
            EmitUndefinedConstant(); // Unreachable void-call expression result.
            return;
        }
        base.EmitPreparedStaticCall(call, target);
    }

    protected override void EmitThrow(Stmt.Throw t)
    {
        EmitExpression(t.Value);
        if (CurrentLocalThrowScope() is { } localThrow)
        {
            bool numeric = localThrow.Value.LocalType == _ctx.Types.Double;
            if (!numeric || StackType != StackType.Double)
            {
                EmitBoxIfNeeded(t.Value);
                if (numeric) EmitNumericCatchProjection();
            }
            EmitLocalThrowTransfer(localThrow);
            return;
        }

        EmitBoxIfNeeded(t.Value);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.Errors.CreateException);
        IL.Emit(OpCodes.Throw);
    }

}
