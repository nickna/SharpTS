using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Compilation.CallHandlers;
using SharpTS.Compilation.Emitters;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public abstract partial class ExpressionEmitterBase
{
    /// <summary>
    /// Returns the hoisted 'this' field from the state machine builder, if available.
    /// Override in emitters that support class context (async methods, async generators).
    /// Arrow functions return null since they don't have their own 'this'.
    /// </summary>
    protected virtual FieldBuilder? GetThisField() => null;

    /// <summary>
    /// Shared call handler registry used by all emitter types.
    /// Handlers are stateless — all state comes from IEmitterContext.Context.
    /// </summary>
    protected static readonly CallHandlerRegistry _callHandlers = CallHandlerRegistry.CreateDefault();

    #region Shared Call Dispatch

    protected Expr.Literal? ResolvePureAsyncCall(Expr expression)
    {
        if (Ctx.ResolvePureAsyncLiteral == null ||
            expression is not Expr.Call { Optional: false, PreparedEvalStatements: null,
                IsCapturedIntrinsicEval: false, Callee: Expr.Variable callee, Arguments.Count: 0 })
            return null;
        var name = callee.Name.Lexeme;
        if (Resolver.HasVariable(name) || Ctx.HasLoopBodyBindingAccess(name) ||
            TryGetClassDefinitionCaptureSlot(name, out _))
            return null;
        return Ctx.ResolvePureAsyncLiteral(Ctx, callee);
    }

    /// <summary>
    /// Shared EmitCall implementation used by all emitter types.
    /// Uses the handler chain for pattern-based dispatch, then falls through
    /// to remaining cases (super, class statics, method calls, direct function calls).
    /// </summary>
    protected virtual void EmitCall(Expr.Call c)
    {
        if (TryEmitGuestSuperCall(c)) return;
        if (TryEmitGuestThisCall(c)) return;
        if (TryEmitNumericRestCompanionCall(c)) return;
        if (TryEmitStaticIndirectEvalGlobal(c))
            return;

        // CommonJS: literal require('./literal') → direct $GetExports() call.
        // Placed at the top so it works in async/generator state machine emitters too
        // (which inherit this method without overriding the prefix dispatch).
        if (TryEmitCjsRequireCall(c))
            return;

        // Share the runtime contract with aliased and constructed calls.
        if (c.Callee is Expr.Variable { Name.Lexeme: "Function" }
            && !Resolver.HasVariable("Function") && !Ctx.HasVisibleValueBinding("Function"))
        {
            EmitFunctionConstructor(c.Arguments);
            return;
        }

        // Handler chain covers: console methods, fetch, parseInt/isNaN/isFinite,
        // setTimeout/clearTimeout/setInterval/clearInterval/queueMicrotask, Symbol/BigInt/Date/Error,
        // Date.now(), Math/JSON/Object/Array/Number/Promise/Symbol statics, built-in module methods,
        // __objectRest
        if (_callHandlers.TryHandle(this, c))
            return;

        // Optional-chain method calls (a.b?.m(x)) short-circuit to undefined
        // when a link is nullish — must be explicit now that InvokeMethodValue
        // throws for non-callable callees (#260).
        if (TryEmitOptionalChainMethodCall(c))
            return;

        // Special case: super.method() call — emit non-virtual Call to base method
        if (c.Callee is Expr.Super superMethodExpr && superMethodExpr.Method != null && superMethodExpr.Method.Lexeme != "constructor")
        {
            if (TryEmitSuperMethodCall(superMethodExpr.Method.Lexeme, c.Arguments))
                return;
        }

        // Handle structuredClone() global function
        if (c.Callee is Expr.Variable scVar && scVar.Name.Lexeme == "structuredClone")
        {
            EmitStructuredClone(c.Arguments);
            return;
        }

        // Handle fetch() with type assertions/groupings unwrapped
        if (c.Callee is not Expr.Variable)
        {
            Expr fetchCallee = c.Callee;
            bool unwrapped = true;
            while (unwrapped)
            {
                unwrapped = false;
                if (fetchCallee is Expr.TypeAssertion ta2) { fetchCallee = ta2.Expression; unwrapped = true; }
                if (fetchCallee is Expr.Grouping g2) { fetchCallee = g2.Expression; unwrapped = true; }
            }
            if (fetchCallee is Expr.Variable fetchVar && fetchVar.Name.Lexeme == "fetch")
            {
                EmitFetchCall(c.Arguments);
                return;
            }
        }

        // Handle Expr.Get callee patterns (module.promises, class statics, instance methods)
        if (c.Callee is Expr.Get methodGet)
        {
            if (TryEmitGetCalleeViaBaseClass(c, methodGet))
                return;

            // For state machine emitters: fall through to function value call
            // ILEmitter overrides EmitCall and routes to EmitMethodCall instead
        }

        // Check if it's a built-in module method binding (e.g., import { readFile } from 'fs/promises')
        if (c.Callee is Expr.Variable builtInVar &&
            Ctx.BuiltInModuleMethodBindings?.TryGetValue(builtInVar.Name.Lexeme, out var binding) == true)
        {
            var builtInEmitter = Ctx.BuiltInModuleEmitterRegistry?.GetEmitter(binding.ModuleName);
            if (builtInEmitter != null && builtInEmitter.TryEmitMethodCall(this, binding.MethodName, c.Arguments))
            {
                SetStackUnknown();
                return;
            }
        }

        // Direct function call with full support: generics, rest params, overloads, spreads
        if (c.Callee is Expr.Variable funcVar)
        {
            string resolvedFuncName = Ctx.ResolveFunctionName(funcVar.Name.Lexeme);
            Ctx.Functions.TryGetValue(resolvedFuncName, out var methodBuilder);
            bool isStableDirectSelfCall =
                methodBuilder != null &&
                ReferenceEquals(Ctx.StableDirectSelfCallTarget, methodBuilder);

            // A function name backed by a static value field may be an import or a same-module
            // live ESM export. Both normally require value dispatch. The sole exception is the
            // current function's exact MethodBuilder when whole-module analysis proved its binding
            // is never reassigned: that recursive call is guaranteed to target the emitted method.
            bool isValueBackedFunction =
                Ctx.TopLevelStaticVars?.ContainsKey(funcVar.Name.Lexeme) == true;

            // A more-local binding of the same name (parameter, local, captured var, or a
            // hoisted nested function declaration) must shadow a module top-level function,
            // matching JS lexical scoping and the interpreter (#607). The variable-read path
            // (EmitVariable) already resolves the local binding before the top-level Functions
            // branch; the direct-call path bypasses the resolver, so without this guard a call
            // `h()` would silently hit the top-level `h` instead of the in-scope `h`. Defer to
            // the inner-function direct call (below) or the function-value call (fallback),
            // both of which honor the resolver's precedence.
            bool shadowedByLocalBinding = Resolver.HasVariable(funcVar.Name.Lexeme)
                || TryGetClassDefinitionCaptureSlot(funcVar.Name.Lexeme, out _);

            // Resolver.HasVariable intentionally includes TopLevelStaticVars for ordinary variable
            // reads, so a live export field makes it report true even when there is no more-local
            // shadow. For an authorized self-call only, separate those cases explicitly. Any real
            // parameter/local/display-class binding keeps the value-call path.
            if (shadowedByLocalBinding && isStableDirectSelfCall &&
                !Ctx.TryGetParameter(funcVar.Name.Lexeme, out _) &&
                !Ctx.CellBindingLocals.ContainsKey(funcVar.Name.Lexeme) &&
                !Ctx.Locals.HasLocal(funcVar.Name.Lexeme) &&
                Ctx.CapturedFunctionLocals?.Contains(funcVar.Name.Lexeme) != true &&
                Ctx.CapturedArrowLocals?.Contains(funcVar.Name.Lexeme) != true &&
                Ctx.ParentArrowCapturedLocals?.Contains(funcVar.Name.Lexeme) != true &&
                Ctx.ExtraArrowScopeBindings?.ContainsKey(funcVar.Name.Lexeme) != true &&
                Ctx.CapturedFields?.ContainsKey(funcVar.Name.Lexeme) != true)
            {
                shadowedByLocalBinding = false;
            }

            // Exception: a same-module top-level function referenced from within a nested
            // closure is materialized into a display-class capture field, so HasVariable
            // reports it — but it is the function itself, not a shadowing binding. Routing it
            // through the value-call path would drop the direct call's typed-parameter
            // conversions (e.g. the `path` stdlib's `posix.join` method calls module helper
            // `posixJoin(parts: string[])`, whose List<string> parameter a value call cannot
            // satisfy from a List<object>). Keep the direct call unless a genuine parameter or
            // local of the same name actually shadows it.
            if (shadowedByLocalBinding &&
                Ctx.Functions.ContainsKey(resolvedFuncName) &&
                Ctx.CapturedFields?.ContainsKey(funcVar.Name.Lexeme) == true &&
                !Ctx.TryGetParameter(funcVar.Name.Lexeme, out _) &&
                !Ctx.Locals.HasLocal(funcVar.Name.Lexeme))
            {
                shadowedByLocalBinding = false;
            }

            // Fixed-signature direct CLR calls cannot represent spread expansion
            // without first materializing the runtime argument list. Route spread
            // calls through the ordinary function-value path, which already expands
            // iterables and publishes the exact caller arguments for `arguments`.
            bool hasSpreadArguments = c.Arguments.Any(arg => arg is Expr.Spread);
            bool hasKnownRestParameter =
                Ctx.FunctionRestParams?.ContainsKey(resolvedFuncName) == true;
            bool directCallSupportsArguments = !hasSpreadArguments || hasKnownRestParameter;
            if (directCallSupportsArguments &&
                !shadowedByLocalBinding &&
                methodBuilder != null &&
                (!isValueBackedFunction ||
                 isStableDirectSelfCall))
            {
                MethodInfo targetMethod = methodBuilder;

                // Generic function instantiation
                if (methodBuilder.IsGenericMethodDefinition)
                {
                    var genericParams = Ctx.FunctionGenericParameters?.Require(methodBuilder)
                        ?? throw new InvalidOperationException("Function generic parameter owner is unavailable.");
                    if (c.TypeArgs != null && c.TypeArgs.Count > 0)
                    {
                        Type[] typeArgs = c.TypeArgs.Select(ResolveTypeArg).ToArray();
                        targetMethod = EmitGenerics.MakeGenericMethod(methodBuilder, typeArgs);
                    }
                    else
                    {
                        Type[] inferredArgs = new Type[genericParams.Count];
                        for (int i = 0; i < genericParams.Count; i++)
                        {
                            var baseConstraint = genericParams[i].BaseType;
                            inferredArgs[i] = (baseConstraint != null && !Types.IsObject(baseConstraint))
                                ? baseConstraint
                                : Types.Object;
                        }
                        targetMethod = EmitGenerics.MakeGenericMethod(methodBuilder, inferredArgs);
                    }
                }

                (int RestParamIndex, int RegularParamCount) restInfo = default;
                bool hasRestParam = Ctx.FunctionRestParams?.TryGetValue(resolvedFuncName, out restInfo) == true;

                if (Ctx.FunctionsCapturingArguments?.Contains(resolvedFuncName) == true
                    && Ctx.Runtime?.Arguments.CurrentField != null)
                {
                    EmitArgumentsObservingCall(c.Arguments, targetMethod.GetParameters(), hasRestParam);
                    EmitPreparedStaticCall(c, targetMethod);
                    return;
                }

                // Preserve the original arity-only optimization behind the
                // ordinary direct-call binding guards, including calls from
                // closures and methods outside exact alias-call analysis.
                if (hasRestParam && !hasSpreadArguments
                    && c.Arguments.Count >= restInfo.RegularParamCount
                    && c.Arguments.Skip(restInfo.RegularParamCount).All(arg => IsNumericType(Ctx.TypeMap?.Get(arg))
                        && Ctx.TypeMap?.IsUndefinedReachableReturn(arg) != true)
                    && Ctx.LiteralNumericRestMethods?.TryGetValue(resolvedFuncName, out var literalMethods) == true
                    && literalMethods.TryGetValue(c.Arguments.Count - restInfo.RegularParamCount, out var literalCompanion))
                {
                    targetMethod = literalCompanion;
                    hasRestParam = false;
                }

                var paramCount = targetMethod.GetParameters().Length;

                if (hasRestParam)
                {
                    if (EmitRestParameterCall(c.Arguments, restInfo.RegularParamCount,
                            targetMethod.GetParameters(), direct: (c, targetMethod)))
                        return;
                }
                else
                {
                    // Overload resolution: find matching overload for argument count
                    if (c.Arguments.Count < paramCount &&
                        Ctx.FunctionOverloads != null &&
                        Ctx.FunctionOverloads.TryGetValue(resolvedFuncName, out var overloads))
                    {
                        var matchingOverload = overloads.FirstOrDefault(o =>
                            o.GetParameters().Length == c.Arguments.Count);
                        if (matchingOverload != null)
                        {
                            targetMethod = matchingOverload;
                            paramCount = c.Arguments.Count;
                        }
                    }

                    // Store each converted arg to a temp for await-safety
                    // (async emitters may yield during EmitExpression).
                    //
                    // When a later argument can suspend (await/yield), spill each earlier argument
                    // to a *registered, boxed* object local: a parameter-typed IL local does not
                    // survive a deferred MoveNext re-entry (only state-machine fields do, #400), so
                    // the earlier arg would read back as null and the typed reload also fails IL
                    // verify (#436). Without a suspending argument — every call in the synchronous
                    // ILEmitter, and await-free calls in async/generator bodies — keep the cheaper
                    // parameter-typed locals (the JIT collapses the store/load and value-typed args
                    // stay unboxed).
                    var targetParams = targetMethod.GetParameters();
                    bool awaitSafe = AnyContainsSuspension(c.Arguments);
                    List<(LocalBuilder Local, Type ParamType, bool Boxed)> callArgTemps = [];

                    for (int i = 0; i < c.Arguments.Count; i++)
                    {
                        var arg = c.Arguments[i];
                        Type paramType = i < targetParams.Length ? targetParams[i].ParameterType : Types.Object;
                        if (arg is Expr.Spread spread)
                        {
                            // A spread in a fixed-arity (non-rest) call is passed as one boxed value.
                            if (awaitSafe)
                            {
                                callArgTemps.Add((SpillBoxed(spread.Expression), Types.Object, true));
                                continue;
                            }
                            EmitExpression(spread.Expression);
                            EnsureBoxed();
                            paramType = Types.Object;
                        }
                        else if (awaitSafe)
                        {
                            callArgTemps.Add((SpillConvertedArg(arg, paramType), paramType, true));
                            continue;
                        }
                        else
                        {
                            EmitExpression(arg);
                            if (i < targetParams.Length)
                                EmitConversionForParameter(arg, targetParams[i].ParameterType);
                            else
                                EnsureBoxed();
                        }
                        var temp = IL.DeclareLocal(paramType);
                        IL.Emit(OpCodes.Stloc, temp);
                        callArgTemps.Add((temp, paramType, false));
                    }

                    for (int i = c.Arguments.Count; i < paramCount; i++)
                    {
                        var pType = targetParams[i].ParameterType;
                        if (pType == Types.Object)
                        {
                            // Missing optional args default to undefined (JS spec)
                            IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Sentinels.UndefinedInstance);
                        }
                        else
                        {
                            EmitDefaultForType(pType);
                        }
                        // Defaults are emitted after every real argument, so no suspension can
                        // follow — a plain parameter-typed local is sufficient (Boxed = false).
                        var temp = IL.DeclareLocal(pType);
                        IL.Emit(OpCodes.Stloc, temp);
                        callArgTemps.Add((temp, pType, false));
                    }

                    // If the callee's body references JS `arguments`, publish the raw
                    // user args (exactly what the caller wrote — no null padding for
                    // optional slots, no declared-arity trimming) to the $TSFunction
                    // thread-static so the callee's prologue can reconstruct the full
                    // arguments object including extras past the declared arity (#64).
                    // Done *before* loading args onto the stack so we don't disturb
                    // the evaluation order for the call itself.
                    if (Ctx.FunctionsCapturingArguments?.Contains(resolvedFuncName) == true &&
                        Ctx.Runtime?.Arguments.CurrentField != null)
                    {
                        int publishCount = c.Arguments.Count;
                        IL.Emit(OpCodes.Ldc_I4, publishCount);
                        IL.Emit(OpCodes.Newarr, Types.Object);
                        for (int i = 0; i < publishCount; i++)
                        {
                            IL.Emit(OpCodes.Dup);
                            IL.Emit(OpCodes.Ldc_I4, i);
                            IL.Emit(OpCodes.Ldloc, callArgTemps[i].Local);
                            // Await-safe temps are already boxed objects; only parameter-typed
                            // value-type temps need boxing for the object[] arguments array.
                            if (!callArgTemps[i].Boxed && callArgTemps[i].ParamType.IsValueType)
                                IL.Emit(OpCodes.Box, callArgTemps[i].ParamType);
                            IL.Emit(OpCodes.Stelem_Ref);
                        }
                        IL.Emit(OpCodes.Stsfld, Ctx.Runtime.Arguments.CurrentField);
                    }

                    // Load args back onto stack for the call — but only up to the
                    // callee's declared arity. Extras are still evaluated (temps
                    // assigned above preserve side effects) but discarded per JS
                    // spec: "any extra arguments are simply ignored." Without this
                    // guard, passing more args than declared leaves orphans on
                    // the stack and produces InvalidProgramException at load time
                    // (#65, prerequisite for #64's zero-declared-param shape).
                    int loadCount = Math.Min(callArgTemps.Count, paramCount);
                    for (int i = 0; i < loadCount; i++)
                    {
                        IL.Emit(OpCodes.Ldloc, callArgTemps[i].Local);
                        // Await-safe temps hold a boxed object — coerce back to the declared
                        // parameter slot (unbox value types / downcast reference types).
                        if (callArgTemps[i].Boxed)
                            EmitCoerceBoxedToType(callArgTemps[i].ParamType);
                    }
                }

                EmitPreparedStaticCall(c, targetMethod);
                return;
            }
        }

        // Inner function direct call (recursive self-calls and sibling inner function calls)
        if (c.Callee is Expr.Variable innerFuncVar &&
            Ctx.InnerFunctionMethodsByName?.TryGetValue(innerFuncVar.Name.Lexeme, out var innerMethod) == true)
        {
            EmitInnerFunctionDirectCall(innerFuncVar.Name.Lexeme, innerMethod, c.Arguments);
            return;
        }

        // Non-escaping direct-call arrow (#858): `add(i)` where `add` is a non-escaping const-bound
        // CAPTURING arrow stored as a bare display-class instance in a typed local (see
        // EmitVarDeclaration). Emit a direct `callvirt Invoke` with unboxed typed args, skipping the
        // per-call $TSFunction wrapper + reflective InvokeMethodValue dispatch. Gated on the in-scope
        // slot's CLR type matching the display class, so a same-named binding in another scope (a
        // parameter, an object local, an async state-machine field) never hits this path.
        if (TryEmitDirectCallArrow(c))
            return;

        // Function value call with spread support
        EmitFunctionValueCall(c);
    }

    // The CLR arguments have been prepared on the stack for a static call.
    protected virtual void EmitPreparedStaticCall(Expr.Call call, MethodInfo target)
    {
        IL.Emit(OpCodes.Call, target);
        BoxReturnValueIfNeeded(target.ReturnType);
    }

    // Called after the call's inputs have been stored and before loading any of them.
    protected virtual void EmitCallCompletion(Expr.Call call, Action emit) => emit();

    /// <summary>
    /// Lowers a constant indirect eval of a single global identifier to the emitted
    /// script-global field. The runtime eval bridge has a separate interpreter scope and
    /// therefore cannot otherwise observe globals stored on the compiled Program type.
    /// Kept in the shared emitter because field initializers can be emitted by state-machine
    /// variants as well as the ordinary IL emitter.
    /// </summary>
    protected bool TryEmitStaticIndirectEvalGlobal(Expr.Call call)
    {
        Expr callee = call.Callee;
        while (callee is Expr.Grouping grouping)
            callee = grouping.Expression;

        Expr? calleeSideEffect = null;
        bool isKnownEval = false;
        if (callee is Expr.Comma
            {
                Right: Expr.Variable { Name.Lexeme: "eval" }
            } comma)
        {
            calleeSideEffect = comma.Left;
            isKnownEval = true;
        }
        else if (callee is Expr.Variable
            && Ctx.StaticIndirectEvalCalls?.Contains(call) == true)
        {
            isKnownEval = true;
        }

        if (!isKnownEval
            || call.Arguments.Count != 1
            || call.Arguments[0] is not Expr.Literal { Value: string source })
        {
            return false;
        }

        List<Stmt>? statements = null;
        Ctx.StaticDirectEvalStatements?.TryGetValue(call, out statements);
        if (statements is null)
        {
            try
            {
                statements = new Parser(new Lexer(source).ScanTokens()).ParseOrThrow();
            }
            catch
            {
                return false;
            }
        }

        if (Ctx.SingleSourceExecutionPolicy == SingleSourceExecutionPolicy.RejectModuleLoading
            && SingleSourceAnalyzer.ValidateModuleLoading(statements, "<eval>").Count > 0)
        {
            return false;
        }

        if (Ctx.IsScriptTopLevel && this is ILEmitter syncEmitter
            && statements.Any(statement => statement is Stmt.Function
                or Stmt.Var { IsVar: true, Initializer: Expr.ArrowFunction { IsAsync: true } }))
        {
            EmitCalleeSideEffect();
            return syncEmitter.TryEmitStaticDirectEval(call, source);
        }

        var executableStatements = statements
            .Where(statement => statement is not Stmt.Directive)
            .ToList();
        if (executableStatements is not [Stmt.Expression { Expr: var expression }])
        {
            return false;
        }

        // At classic-script top level, a small expression-only indirect eval can
        // execute directly against the emitted global bindings. This preserves
        // both completion values and updates to globals without pretending that
        // the interpreter bridge shares the compiled assembly's environment.
        if (Ctx.IsScriptTopLevel
            && expression is Expr.Literal or Expr.Variable or Expr.Assign or Expr.Call
                or Expr.PrefixIncrement or Expr.PostfixIncrement)
        {
            Ctx.NativeClrAdmission?.RecordUnclassifiedSourceBoundary(call,
                "static eval lowering is outside the captured CLR source proof");
            EmitCalleeSideEffect();
            EmitExpression(expression);
            EnsureBoxed();
            return true;
        }

        if (expression is not Expr.Variable identifier)
            return false;

        FieldBuilder? globalField = null;
        FieldBuilder? capturedField = null;
        bool isStaticGlobal = Ctx.TopLevelStaticVars?.TryGetValue(
            identifier.Name.Lexeme, out globalField) == true;
        bool isCapturedGlobal = Ctx.CapturedTopLevelVars?.Contains(identifier.Name.Lexeme) == true
            && Ctx.EntryPointDisplayClassFields?.TryGetValue(
                identifier.Name.Lexeme, out capturedField) == true
            && Ctx.EntryPointDisplayClassStaticField != null;
        if (!isStaticGlobal && !isCapturedGlobal)
            return false;

        Ctx.NativeClrAdmission?.RecordUnclassifiedSourceBoundary(call,
            "static eval global-read lowering is outside the captured CLR source proof");
        EmitCalleeSideEffect();
        if (isStaticGlobal)
        {
            IL.Emit(OpCodes.Ldsfld, globalField!);
        }
        else
        {
            IL.Emit(OpCodes.Ldsfld, Ctx.EntryPointDisplayClassStaticField!);
            IL.Emit(OpCodes.Ldfld, capturedField!);
        }
        SetStackUnknown();
        return true;

        void EmitCalleeSideEffect()
        {
            if (calleeSideEffect is null)
                return;
            EmitExpression(calleeSideEffect);
            EnsureBoxed();
            IL.Emit(OpCodes.Pop);
        }
    }

    /// <summary>
    /// Fast path for a non-escaping const-bound arrow invoked by name (#858 and its follow-up). Returns
    /// false (caller falls back to the generic value-call) unless every guard holds: the callee is a
    /// bare, non-optional variable flagged by <see cref="NonEscapingArrowLocalAnalyzer"/> with a known
    /// arrow method; the call has no spread / type arguments and matches the declared arity; and no
    /// argument can suspend (defensive for state-machine emitters that inherit this method but never
    /// produce the binding). Two shapes are handled, both keyed on the *actual in-scope binding* so a
    /// same-named parameter/local in another scope can never match:
    /// <list type="bullet">
    ///   <item><b>capturing</b> — the arrow has a display class; the binding stored the bare display
    ///   instance in a typed local. Keyed on that local's CLR type; emitted as `callvirt Invoke` with
    ///   the instance as receiver.</item>
    ///   <item><b>non-capturing</b> — the arrow is a static method with no instance; the binding tagged
    ///   its in-scope slot with the arrow node. Keyed on that tag; emitted as a direct `call` (no
    ///   receiver).</item>
    /// </list>
    /// Either way value-typed params (double/bool) stay unboxed — no per-call boxing or object[].
    /// </summary>
    private bool TryEmitDirectCallArrow(Expr.Call c)
    {
        if (c.Callee is not Expr.Variable arrowVar || c.Optional)
            return false;
        if (c.TypeArgs is { Count: > 0 })
            return false;
        if (Ctx.DirectCallArrowBindings == null ||
            !Ctx.DirectCallArrowBindings.TryGetValue(arrowVar.Name.Lexeme, out var arrow) ||
            !Ctx.ArrowMethods.TryGetValue(arrow, out var method))
            return false;

        // Resolve and validate the in-scope binding. Capturing → typed display-class local; non-capturing
        // → tagged marker slot. A miss on either keying means this name is NOT our optimized binding here.
        LocalBuilder? receiver = null;
        if (Ctx.DisplayClasses.TryGetValue(arrow, out var displayClass))
        {
            if (!Ctx.Locals.TryGetLocal(arrowVar.Name.Lexeme, out var arrowLocal) ||
                arrowLocal.LocalType != displayClass)
                return false;
            receiver = arrowLocal;
        }
        else
        {
            if (!Ctx.Locals.TryGetTag(arrowVar.Name.Lexeme, out var tag) || !ReferenceEquals(tag, arrow))
                return false;
        }

        var parameters = method.GetParameters();
        if (c.Arguments.Count != parameters.Length)
            return false;
        if (c.Arguments.Any(a => a is Expr.Spread) || AnyContainsSuspension(c.Arguments))
            return false;

        // Receiver (display instance) first for the capturing/instance call; none for the static call.
        // Then each argument converted to its declared parameter slot.
        if (receiver != null)
            IL.Emit(OpCodes.Ldloc, receiver);
        for (int i = 0; i < c.Arguments.Count; i++)
        {
            EmitExpression(c.Arguments[i]);
            EmitConversionForParameter(c.Arguments[i], parameters[i].ParameterType);
        }
        IL.Emit(receiver != null ? OpCodes.Callvirt : OpCodes.Call, method);
        BoxReturnValueIfNeeded(method.ReturnType);
        return true;
    }

    /// <summary>
    /// Emits a method call whose name (e.g. <c>charAt</c>) collides with a built-in string
    /// method, but whose static receiver type is <i>not</i> known to be a string. The
    /// naive "fall back to the string strategy" path crashes at runtime with
    /// <c>InvalidCastException</c> when the receiver is actually a user class with its
    /// own <c>charAt</c> (e.g. yaml's Lexer). Instead, emit dynamic method lookup that
    /// preserves <c>this</c>: <c>InvokeMethodValue(obj, GetProperty(obj, methodName), args)</c>.
    /// String receivers still resolve correctly — <c>GetProperty</c> routes string method
    /// lookups to the built-in string prototype, and <c>InvokeMethodValue</c> binds the
    /// receiver so the built-in can read it back.
    /// </summary>
    protected void EmitDynamicMethodCallPreservingThis(Expr obj, string methodName, List<Expr> arguments)
    {
        EmitExpression(obj);
        EnsureBoxed();
        // SpillStoreObject (not a plain local) so the receiver survives a MoveNext re-entry when a
        // later argument suspends (#400/#614); in the synchronous emitter it is just a plain local.
        var objLocal = _helpers.SpillStoreObject();

        // Fast path: if receiver is a string at runtime, dispatch to the string-strategy path
        // directly. GetProperty(str, methodName) returns null for everything except "length",
        // so the generic path below would produce null → InvokeMethodValue(_, null, _) → null.
        // This matters in generator/async bodies where TypeMap typically can't prove the
        // receiver is a string.
        if (IsRuntimeDispatchableStringMethod(methodName))
        {
            // The string fast path and the generic GetProperty path both contain the arguments and
            // are mutually exclusive at runtime. When an argument can suspend, spill the arguments
            // once here so each `await`/`yield` is emitted exactly once — emitting them in both
            // branches would emit the suspension twice and desync the await-state counter (#614).
            LocalBuilder[]? argLocals = AnyContainsSuspension(arguments)
                ? arguments.Select(SpillBoxed).ToArray()
                : null;

            var notStringLabel = IL.DefineLabel();
            var endLabel = IL.DefineLabel();
            IL.Emit(OpCodes.Ldloc, objLocal);
            IL.Emit(OpCodes.Isinst, Types.String);
            IL.Emit(OpCodes.Brfalse, notStringLabel);

            EmitRuntimeStringMethod(objLocal, methodName, arguments, argLocals);
            IL.Emit(OpCodes.Br, endLabel);

            IL.MarkLabel(notStringLabel);
            EmitGetPropertyAndInvoke(objLocal, methodName, arguments, argLocals);
            IL.MarkLabel(endLabel);
            SetStackUnknown();
            return;
        }

        EmitGetPropertyAndInvoke(objLocal, methodName, arguments);
        SetStackUnknown();
    }

    public virtual void EmitRuntimeStringReceiverCall(Expr receiver, string methodName, List<Expr> arguments)
    {
        EmitExpression(receiver);
        EnsureBoxed();
        var local = _helpers.SpillStoreObject();
        EmitGetPropertyAndInvoke(local, methodName, arguments);
        SetStackUnknown();
    }

    protected void EmitGetPropertyAndInvoke(LocalBuilder objLocal, string methodName, List<Expr> arguments, LocalBuilder[]? argLocals = null)
    {
        // ECMA-262 §13.3.2.1: evaluating the member-access callee `recv.method`
        // performs RequireObjectCoercible(recv), so an undefined receiver throws
        // TypeError *before* ArgumentListEvaluation (§13.3.6.1 step 2 runs before
        // the callability check in steps 3/4). $Runtime.GetProperty returns
        // undefined for a nullish base (so optional chains can short-circuit),
        // which would otherwise defer the throw past the arguments and run their
        // side effects. Enforce coercibility here, on the non-optional method-call
        // path. (test262 language/expressions/call/11.2.3-3_3)
        EmitThrowIfReceiverUndefined(objLocal, methodName);

        // Resolve the method first (property lookup precedes argument evaluation, per spec) and
        // store it, so the receiver and resolved fn aren't left on the IL stack while arguments are
        // evaluated — a later argument can suspend (await/yield), which requires a clear stack.
        IL.Emit(OpCodes.Ldloc, objLocal);
        IL.Emit(OpCodes.Ldstr, methodName);
        IL.Emit(OpCodes.Call, Ctx.Runtime!.ObjectRead.Property); // → fn
        var fnLocal = _helpers.SpillStoreObject();

        // An argument may open a resumed-generator exception guard without
        // containing a suspension itself. Finish argument evaluation before
        // placing any invocation operands on the stack.
        if (argLocals is null)
            EmitArgsArrayWithSpread(arguments);
        else
            EmitBoxedArgsArray(arguments, argLocals);
        var argumentValues = IL.DeclareLocal(Types.ObjectArray);
        IL.Emit(OpCodes.Stloc, argumentValues);
        IL.Emit(OpCodes.Ldloc, objLocal);                // receiver for InvokeMethodValue
        IL.Emit(OpCodes.Ldloc, fnLocal);                 // resolved fn
        IL.Emit(OpCodes.Ldloc, argumentValues);
        IL.Emit(OpCodes.Call, Ctx.Runtime!.Invocation.Method);
    }

    /// <summary>
    /// True for compile-time null-placeholder globals — globals that emit CLR
    /// <c>null</c> and rely on special-cased property access (currently just
    /// <c>process</c>, see <c>EmitVariable</c>'s <c>process</c> branch). An
    /// uncovered property on such a placeholder yields <c>null</c>/<c>undefined</c>
    /// via <c>GetProperty</c>'s null branch rather than a <c>TypeError</c>, because
    /// the receiver is a stand-in for a host object whose full reification isn't
    /// emitted — not a runtime JS <c>null</c>. Exempting it preserves the
    /// pre-#735/#733 behavior for <c>process.X</c> reads/writes the dedicated
    /// emitters don't cover (#735/#733).
    /// </summary>
    protected static bool IsNullPlaceholderGlobal(Expr receiver) =>
        receiver is Expr.Variable v && v.Name.Lexeme == "process";

    /// <summary>
    /// Emits a guard that throws <c>TypeError</c> when <paramref name="objLocal"/>
    /// holds <c>$Undefined</c> or CLR <c>null</c> — the RequireObjectCoercible step a
    /// member-access callee performs before its arguments are evaluated. Missing-property reads
    /// (e.g. <c>o.bar</c> where <c>bar</c> is absent) yield <c>$Undefined</c>, so
    /// this catches <c>o.bar.gar(sideEffect())</c> before the side effect runs.
    ///
    /// Compiled sloppy-mode <c>this</c> is no longer represented as bare CLR <c>null</c>:
    /// it resolves to the globalThis sentinel (see <see cref="LocalVariableResolver.LoadThis"/>
    /// and <c>InvokeWithThis</c>), so a CLR <c>null</c> receiver here is an unambiguous
    /// genuine JS <c>null</c> and is rejected with the "Cannot read properties of null"
    /// message (#735). Symbols/primitives are coercible and pass through.
    /// </summary>
    protected void EmitThrowIfReceiverUndefined(LocalBuilder objLocal, string methodName, bool isWrite = false)
    {
        var action = isWrite ? "set" : "read";
        var actionIng = isWrite ? "setting" : "reading";
        var undefinedLabel = IL.DefineLabel();
        var nullLabel = IL.DefineLabel();
        var okLabel = IL.DefineLabel();

        IL.Emit(OpCodes.Ldloc, objLocal);
        IL.Emit(OpCodes.Isinst, Ctx.Runtime!.Sentinels.UndefinedType);
        IL.Emit(OpCodes.Brtrue, undefinedLabel);          // $Undefined → throw "undefined"

        IL.Emit(OpCodes.Ldloc, objLocal);
        IL.Emit(OpCodes.Brfalse, nullLabel);              // CLR null → throw "null"

        IL.Emit(OpCodes.Br, okLabel);

        IL.MarkLabel(undefinedLabel);
        IL.Emit(OpCodes.Ldstr, $"Cannot {action} properties of undefined ({actionIng} '{methodName}')");
        GuestErrorEmitter.ThrowErrorFromStack(IL, Ctx.Runtime!, Ctx.Runtime!.Errors.TypeErrorConstructor);

        IL.MarkLabel(nullLabel);
        IL.Emit(OpCodes.Ldstr, $"Cannot {action} properties of null ({actionIng} '{methodName}')");
        GuestErrorEmitter.ThrowErrorFromStack(IL, Ctx.Runtime!, Ctx.Runtime!.Errors.TypeErrorConstructor);

        IL.MarkLabel(okLabel);
    }

    /// <summary>
    /// ECMA-262 RequireObjectCoercible for a NON-optional member READ (<c>o.x</c>):
    /// with the boxed receiver on top of the stack, throws a guest <c>TypeError</c>
    /// when it is <c>$Undefined</c> or CLR <c>null</c>, leaving the receiver on the
    /// stack otherwise. The message distinguishes the two ("Cannot read properties of
    /// undefined|null (reading '<paramref name="propertyName"/>')"). The read-expression
    /// analog of <see cref="EmitThrowIfReceiverUndefined"/> (the method-call-callee guard)
    /// and the compiled counterpart of the interpreter's guard. Compiled sloppy-mode
    /// <c>this</c> now resolves to the globalThis sentinel instead of CLR <c>null</c>,
    /// so a null receiver here is an unambiguous genuine JS <c>null</c> (#735). Fixes
    /// #701 (undefined) and #735 (null). Callers MUST short-circuit the optional-chain
    /// case (<c>o?.x</c>) before calling this.
    /// </summary>
    protected void EmitThrowIfUndefinedReceiverOnStack(string propertyName)
    {
        var undefinedLabel = IL.DefineLabel();
        var nullLabel = IL.DefineLabel();
        var okLabel = IL.DefineLabel();

        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Isinst, Ctx.Runtime!.Sentinels.UndefinedType);
        IL.Emit(OpCodes.Brtrue, undefinedLabel);          // $Undefined → throw "undefined"

        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Brfalse, nullLabel);              // CLR null → throw "null"

        IL.Emit(OpCodes.Br, okLabel);

        IL.MarkLabel(undefinedLabel);
        IL.Emit(OpCodes.Pop);                             // discard receiver
        IL.Emit(OpCodes.Ldstr, $"Cannot read properties of undefined (reading '{propertyName}')");
        GuestErrorEmitter.ThrowErrorFromStack(IL, Ctx.Runtime!, Ctx.Runtime!.Errors.TypeErrorConstructor);

        IL.MarkLabel(nullLabel);
        IL.Emit(OpCodes.Pop);                             // discard receiver
        IL.Emit(OpCodes.Ldstr, $"Cannot read properties of null (reading '{propertyName}')");
        GuestErrorEmitter.ThrowErrorFromStack(IL, Ctx.Runtime!, Ctx.Runtime!.Errors.TypeErrorConstructor);

        IL.MarkLabel(okLabel);
    }

    /// <summary>
    /// Bracket-access (<c>o[k]</c>) counterpart of
    /// <see cref="EmitThrowIfUndefinedReceiverOnStack"/>: throws a guest
    /// <c>TypeError</c> when <paramref name="objLocal"/> holds <c>$Undefined</c> or
    /// CLR <c>null</c>, splicing the runtime key (<paramref name="keyLocal"/>, a boxed
    /// <see cref="object"/>) into the message to match Node ("Cannot read properties of
    /// undefined|null (reading '&lt;key&gt;')"). Leaves the stack untouched. Callers MUST
    /// short-circuit the optional-chain case first. (#701 undefined / #735 null)
    /// </summary>
    protected void EmitThrowIfUndefinedIndexReceiver(LocalBuilder objLocal, LocalBuilder keyLocal, bool isWrite = false)
    {
        var prefixUndef = isWrite
            ? "Cannot set properties of undefined (setting '"
            : "Cannot read properties of undefined (reading '";
        var prefixNull = isWrite
            ? "Cannot set properties of null (setting '"
            : "Cannot read properties of null (reading '";
        var undefinedLabel = IL.DefineLabel();
        var nullLabel = IL.DefineLabel();
        var okLabel = IL.DefineLabel();

        IL.Emit(OpCodes.Ldloc, objLocal);
        IL.Emit(OpCodes.Isinst, Ctx.Runtime!.Sentinels.UndefinedType);
        IL.Emit(OpCodes.Brtrue, undefinedLabel);          // $Undefined → throw "undefined"

        IL.Emit(OpCodes.Ldloc, objLocal);
        IL.Emit(OpCodes.Brfalse, nullLabel);              // CLR null → throw "null"

        IL.Emit(OpCodes.Br, okLabel);

        // "<prefix>" + key + "')" — Concat(object, object) is null-safe
        // (a null key stringifies to "").
        IL.MarkLabel(undefinedLabel);
        IL.Emit(OpCodes.Ldstr, prefixUndef);
        IL.Emit(OpCodes.Ldloc, keyLocal);
        IL.Emit(OpCodes.Call, Types.StringConcatObjectObject);
        IL.Emit(OpCodes.Ldstr, "')");
        IL.Emit(OpCodes.Call, Types.StringConcat2);
        GuestErrorEmitter.ThrowErrorFromStack(IL, Ctx.Runtime!, Ctx.Runtime!.Errors.TypeErrorConstructor);

        IL.MarkLabel(nullLabel);
        IL.Emit(OpCodes.Ldstr, prefixNull);
        IL.Emit(OpCodes.Ldloc, keyLocal);
        IL.Emit(OpCodes.Call, Types.StringConcatObjectObject);
        IL.Emit(OpCodes.Ldstr, "')");
        IL.Emit(OpCodes.Call, Types.StringConcat2);
        GuestErrorEmitter.ThrowErrorFromStack(IL, Ctx.Runtime!, Ctx.Runtime!.Errors.TypeErrorConstructor);

        IL.MarkLabel(okLabel);
    }

    /// <summary>
    /// Builds an <c>object[]</c> of the boxed call arguments on the stack. Stack: [] -&gt; [object[]].
    /// When <paramref name="argLocals"/> is non-null each element is loaded from those pre-spilled,
    /// already-boxed locals (await-safe: the arguments were evaluated and spilled by the caller, so
    /// no suspension is re-emitted here); otherwise each argument expression is emitted inline.
    /// </summary>
    protected void EmitBoxedArgsArray(List<Expr> arguments, LocalBuilder[]? argLocals)
    {
        IL.Emit(OpCodes.Ldc_I4, arguments.Count);
        IL.Emit(OpCodes.Newarr, Types.Object);
        for (int i = 0; i < arguments.Count; i++)
        {
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Ldc_I4, i);
            if (argLocals != null)
            {
                IL.Emit(OpCodes.Ldloc, argLocals[i]);
            }
            else
            {
                EmitExpression(arguments[i]);
                EnsureBoxed();
            }
            IL.Emit(OpCodes.Stelem_Ref);
        }
    }

    private static bool IsRuntimeDispatchableStringMethod(string methodName) => methodName is
        "substring" or "substr" or "charAt" or "charCodeAt" or "toUpperCase" or "toLowerCase"
        or "trim" or "trimStart" or "trimEnd" or "startsWith" or "endsWith"
        or "repeat" or "padStart" or "padEnd" or "at";

    /// <param name="argLocals">
    /// Pre-spilled, already-boxed argument locals to read from instead of re-emitting the argument
    /// expressions. The caller passes these when an argument can suspend so the <c>await</c>/<c>yield</c>
    /// is emitted exactly once (#614); null means emit the arguments inline.
    /// </param>
    private void EmitRuntimeStringMethod(LocalBuilder objLocal, string methodName, List<Expr> arguments, LocalBuilder[]? argLocals = null)
    {
        // Stack entry: (nothing — objLocal is the receiver). Push the string, then args, then call.
        IL.Emit(OpCodes.Ldloc, objLocal);
        IL.Emit(OpCodes.Castclass, Types.String);

        switch (methodName)
        {
            case "substring":
                // StringSubstring takes (string, object[]): pack args into object[].
                EmitBoxedArgsArray(arguments, argLocals);
                IL.Emit(OpCodes.Call, Ctx.Runtime!.Strings.Substring);
                break;

            case "substr":
                EmitBoxedArgsArray(arguments, argLocals);
                IL.Emit(OpCodes.Call, Ctx.Runtime!.Strings.Substr);
                break;

            case "toUpperCase":
                IL.Emit(OpCodes.Callvirt, Types.GetMethodNoParams(Types.String, "ToUpper"));
                break;

            case "toLowerCase":
                IL.Emit(OpCodes.Callvirt, Types.GetMethodNoParams(Types.String, "ToLower"));
                break;

            case "trim":
                IL.Emit(OpCodes.Callvirt, Types.GetMethodNoParams(Types.String, "Trim"));
                break;

            default:
                // Other known methods: fall back to GetProperty+Invoke; the caller still
                // returns a value, just not via the direct runtime method.
                IL.Emit(OpCodes.Pop); // pop the cast-to-string receiver we pushed
                EmitGetPropertyAndInvoke(objLocal, methodName, arguments, argLocals);
                break;
        }
    }

    /// <summary>
    /// Emits an exact call site proven eligible for scalar rest parameters.
    /// </summary>
    protected bool TryEmitNumericRestCompanionCall(Expr.Call call)
    {
        if (Ctx.NumericRestCallMethods?.TryGetValue(call, out var companion) != true || companion == null
            || AnyContainsSuspension(call.Arguments))
            return false;

        // The binding analysis proves both direct declarations and initialized
        // immutable aliases. Evaluating the arguments still occurs exactly once,
        // in source order; only unobservable rest materialization is removed.
        var parameters = companion.GetParameters();
        var inputs = Ctx.RuntimeFeatures?.NumericRestSpreadArguments.GetValueOrDefault(call) ?? call.Arguments;
        var arguments = new LocalBuilder[inputs.Count];
        for (int i = 0; i < arguments.Length; i++)
        {
            EmitExpression(inputs[i]);
            EmitConversionForParameter(inputs[i], parameters[i].ParameterType);
            arguments[i] = IL.DeclareLocal(parameters[i].ParameterType);
            IL.Emit(OpCodes.Stloc, arguments[i]);
        }
        foreach (var argument in arguments) IL.Emit(OpCodes.Ldloc, argument);
        IL.Emit(OpCodes.Call, companion);
        BoxReturnValueIfNeeded(companion.ReturnType);
        return true;
    }

    // Returns true when a scalar dispatch consumed the arguments and emitted
    // the call. Otherwise the ordinary arguments are ready on the stack.
    private bool EmitRestParameterCall(List<Expr> arguments, int regularCount, ParameterInfo[] targetParams,
        (Expr.Call Call, MethodInfo Target)? direct = null)
    {
        // Spread elements enter the adaptive builder individually. A raw spread
        // wrapper does not require boxed storage when its actual elements are numeric.
        bool allowNumericStorage = direct != null && this is ILEmitter && !arguments.Any(argument => argument is not Expr.Spread
            && Ctx.TypeMap?.IsUndefinedReachableReturn(argument) == true);
        bool hasSpreads = arguments.Any(a => a is Expr.Spread);
        if (hasSpreads)
        {
            var expanded = EmitExpandedRestStorage(arguments,
                numeric: allowNumericStorage && !AnyContainsSuspension(arguments));
            for (int i = 0; i < regularCount; i++)
            {
                var missing = IL.DefineLabel();
                var ready = IL.DefineLabel();
                IL.Emit(OpCodes.Ldloc, expanded);
                IL.Emit(OpCodes.Castclass, Ctx.Runtime!.ArrayStorage.Type);
                IL.Emit(OpCodes.Call, Ctx.Runtime.ArrayStorage.LengthGetter);
                IL.Emit(OpCodes.Ldc_I4, i);
                IL.Emit(OpCodes.Ble, missing);
                IL.Emit(OpCodes.Ldloc, expanded);
                IL.Emit(OpCodes.Castclass, Ctx.Runtime!.ArrayStorage.Type);
                IL.Emit(OpCodes.Ldc_I4, i);
                IL.Emit(OpCodes.Conv_I8);
                IL.Emit(OpCodes.Call, Ctx.Runtime.ArrayStorage.GetLong);
                EmitCoerceBoxedToType(targetParams[i].ParameterType);
                IL.Emit(OpCodes.Br, ready);
                IL.MarkLabel(missing);
                EmitOmittedArgument(targetParams[i].ParameterType);
                IL.MarkLabel(ready);
            }
            IL.Emit(OpCodes.Ldloc, expanded);
            IL.Emit(OpCodes.Castclass, Ctx.Runtime!.ArrayStorage.Type);
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Ldc_I4, regularCount);
            IL.Emit(OpCodes.Call, Ctx.Runtime.ArrayStorage.FinishRest);
            return false;
        }

        bool hasSuspension = AnyContainsSuspension(arguments);

        // Spill every argument (spreads spill their inner expression) before touching the stack.
        var argLocals = new LocalBuilder[arguments.Count];
        for (int i = 0; i < arguments.Count; i++)
        {
            // Only statically numeric non-suspending regular arguments can avoid
            // boxing here. Dynamic coercions still happen after all evaluations,
            // as on the ordinary ABI, and registered boxed spills survive awaits.
            if (!hasSuspension
                && i < regularCount && targetParams[i].ParameterType == Types.Double
                && IsNumericType(Ctx.TypeMap?.Get(arguments[i])))
            {
                EmitExpressionAsDouble(arguments[i]);
                argLocals[i] = IL.DeclareLocal(Types.Double);
                IL.Emit(OpCodes.Stloc, argLocals[i]);
            }
            else if (allowNumericStorage && !hasSuspension && i >= regularCount)
            {
                argLocals[i] = SpillNumberOrObject(arguments[i]);
            }
            else
                argLocals[i] = SpillBoxed(arguments[i] is Expr.Spread spread ? spread.Expression : arguments[i]);
        }

        if (direct is { } site && this is ILEmitter emitter &&
            emitter.TryEmitNumericRestOffsetCall(site.Call, site.Target, argLocals))
            return true;

        // Load regular arguments (before rest param) from their locals, coercing each boxed
        // object back to the parameter's declared CLR type — free-function params are emitted
        // with their real type (e.g. string, double), so passing a bare object would fail
        // verification (StackUnexpected).
        for (int i = 0; i < Math.Min(regularCount, arguments.Count); i++)
        {
            IL.Emit(OpCodes.Ldloc, argLocals[i]);
            if (i < targetParams.Length && argLocals[i].LocalType == Types.Object)
                EmitCoerceBoxedToType(targetParams[i].ParameterType);
        }

        // Pad omitted regular args with the JavaScript undefined sentinel whenever
        // the slot can represent it. This is especially important for a defaulted
        // parameter before a rest parameter: the rest-call path bypasses lower-arity
        // overloads and invokes the full method directly.
        for (int i = arguments.Count; i < regularCount; i++)
            EmitOmittedArgument(targetParams[i].ParameterType);

        // Build rest parameter array from remaining arguments
        int restArgsCount = Math.Max(0, arguments.Count - regularCount);
        bool numericRest = allowNumericStorage && !hasSuspension && restArgsCount > 0
            && argLocals.Skip(regularCount).All(local => local.LocalType == Types.Double);
        IL.Emit(OpCodes.Ldc_I4, restArgsCount);
        if (numericRest) IL.Emit(OpCodes.Call, Ctx.Runtime!.ArrayStorage.CreateNumericRest);
        else IL.Emit(OpCodes.Newobj, Ctx.Runtime!.ArrayStorage.RestCtor);
        for (int i = 0; i < restArgsCount; i++)
        {
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Ldloc, argLocals[regularCount + i]);
            if (!numericRest && argLocals[regularCount + i].LocalType == Types.Double)
                IL.Emit(OpCodes.Box, Types.Double);
            IL.Emit(OpCodes.Call, numericRest ? Ctx.Runtime.ArrayStorage.PushDouble : Ctx.Runtime.ArrayStorage.AppendRest);
        }
        return false;
    }

    // Preserve native doubles without coercing a foreign value just because
    // it has a numeric annotation. Suspending lists need registered spills.
    internal LocalBuilder SpillNumberOrObject(Expr argument, bool suspends = false)
    {
        // The virtual spill also protects synchronous arguments inside an
        // async generator's try block when another argument can suspend.
        if (suspends) return SpillAwaitSafeArgument(argument);
        EmitExpression(argument);
        var type = StackType == StackType.Double ? Types.Double : Types.Object;
        if (type == Types.Object) EnsureBoxedArg(argument);
        var local = IL.DeclareLocal(type);
        IL.Emit(OpCodes.Stloc, local);
        return local;
    }

    /// <summary>
    /// Expands each spread immediately, before evaluating the next argument.
    /// The private destination is a registered spill so it survives suspension;
    /// callers finalize its length only after extracting any regular parameters.
    /// </summary>
    private LocalBuilder EmitExpandedRestStorage(IReadOnlyList<Expr> arguments, bool numeric = false)
    {
        // Numeric builders reserve at the first known spread length. A scalar
        // prefix uses the normal small numeric capacity, not expression count.
        IL.Emit(OpCodes.Ldc_I4, numeric ? 0 : arguments.Count);
        if (numeric) IL.Emit(OpCodes.Call, Ctx.Runtime!.ArrayStorage.CreateNumericRest);
        else IL.Emit(OpCodes.Newobj, Ctx.Runtime!.ArrayStorage.RestCtor);
        var target = _helpers.SpillStoreObject();
        foreach (var argument in arguments)
        {
            if (numeric && argument is not Expr.Spread)
            {
                EmitExpression(argument);
                bool native = StackType == StackType.Double;
                if (!native) EnsureBoxedArg(argument);
                var scalar = IL.DeclareLocal(native ? Types.Double : Types.Object);
                IL.Emit(OpCodes.Stloc, scalar);
                IL.Emit(OpCodes.Ldloc, target);
                IL.Emit(OpCodes.Castclass, Ctx.Runtime.ArrayStorage.Type);
                IL.Emit(OpCodes.Ldloc, scalar);
                IL.Emit(OpCodes.Call, native ? Ctx.Runtime.ArrayStorage.AppendRestDouble : Ctx.Runtime.ArrayStorage.AppendRest);
                continue;
            }
            var value = SpillBoxed(argument is Expr.Spread spread ? spread.Expression : argument);
            if (argument is Expr.Spread { IsMaterializedArguments: true })
            {
                IL.Emit(OpCodes.Ldloc, target);
                IL.Emit(OpCodes.Castclass, Types.ListOfObject);
                IL.Emit(OpCodes.Ldloc, value);
                IL.Emit(OpCodes.Castclass, Types.IEnumerableOfObject);
                IL.Emit(OpCodes.Callvirt, Types.GetMethod(Types.ListOfObject, "AddRange", Types.IEnumerableOfObject));
            }
            else if (argument is Expr.Spread)
            {
                IL.Emit(OpCodes.Ldloc, value);
                IL.Emit(OpCodes.Ldsfld, Ctx.Runtime.Symbols.Iterator);
                IL.Emit(OpCodes.Ldtoken, Ctx.Runtime.RuntimeClass.Type);
                IL.Emit(OpCodes.Call, Types.TypeGetTypeFromHandle);
                IL.Emit(OpCodes.Ldloc, target);
                IL.Emit(OpCodes.Castclass, Types.ListOfObject);
                IL.Emit(OpCodes.Call, Ctx.Runtime.IteratorCollection.IntoList);
                IL.Emit(OpCodes.Pop);
            }
            else
            {
                IL.Emit(OpCodes.Ldloc, target);
                IL.Emit(OpCodes.Castclass, Ctx.Runtime.ArrayStorage.Type);
                IL.Emit(OpCodes.Ldloc, value);
                IL.Emit(OpCodes.Call, Ctx.Runtime.ArrayStorage.AppendRest);
            }
        }
        return target;
    }

    /// <summary>
    /// Emits arguments for a statically resolved user-class method without leaking JavaScript
    /// surplus arguments onto the CLR evaluation stack. All supplied arguments are evaluated in
    /// source order; only declared slots are reloaded for a fixed signature, while a trailing
    /// <c>List&lt;object&gt;</c> rest marker receives the packed remainder.
    /// </summary>
    public void EmitStaticCallArguments(List<Expr> arguments, MethodBase targetMethod)
        => EmitStaticCallArguments(arguments, targetMethod, targetMethod.GetParameters());

    /// <summary>Uses guest slots for lowering and the canonical target for arguments capture.</summary>
    public void EmitStaticCallArguments(List<Expr> arguments, MethodBase targetMethod, ParameterInfo[] guestParameters)
    {
        int paramCount = guestParameters.Length;

        // Implicit `extends Array` constructors are represented by one internal
        // params object[] slot so their CLR signature can carry an arbitrary JS
        // argument list. Pack spreads and ordinary arguments through the normal
        // JS argument-array helper instead of treating the first value as object[].
        if (paramCount == 1
            && guestParameters[0].ParameterType == Types.ObjectArray
            && guestParameters[0].Name == "__jsArgs")
        {
            EmitArgsArrayWithSpread(arguments);
            return;
        }

        bool hasRestParam = paramCount > 0 &&
            guestParameters[paramCount - 1].ParameterType == typeof(List<object>);

        bool publishesArguments =
            Ctx.MethodsCapturingArguments?.Contains(targetMethod) == true &&
            Ctx.Runtime?.Arguments.CurrentField != null;

        if (publishesArguments)
        {
            EmitArgumentsObservingCall(arguments, guestParameters, hasRestParam);
            return;
        }

        // A spread can change both the number and the positions of the runtime arguments, so it
        // cannot be lowered as one CLR argument per source expression. Expand through the shared
        // iterator-aware helper first, then reload only the target's fixed slots. This preserves
        // iterator protocol errors and source order for calls such as super(...iterable), while
        // still discarding JavaScript surplus arguments at the CLR boundary.
        if (!hasRestParam && arguments.Any(arg => arg is Expr.Spread))
        {
            var expandedArguments = IL.DeclareLocal(Types.ObjectArray);
            EmitArgsArrayWithSpread(arguments);
            IL.Emit(OpCodes.Stloc, expandedArguments);

            for (int i = 0; i < paramCount; i++)
            {
                var missing = IL.DefineLabel();
                var loaded = IL.DefineLabel();
                IL.Emit(OpCodes.Ldloc, expandedArguments);
                IL.Emit(OpCodes.Ldlen);
                IL.Emit(OpCodes.Conv_I4);
                IL.Emit(OpCodes.Ldc_I4, i);
                IL.Emit(OpCodes.Ble, missing);
                IL.Emit(OpCodes.Ldloc, expandedArguments);
                IL.Emit(OpCodes.Ldc_I4, i);
                IL.Emit(OpCodes.Ldelem_Ref);
                EmitCoerceBoxedToType(guestParameters[i].ParameterType);
                IL.Emit(OpCodes.Br, loaded);
                IL.MarkLabel(missing);
                EmitOmittedArgument(guestParameters[i].ParameterType);
                IL.MarkLabel(loaded);
            }
            return;
        }

        if (hasRestParam)
        {
            EmitRestParameterCall(arguments, paramCount - 1, guestParameters);
            return;
        }

        // A later await/yield cannot suspend with earlier arguments on the IL stack. Spill every
        // supplied argument first, then reload only those represented by the CLR signature.
        if (AnyContainsSuspension(arguments))
        {
            var argLocals = new LocalBuilder[arguments.Count];
            for (int i = 0; i < arguments.Count; i++)
            {
                if (i < paramCount)
                    argLocals[i] = SpillConvertedArg(arguments[i], guestParameters[i].ParameterType);
                else
                    argLocals[i] = SpillBoxed(arguments[i]);
            }

            for (int i = 0; i < Math.Min(arguments.Count, paramCount); i++)
            {
                IL.Emit(OpCodes.Ldloc, argLocals[i]);
                EmitCoerceBoxedToType(guestParameters[i].ParameterType);
            }
        }
        else
        {
            for (int i = 0; i < arguments.Count; i++)
            {
                EmitExpression(arguments[i]);
                if (i < paramCount)
                {
                    EmitConversionForParameter(arguments[i], guestParameters[i].ParameterType);
                }
                else
                {
                    // JavaScript observes evaluation side effects but ignores the surplus value.
                    EnsureBoxedArg(arguments[i]);
                    IL.Emit(OpCodes.Pop);
                }
            }
        }

        for (int i = arguments.Count; i < paramCount; i++)
            EmitOmittedArgument(guestParameters[i].ParameterType);
    }

    /// <summary>
    /// Coerces the boxed object currently on the stack to <paramref name="targetType"/>:
    /// unbox for value types, downcast for reference types, no-op for object. Used when
    /// loading a previously-spilled (boxed) argument into a typed parameter slot.
    /// </summary>
    private void EmitCoerceBoxedToType(Type targetType)
    {
        if (targetType == typeof(object) || targetType == Types.Object)
            return;
        if (targetType.IsValueType)
            IL.Emit(OpCodes.Unbox_Any, targetType);
        else
            IL.Emit(OpCodes.Castclass, targetType);
    }

    /// <summary>
    /// Emits <paramref name="arg"/>, converts it to <paramref name="paramType"/> (preserving
    /// <see cref="EmitConversionForParameter"/>'s union/implicit-conversion semantics), then boxes
    /// the result and spills it to a <em>registered</em> object local so a suspension (await/yield)
    /// in a <em>later</em> argument persists it across the MoveNext re-entry (#400/#436/#439). Load
    /// it back with <c>Ldloc</c> + <see cref="EmitCoerceBoxedToType"/>(paramType). Value types are
    /// boxed explicitly (not via <c>EnsureBoxed</c>) because the conversion leaves them unboxed with
    /// an untracked stack type after an <c>unbox.any</c>.
    /// </summary>
    private LocalBuilder SpillConvertedArg(Expr arg, Type paramType)
        => SpillAwaitSafeArgument(arg, () =>
        {
            EmitExpression(arg);
            EmitConversionForParameter(arg, paramType);
            if (paramType.IsValueType)
                IL.Emit(OpCodes.Box, paramType);
            SetStackUnknown();
        });

    protected virtual LocalBuilder SpillAwaitSafeArgument(Expr argument, Action? emitBoxed = null)
    {
        if (emitBoxed is null) return SpillBoxed(argument);
        emitBoxed();
        return _helpers.SpillStoreObject();
    }

    /// <summary>
    /// True when evaluating any of <paramref name="exprs"/> can suspend the enclosing state machine
    /// (contains an <c>await</c> or <c>yield</c>). Used to gate await-safe argument spilling: the
    /// fast typed-local call path is only unsafe when a later argument can suspend, so non-suspending
    /// calls (every call in the synchronous ILEmitter, and await-free calls in async/generator
    /// bodies) keep their cheaper codegen (#436).
    /// </summary>
    protected static bool AnyContainsSuspension(IEnumerable<Expr> exprs)
    {
        foreach (var e in exprs)
            if (ExprContainsSuspension(e))
                return true;
        return false;
    }

    /// <summary>
    /// True when evaluating <paramref name="expr"/> can suspend the enclosing state machine. Only
    /// <see cref="Expr.Await"/>/<see cref="Expr.Yield"/> suspend; this walks every composite that
    /// can nest one. Nested function/arrow and class-expression bodies are NOT traversed — their
    /// <c>await</c>/<c>yield</c> belong to their own state machine, not the one being emitted. New
    /// expression containers must be added here (an unhandled type conservatively reports "no
    /// suspension", which would re-expose the spill bug if it can actually nest one).
    /// </summary>
    protected static bool ExprContainsSuspension(Expr expr) => expr switch
    {
        Expr.Await or Expr.Yield => true,
        Expr.DestructuringAssign assignment => AnyStmtContainsSuspension(assignment.Assignments)
            || ExprContainsSuspension(assignment.ResultValue),
        Expr.Comma c => ExprContainsSuspension(c.Left) || ExprContainsSuspension(c.Right),
        Expr.Binary b => ExprContainsSuspension(b.Left) || ExprContainsSuspension(b.Right),
        Expr.Logical l => ExprContainsSuspension(l.Left) || ExprContainsSuspension(l.Right),
        Expr.NullishCoalescing n => ExprContainsSuspension(n.Left) || ExprContainsSuspension(n.Right),
        Expr.Ternary t => ExprContainsSuspension(t.Condition) || ExprContainsSuspension(t.ThenBranch) || ExprContainsSuspension(t.ElseBranch),
        Expr.Grouping g => ExprContainsSuspension(g.Expression),
        Expr.Unary u => ExprContainsSuspension(u.Right),
        Expr.Delete d => ExprContainsSuspension(d.Operand),
        Expr.Call call => ExprContainsSuspension(call.Callee) || AnyContainsSuspension(call.Arguments),
        Expr.New nw => ExprContainsSuspension(nw.Callee) || AnyContainsSuspension(nw.Arguments),
        Expr.CallPrivate cp => ExprContainsSuspension(cp.Object) || AnyContainsSuspension(cp.Arguments),
        Expr.Get get => ExprContainsSuspension(get.Object),
        Expr.GetPrivate gp => ExprContainsSuspension(gp.Object),
        Expr.PrivateIn presence => ExprContainsSuspension(presence.Object),
        Expr.Set s => ExprContainsSuspension(s.Object) || ExprContainsSuspension(s.Value),
        Expr.SetSuper superSet => ExprContainsSuspension(superSet.Value),
        Expr.SetPrivate sp => ExprContainsSuspension(sp.Object) || ExprContainsSuspension(sp.Value),
        Expr.GetIndex gi => ExprContainsSuspension(gi.Object) || ExprContainsSuspension(gi.Index),
        Expr.SetIndex si => ExprContainsSuspension(si.Object) || ExprContainsSuspension(si.Index) || ExprContainsSuspension(si.Value),
        Expr.Assign a => ExprContainsSuspension(a.Value),
        Expr.AssertedAssignment assignment => ExprContainsSuspension(assignment.LoweredAssignment),
        Expr.CompoundAssign ca => ExprContainsSuspension(ca.Value),
        Expr.CompoundSet cs => ExprContainsSuspension(cs.Object) || ExprContainsSuspension(cs.Value),
        Expr.CompoundSetPrivate privateCompound => ExprContainsSuspension(privateCompound.Object) || ExprContainsSuspension(privateCompound.Value),
        Expr.CompoundSetIndex csi => ExprContainsSuspension(csi.Object) || ExprContainsSuspension(csi.Index) || ExprContainsSuspension(csi.Value),
        Expr.LogicalAssign la => ExprContainsSuspension(la.Value),
        Expr.LogicalSet lst => ExprContainsSuspension(lst.Object) || ExprContainsSuspension(lst.Value),
        Expr.LogicalSetPrivate privateLogical => ExprContainsSuspension(privateLogical.Object) || ExprContainsSuspension(privateLogical.Value),
        Expr.LogicalSetIndex lsi => ExprContainsSuspension(lsi.Object) || ExprContainsSuspension(lsi.Index) || ExprContainsSuspension(lsi.Value),
        Expr.PrefixIncrement pi => ExprContainsSuspension(pi.Operand),
        Expr.PostfixIncrement pi => ExprContainsSuspension(pi.Operand),
        Expr.ArrayLiteral al => AnyContainsSuspension(al.Elements),
        Expr.ObjectLiteral ol => ol.Properties.Any(p =>
            (p.Key is Expr.ComputedKey ck && ExprContainsSuspension(ck.Expression)) || ExprContainsSuspension(p.Value)),
        Expr.TemplateLiteral tl => AnyContainsSuspension(tl.Expressions),
        Expr.TaggedTemplateLiteral tagged => ExprContainsSuspension(tagged.Tag) || AnyContainsSuspension(tagged.Expressions),
        Expr.Spread sp => ExprContainsSuspension(sp.Expression),
        Expr.Instantiation instantiation => ExprContainsSuspension(instantiation.Expression),
        Expr.TypeAssertion ta => ExprContainsSuspension(ta.Expression),
        Expr.Satisfies sa => ExprContainsSuspension(sa.Expression),
        Expr.NonNullAssertion nn => ExprContainsSuspension(nn.Expression),
        Expr.DynamicImport di => ExprContainsSuspension(di.PathExpression),
        Expr.ClassExpr ce => AnyContainsSuspension(ClassDefinitionExpressions.Enumerate(ce)),
        // Leaves and nested function bodies cannot suspend the current frame.
        // Class heritage and computed names execute in the current frame.
        _ => false
    };

    /// <summary>
    /// True when any statement in <paramref name="statements"/> can suspend the enclosing state
    /// machine. Statement analogue of <see cref="AnyContainsSuspension(IEnumerable{Expr})"/>.
    /// </summary>
    protected static bool AnyStmtContainsSuspension(IEnumerable<Stmt> statements)
    {
        foreach (var stmt in statements)
            if (StmtContainsSuspension(stmt))
                return true;
        return false;
    }

    /// <summary>
    /// True when executing <paramref name="stmt"/> can suspend the enclosing state machine (contains an
    /// <c>await</c>, a <c>yield</c>, or an implicit <c>for await…of</c> suspension). Every state-machine
    /// family — sync generator, async function/arrow, and async generator — shares this single walker so
    /// the hand-maintained copies can no longer drift apart; that drift repeatedly shipped illegal
    /// <c>BranchIntoTry</c> resume labels (InvalidProgramException) when a suspension inside a <c>try</c>
    /// was under-reported and took the real-IL try path (#631 / #850 / #914). Expression suspension is
    /// delegated to <see cref="ExprContainsSuspension"/> (the paired walker that was unified first); nested
    /// function/arrow/class bodies are not traversed there — their await/yield belong to their own state
    /// machine. A <c>for await…of</c> always suspends on its implicit next()/return() awaits (#631/#697)
    /// even with no explicit await in the iterable or body; a plain generator can never parse a
    /// <c>for await</c>, so its <c>fo.IsAsync</c> arm is vacuously false.
    /// </summary>
    protected static bool StmtContainsSuspension(Stmt stmt) => stmt switch
    {
        Stmt.Class c => AnyContainsSuspension(ClassDefinitionExpressions.Enumerate(c)),
        Stmt.Expression e => ExprContainsSuspension(e.Expr),
        Stmt.Var v => v.Initializer != null && ExprContainsSuspension(v.Initializer),
        Stmt.Const c => ExprContainsSuspension(c.Initializer),
        Stmt.Return r => r.Value != null && ExprContainsSuspension(r.Value),
        Stmt.If i => ExprContainsSuspension(i.Condition)
            || StmtContainsSuspension(i.ThenBranch)
            || (i.ElseBranch != null && StmtContainsSuspension(i.ElseBranch)),
        Stmt.While w => ExprContainsSuspension(w.Condition) || StmtContainsSuspension(w.Body),
        Stmt.DoWhile dw => StmtContainsSuspension(dw.Body) || ExprContainsSuspension(dw.Condition),
        Stmt.For f => (f.Initializer != null && StmtContainsSuspension(f.Initializer))
            || (f.Condition != null && ExprContainsSuspension(f.Condition))
            || (f.Increment != null && ExprContainsSuspension(f.Increment))
            || StmtContainsSuspension(f.Body),
        Stmt.ForOf fo => fo.IsAsync || ExprContainsSuspension(fo.Iterable) || StmtContainsSuspension(fo.Body),
        Stmt.ForIn fi => ExprContainsSuspension(fi.Object) || StmtContainsSuspension(fi.Body),
        Stmt.Block b => AnyStmtContainsSuspension(b.Statements),
        Stmt.Sequence seq => AnyStmtContainsSuspension(seq.Statements),
        Stmt.LabeledStatement ls => StmtContainsSuspension(ls.Statement),
        Stmt.Switch s => s.Clauses.Any(c =>
            c.Value is { } value && ExprContainsSuspension(value) || AnyStmtContainsSuspension(c.Body)),
        Stmt.TryCatch t => AnyStmtContainsSuspension(t.TryBlock)
            || (t.CatchBlock != null && AnyStmtContainsSuspension(t.CatchBlock))
            || (t.FinallyBlock != null && AnyStmtContainsSuspension(t.FinallyBlock)),
        Stmt.Throw th => ExprContainsSuspension(th.Value),
        _ => false
    };

    /// <summary>
    /// Emits the ExpandCallArgs call with Symbol.iterator and runtime type arguments.
    /// Expects args array and isSpread array on the stack.
    /// </summary>
    protected void EmitExpandCallArgs()
    {
        IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Symbols.Iterator);
        IL.Emit(OpCodes.Ldtoken, Ctx.Runtime!.RuntimeClass.Type);
        IL.Emit(OpCodes.Call, Types.TypeGetTypeFromHandle);
        IL.Emit(OpCodes.Call, Ctx.Runtime!.CallArguments.Expand);
    }

    /// <summary>
    /// Evaluates <paramref name="args"/> and leaves a single <c>object[]</c> of the boxed
    /// argument values on the IL stack. No spread expansion — use
    /// <see cref="EmitArgsArrayWithSpread"/> when arguments may contain <see cref="Expr.Spread"/>.
    /// When <paramref name="argLocals"/> is supplied (await-safe pre-spilled args, #850) each
    /// element is loaded from its local rather than re-evaluated — building the array inline
    /// would strand the partly built array on the IL stack across a suspending argument.
    /// </summary>
    public void EmitArgsArray(IReadOnlyList<Expr> args, LocalBuilder[]? argLocals = null)
    {
        IL.Emit(OpCodes.Ldc_I4, args.Count);
        IL.Emit(OpCodes.Newarr, Types.Object);
        for (int i = 0; i < args.Count; i++)
        {
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Ldc_I4, i);
            if (argLocals != null)
            {
                IL.Emit(OpCodes.Ldloc, argLocals[i]);
            }
            else
            {
                EmitExpression(args[i]);
                // Interface dispatch — matches the retired per-file copies, which
                // called through IEmitterContext (ILEmitter's type-aware override
                // vs the base's EnsureBoxed default).
                ((IEmitterContext)this).EmitBoxIfNeeded(args[i]);
            }
            IL.Emit(OpCodes.Stelem_Ref);
        }
    }

    /// <summary>
    /// Evaluates <paramref name="args"/> and leaves a single <c>object[]</c> on the IL stack with
    /// any <see cref="Expr.Spread"/> arguments consumed in source order into fresh storage.
    /// Registered spill locals keep the destination and values live across suspension.
    /// Shared by <see cref="EmitFunctionValueCall"/> and the variadic <c>Math.*</c> emitter
    /// so <c>Math.max(...arr)</c> expands spreads identically to <c>f(...arr)</c> (#951).
    /// </summary>
    public void EmitArgsArrayWithSpread(IReadOnlyList<Expr> args)
    {
        if (args.Any(argument => argument is Expr.Spread))
        {
            var expanded = EmitExpandedRestStorage(args);
            IL.Emit(OpCodes.Ldloc, expanded);
            IL.Emit(OpCodes.Castclass, Types.ListOfObject);
            IL.Emit(OpCodes.Callvirt, Types.GetMethod(Types.ListOfObject, "ToArray", Types.EmptyTypes));
            return;
        }
        var argumentLocals = AnyContainsSuspension(args)
            ? args.Select(argument => SpillAwaitSafeArgument(argument)).ToArray()
            : args.Select(SpillBoxed).ToArray();
        EmitArgsArray(args, argumentLocals);
    }

    /// <summary>
    /// Emits <c>module.promises.methodName()</c> (fs.promises, dns.promises,
    /// stream.promises) via the registered "/promises" module emitter.
    /// Shared by <see cref="TryEmitGetCalleeViaBaseClass"/> and ILEmitter's
    /// EmitCall so the dispatch rules can't drift apart.
    /// </summary>
    protected bool TryEmitModulePromisesMethodCall(Expr.Get methodGet, List<Expr> arguments)
    {
        if (methodGet.Object is Expr.Get promisesGet &&
            promisesGet.Name.Lexeme == "promises" &&
            promisesGet.Object is Expr.Variable promisesModuleVar &&
            Ctx.BuiltInModuleNamespaces != null &&
            Ctx.BuiltInModuleNamespaces.TryGetValue(promisesModuleVar.Name.Lexeme, out var promisesModuleName) &&
            Ctx.BuiltInModuleEmitterRegistry?.GetEmitter(promisesModuleName + "/promises") is { } promisesEmitter &&
            promisesEmitter.TryEmitMethodCall(this, methodGet.Name.Lexeme, arguments))
        {
            SetStackUnknown();
            return true;
        }
        return false;
    }

    /// <summary>
    /// Emits <c>Class.staticMethod()</c> (with generic class support) and the
    /// inherited Promise statics on Promise subclasses (#242/#309:
    /// MyP.resolve / reject / all / … are not user-declared statics, so the
    /// static-method lookup misses them — retain the subclass constructor
    /// through the receiver-aware Promise static wrapper). Shared by
    /// <see cref="TryEmitGetCalleeViaBaseClass"/> and ILEmitter's EmitCall;
    /// the ILEmitter copy of this block had previously drifted and omitted
    /// the Promise-subclass arm, so MyP.resolve(1) threw. Extra-arg boxing
    /// goes through the <see cref="EnsureBoxedArg"/> seam (ILEmitter overrides
    /// it with its richer EmitBoxIfNeeded).
    /// </summary>
    protected bool TryEmitClassStaticDispatch(Expr.Call c, Expr.Get methodGet)
    {
        if (methodGet.Object is not Expr.Variable classVar ||
            HasClassDefinitionCaptureShadow(classVar.Name.Lexeme) ||
            !Ctx.Classes.TryGetValue(Ctx.ResolveClassName(classVar.Name.Lexeme), out var classBuilder))
        {
            return false;
        }

        string resolvedClassName = Ctx.ResolveClassName(classVar.Name.Lexeme);
        if (Ctx.ClassRegistry!.TryGetCallableStaticMethod(resolvedClassName, methodGet.Name.Lexeme, classBuilder, out var callableMethod))
        {
            var targetMethod = callableMethod!;
            EmitStaticCallArguments(c.Arguments, targetMethod);

            // Arguments retain the actual target's conversion/publication metadata.
            // A separate typed frame restores CurrentThis even when the target throws,
            // without an exception region around the caller's pending evaluation stack.
            var receiverCall = Ctx.GetStaticReceiverCall?.Invoke(classBuilder, targetMethod)
                ?? throw new InvalidOperationException("Static receiver call service is unavailable.");
            IL.Emit(OpCodes.Call, receiverCall);

            SetStackUnknown();
            return true;
        }

        // Promise subclasses inherit the receiver-aware static capability
        // operations, including constructor replacement and callback validation.
        if (methodGet.Name.Lexeme is "resolve" or "reject" or "all" or "allKeyed"
            or "race" or "allSettled" or "allSettledKeyed" or "any" or "withResolvers"
            && Ctx.ClassRegistry.IsPromiseSubclass(resolvedClassName)
            && TryEmitDerivedPromiseStatic(classBuilder, methodGet.Name.Lexeme, c.Arguments))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Tries to handle an Expr.Get callee via shared dispatch patterns:
    /// module.promises, class statics, Promise.then/catch/finally, type-first dispatch,
    /// fallback string/array methods, ambiguous methods.
    /// Returns true if handled, false to fall through to emitter-specific instance method dispatch.
    /// ILEmitter calls this before its EmitMethodCall; state machine emitters use it as their
    /// only Expr.Get dispatch (with InvokeMethodValue as the final fallback).
    /// </summary>
    protected bool TryEmitGetCalleeViaBaseClass(Expr.Call c, Expr.Get methodGet)
    {
        // Handler chain: static types, Date.now, built-in modules, process streams,
        // globalThis chaining, imported/class-expr/this statics, etc.
        if (_callHandlers.TryHandle(this, c))
            return true;

        if (TryEmitModulePromisesMethodCall(methodGet, c.Arguments))
            return true;

        if (TryEmitClassStaticDispatch(c, methodGet))
            return true;

        // Promise instance methods: promise.then/catch/finally
        string methodName = methodGet.Name.Lexeme;
        if (TryEmitStableNumberConversionCall(methodGet, c.Arguments))
            return true;

        if (methodName is "then" or "catch" or "finally"
            && (Ctx.RuntimeFeatures?.UsesPromisePrototypeMutation != true
                || methodName == "then"
                    && Ctx.TypeMap?.IsStablePrimitivePromiseThen(methodGet) == true))
        {
            EmitPromiseInstanceMethodCall(methodGet, methodName, c.Arguments);
            return true;
        }

        // Direct dispatch for known class instance methods
        if (TryEmitDirectMethodCall(methodGet.Object, methodName, c.Arguments))
            return true;

        // Type-first dispatch via TypeEmitterRegistry
        var objType = Ctx.TypeMap?.Get(methodGet.Object);
        if (Ctx.TypeMapper.IsDynamicClassInstance(objType))
        {
            // A constructor replacement can carry its own method, while a
            // fallthrough result still carries the class's implementation.
            // Resolve both through the actual receiver before builtin fallbacks.
            EmitDynamicMethodCallPreservingThis(methodGet.Object, methodName, c.Arguments);
            return true;
        }
        if (objType is TypeSystem.TypeInfo.Array
            && Emitters.ArrayEmitter.RequiresLiveMethod(Ctx.RuntimeFeatures, methodName))
        {
            EmitDynamicMethodCallPreservingThis(methodGet.Object, methodName, c.Arguments);
            return true;
        }
        if (objType != null && Ctx.TypeEmitterRegistry != null)
        {
            var strategy = Ctx.TypeEmitterRegistry.GetStrategy(objType);
            if (strategy != null && strategy.TryEmitMethodCall(this, methodGet.Object, methodName, c.Arguments))
                return true;

            // Union type handling
            if (objType is TypeSystem.TypeInfo.Union union)
            {
                bool hasBufferMember = union.Types.Any(t => t is TypeSystem.TypeInfo.Buffer);
                bool hasStringMember = union.Types.Any(t => t is TypeSystem.TypeInfo.String or TypeSystem.TypeInfo.StringLiteral);
                bool hasArrayMember = union.Types.Any(t => t is TypeSystem.TypeInfo.Array);

                bool isAmbiguousMethod = methodName is "slice" or "concat" or "includes" or "indexOf" or "toString";
                int typesWithMethod = 0;
                if (hasBufferMember && isAmbiguousMethod) typesWithMethod++;
                if (hasStringMember && isAmbiguousMethod) typesWithMethod++;
                if (hasArrayMember && isAmbiguousMethod) typesWithMethod++;

                if (typesWithMethod <= 1)
                {
                    if (hasBufferMember)
                    {
                        var bufferStrategy = Ctx.TypeEmitterRegistry.GetStrategy(new TypeSystem.TypeInfo.Buffer());
                        if (bufferStrategy != null && bufferStrategy.TryEmitMethodCall(this, methodGet.Object, methodName, c.Arguments))
                            return true;
                    }
                    if (hasStringMember)
                    {
                        var stringStrategy = Ctx.TypeEmitterRegistry.GetStrategy(new TypeSystem.TypeInfo.String());
                        if (stringStrategy != null && stringStrategy.TryEmitMethodCall(this, methodGet.Object, methodName, c.Arguments))
                            return true;
                    }
                    if (hasArrayMember)
                    {
                        var arrayStrategy = Ctx.TypeEmitterRegistry.GetStrategy(new TypeSystem.TypeInfo.Array(new TypeSystem.TypeInfo.Any()));
                        if (arrayStrategy != null && arrayStrategy.TryEmitMethodCall(this, methodGet.Object, methodName, c.Arguments))
                            return true;
                    }
                }
            }
        }

        // Fallback: method name-based dispatch for known built-in methods, BUT only when
        // the receiver's static type doesn't already point to a user-defined class. A
        // JS class can legitimately define its own `charAt`/`slice`/etc. (yaml's Lexer
        // does exactly this: `charAt(n) { return this.buffer[this.pos + n]; }`); if we
        // fell through to the string strategy for those, we'd emit `castclass string`
        // on the Lexer instance and blow up at runtime with InvalidCastException.
        // `null`/`Any`/`Unknown` still fall through — those are the genuinely-ambiguous
        // callsites this fallback was added for.
        bool receiverIsUserClassLike = objType is TypeSystem.TypeInfo.Instance
            or TypeSystem.TypeInfo.Class
            or TypeSystem.TypeInfo.GenericClass
            or TypeSystem.TypeInfo.MutableClass
            or TypeSystem.TypeInfo.Interface
            or TypeSystem.TypeInfo.GenericInterface
            or TypeSystem.TypeInfo.Record
            or TypeSystem.TypeInfo.InstantiatedGeneric;

        if (Ctx.TypeEmitterRegistry != null && !receiverIsUserClassLike)
        {
            if (methodName is "charAt" or "substring" or "substr" or "toUpperCase" or "toLowerCase"
                or "trim" or "replace" or "split" or "startsWith" or "endsWith"
                or "repeat" or "padStart" or "padEnd" or "charCodeAt" or "lastIndexOf"
                or "trimStart" or "trimEnd" or "replaceAll" or "at" or "match" or "search")
            {
                // When the receiver's type is statically known to be a String (or a
                // union/literal that resolves to string), use the direct string-strategy
                // path. Otherwise — e.g., objType is null/Any/Unknown, which happens
                // frequently for values flowing through CJS imports — emit a runtime
                // `isinst string` dispatch so a user class with its own `charAt` is
                // routed to dynamic method invocation instead of a cast-to-string crash.
                bool receiverIsKnownString = objType is TypeSystem.TypeInfo.String or TypeSystem.TypeInfo.StringLiteral;
                if (receiverIsKnownString)
                {
                    var stringStrategy = Ctx.TypeEmitterRegistry.GetStrategy(new TypeSystem.TypeInfo.String());
                    if (stringStrategy != null && stringStrategy.TryEmitMethodCall(this, methodGet.Object, methodName, c.Arguments))
                        return true;
                }
                else
                {
                    EmitDynamicMethodCallPreservingThis(methodGet.Object, methodName, c.Arguments);
                    return true;
                }
            }

            if (methodName is "pop" or "shift" or "unshift" or "map" or "filter"
                or "push" or "find" or "findIndex" or "some" or "every" or "reduce" or "join"
                or "reverse" or "fill")
            {
                // A spelling such as push does not identify an Array when
                // the receiver is dynamic (Readable.push is a stream method).
                EmitDynamicMethodCallPreservingThis(methodGet.Object, methodName, c.Arguments);
                return true;
            }
        }

        // Ambiguous methods (slice, concat, includes, indexOf)
        if (methodName is "slice" or "concat" or "includes" or "indexOf")
        {
            EmitAmbiguousMethodCall(methodGet.Object, methodName, c.Arguments);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Emits a function value call with full spread argument support.
    /// Uses temp locals for await-safety (async emitters may yield during EmitExpression).
    /// </summary>
    protected virtual void EmitFunctionValueCall(Expr.Call c)
    {
        LocalBuilder calleeLocal;
        var callReference = UnwrapCallReference(c.Callee);

        // Member references bind `this` to their receiver. Synchronous dot-method calls
        // also have a dedicated EmitMethodCall path. A dot getter backed by a type
        // strategy keeps its existing value-call behavior.
        LocalBuilder? receiverLocal = null;
        // Lowered arguments can clear ordinary spills at a statement boundary before suspending.
        // Keep the call reference live until invocation.
        if (callReference is Expr.Get methodGet && !ReceiverHasGetStrategy(methodGet))
        {
            // Evaluate the receiver once, spill it (a MoveNext re-entry from a suspending argument
            // wipes plain IL locals, #400), enforce RequireObjectCoercible before the arguments'
            // side effects fire (ECMA-262 §13.3.6.1, mirroring EmitMethodCall/EmitGet), then resolve
            // the method off the same receiver and pass it through to InvokeMethodValue below.
            EmitExpression(methodGet.Object);
            EnsureBoxed();
            receiverLocal = _helpers.SpillStoreObject(retainAcrossStatements: true);
            IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Sentinels.UndefinedInstance);
            calleeLocal = _helpers.SpillStoreObject(retainAcrossStatements: true);
            Label? skippedRead = null;
            if (methodGet.Optional || HasOptionalLink(methodGet.Object))
            {
                skippedRead = IL.DefineLabel();
                IL.Emit(OpCodes.Ldloc, receiverLocal);
                IL.Emit(OpCodes.Brfalse, skippedRead.Value);
                IL.Emit(OpCodes.Ldloc, receiverLocal);
                IL.Emit(OpCodes.Isinst, Ctx.Runtime.Sentinels.UndefinedType);
                IL.Emit(OpCodes.Brtrue, skippedRead.Value);
            }
            else EmitThrowIfReceiverUndefined(receiverLocal, methodGet.Name.Lexeme);
            IL.Emit(OpCodes.Ldloc, receiverLocal);
            IL.Emit(OpCodes.Ldstr, methodGet.Name.Lexeme);
            IL.Emit(OpCodes.Call, Ctx.Runtime!.ObjectRead.Property);
            IL.Emit(OpCodes.Stloc, calleeLocal);
            if (skippedRead is { } skip) IL.MarkLabel(skip);
        }
        else if (callReference is Expr.GetIndex methodIndex)
        {
            // Computed member calls have the same Reference receiver semantics as
            // dot-member calls: `obj[key]()` invokes the resolved function with
            // `obj` as this.  The old generic value-call path evaluated GetIndex
            // correctly but then passed a null receiver to InvokeMethodValue,
            // breaking every prototype method reached through brackets (for
            // example false["toString"]() and "x"["charAt"]()).
            EmitExpression(methodIndex.Object);
            EnsureBoxed();
            receiverLocal = _helpers.SpillStoreObject(retainAcrossStatements: true);
            IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Sentinels.UndefinedInstance);
            calleeLocal = _helpers.SpillStoreObject(retainAcrossStatements: true);
            Label? skippedRead = null;
            if (methodIndex.Optional || HasOptionalLink(methodIndex.Object))
            {
                skippedRead = IL.DefineLabel();
                IL.Emit(OpCodes.Ldloc, receiverLocal);
                IL.Emit(OpCodes.Brfalse, skippedRead.Value);
                IL.Emit(OpCodes.Ldloc, receiverLocal);
                IL.Emit(OpCodes.Isinst, Ctx.Runtime.Sentinels.UndefinedType);
                IL.Emit(OpCodes.Brtrue, skippedRead.Value);
            }

            EmitExpression(methodIndex.Index);
            EnsureBoxed();
            var indexLocal = _helpers.SpillStoreObject();
            if (!methodIndex.Optional && !IsNullPlaceholderGlobal(methodIndex.Object))
                EmitThrowIfUndefinedIndexReceiver(receiverLocal, indexLocal);
            IL.Emit(OpCodes.Ldloc, receiverLocal);
            IL.Emit(OpCodes.Ldloc, indexLocal);
            IL.Emit(OpCodes.Call, Ctx.Runtime!.ObjectRead.Index);
            IL.Emit(OpCodes.Stloc, calleeLocal);
            if (skippedRead is { } skip) IL.MarkLabel(skip);
        }
        else
        {
            // Store callee in temp (await-safe)
            EmitExpression(c.Callee);
            EnsureBoxed();
            calleeLocal = _helpers.SpillStoreObject(retainAcrossStatements: true);
        }

        // Optional link in the callee chain (a?.[0](), (x?.f)()): a nullish
        // callee means the chain short-circuited — yield undefined instead of
        // letting InvokeMethodValue throw (#260). The Expr.Get-callee shape is
        // intercepted earlier by TryEmitOptionalChainMethodCall.
        Label? optChainNullishLabel = null;
        Label? optChainEndLabel = null;
        if (HasOptionalLink(c.Callee))
        {
            optChainNullishLabel = IL.DefineLabel();
            optChainEndLabel = IL.DefineLabel();
            IL.Emit(OpCodes.Ldloc, calleeLocal);
            IL.Emit(OpCodes.Brfalse, optChainNullishLabel.Value);
            IL.Emit(OpCodes.Ldloc, calleeLocal);
            IL.Emit(OpCodes.Isinst, Ctx.Runtime!.Sentinels.UndefinedType);
            IL.Emit(OpCodes.Brtrue, optChainNullishLabel.Value);
        }

        // A detached callback such as await fn() needs no per-call argument
        // array. $TSFunction materializes guest arguments and rest separately.
        // A host callable can retain the actual object[], so keep fresh storage
        // for other targets and leave receiver-aware dispatch unchanged.
        if (receiverLocal is null && c.Arguments.Count == 0)
        {
            var fresh = IL.DefineLabel();
            var ready = IL.DefineLabel();
            IL.Emit(OpCodes.Ldloc, calleeLocal);
            IL.Emit(OpCodes.Isinst, Ctx.Runtime!.FunctionValues.Type);
            IL.Emit(OpCodes.Brfalse, fresh);
            IL.Emit(OpCodes.Call, EmitGenerics.MakeGenericMethod(Types.GetMethod(typeof(Array), "Empty"), Types.Object));
            IL.Emit(OpCodes.Br, ready);
            IL.MarkLabel(fresh);
            IL.Emit(OpCodes.Ldc_I4_0);
            IL.Emit(OpCodes.Newarr, Types.Object);
            IL.MarkLabel(ready);
        }
        else
        {
            EmitArgsArrayWithSpread(c.Arguments);
        }

        // Call InvokeMethodValue(receiver, function, args). The receiver is the spilled `o` for a
        // threaded `o.m()` (#923, above), else the JS undefined sentinel for a detached call.
        // Using CLR null here made strict callees observe globalThis because null is also the
        // runtime's legacy sloppy-call marker; undefined lets OrdinaryCallBindThis choose by the
        // callee's strictness while preserving an explicit `.call(null)` as null.
        var argsLocal = IL.DeclareLocal(Types.ObjectArray);
        IL.Emit(OpCodes.Stloc, argsLocal);
        EmitCallCompletion(c, () =>
        {
            if (receiverLocal != null)
                IL.Emit(OpCodes.Ldloc, receiverLocal);
            else
                IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Sentinels.UndefinedInstance);
            IL.Emit(OpCodes.Ldloc, calleeLocal);
            IL.Emit(OpCodes.Ldloc, argsLocal);
            IL.Emit(OpCodes.Call, Ctx.Runtime!.Invocation.Method);
            SetStackUnknown();
        });
        _helpers.ReleaseSpill(calleeLocal);
        if (receiverLocal != null)
            _helpers.ReleaseSpill(receiverLocal);

        if (optChainNullishLabel != null)
        {
            IL.Emit(OpCodes.Br, optChainEndLabel!.Value);
            IL.MarkLabel(optChainNullishLabel.Value);
            IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Sentinels.UndefinedInstance);
            IL.MarkLabel(optChainEndLabel.Value);
        }

        SetStackUnknown();
    }

    /// <summary>
    /// True when reading <c>obj.&lt;member&gt;</c> would resolve through a <see cref="TypeEmitterRegistry"/>
    /// strategy (a static-type property getter, e.g. <c>Math.PI</c>, or a type-first instance getter,
    /// e.g. <c>AbortController.signal</c>) rather than the plain dynamic <c>GetProperty</c> fallback.
    /// Mirrors the two strategy checks <see cref="EmitGet"/> performs before that fallback. The #923
    /// receiver-threading in <see cref="EmitFunctionValueCall"/> only fires when this is false, so the
    /// resolved callee value stays identical to today for strategy-backed receivers (which keep the
    /// pre-existing null-receiver behavior) and only changes for genuinely dynamic receivers.
    /// </summary>
    private bool ReceiverHasGetStrategy(Expr.Get member)
    {
        if (Ctx.TypeEmitterRegistry == null)
            return false;
        var obj = member.Object;
        // These Buffer methods use ordinary lookup and retain the receiver across argument suspension.
        if (obj is Expr.Variable { Name.Lexeme: "Buffer" } && member.Name.Lexeme is "from" or "alloc" or "byteLength")
            return false;
        if (obj is Expr.Variable { Name.Lexeme: "process" } &&
            member.Name.Lexeme is "cwd" or "uptime" or "memoryUsage" or "hrtime" or "cpuUsage" or "resourceUsage"
                or "availableMemory" or "constrainedMemory" or "getActiveResourcesInfo")
            return false;
        if (obj is Expr.Variable { Name.Lexeme: "globalThis" or "global" } && member.Name.Lexeme == "parseFloat")
            return false;
        // Math's property strategy declines live mutations. Its ordinary lookup must retain the
        // original namespace receiver, including when evaluating an argument suspends this call.
        if (obj is Expr.Variable { Name.Lexeme: "Math" }
            && Ctx.RuntimeFeatures?.UsesMathMutation == true)
            return false;
        if (obj is Expr.Variable v
            && CanUseStaticTypeStrategy(v.Name.Lexeme)
            && Ctx.TypeEmitterRegistry.GetStaticStrategy(v.Name.Lexeme) != null)
            return true;
        var objType = Ctx.TypeMap?.Get(obj);
        // IteratorEmitter specializes protocol calls but never a property read.
        // Unhandled members such as return/throw use ordinary lookup and need
        // the receiver, including across a yield while evaluating arguments.
        return objType != null && Ctx.TypeEmitterRegistry.GetStrategy(objType) is { } strategy
            && strategy is not Emitters.IteratorEmitter;
    }

    /// <summary>
    /// True when the expression chain contains an optional link (<c>?.</c>),
    /// mirroring the interpreter's HasOptionalInChain: a call at the end of such
    /// a chain short-circuits to undefined when the callee resolves nullish
    /// (ECMA-262 §13.3 OptionalExpression) instead of throwing.
    /// </summary>
    protected static bool HasOptionalLink(Expr expr) => expr switch
    {
        Expr.Get g => g.Optional || HasOptionalLink(g.Object),
        Expr.GetIndex gi => gi.Optional || HasOptionalLink(gi.Object),
        Expr.Call call => call.Optional || HasOptionalLink(call.Callee),
        Expr.Grouping => false,
        Expr.Instantiation instantiation => HasOptionalLink(instantiation.Expression),
        Expr.TypeAssertion ta => HasOptionalLink(ta.Expression),
        Expr.NonNullAssertion assertion => HasOptionalLink(assertion.Expression),
        Expr.Satisfies satisfies => HasOptionalLink(satisfies.Expression),
        _ => false
    };

    /// <summary>
    /// Grouping and type-only wrappers preserve a member Reference for call
    /// evaluation; peel only those transparent wrappers when selecting the
    /// receiver that becomes `this`.
    /// </summary>
    private static Expr UnwrapCallReference(Expr expr) => ExpressionUnwrapper.Unwrap(expr);

    /// <summary>
    /// Intercepts a method call whose callee chain contains an optional link
    /// (<c>a.b?.m(x)</c>, <c>a?.b.m(x)</c>) and emits a receiver-preserving
    /// dynamic dispatch that short-circuits to undefined when the receiver or
    /// resolved method is nullish. Before #260 these shapes leaned on
    /// InvokeMethodValue's silent null for the short-circuit; now that the
    /// fallback throws, the chain semantics must be emitted explicitly.
    /// Returns false when the call doesn't match (callee isn't a Get with an
    /// optional link, or the call itself is optional — EmitOptionalCall owns
    /// <c>?.()</c>).
    /// </summary>
    protected bool TryEmitOptionalChainMethodCall(Expr.Call c)
    {
        Expr reference = c.Callee;
        while (reference is Expr.NonNullAssertion assertion) reference = assertion.Expression;
        if (c.Optional || reference is not Expr.Get g || !HasOptionalLink(g))
            return false;

        // When an argument can suspend, the receiver and resolved fn are live across that
        // suspension, so spill them to *registered* locals (which persist to fields across the
        // MoveNext re-entry, #400) and assemble the args array from pre-spilled locals rather than
        // inline (#439). Synchronous mode never suspends, so SpillStoreObject is a plain local and
        // the inline array build is kept.
        bool awaitSafe = AnyContainsSuspension(c.Arguments);

        EmitExpression(g.Object);
        EnsureBoxed();
        var recvLocal = _helpers.SpillStoreObject();

        var nullishLabel = IL.DefineLabel();
        var endLabel = IL.DefineLabel();

        IL.Emit(OpCodes.Ldloc, recvLocal);
        IL.Emit(OpCodes.Brfalse, nullishLabel);
        IL.Emit(OpCodes.Ldloc, recvLocal);
        IL.Emit(OpCodes.Isinst, Ctx.Runtime!.Sentinels.UndefinedType);
        IL.Emit(OpCodes.Brtrue, nullishLabel);

        bool stringMethod = IsRuntimeDispatchableStringMethod(g.Name.Lexeme);

        if (stringMethod && awaitSafe)
        {
            // A string-named method with a suspending argument needs the args resolved *after* the
            // short-circuit decision yet emitted exactly once. Handled in its own block (#614/#627).
            EmitOptionalChainStringMethodAwaitSafe(c, g, recvLocal, nullishLabel, endLabel);
        }
        else
        {
            // Pre-spilled, already-boxed argument locals shared by the string fast path and the
            // generic path below. Stays null unless an argument can suspend.
            LocalBuilder[]? argLocals = null;

            // GetProperty can't resolve most string prototype methods (see
            // EmitDynamicMethodCallPreservingThis) — keep its string fast path. Without a suspending
            // argument the args are emitted inline; the two paths are mutually exclusive at runtime,
            // and with no await/yield, duplicating the (side-effect-free-to-the-counter) arg IL in
            // both is harmless. The generic branch's fn-nullish check below still short-circuits
            // before its inline args run, so a missing method never evaluates the args.
            if (stringMethod)
            {
                var notStringLabel = IL.DefineLabel();
                IL.Emit(OpCodes.Ldloc, recvLocal);
                IL.Emit(OpCodes.Isinst, Types.String);
                IL.Emit(OpCodes.Brfalse, notStringLabel);
                EmitRuntimeStringMethod(recvLocal, g.Name.Lexeme, c.Arguments, argLocals);
                IL.Emit(OpCodes.Br, endLabel);
                IL.MarkLabel(notStringLabel);
            }

            // fn = GetProperty(recv, name); nullish fn short-circuits to undefined,
            // matching the interpreter's HasOptionalInChain rule.
            IL.Emit(OpCodes.Ldloc, recvLocal);
            IL.Emit(OpCodes.Ldstr, g.Name.Lexeme);
            IL.Emit(OpCodes.Call, Ctx.Runtime!.ObjectRead.Property);
            var fnLocal = _helpers.SpillStoreObject();
            IL.Emit(OpCodes.Ldloc, fnLocal);
            IL.Emit(OpCodes.Brfalse, nullishLabel);
            IL.Emit(OpCodes.Ldloc, fnLocal);
            IL.Emit(OpCodes.Isinst, Ctx.Runtime!.Sentinels.UndefinedType);
            IL.Emit(OpCodes.Brtrue, nullishLabel);

            // InvokeMethodValue(recv, fn, args) — args evaluated only on the non-nullish path, per
            // spec. For a non-string method spill the args here, after the method lookup, so an await
            // in a later arg doesn't suspend with the receiver, fn, and the partially-built array all
            // stacked (#439); this preserves the lookup-before-args evaluation order.
            if (awaitSafe)
                argLocals = c.Arguments.Select(SpillBoxed).ToArray();
            IL.Emit(OpCodes.Ldloc, recvLocal);
            IL.Emit(OpCodes.Ldloc, fnLocal);
            EmitBoxedArgsArray(c.Arguments, argLocals);
            IL.Emit(OpCodes.Call, Ctx.Runtime!.Invocation.Method);
            IL.Emit(OpCodes.Br, endLabel);
        }

        IL.MarkLabel(nullishLabel);
        IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Sentinels.UndefinedInstance);

        IL.MarkLabel(endLabel);
        SetStackUnknown();
        return true;
    }

    /// <summary>
    /// Emits the optional-chain dispatch for a string-named method (<c>substring</c>, <c>charAt</c>,
    /// …) when an argument can suspend (<c>await</c>/<c>yield</c>). Two constraints collide here:
    /// <list type="bullet">
    /// <item>The string fast path (<see cref="EmitRuntimeStringMethod"/>, no method-existence check —
    /// the method always exists on a real string) and the generic <c>GetProperty</c>+
    /// <c>InvokeMethodValue</c> path are mutually exclusive at runtime, but the suspending argument
    /// must be emitted <em>exactly once</em>; emitting it in both branches desyncs the await-state
    /// counter and crashes the compiler (#614).</item>
    /// <item>When the receiver is a non-string object that lacks the method, the chain short-circuits
    /// to <c>undefined</c> and the argument must stay <em>unevaluated</em> — matching the interpreter,
    /// which short-circuits before evaluating arguments (#627).</item>
    /// </list>
    /// So the dispatch is decided and the generic fn null-checked <em>before</em> any argument runs
    /// (short-circuiting straight to <paramref name="nullishLabel"/> when the method is missing), then
    /// the argument(s) are evaluated once in a shared block both live dispatches reach. The receiver
    /// kind is re-tested with <c>isinst string</c> after the evaluation rather than stashed in a flag,
    /// because <paramref name="recvLocal"/> persists across the suspension but a plain bool local would
    /// reset on MoveNext re-entry.
    ///
    /// Note: like the rest of <see cref="TryEmitOptionalChainMethodCall"/> this keeps SharpTS's
    /// pre-existing <c>HasOptionalInChain</c> quirk — a missing method on a non-nullish receiver yields
    /// <c>undefined</c> rather than throwing <c>TypeError</c> (ECMA-262 would evaluate the args and
    /// throw). Both modes share that quirk; this only realigns <em>when</em> the args run.
    /// </summary>
    private void EmitOptionalChainStringMethodAwaitSafe(Expr.Call c, Expr.Get g, LocalBuilder recvLocal, Label nullishLabel, Label endLabel)
    {
        var evalArgsLabel = IL.DefineLabel();
        var genericDispatchLabel = IL.DefineLabel();

        // String receiver → the method exists, so skip the lookup and go straight to arg eval.
        IL.Emit(OpCodes.Ldloc, recvLocal);
        IL.Emit(OpCodes.Isinst, Types.String);
        IL.Emit(OpCodes.Brtrue, evalArgsLabel);

        // Non-string receiver: resolve the method generically; a nullish fn short-circuits to
        // undefined WITHOUT evaluating the argument (the parity fix — #627).
        IL.Emit(OpCodes.Ldloc, recvLocal);
        IL.Emit(OpCodes.Ldstr, g.Name.Lexeme);
        IL.Emit(OpCodes.Call, Ctx.Runtime!.ObjectRead.Property);
        var fnLocal = _helpers.SpillStoreObject();
        IL.Emit(OpCodes.Ldloc, fnLocal);
        IL.Emit(OpCodes.Brfalse, nullishLabel);
        IL.Emit(OpCodes.Ldloc, fnLocal);
        IL.Emit(OpCodes.Isinst, Ctx.Runtime!.Sentinels.UndefinedType);
        IL.Emit(OpCodes.Brtrue, nullishLabel);

        // Shared block both live dispatches reach: evaluate the suspending argument(s) exactly once.
        IL.MarkLabel(evalArgsLabel);
        var argLocals = c.Arguments.Select(SpillBoxed).ToArray();

        // Re-test the receiver kind (recvLocal survives the suspension) to pick the dispatch.
        IL.Emit(OpCodes.Ldloc, recvLocal);
        IL.Emit(OpCodes.Isinst, Types.String);
        IL.Emit(OpCodes.Brfalse, genericDispatchLabel);
        EmitRuntimeStringMethod(recvLocal, g.Name.Lexeme, c.Arguments, argLocals);
        IL.Emit(OpCodes.Br, endLabel);

        // Non-string receiver with a real method: InvokeMethodValue(recv, fn, args). fnLocal was
        // stored on the non-string path above (the only way to reach this dispatch at runtime).
        IL.MarkLabel(genericDispatchLabel);
        IL.Emit(OpCodes.Ldloc, recvLocal);
        IL.Emit(OpCodes.Ldloc, fnLocal);
        EmitBoxedArgsArray(c.Arguments, argLocals);
        IL.Emit(OpCodes.Call, Ctx.Runtime!.Invocation.Method);
        IL.Emit(OpCodes.Br, endLabel);
    }

    /// <summary>
    /// Emits an optional call expression (?.()). Evaluates the callee, checks for
    /// null/undefined, and either short-circuits to undefined or invokes via InvokeMethodValue.
    /// </summary>
    private void EmitOptionalCall(Expr.Call c)
    {
        if (TryEmitGuestSuperCall(c)) return;
        var reference = UnwrapCallReference(c.Callee);

        var nullishLabel = IL.DefineLabel();
        var endLabel = IL.DefineLabel();

        // Optional calls preserve the Reference receiver: `obj.method?.()` and
        // `(obj.method)?.()` invoke the function with obj as `this`.  Evaluate
        // the receiver once, then resolve the callable from that same value.
        LocalBuilder? receiverLocal = null;
        LocalBuilder calleeLocal;
        if (reference is Expr.Get get)
        {
            EmitExpression(get.Object);
            EnsureBoxed();
            receiverLocal = _helpers.SpillStoreObject();

            if (get.Optional)
            {
                IL.Emit(OpCodes.Ldloc, receiverLocal);
                IL.Emit(OpCodes.Brfalse, nullishLabel);
                IL.Emit(OpCodes.Ldloc, receiverLocal);
                IL.Emit(OpCodes.Isinst, Ctx.Runtime!.Sentinels.UndefinedType);
                IL.Emit(OpCodes.Brtrue, nullishLabel);
            }
            else
            {
                EmitThrowIfReceiverUndefined(receiverLocal, get.Name.Lexeme);
            }

            IL.Emit(OpCodes.Ldloc, receiverLocal);
            IL.Emit(OpCodes.Ldstr, get.Name.Lexeme);
            IL.Emit(OpCodes.Call, Ctx.Runtime!.ObjectRead.Property);
            calleeLocal = _helpers.SpillStoreObject();
        }
        else if (reference is Expr.GetIndex index)
        {
            EmitExpression(index.Object);
            EnsureBoxed();
            receiverLocal = _helpers.SpillStoreObject();

            if (index.Optional)
            {
                IL.Emit(OpCodes.Ldloc, receiverLocal);
                IL.Emit(OpCodes.Brfalse, nullishLabel);
                IL.Emit(OpCodes.Ldloc, receiverLocal);
                IL.Emit(OpCodes.Isinst, Ctx.Runtime!.Sentinels.UndefinedType);
                IL.Emit(OpCodes.Brtrue, nullishLabel);
            }

            EmitExpression(index.Index);
            EnsureBoxed();
            var indexLocal = _helpers.SpillStoreObject();
            if (!index.Optional && !IsNullPlaceholderGlobal(index.Object))
                EmitThrowIfUndefinedIndexReceiver(receiverLocal, indexLocal);
            IL.Emit(OpCodes.Ldloc, receiverLocal);
            IL.Emit(OpCodes.Ldloc, indexLocal);
            IL.Emit(OpCodes.Call, Ctx.Runtime!.ObjectRead.Index);
            calleeLocal = _helpers.SpillStoreObject();
        }
        else if (reference is Expr.Super)
        {
            EmitThis();
            EnsureBoxed();
            receiverLocal = _helpers.SpillStoreObject();
            EmitExpression(c.Callee);
            EnsureBoxed();
            calleeLocal = _helpers.SpillStoreObject();
        }
        else
        {
            EmitExpression(c.Callee);
            EnsureBoxed();
            calleeLocal = _helpers.SpillStoreObject();
        }

        // Check for null
        IL.Emit(OpCodes.Ldloc, calleeLocal);
        IL.Emit(OpCodes.Brfalse, nullishLabel);

        // Check for undefined
        IL.Emit(OpCodes.Ldloc, calleeLocal);
        IL.Emit(OpCodes.Isinst, Ctx.Runtime!.Sentinels.UndefinedType);
        IL.Emit(OpCodes.Brtrue, nullishLabel);

        // Not nullish — evaluate arguments (await-safe, spreads flattened) and invoke
        EmitArgsArrayWithSpread(c.Arguments);

        // InvokeMethodValue(receiver, function, args)
        var argsLocal = IL.DeclareLocal(Types.ObjectArray);
        IL.Emit(OpCodes.Stloc, argsLocal);
        if (receiverLocal != null)
            IL.Emit(OpCodes.Ldloc, receiverLocal);
        else
            IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Sentinels.UndefinedInstance);
        IL.Emit(OpCodes.Ldloc, calleeLocal);
        IL.Emit(OpCodes.Ldloc, argsLocal);
        IL.Emit(OpCodes.Call, Ctx.Runtime!.Invocation.Method);
        IL.Emit(OpCodes.Br, endLabel);

        // Nullish path: push undefined
        IL.MarkLabel(nullishLabel);
        IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Sentinels.UndefinedInstance);

        IL.MarkLabel(endLabel);
        SetStackUnknown();
    }

    #endregion

    #region Call Helpers

    protected string ResolveInstanceClassName(Expr receiver, string simpleClassName)
    {
        // A namespace/named import's constructor has an exact exported owner. Reuse
        // that identity instead of the program-wide simple class-name index.
        if (receiver is Expr.New construction)
        {
            var (parts, name) = ExtractQualifiedNameFromCallee(construction.Callee);
            if (name.Length > 0)
                return Ctx.ResolveClassName(Ctx.TypeMap?.Get(construction.Callee),
                    ResolveClassNameForNew(parts, name));
        }
        return Ctx.ResolveClassName(Ctx.TypeMap?.Get(receiver), simpleClassName);
    }

    protected bool GuardClassMethodPrototype => Ctx.RuntimeFeatures?.UsesReflect != false
        || Ctx.RuntimeFeatures.UsesComputedClassMemberWrites
        || Ctx.RuntimeFeatures is { UsesClassPrototypeMutation: true };

    // The direct-call emitters retain their nominal fast path. Structural class
    // values and Reflect.construct receivers can require guest property dispatch.
    // Return the evaluated receiver for the fast arm and join both arms as a
    // boxed guest value. Suspending arguments use the existing dynamic path
    // instead, so no await/yield state is emitted twice.
    protected LocalBuilder? EmitAlternateClassMethodCallGuard(
        Expr receiver, string methodName, List<Expr> arguments, out Label completed,
        Type? requiredInstanceType = null)
    {
        completed = default;
        if (!GuardClassMethodPrototype && requiredInstanceType is null) return null;

        var receiverLocal = SpillBoxed(receiver);
        var nominal = IL.DefineLabel();
        var checkNominalChain = IL.DefineLabel();
        var dynamicCall = IL.DefineLabel();
        completed = IL.DefineLabel();
        EmitThrowIfReceiverUndefined(receiverLocal, methodName);
        if (requiredInstanceType is not null)
        {
            IL.Emit(OpCodes.Ldloc, receiverLocal);
            IL.Emit(OpCodes.Isinst, requiredInstanceType);
            IL.Emit(OpCodes.Brfalse, dynamicCall);
        }
        if (GuardClassMethodPrototype)
        {
            IL.Emit(OpCodes.Ldloc, receiverLocal);
            IL.Emit(OpCodes.Ldstr, methodName);
            IL.Emit(OpCodes.Call, Ctx.Runtime!.ObjectOwnProperties.HasOwnProperty);
            IL.Emit(OpCodes.Brtrue, dynamicCall);
        }
        if (!GuardClassMethodPrototype)
            IL.Emit(OpCodes.Br, nominal);
        IL.Emit(OpCodes.Ldloc, receiverLocal);
        IL.Emit(OpCodes.Call, Ctx.Runtime!.DescriptorStorage.HasPrototypeEntry);
        IL.Emit(OpCodes.Brfalse, checkNominalChain);
        IL.Emit(OpCodes.Ldloc, receiverLocal);
        IL.Emit(OpCodes.Callvirt, Types.GetMethodNoParams(Types.Object, "GetType"));
        IL.Emit(OpCodes.Call, Ctx.Runtime.ClassPrototypes.Get);
        IL.Emit(OpCodes.Ldloc, receiverLocal);
        IL.Emit(OpCodes.Call, Ctx.Runtime.ObjectPrototypes.GetPrototypeOf);
        IL.Emit(OpCodes.Bne_Un, dynamicCall);
        IL.MarkLabel(checkNominalChain);
        if (Ctx.RuntimeFeatures?.UsesClassPrototypeMutation != false)
        {
            IL.Emit(OpCodes.Ldloc, receiverLocal);
            IL.Emit(OpCodes.Callvirt, Types.GetMethodNoParams(Types.Object, "GetType"));
            IL.Emit(OpCodes.Call, Ctx.Runtime.ClassPrototypes.HasModifiedChain);
            IL.Emit(OpCodes.Brfalse, nominal);
        }
        else
            IL.Emit(OpCodes.Br, nominal);
        IL.MarkLabel(dynamicCall);
        EmitGetPropertyAndInvoke(receiverLocal, methodName, arguments);
        IL.Emit(OpCodes.Br, completed);
        IL.MarkLabel(nominal);
        return receiverLocal;
    }

    protected bool TryEmitDirectMethodCall(Expr receiver, string methodName, List<Expr> arguments)
    {
        string? simpleClassName = null;

        // Path A: TypeMap resolved the receiver to a class Instance — the normal case for
        // ILEmitter and for user code whose types we fully inferred.
        // Use ResolvedClassType so chained call returns (whose type was captured while the
        // class was still a MutableClass) resolve to the frozen Class here.
        var receiverType = Ctx.TypeMap?.Get(receiver);
        if (Ctx.TypeMapper.IsDynamicClassInstance(receiverType)) return false;
        if (receiverType is TypeSystem.TypeInfo.Instance instance)
        {
            simpleClassName = instance.ResolvedClassType switch
            {
                TypeSystem.TypeInfo.Class classType => classType.Name,
                TypeSystem.TypeInfo.MutableClass mc => mc.Name,
                _ => null
            };
        }

        // Path B: `this` inside a state-machine body (generator/async `MoveNext`). The
        // TypeMap entry for the original `Expr.This` node is often null here — the node
        // was type-checked in the class-method body, then re-used verbatim inside the
        // lowered state-machine body where no fresh type-check runs. CurrentClassName
        // tells us which class we're lowering from, which is enough to route the call
        // through the user's own method (e.g. yaml's `*end() { ...; yield* this.pop(); }`
        // sees `pop` on Parser and would otherwise crash — "pop" in the array-method
        // fallback list would send it through ArrayPop with the Parser receiver cast to
        // a null `List<object>`).
        if (simpleClassName is null && receiver is Expr.This && Ctx.CurrentClassName is { } className1)
        {
            simpleClassName = className1;
        }

        if (simpleClassName == null)
            return false;

        string className = ResolveInstanceClassName(receiver, simpleClassName);
        var methodBuilder = Ctx.ResolveInstanceMethod(className, methodName);
        if (methodBuilder == null)
            return false;

        if (!Ctx.Classes.TryGetValue(className, out var classType2))
            return false;

        // Generic classes need instantiated tokens (Stack<!T>), only expressible inside
        // the class's own bodies — never the case for state-machine emitters, where
        // EmittingTypeBuilder is null. Fall back to runtime dispatch there (#178).
        if (!EmitterTypeHelpers.TryResolveInstanceDispatch(
                classType2, methodBuilder, Ctx.EmittingTypeBuilder, out var castType, out var callTarget))
            return false;

        if (AnyContainsSuspension(arguments) || Ctx.RuntimeFeatures?.NeedsDynamicMethodLookup(methodName) == true)
        {
            EmitDynamicMethodCallPreservingThis(receiver, methodName, arguments);
            return true;
        }

        var guardedReceiver = EmitAlternateClassMethodCallGuard(
            receiver, methodName, arguments, out var prototypeCallCompleted, castType);

        var methodParams = methodBuilder.GetParameters();
        int expectedParamCount = methodParams.Length;

        // Spill the receiver and every argument to object locals, then load from the locals. When
        // any argument can suspend (await/yield), spill through SpillBoxed so the locals are
        // *registered* and persist across the MoveNext re-entry — otherwise an await in a later
        // argument loses the earlier values and crashes (#400/#439). The suspending path spills the
        // receiver first (JS left-to-right: receiver before arguments); the non-suspending path
        // keeps the prior args-then-receiver order so observable side-effect ordering is unchanged.
        LocalBuilder recvLocal;
        var argLocals = new LocalBuilder[arguments.Count];
        if (AnyContainsSuspension(arguments))
        {
            recvLocal = SpillBoxed(receiver);
            for (int i = 0; i < arguments.Count; i++)
                argLocals[i] = SpillBoxed(arguments[i]);
        }
        else
        {
            for (int i = 0; i < arguments.Count; i++)
            {
                EmitExpression(arguments[i]);
                EnsureBoxed();
                var temp = IL.DeclareLocal(typeof(object));
                IL.Emit(OpCodes.Stloc, temp);
                argLocals[i] = temp;
            }
            if (guardedReceiver != null)
                IL.Emit(OpCodes.Ldloc, guardedReceiver);
            else
            {
                EmitExpression(receiver);
                EnsureBoxed();
            }
            recvLocal = IL.DeclareLocal(typeof(object));
            IL.Emit(OpCodes.Stloc, recvLocal);
        }

        IL.Emit(OpCodes.Ldloc, recvLocal);
        IL.Emit(OpCodes.Castclass, castType);
        // Coerce each boxed argument to its declared parameter slot: unbox value types AND downcast
        // reference types. The previous unbox-only logic left a bare object on the stack for a typed
        // reference parameter (e.g. `string`), which the JIT tolerated but `--verify` rejected with
        // StackUnexpected (#439) — both the await and the plain call shapes.
        for (int i = 0; i < argLocals.Length; i++)
        {
            IL.Emit(OpCodes.Ldloc, argLocals[i]);
            if (i < methodParams.Length)
                EmitCoerceBoxedToType(methodParams[i].ParameterType);
        }

        for (int i = arguments.Count; i < expectedParamCount; i++)
        {
            EmitOmittedArgument(methodParams[i].ParameterType);
        }

        IL.Emit(OpCodes.Callvirt, callTarget);
        if (guardedReceiver != null)
        {
            if (methodBuilder.ReturnType == Types.Void)
                EmitUndefinedConstant();
            else if (methodBuilder.ReturnType.IsValueType || methodBuilder.ReturnType.IsGenericParameter)
                IL.Emit(OpCodes.Box, methodBuilder.ReturnType);
            IL.MarkLabel(prototypeCallCompleted);
        }
        SetStackUnknown();
        return true;
    }

    /// <summary>
    /// Calls a lexical-class bridge for super.method() from a state machine.
    /// The bridge performs the nonvirtual parent call with its own this receiver.
    /// </summary>
    protected virtual bool TryEmitSuperMethodCall(string methodName, List<Expr> arguments)
    {
        string? superclassName = Ctx.CurrentSuperclassName;

        if (superclassName == null && Ctx.CurrentClassName != null)
        {
            superclassName = Ctx.ClassRegistry?.GetSuperclass(
                Ctx.CurrentClassBuilder?.FullName ?? Ctx.CurrentClassName)
                ?? Ctx.ClassRegistry?.GetSuperclass(Ctx.CurrentClassName);
        }

        if (superclassName == null && Ctx.CurrentClassExpr != null)
        {
            Ctx.ClassExprSuperclass?.TryGetValue(Ctx.CurrentClassExpr, out superclassName);
        }

        if (superclassName == null)
            return false;

        string resolvedSuperName = Ctx.ResolveClassName(superclassName);
        var methodBuilder = Ctx.ResolveInstanceMethod(resolvedSuperName, methodName);
        if (methodBuilder == null || !CanEmitNominalSuperMethodCall(resolvedSuperName, methodName, methodBuilder, arguments))
            return false;

        if (Ctx.CurrentClassBuilder is not { } owner || Ctx.ClassRegistry is not { } registry)
            return false;

        var (receiverType, callTarget) = registry.GetOrCreateSuperCallBridge(owner, methodBuilder, Ctx.Runtime!.FunctionAttributes);

        var methodParams = methodBuilder.GetParameters();

        var argTemps = arguments.Select(SpillBoxed).ToArray();

        // EmitThis also supports async arrows whose lexical receiver lives in an
        // outer state machine or a standalone capture field.
        EmitThis();
        IL.Emit(OpCodes.Castclass, receiverType);

        for (int i = 0; i < Math.Min(argTemps.Length, methodParams.Length); i++)
        {
            IL.Emit(OpCodes.Ldloc, argTemps[i]);
            EmitCoerceBoxedToType(methodParams[i].ParameterType);
        }

        for (int i = arguments.Count; i < methodParams.Length; i++)
        {
            EmitOmittedArgument(methodParams[i].ParameterType);
        }

        IL.Emit(OpCodes.Callvirt, callTarget);
        SetStackUnknown();
        return true;
    }

    protected void EmitStructuredClone(List<Expr> arguments)
    {
        EmitBoxedArgOrNull(arguments, 0);
        EmitBoxedArgOrNull(arguments, 1);
        IL.Emit(OpCodes.Call, Ctx.Runtime!.StructuredClone.GuestClone);
    }

    protected void EmitFetchCall(List<Expr> arguments)
    {
        EmitBoxedArgOrNull(arguments, 0);
        EmitBoxedArgOrNull(arguments, 1);
        IL.Emit(OpCodes.Call, Ctx.Runtime!.Fetch.RequireImplementation().Invoke);
        SetStackUnknown();
    }

    /// <summary>
    /// Emits an inherited Promise static through its receiver-aware capability
    /// wrapper, retaining the guest constructor's selected result and validation.
    /// </summary>
    protected bool TryEmitDerivedPromiseStatic(Type classBuilder, string methodName, List<Expr> arguments)
    {
        var promise = Ctx.Runtime!.RequirePromise();
        MethodInfo? wrapper = methodName switch
        {
            "resolve" => promise.ResolveStatic,
            "reject" => promise.RejectStatic,
            "all" => promise.AllStatic,
            "allKeyed" => promise.AllKeyedStatic,
            "race" => promise.RaceStatic,
            "allSettled" => promise.AllSettledStatic,
            "allSettledKeyed" => promise.AllSettledKeyedStatic,
            "any" => promise.AnyStatic,
            "withResolvers" => promise.WithResolversStatic,
            _ => null
        };
        if (wrapper is null) return false;

        // The synthetic receiver is not a guest argument. Lower the original
        // list first so spreads, surplus effects and suspension retain normal
        // call order before the static wrapper constructs its capability.
        EmitStaticCallArguments(arguments, wrapper, wrapper.GetParameters()[1..]);
        var value = wrapper.GetParameters().Length > 1 ? _helpers.SpillStoreObject() : null;
        Type constructorType = classBuilder;
        if (classBuilder.IsGenericTypeDefinition)
        {
            var typeArgs = classBuilder.GetGenericArguments().Select(_ => Types.Object).ToArray();
            constructorType = EmitGenerics.MakeGenericType(classBuilder, typeArgs);
        }
        IL.Emit(OpCodes.Ldtoken, constructorType);
        IL.Emit(OpCodes.Call, Types.TypeGetTypeFromHandle);
        if (value is not null) IL.Emit(OpCodes.Ldloc, value);
        IL.Emit(OpCodes.Call, wrapper);
        SetStackUnknown();
        return true;
    }

    // A single-site linear chain can store one Number instead of binding the
    // same input + snapshot callback on every iteration. Match only direct
    // reads from the same native storage used by the arrow's display class.
    private bool TryEmitPromiseAddend(Expr.ArrowFunction handler)
    {
        if (Ctx.TypeMap is not { } types || Ctx.RuntimeFeatures?.UsesWithEnvironment == true
            || StablePrimitivePromiseThenAnalyzer.GetNumericAddend(handler, types) is not { } operand)
            return false;

        if (operand is Expr.Literal { Value: double literal })
        {
            IL.Emit(OpCodes.Ldc_R8, literal);
            return true;
        }

        if (operand is not Expr.Variable { Name.Lexeme: var name }
            || Ctx.DisplayClassFields?.GetValueOrDefault(handler) is not { Count: 1 } fields
            || !fields.TryGetValue(name, out var snapshot) || snapshot.FieldType != Types.Double
            || Ctx.CellBindingLocals.ContainsKey(name))
            return false;

        string source = ResolveCaptureSourceName(handler, name);
        if (GetHoistedVariableField(source) is { } field)
        {
            if (field.FieldType != Types.Double) return false;
            IL.Emit(OpCodes.Ldarg_0);
            IL.Emit(OpCodes.Ldfld, field);
        }
        else
        {
            if (!Ctx.Locals.TryGetLocal(source, out var local) || local.LocalType != Types.Double) return false;
            IL.Emit(OpCodes.Ldloc, local);
        }
        return true;
    }

    protected void EmitPromiseInstanceMethodCall(
        Expr.Get methodGet,
        string methodName,
        List<Expr> arguments)
    {
        Expr promise = methodGet.Object;
        Expr promiseReference = UnwrapCallReference(promise);

        // Direct intrinsic Promise.all always yields the base Promise task. If
        // its sole synchronous fulfillment arrow accepts the array as object
        // and returns a number, the result cannot require thenable adoption.
        // Use the compact queued reaction machine while preserving the same
        // FIFO Promise-job boundary as ordinary then().
        if (methodName == "then"
            && promiseReference is Expr.Call
            {
                Optional: false,
                Callee: Expr.Get
                {
                    Optional: false,
                    Object: Expr.Variable { Name.Lexeme: "Promise" },
                    Name.Lexeme: "all"
                }
            }
            && arguments is [Expr.ArrowFunction
            {
                IsAsync: false,
                IsGenerator: false,
                HasOwnThis: false,
                Parameters: [{ IsRest: false, IsOptional: false, DefaultValue: null }]
            } objectHandler]
            && (objectHandler.ReturnType?.Trim() == "number"
                || Ctx.TypeMap?.Get(objectHandler) is TypeSystem.TypeInfo.Function
                {
                    ReturnType: TypeSystem.TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER }
                        or TypeSystem.TypeInfo.NumberLiteral
                })
            && Ctx.ArrowMethods?.TryGetValue(objectHandler, out var objectHandlerMethod) == true
            && objectHandlerMethod.ReturnType == Types.Object
            && objectHandlerMethod.GetParameters() is [var objectHandlerParameter]
            && objectHandlerParameter.ParameterType == Types.Object)
        {
            EmitExpression(promise);
            EnsureBoxed();
            IL.Emit(OpCodes.Castclass, Types.TaskOfObject);
            var promiseLocal = IL.DeclareLocal(Types.TaskOfObject);
            IL.Emit(OpCodes.Stloc, promiseLocal);
            IL.Emit(OpCodes.Ldloc, promiseLocal);

            if (TryEmitArrowAsDelegate(objectHandler, typeof(Func<object, object>)))
            {
                IL.Emit(OpCodes.Call, Ctx.Runtime!.RequirePromise().ThenObjectPrimitive);
            }
            else
            {
                EmitExpression(objectHandler);
                EnsureBoxed();
                IL.Emit(OpCodes.Ldnull);
                IL.Emit(OpCodes.Call, Ctx.Runtime!.RequirePromise().Then);
            }
            SetStackUnknown();
            return;
        }

        // #1438: a whole-program proof established that this receiver is a
        // fresh intrinsic Promise binding which never aliases or escapes, and
        // that its inline callback results are primitive. Those callback
        // results therefore cannot require Promise Resolve/thenable
        // adoption, while the intrinsic receiver cannot require constructor /
        // species observation or derived-result wrapping.
        if (methodName == "then"
            && Ctx.TypeMap?.IsStablePrimitivePromiseThen(methodGet) == true)
        {
            bool useTypedRejection = arguments is
                [Expr.ArrowFunction fulfilled, Expr.ArrowFunction rejected]
                && Ctx.ArrowMethods?.TryGetValue(fulfilled, out var fulfilledMethod) == true
                && fulfilledMethod.ReturnType == Types.Double
                && fulfilledMethod.GetParameters() is [var fulfilledParameter]
                && fulfilledParameter.ParameterType == Types.Double
                && Ctx.ArrowMethods.TryGetValue(rejected, out var rejectedMethod)
                && rejectedMethod.ReturnType == Types.Double
                && rejectedMethod.GetParameters() is [var rejectedParameter]
                && rejectedParameter.ParameterType == Types.Object;

            EmitExpression(promise);
            EnsureBoxed();
            IL.Emit(OpCodes.Castclass, Types.TaskOfObject);
            var promiseLocal = IL.DeclareLocal(Types.TaskOfObject);
            IL.Emit(OpCodes.Stloc, promiseLocal);

            if (useTypedRejection)
            {
                var fulfilledHandler = (Expr.ArrowFunction)arguments[0];
                var rejectedHandler = (Expr.ArrowFunction)arguments[1];
                var fulfilledLocal = IL.DeclareLocal(typeof(Func<double, double>));
                var rejectedLocal = IL.DeclareLocal(typeof(Func<object, double>));
                bool emittedTypedHandlers = false;

                if (TryEmitArrowAsDelegate(fulfilledHandler, typeof(Func<double, double>)))
                {
                    IL.Emit(OpCodes.Stloc, fulfilledLocal);
                    if (TryEmitArrowAsDelegate(rejectedHandler, typeof(Func<object, double>)))
                    {
                        IL.Emit(OpCodes.Stloc, rejectedLocal);
                        emittedTypedHandlers = true;
                    }
                }

                IL.Emit(OpCodes.Ldloc, promiseLocal);
                if (emittedTypedHandlers)
                {
                    IL.Emit(OpCodes.Ldloc, fulfilledLocal);
                    IL.Emit(OpCodes.Ldloc, rejectedLocal);
                    IL.Emit(OpCodes.Call, Ctx.Runtime!.RequirePromise().ThenPrimitiveWithRejection);
                }
                else
                {
                    EmitBoxedArgOrNull(arguments, 0);
                    EmitBoxedArgOrNull(arguments, 1);
                    IL.Emit(OpCodes.Call, Ctx.Runtime!.RequirePromise().Then);
                }
            }
            else if (arguments is [Expr.ArrowFunction handler])
            {
                IL.Emit(OpCodes.Ldloc, promiseLocal);
                // Return-slot analysis can widen an annotated numeric callback
                // after the Promise eligibility proof. Bind only its actual ABI.
                var handlerMethod = Ctx.ArrowMethods?.GetValueOrDefault(handler);
                bool numeric = handlerMethod?.ReturnType == Types.Double
                    && handlerMethod.GetParameters() is [var handlerParameter]
                    && handlerParameter.ParameterType == Types.Double;
                Label? appended = null;
                if (numeric && TryEmitPromiseAddend(handler))
                {
                    // A pending or rejected seed needs the regular state machine.
                    // Bind the original delegate only on that cold path.
                    appended = IL.DefineLabel();
                    IL.Emit(OpCodes.Call, Ctx.Runtime!.RequirePromise().TryThenAddNumber);
                    IL.Emit(OpCodes.Dup);
                    IL.Emit(OpCodes.Brtrue, appended.Value);
                    IL.Emit(OpCodes.Pop);
                    IL.Emit(OpCodes.Ldloc, promiseLocal);
                }
                if (numeric && TryEmitArrowAsDelegate(handler, typeof(Func<double, double>)))
                {
                    IL.Emit(OpCodes.Call, Ctx.Runtime!.RequirePromise().ThenPrimitive);
                }
                else if (handlerMethod?.ReturnType == Types.Object
                    && handlerMethod.GetParameters() is [var boxedParameter]
                    && boxedParameter.ParameterType == Types.Object
                    && Ctx.TypeMap.IsLinearPromiseHandler(handler)
                    && !Resolver.HasVariable("Promise") && !Ctx.HasVisibleValueBinding("Promise")
                    && handler.ExpressionBody is { } body
                    && ExpressionUnwrapper.Unwrap(body) is Expr.Binary
                        { Operator.Type: TokenType.PLUS or TokenType.MINUS or TokenType.STAR or TokenType.SLASH or TokenType.PERCENT }
                    && TryEmitArrowAsDelegate(handler, typeof(Func<object, object>)))
                {
                    // These operators produce a primitive or throw even when a
                    // guest operand coerces to a string or BigInt. Keep both
                    // slots boxed and run each callback in its own Promise job.
                    IL.Emit(OpCodes.Call, Ctx.Runtime!.RequirePromise().ThenLinearBoxedPrimitive);
                }
                else
                {
                    EmitBoxedArgOrNull(arguments, 0);
                    IL.Emit(OpCodes.Ldnull);
                    IL.Emit(OpCodes.Call, Ctx.Runtime!.RequirePromise().Then);
                }
                if (appended.HasValue) IL.MarkLabel(appended.Value);
            }
            else
            {
                // Defensive fallback if a future emitter cannot materialize the
                // proven arrow as a typed delegate. The receiver is still stable,
                // but callback behavior remains on the general state machine.
                IL.Emit(OpCodes.Ldloc, promiseLocal);
                EmitBoxedArgOrNull(arguments, 0);
                EmitBoxedArgOrNull(arguments, 1);
                IL.Emit(OpCodes.Call, Ctx.Runtime!.RequirePromise().Then);
            }
            SetStackUnknown();
            return;
        }

        // Receivers may be raw Task<object?> OR $Promise objects (#242 Promise
        // subclasses derive from $Promise) — keep the receiver for derived-result
        // wrapping and unwrap to the task for the PromiseThen/Catch/Finally
        // state machines.
        EmitExpression(promise);
        EnsureBoxed();
        var promiseReceiverLocal = _helpers.SpillStoreObject();
        // Promise.prototype.catch/finally are specified in terms of an
        // observable Get(promise, "then") followed by Invoke. Keep compiled
        // instance calls on their prototype-helper paths so own accessors or
        // replacements are not bypassed by the Task fast path.
        if (methodName is "catch" or "finally")
        {
            var helper = methodName == "catch"
                ? Ctx.Runtime!.RequirePromise().CatchHelperMethod
                : Ctx.Runtime!.RequirePromise().FinallyHelperMethod;
            EmitStaticCallArguments(arguments, helper, helper.GetParameters()[1..]);
            var handler = _helpers.SpillStoreObject();
            IL.Emit(OpCodes.Ldloc, promiseReceiverLocal);
            IL.Emit(OpCodes.Ldloc, handler);
            IL.Emit(OpCodes.Call, helper);
            SetStackUnknown();
            return;
        }

        var preparedCapability = IL.DeclareLocal(Types.Object);
        switch (methodName)
        {
            case "then":
                var onFulfilledLocal = IL.DeclareLocal(typeof(object));
                var onRejectedLocal = IL.DeclareLocal(typeof(object));
                var thenHelper = Ctx.Runtime!.RequirePromise().ThenHelperMethod;
                EmitStaticCallArguments(arguments, thenHelper, thenHelper.GetParameters()[1..]);
                IL.Emit(OpCodes.Stloc, onRejectedLocal);
                IL.Emit(OpCodes.Stloc, onFulfilledLocal);
                IL.Emit(OpCodes.Ldloc, promiseReceiverLocal);
                IL.Emit(OpCodes.Call, Ctx.Runtime.RequirePromise().PrepareDerivedPromiseCapabilityMethod);
                IL.Emit(OpCodes.Stloc, preparedCapability);
                IL.Emit(OpCodes.Ldloc, promiseReceiverLocal);
                IL.Emit(OpCodes.Call, Ctx.Runtime!.RequirePromise().UnwrapPromiseReceiverMethod);
                IL.Emit(OpCodes.Ldloc, onFulfilledLocal);
                IL.Emit(OpCodes.Ldloc, onRejectedLocal);
                IL.Emit(OpCodes.Call, Ctx.Runtime!.RequirePromise().Then);
                break;
        }

        IL.Emit(OpCodes.Ldloc, preparedCapability);
        IL.Emit(OpCodes.Call, Ctx.Runtime!.RequirePromise().WrapDerivedPromiseResultMethod);
        SetStackUnknown();
    }

    protected void EmitAmbiguousMethodCall(Expr obj, string methodName, List<Expr> arguments)
    {
        if (ExprContainsSuspension(obj) || AnyContainsSuspension(arguments))
        {
            EmitAmbiguousMethodCallCore(obj, methodName, arguments);
            return;
        }

        // A resumed enclosing expression is outside the statement's synchronous
        // try segment. Guard this complete non-suspending call with an empty stack,
        // including receiver/method/argument getters and the final invocation.
        var result = IL.DeclareLocal(Types.Object);
        EmitPropertyWriteOperation(() =>
        {
            EmitAmbiguousMethodCallCore(obj, methodName, arguments);
            EnsureBoxed();
            IL.Emit(OpCodes.Stloc, result);
        });
        IL.Emit(OpCodes.Ldloc, result);
        SetStackUnknown();
    }

    private void EmitAmbiguousMethodCallCore(Expr obj, string methodName, List<Expr> arguments)
    {
        EmitExpression(obj);
        EnsureBoxed();
        bool capturesMethod = methodName is "slice" or "concat" or "indexOf" or "includes";
        // Lowered arguments can contain statement boundaries before a yield;
        // keep both parts of the selected reference live until invocation.
        var objLocal = _helpers.SpillStoreObject(retainAcrossStatements: capturesMethod);

        if (capturesMethod)
        {
            // Mutually exclusive type branches must not emit the same source await twice.
            // Select the method before arguments and retain both receiver and callable.
            // Arguments can also open a with-binding exception guard without
            // suspending, so argument evaluation always starts with an empty stack.
            IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Sentinels.UndefinedInstance);
            var callee = _helpers.SpillStoreObject(retainAcrossStatements: true);
            EmitPropertyWriteOperation(() =>
            {
                EmitThrowIfReceiverUndefined(objLocal, methodName);
                IL.Emit(OpCodes.Ldloc, objLocal);
                IL.Emit(OpCodes.Ldstr, methodName);
                IL.Emit(OpCodes.Call, Ctx.Runtime.ObjectRead.Property);
                IL.Emit(OpCodes.Stloc, callee);
            });
            EmitArgsArrayWithSpread(arguments);
            var argumentValues = IL.DeclareLocal(Types.ObjectArray);
            IL.Emit(OpCodes.Stloc, argumentValues);
            var result = IL.DeclareLocal(Types.Object);
            EmitPropertyWriteOperation(() =>
            {
                IL.Emit(OpCodes.Ldloc, objLocal);
                IL.Emit(OpCodes.Ldloc, callee);
                IL.Emit(OpCodes.Ldloc, argumentValues);
                IL.Emit(OpCodes.Call, Ctx.Runtime.Invocation.Method);
                IL.Emit(OpCodes.Stloc, result);
            });
            _helpers.ReleaseSpill(callee);
            _helpers.ReleaseSpill(objLocal);
            IL.Emit(OpCodes.Ldloc, result);
            SetStackUnknown();
            return;
        }

        var isStringLabel = IL.DefineLabel();
        var isListLabel = IL.DefineLabel();
        var doneLabel = IL.DefineLabel();

        IL.Emit(OpCodes.Ldloc, objLocal);
        IL.Emit(OpCodes.Isinst, typeof(string));
        IL.Emit(OpCodes.Brtrue, isStringLabel);
        IL.Emit(OpCodes.Br, isListLabel);

        // String path
        IL.MarkLabel(isStringLabel);
        IL.Emit(OpCodes.Ldloc, objLocal);
        IL.Emit(OpCodes.Castclass, typeof(string));
        switch (methodName)
        {
            case "includes":
                // StringIncludes takes (string, object, object): self,
                // searchString, position. Helper handles IsRegExp / ToJsString
                // / JsToInt32 internally.
                if (arguments.Count > 0) { EmitExpression(arguments[0]); EnsureBoxed(); }
                else { IL.Emit(OpCodes.Ldstr, ""); }
                if (arguments.Count > 1) { EmitExpression(arguments[1]); EnsureBoxed(); }
                else { IL.Emit(OpCodes.Ldnull); }
                IL.Emit(OpCodes.Call, Ctx.Runtime!.Strings.Includes);
                IL.Emit(OpCodes.Box, typeof(bool));
                break;
            case "indexOf":
                if (Ctx.RuntimeFeatures?.UsesStringPrototypeMutation != false)
                {
                    // Discard the temporary cast receiver. Resolve the live chain
                    // with the original primitive before evaluating arguments.
                    IL.Emit(OpCodes.Pop);
                    EmitGetPropertyAndInvoke(objLocal, methodName, arguments);
                }
                else
                {
                    // ECMA-262 §22.1.3.8 step 3: searchString = ? ToString(searchString).
                    if (arguments.Count > 0) { EmitExpression(arguments[0]); EnsureBoxed(); IL.Emit(OpCodes.Call, Ctx.Runtime!.StringCoercion.ToJsString); }
                    else { IL.Emit(OpCodes.Ldstr, "undefined"); }
                    IL.Emit(OpCodes.Call, Ctx.Runtime!.Strings.IndexOf);
                    IL.Emit(OpCodes.Box, typeof(double));
                }
                break;
            case "lastIndexOf":
                if (arguments.Count > 0) { EmitExpression(arguments[0]); EnsureBoxed(); IL.Emit(OpCodes.Call, Ctx.Runtime!.StringCoercion.ToJsString); }
                else { IL.Emit(OpCodes.Ldstr, "undefined"); }
                IL.Emit(OpCodes.Call, Ctx.Runtime!.Strings.LastIndexOf);
                IL.Emit(OpCodes.Box, typeof(double));
                break;
            case "slice":
                // StringSlice(string str, object[] args). argCount derived from args.Length.
                IL.Emit(OpCodes.Ldc_I4, arguments.Count);
                IL.Emit(OpCodes.Newarr, typeof(object));
                for (int i = 0; i < arguments.Count; i++)
                {
                    IL.Emit(OpCodes.Dup); IL.Emit(OpCodes.Ldc_I4, i);
                    EmitExpression(arguments[i]); EnsureBoxed();
                    IL.Emit(OpCodes.Stelem_Ref);
                }
                IL.Emit(OpCodes.Call, Ctx.Runtime!.Strings.Slice);
                break;
            case "concat":
                IL.Emit(OpCodes.Ldc_I4, arguments.Count);
                IL.Emit(OpCodes.Newarr, typeof(object));
                for (int i = 0; i < arguments.Count; i++)
                {
                    IL.Emit(OpCodes.Dup); IL.Emit(OpCodes.Ldc_I4, i);
                    EmitExpression(arguments[i]); EnsureBoxed();
                    IL.Emit(OpCodes.Stelem_Ref);
                }
                IL.Emit(OpCodes.Call, Ctx.Runtime!.Strings.Concat);
                break;
        }
        IL.Emit(OpCodes.Br, doneLabel);

        // List path
        IL.MarkLabel(isListLabel);
        IL.Emit(OpCodes.Ldloc, objLocal);
        IL.Emit(OpCodes.Castclass, typeof(List<object>));
        switch (methodName)
        {
            case "includes":
                if (arguments.Count == 0)
                    IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Sentinels.UndefinedInstance);
                else
                    EmitBoxedArgOrNull(arguments, 0);
                if (arguments.Count > 1)
                    EmitBoxedArgOrNull(arguments, 1);
                else
                    IL.Emit(OpCodes.Ldnull);
                // ArrayIncludes already returns a boxed bool — do not re-box
                // (double-boxing reinterprets the object reference as a bool).
                IL.Emit(OpCodes.Call, Ctx.Runtime!.ArrayOperations.WithReceiverScope(Ctx.Runtime.ArrayOperations.Includes));
                break;
            case "indexOf":
            case "lastIndexOf":
                if (arguments.Count == 0)
                    IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Sentinels.UndefinedInstance);
                else
                    EmitBoxedArgOrNull(arguments, 0);
                if (arguments.Count > 1)
                    EmitBoxedArgOrNull(arguments, 1);
                else
                    IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.ArrayStorage.HoleInstance);
                IL.Emit(OpCodes.Call, methodName == "indexOf" ? Ctx.Runtime!.ArrayOperations.IndexOf : Ctx.Runtime!.ArrayOperations.LastIndexOf);
                IL.Emit(OpCodes.Box, typeof(double));
                break;
            case "slice":
                IL.Emit(OpCodes.Ldc_I4, arguments.Count);
                IL.Emit(OpCodes.Newarr, typeof(object));
                for (int i = 0; i < arguments.Count; i++)
                {
                    IL.Emit(OpCodes.Dup); IL.Emit(OpCodes.Ldc_I4, i);
                    EmitExpression(arguments[i]); EnsureBoxed();
                    IL.Emit(OpCodes.Stelem_Ref);
                }
                IL.Emit(OpCodes.Call, Ctx.Runtime!.ArrayOperations.Slice);
                break;
            case "concat":
                // ECMA-262: concat(...items) is variadic. Pass args as object[]
                // so each argument spreads (Array/List) or appends individually.
                // A `...spread` arg is flattened first (#952) so concat sees the
                // expanded elements, not the source array as one nested item.
                EmitArgsArrayWithSpread(arguments);
                IL.Emit(OpCodes.Call, Ctx.Runtime!.ArrayOperations.Concat);
                break;
        }

        IL.MarkLabel(doneLabel);
        SetStackUnknown();
    }

    protected void EmitDefaultForType(Type type)
    {
        if (type == typeof(double)) { IL.Emit(OpCodes.Ldc_R8, 0.0); }
        else if (type == typeof(int)) { IL.Emit(OpCodes.Ldc_I4_0); }
        else if (type == typeof(bool)) { IL.Emit(OpCodes.Ldc_I4_0); }
        else if (type == typeof(float)) { IL.Emit(OpCodes.Ldc_R4, 0.0f); }
        else if (type == typeof(long)) { IL.Emit(OpCodes.Ldc_I8, 0L); }
        else if (type.IsValueType)
        {
            var local = IL.DeclareLocal(type);
            IL.Emit(OpCodes.Ldloca, local);
            IL.Emit(OpCodes.Initobj, type);
            IL.Emit(OpCodes.Ldloc, local);
        }
        else { IL.Emit(OpCodes.Ldnull); }
    }

    /// <summary>
    /// Emits the value for a trailing parameter slot that the call site omits. JS semantics: an
    /// omitted argument is <c>undefined</c>, so an <c>object</c> slot — which every optional or
    /// value-type-defaulted parameter uses after widening (#705/#739) — is padded with the
    /// <c>$Undefined</c> sentinel. That is observable through <c>typeof</c>/<c>=== undefined</c> for a
    /// plain optional (#739) and fires the default-parameter prologue for a defaulted one
    /// (#705/#723/#737). A non-<c>object</c> slot is required and takes its CLR default. Mirrors
    /// the existing $TSFunction.Invoke value-call padding and
    /// <see cref="EmitPrivateCallUndefinedPadding"/>.
    /// Public (unlike the sibling <see cref="EmitDefaultForType"/>) so the ILCompiler can pad an
    /// implicit base-constructor call directly; also satisfies <see cref="IEmitterContext"/>.
    /// </summary>
    public void EmitOmittedArgument(Type slotType)
    {
        if (slotType == Types.Object)
            EmitUndefinedConstant();
        else
            EmitDefaultForType(slotType);
    }

    /// <summary>
    /// Emits conversion from the current stack value to the target parameter type.
    /// Handles boxing for object, unboxing for value types, union types, and pass-through for matching types.
    /// </summary>
    protected void EmitConversionForParameter(Expr expr, Type targetType)
    {
        // If target is object, box value types
        if (targetType == typeof(object))
        {
            EnsureBoxed();
            return;
        }

        // Check if the expression produces a matching type
        if (expr is Expr.Literal lit)
        {
            if (lit.Value is double && targetType == typeof(double))
                return;
            if (lit.Value is bool && targetType == typeof(bool))
                return;
            if (lit.Value is string && targetType == typeof(string))
                return;
        }

        // If stack has a known type matching target, no conversion needed
        if (StackType == StackType.Double && targetType == typeof(double))
            return;
        if (StackType == StackType.Boolean && targetType == typeof(bool))
            return;

        // Check if target is a union type using marker interface
        if (UnionTypeHelper.IsUnionType(targetType))
        {
            // Determine source type from stack or expression
            Type? sourceType = StackType switch
            {
                StackType.Double => typeof(double),
                StackType.Boolean => typeof(bool),
                StackType.String => typeof(string),
                _ => null
            };

            if (sourceType == null && expr is Expr.Literal exprLit)
            {
                sourceType = exprLit.Value switch
                {
                    double => typeof(double),
                    string => typeof(string),
                    bool => typeof(bool),
                    _ => null
                };
            }

            if (sourceType != null && Ctx.UnionGenerator != null)
            {
                var implicitOp = Ctx.UnionGenerator.GetImplicitConversion(targetType, sourceType);
                if (implicitOp != null)
                {
                    IL.Emit(OpCodes.Call, implicitOp);
                    return;
                }
            }

            // Fallback: box and create default union
            EnsureBoxed();
            var valueLocal = IL.DeclareLocal(typeof(object));
            IL.Emit(OpCodes.Stloc, valueLocal);
            var unionLocal = IL.DeclareLocal(targetType);
            IL.Emit(OpCodes.Ldloca, unionLocal);
            IL.Emit(OpCodes.Initobj, targetType);
            IL.Emit(OpCodes.Ldloc, unionLocal);
            return;
        }

        // If target is a value type and we have an object, unbox
        if (targetType.IsValueType)
        {
            if (StackType != StackType.Double && StackType != StackType.Boolean)
                IL.Emit(OpCodes.Unbox_Any, targetType);
            return;
        }

        // Target is a non-object reference type. EmitExpression can leave a broader `object` on the
        // stack — an `any`-typed value, or a GetIndex/GetProperty result — that the callee's typed
        // string slot would reject at IL verification even though the JIT tolerates it. Emit the
        // downcast the verifier needs (#1246). Ordinary user-class instance slots also need it
        // after constructor return selection leaves an object on the stack. Replacement-capable
        // instances use object slots and exit above. Delegate/List/Task runtime representations
        // remain outside this conversion.
        if ((Types.IsString(targetType) && StackType != StackType.String)
            || Ctx.TypeMapper.IsUserClassReferenceType(targetType))
        {
            EnsureBoxed();
            IL.Emit(OpCodes.Castclass, targetType);
        }
    }

    /// <summary>
    /// Handles return value from a direct function call — boxes value types, pushes null for void.
    /// </summary>
    protected void BoxReturnValueIfNeeded(Type returnType)
    {
        if (returnType == typeof(void))
        {
            // A void-returning method used in a value context yields `undefined` (ECMA-262),
            // not C# null (= JS null): a TS `void` function still produces `undefined` when its
            // result is read — e.g. an off-the-end function compiled to a void slot. The helper
            // pushes the $Undefined sentinel (with a null fallback for standalone) and sets the
            // stack type to Unknown. #563
            EmitUndefinedConstant();
        }
        else if (Types.IsDouble(returnType))
        {
            SetStackType(StackType.Double);
        }
        else if (Types.IsBoolean(returnType))
        {
            SetStackType(StackType.Boolean);
        }
        else if (returnType.IsValueType)
        {
            IL.Emit(OpCodes.Box, returnType);
            SetStackUnknown();
        }
        else if (Types.IsString(returnType))
        {
            StackType = StackType.String;
        }
        else
        {
            SetStackUnknown();
        }
    }

    /// <summary>
    /// Emits a direct call to an inner function method (recursive or sibling).
    /// </summary>
    protected void EmitInnerFunctionDirectCall(string funcName, MethodBuilder innerMethod, List<Expr> arguments)
    {
        bool isCapturing = Ctx.InnerFunctionDisplayClassesByName?.ContainsKey(funcName) == true;

        if (isCapturing)
            IL.Emit(OpCodes.Ldarg_0);

        var parameters = innerMethod.GetParameters();
        for (int i = 0; i < arguments.Count; i++)
        {
            EmitExpression(arguments[i]);
            if (i < parameters.Length)
                EmitConversionForParameter(arguments[i], parameters[i].ParameterType);
            else
                EnsureBoxed();
        }

        for (int i = arguments.Count; i < parameters.Length; i++)
            EmitOmittedArgument(parameters[i].ParameterType);

        IL.Emit(isCapturing ? OpCodes.Callvirt : OpCodes.Call, innerMethod);
        SetStackUnknown();
    }

    #endregion
}
