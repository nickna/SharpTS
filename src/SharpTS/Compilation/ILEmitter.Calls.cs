using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Diagnostics.Exceptions;
using SharpTS.Parsing;
using SharpTS.Runtime.DotNet;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

/// <summary>
/// Main call dispatch and function call emission methods for the IL emitter.
/// </summary>
public partial class ILEmitter
{
    /// <summary>
    /// Lowers a statically known eval program containing expressions and simple
    /// <c>var</c> declarations into the current lexical environment. Other
    /// declarations/control flow continue through the runtime eval bridge.
    /// </summary>
    internal bool TryEmitStaticDirectEval(Expr.Call call, string source)
    {
        List<Stmt>? statements = null;
        _ctx.StaticDirectEvalStatements?.TryGetValue(call, out statements);

        // Generator/function lifting can clone the containing call node after
        // callable discovery, so the reference-keyed registry no longer finds
        // it. Declaration-only literal eval has no nested callable AST identity
        // to preserve; safely reparse that narrow shape at emission time.
        if (statements is null)
        {
            try
            {
                var reparsed = new Parser(new Lexer(source).ScanTokens()).ParseOrThrow();
                reparsed = WithStatementLowering.ApplyEvalEnvironments(reparsed, call.EvalObjectEnvironments);
                if (reparsed.All(statement =>
                        statement is Stmt.Var { IsVar: true }
                        || statement is Stmt.Directive
                        || statement is Stmt.Expression expression
                            && !EvalCallableScanner.ContainsCallable(expression.Expr)))
                    statements = reparsed;
            }
            catch
            {
                // The runtime eval bridge retains responsibility for syntax errors.
            }
        }

        if (statements is null)
            return false;

        if (_ctx.SingleSourceExecutionPolicy == SingleSourceExecutionPolicy.RejectModuleLoading
            && SingleSourceAnalyzer.ValidateModuleLoading(statements, "<eval>").Count > 0)
        {
            return false;
        }

        if (_ctx.ClosureAnalyzer?.GetEvalDeclarationConflict(call) is { } conflict)
        {
            GuestErrorEmitter.ThrowSyntaxError(IL, _ctx.Runtime!, $"Identifier '{conflict}' has already been declared");
            IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.Sentinels.UndefinedInstance);
            SetStackUnknown();
            return true;
        }

        if (!statements.All(StaticEvalLowering.CanEmitStatement))
            return false;

        _ctx.NativeClrAdmission?.RecordUnclassifiedSourceBoundary(call,
            "static eval lowering is outside the captured CLR source proof");

        if (statements.Count == 0)
        {
            IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.Sentinels.UndefinedInstance);
            SetStackUnknown();
            return true;
        }

        bool savedStrictMode = _ctx.IsStrictMode;
        bool? savedThisBindingStrictOverride = _ctx.ThisBindingIsStrictOverride;
        _ctx.ThisBindingIsStrictOverride ??= savedStrictMode;
        _ctx.IsStrictMode = savedStrictMode
            || Parsing.DirectivePrologue.HasUseStrict(statements);

        if (!_ctx.IsStrictMode && _ctx.DefaultParameterTdzNames is not null)
        {
            // Literal eval vars belong to the parameter environment. Publish
            // into its shared storage so default-created and body closures
            // observe one binding rather than an uninitialized capture field.
            foreach (var declaration in Runtime.ParameterBinder.BodyVarDeclarations(statements))
            {
                string name = declaration.Name.Lexeme;
                if (_ctx.ArrowScopeDisplayClassFields?.ContainsKey(name) == true)
                {
                    (_ctx.CapturedArrowLocals ??= []).Add(name);
                    (_ctx.InitializedParameterBindingNames ??= []).Add(name);
                }
                if (_ctx.FunctionDisplayClassFields?.ContainsKey(name) == true)
                {
                    (_ctx.CapturedFunctionLocals ??= []).Add(name);
                    (_ctx.InitializedParameterBindingNames ??= []).Add(name);
                }
            }
        }

        // Template sites belong to this execution of the eval script. Create
        // its cache before hoisting functions, which capture the array by value.
        if (_ctx.ClosureAnalyzer?.GetEvalTemplateCache(statements) is { } templateCache)
        {
            var cacheLocal = IL.DeclareLocal(typeof(object[]));
            IL.Emit(OpCodes.Ldc_I4, templateCache.Count);
            IL.Emit(OpCodes.Newarr, _ctx.Types.Object);
            IL.Emit(OpCodes.Stloc, cacheLocal);
            _ctx.Locals.RegisterLocal(templateCache.Storage, cacheLocal);
        }

        if (_ctx.IsScriptTopLevel && !_ctx.IsStrictMode)
        {
            // A new script-global var is an ordinary global object property.
            // Establish it before the body runs, without reading or resetting
            // an existing property when the declaration has no initializer.
            foreach (var (name, isFunction) in Runtime.ParameterBinder.BodyVarDeclarations(statements))
            {
                if (isFunction || _resolver.HasVariable(name.Lexeme)) continue;
                var exists = IL.DefineLabel();
                IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.GlobalObject.SingletonField);
                IL.Emit(OpCodes.Ldstr, name.Lexeme);
                IL.Emit(OpCodes.Call, _ctx.Runtime.ObjectOwnProperties.HasOwnProperty);
                IL.Emit(OpCodes.Brtrue, exists);
                IL.Emit(OpCodes.Ldstr, name.Lexeme);
                IL.Emit(OpCodes.Ldsfld, _ctx.Runtime.Sentinels.UndefinedInstance);
                IL.Emit(OpCodes.Call, _ctx.Runtime.GlobalObject.SetProperty);
                IL.MarkLabel(exists);
            }
        }

        // Function declarations are instantiated before the first eval
        // statement, regardless of textual order.
        foreach (var function in statements.OfType<Stmt.Function>())
        {
            _ctx.EmitBlockScopedInnerFunction?.Invoke(IL, _ctx, function);
            if (_ctx.IsScriptTopLevel && _resolver.TryLoadVariable(function.Name.Lexeme) != null)
            {
                var value = IL.DeclareLocal(_ctx.Types.Object);
                IL.Emit(OpCodes.Stloc, value);
                IL.Emit(OpCodes.Ldstr, function.Name.Lexeme);
                IL.Emit(OpCodes.Ldloc, value);
                IL.Emit(OpCodes.Call, _ctx.Runtime!.GlobalObject.SetProperty);
            }
        }

        var completion = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.Sentinels.UndefinedInstance);
        IL.Emit(OpCodes.Stloc, completion);
        var savedCapture = _staticEvalCompletionCapture;
        _staticEvalCompletionCapture = new(completion, statements);
        try
        {
            foreach (var statement in statements)
                EmitStatement(statement);
            IL.Emit(OpCodes.Ldloc, completion);
        }
        finally
        {
            _staticEvalCompletionCapture = savedCapture;
            _ctx.IsStrictMode = savedStrictMode;
            _ctx.ThisBindingIsStrictOverride = savedThisBindingStrictOverride;
        }
        SetStackUnknown();
        return true;
    }

    private StaticEvalCompletionCapture? _staticEvalCompletionCapture;

    /// <summary>
    /// Captures only the existing eval program's own statement identities. Blocks
    /// pass through empty completions; a for loop starts a fresh undefined value.
    /// Initializers and increments, nested callable bodies, and other control-flow
    /// shapes retain their ordinary emission and cannot update this capture.
    /// </summary>
    private sealed class StaticEvalCompletionCapture
    {
        internal LocalBuilder Completion { get; }
        internal HashSet<Stmt> Statements { get; } = new(ReferenceEqualityComparer.Instance);
        internal HashSet<Stmt.Function> HoistedFunctions { get; } = new(ReferenceEqualityComparer.Instance);

        internal StaticEvalCompletionCapture(LocalBuilder completion, List<Stmt> statements)
        {
            Completion = completion;
            foreach (var function in statements.OfType<Stmt.Function>()) HoistedFunctions.Add(function);
            foreach (var statement in statements) Include(statement);
        }

        private void Include(Stmt statement)
        {
            Statements.Add(statement);
            switch (statement)
            {
                case Stmt.Block block:
                    foreach (var child in block.Statements) Include(child);
                    break;
                case Stmt.Sequence sequence:
                    foreach (var child in sequence.Statements) Include(child);
                    break;
                case Stmt.For loop:
                    Include(loop.Body);
                    break;
                case Stmt.If conditional:
                    Include(conditional.ThenBranch);
                    if (conditional.ElseBranch is { } otherwise) Include(otherwise);
                    break;
            }
        }
    }

    private bool TryEmitStaticEvalCompletionStatement(Stmt statement)
    {
        if (_staticEvalCompletionCapture is not { } capture || !capture.Statements.Contains(statement))
            return false;
        switch (statement)
        {
            case Stmt.Expression expression:
                EmitExpression(expression.Expr);
                if (expression.HasEmptyCompletion) IL.Emit(OpCodes.Pop);
                else
                {
                    EnsureBoxed();
                    IL.Emit(OpCodes.Stloc, capture.Completion);
                }
                return true;
            case Stmt.Var { IsVar: true } declaration:
                // EvalDeclarationInstantiation reuses an existing var-env slot.
                if (_ctx.IsScriptTopLevel && !_ctx.IsStrictMode && !_resolver.HasVariable(declaration.Name.Lexeme))
                {
                    if (declaration.Initializer is { } globalInitializer)
                    {
                        EmitAssign(new Expr.Assign(declaration.Name, globalInitializer));
                        IL.Emit(OpCodes.Pop);
                    }
                }
                else if (!_ctx.IsStrictMode && !HasOwnEvalVariable(declaration.Name.Lexeme))
                {
                    InstantiateEvalVar(declaration.Name.Lexeme);
                    if (declaration.Initializer is { } evalInitializer)
                    {
                        EmitAssign(new Expr.Assign(declaration.Name, evalInitializer));
                        IL.Emit(OpCodes.Pop);
                    }
                }
                else if (_resolver.HasVariable(declaration.Name.Lexeme))
                {
                    if (declaration.Initializer is { } initializer)
                    {
                        EmitExpression(initializer);
                        EnsureBoxed();
                        _resolver.TryStoreVariable(declaration.Name.Lexeme);
                    }
                }
                else EmitVarDeclaration(declaration);
                return true;
            case Stmt.Function function when capture.HoistedFunctions.Contains(function):
                return true;
            case Stmt.Directive directive:
                IL.Emit(OpCodes.Ldstr, directive.Value);
                IL.Emit(OpCodes.Stloc, capture.Completion);
                return true;
            case Stmt.Block or Stmt.Sequence or Stmt.Class or Stmt.Var or Stmt.Const or Stmt.Function
                or Stmt.Break or Stmt.Continue:
                return false;
            default:
                // For evaluates to undefined before its first body execution,
                // including when no iteration runs. Other control statements keep
                // the existing static-lowering completion ceiling.
                IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.Sentinels.UndefinedInstance);
                IL.Emit(OpCodes.Stloc, capture.Completion);
                return false;
        }
    }

    private sealed class EvalCallableScanner : Parsing.Visitors.AstVisitorBase
    {
        public bool Found { get; private set; }

        public static bool ContainsCallable(Expr expression)
        {
            var scanner = new EvalCallableScanner();
            scanner.Visit(expression);
            return scanner.Found;
        }

        protected override void VisitArrowFunction(Expr.ArrowFunction expr)
        {
            Found = true;
            ShouldContinue = false;
        }

        protected override void VisitClassExpr(Expr.ClassExpr expr)
        {
            Found = true;
            ShouldContinue = false;
        }
    }

    internal bool TryEmitNumericRestOffsetCall(Expr.Call call, MethodInfo target, LocalBuilder[] arguments)
    {
        // A TypeScript number annotation is insufficient. Check the actual
        // argument spills and the binding backing the native counter first.
        if (_ctx.NumericRestOffsetMethods?.TryGetValue(call, out var plan) != true ||
            !ReferenceEquals(target, plan.Target) || arguments.Any(arg => arg.LocalType != _ctx.Types.Double) ||
            call.Arguments[0] is not Expr.Binary { Operator.Type: TokenType.PERCENT, Left: Expr.Variable counter } modulo ||
            !TryGetCounterModulus(modulo, out long divisor) || divisor != plan.Variants.Length ||
            _integerCounterLoop?.Initializer is not Stmt.Var declaration ||
            _ctx.TypeMap?.GetValueBinding(declaration.Name) is not { } binding ||
            _ctx.TypeMap.GetValueBinding(counter.Name) != binding)
            return false;

        // Every argument (including unused ends of the window) has already
        // been evaluated once. The remainder is an exact integer in [0, divisor).
        var done = IL.DefineLabel();
        for (int offset = 0; offset < plan.Variants.Length; offset++)
        {
            bool last = offset == plan.Variants.Length - 1;
            var next = IL.DefineLabel();
            if (!last)
            {
                IL.Emit(OpCodes.Ldloc, arguments[0]);
                IL.Emit(OpCodes.Ldc_R8, (double)offset);
                IL.Emit(OpCodes.Bne_Un, next);
            }
            foreach (var argument in arguments) IL.Emit(OpCodes.Ldloc, argument);
            EmitPreparedStaticCall(call, plan.Variants[offset]);
            if (!last) IL.Emit(OpCodes.Br, done);
            IL.MarkLabel(next);
        }
        IL.MarkLabel(done);
        return true;
    }

    protected override void EmitCall(Expr.Call c)
    {
        if (TryEmitGuestSuperCall(c)) return;
        if (TryEmitGuestThisCall(c)) return;
        if (TryEmitPromotedObjectConsumer(c)) return;
        if (TryEmitNumericRestCompanionCall(c)) return;
        // A lexical super() inside an immediately invoked arrow must still be
        // emitted in the derived CLR constructor. Moving it into the arrow's
        // helper method would make the IL invalid: only a constructor may call
        // its base constructor. This covers the spec-shaped
        // `(_ => super())()` form while preserving argument side effects.
        if (TryEmitImmediateLexicalSuperArrow(c)) return;

        // A constant, expression-only indirect eval of a global identifier can bind directly
        // to the emitted script-global field. The interpreter bridge has its own global scope
        // and cannot see fields in the compiled assembly, so `(0, eval)('arguments;')` would
        // otherwise throw even though the binding exists in this script.
        if (TryEmitStaticIndirectEvalGlobal(c)) return;

        // CommonJS require() lowering is handled by ExpressionEmitterBase.EmitCall
        // (called via base.EmitCall below), so it works in async/generator emitters too.

        // ECMA-262 Array.prototype.*.call(receiver, ...) — rewrite to
        // ArrayX(Materialize(receiver), ...). Intercepted at the syntactic level
        // because compiled mode does not emit a JS-shaped Array.prototype object;
        // real dispatch would need a full $ArrayPrototype surface. Handles the
        // dominant test262 pattern (direct syntactic usage). Aliased access
        // (`var m = Array.prototype.every; m.call(arr, cb)`) is NOT covered.
        // ECMA-262 Array.prototype.*.call(receiver, ...) — rewrite to
        // ArrayX(Materialize(receiver), ...args). Intercepted at the syntactic
        // level because compiled mode does not emit a JS-shaped Array.prototype
        // object. With Stages 0b/0c landed (function-prototype, instanceof, and
        // new-FuncDecl all working correctly), test262 harness asserts fire
        // properly so any false positives surfaced by this pattern matcher
        // reclassify as real Fails — making Test262 numbers meaningful.
        if (_ctx.RuntimeFeatures?.UsesArrayConstructorMutation != true && TryEmitArrayPrototypeCall(c)) return;

        // ECMA-262 Object.prototype.toString.call(x) — return the proper
        // "[object X]" tag for built-in types. Intercepted at the syntactic
        // level because compiled mode emits Object.prototype as null (no
        // user-callable Object.prototype.toString). Common idiom in test262:
        // `'[object Math]' === Object.prototype.toString.call(Math)`.
        if (TryEmitObjectPrototypeToStringCall(c)) return;

        // `String(x)` / `Number(x)` / `Boolean(x)` — non-`new` coercion calls.
        // Compiled mode would otherwise resolve `String` as `typeof(string)` and
        // try to "call" the Type, which devolves to Stringify → wrong format for
        // objects with a custom toString. Match the syntactic pattern early so
        // these coerce via ECMA-262 ToString/ToNumber/ToBoolean.
        if (c.Callee is Expr.Variable coerceVar && c.Arguments.Count == 1)
        {
            switch (coerceVar.Name.Lexeme)
            {
                case "String":
                    // StringFromValue, not ToJsString: §22.1.1.1 exempts the
                    // String() call form from ToString's Symbol TypeError.
                    EmitExpression(c.Arguments[0]);
                    EmitBoxIfNeeded(c.Arguments[0]);
                    IL.Emit(OpCodes.Call, _ctx.Runtime!.StringCoercion.FromValue);
                    SetStackUnknown();
                    return;
                case "Number":
                    EmitExpression(c.Arguments[0]);
                    EmitBoxIfNeeded(c.Arguments[0]);
                    IL.Emit(OpCodes.Call, _ctx.Runtime!.NumericCoercion.ConvertToNumber);
                    IL.Emit(OpCodes.Box, _ctx.Types.Double);
                    SetStackUnknown();
                    return;
                case "Boolean":
                    EmitExpression(c.Arguments[0]);
                    EmitBoxIfNeeded(c.Arguments[0]);
                    IL.Emit(OpCodes.Call, _ctx.Runtime!.Booleans.IsTruthy);
                    IL.Emit(OpCodes.Box, _ctx.Types.Boolean);
                    SetStackUnknown();
                    return;
                case "Object":
                    // ECMA-262 §20.1.1.1 Object(value): non-new path routes
                    // through ToObject. Primitives → boxed wrapper; null/
                    // undefined → empty $Object; everything else → arg unchanged.
                    EmitExpression(c.Arguments[0]);
                    EmitBoxIfNeeded(c.Arguments[0]);
                    IL.Emit(OpCodes.Call, _ctx.Runtime!.BoxedPrimitives.ToObject);
                    SetStackUnknown();
                    return;
            }
        }
        // ECMA-262 §20.1.1.1 Object(...args): only args[0] is consulted;
        // remaining args are ignored. Zero args → empty $Object (mirroring
        // new Object()). Multi-arg `Object(1, 2, 3)` must coerce just the
        // 1 via ToObject, matching the 1-arg case above. Without this multi-
        // arg fallthrough, the general call dispatch fails to resolve Object
        // and returns null (test262 S15.2.1.1_A3_T1/_T2/_T3 + S15.2.2.1_A1*).
        if (c.Callee is Expr.Variable objVar && objVar.Name.Lexeme == "Object")
        {
            if (c.Arguments.Count == 0)
            {
                IL.Emit(OpCodes.Newobj, _ctx.Types.GetDefaultConstructor(_ctx.Types.DictionaryStringObject));
                IL.Emit(OpCodes.Newobj, _ctx.Runtime!.ObjectStorage.Constructor);
                SetStackUnknown();
                return;
            }
            if (c.Arguments.Count > 1)
            {
                EmitExpression(c.Arguments[0]);
                EmitBoxIfNeeded(c.Arguments[0]);
                IL.Emit(OpCodes.Call, _ctx.Runtime!.BoxedPrimitives.ToObject);
                SetStackUnknown();
                return;
            }
        }

        // ECMA-262 non-callable singletons: JSON, Math, Reflect, Atomics
        // are objects without [[Call]] internal method. Calling them must
        // throw TypeError. Pattern-match the syntactic Variable callee so
        // we don't trip on user code that names a local/parameter the
        // same — only fires when the resolver agrees the name resolves
        // to the global (we approximate by checking the JSON/Math/etc.
        // singleton field exists in the runtime and the local table
        // doesn't claim the identifier).
        if (c.Callee is Expr.Variable nonCallableVar)
        {
            var name = nonCallableVar.Name.Lexeme;
            bool isNonCallableSingleton = name switch
            {
                "JSON" or "Math" or "Reflect" or "Atomics" => true,
                _ => false
            };
            if (isNonCallableSingleton
                && _ctx.Locals.GetLocal(name) == null
                && _ctx.Functions.TryGetValue(_ctx.ResolveFunctionName(name), out _) == false)
            {
                IL.Emit(OpCodes.Ldstr, name + " is not a function");
                GuestErrorEmitter.ThrowErrorFromStack(IL, _ctx.Runtime!, _ctx.Runtime!.Errors.TypeErrorConstructor);
                IL.Emit(OpCodes.Ldnull);  // unreachable, balance stack
                SetStackUnknown();
                return;
            }
        }

        // External .NET type static methods (e.g., Console.WriteLine() via @DotNetType)
        // This is ILEmitter-only — requires TypeMapper.ExternalTypes + complex type conversion helpers
        if (c.Callee is Expr.Get externalStaticGet &&
            externalStaticGet.Object is Expr.Variable externalClassVar &&
            _ctx.TypeMapper?.ExternalTypes.TryGetValue(externalClassVar.Name.Lexeme, out var externalType) == true)
        {
            EmitExternalStaticMethodCall(
                externalType, externalStaticGet.Name.Lexeme,
                c.Arguments, c.TypeArgs, _ctx.TypeMap?.Get(c));
            return;
        }

        // For Expr.Get callees: run base class dispatch for handler chain, module.promises,
        // class statics, super.method, Promise.then/catch/finally, etc. If none match,
        // fall through to ILEmitter's EmitMethodCall for optimized instance method dispatch.
        if (c.Callee is Expr.Get methodGet)
        {
            // Handler chain: static types, Date.now, built-in modules, process streams,
            // globalThis chaining, imported/class-expr/this statics
            if (_callHandlers.TryHandle(this, c))
                return;

            // Optional-chain method calls (a.b?.m(x)) short-circuit to undefined
            // when a link is nullish — must be explicit now that InvokeMethodValue
            // throws for non-callable callees (#260).
            if (TryEmitOptionalChainMethodCall(c))
                return;

            // module.promises + Class.staticMethod + inherited Promise statics:
            // shared with TryEmitGetCalleeViaBaseClass so the dispatch rules
            // can't drift (an earlier inline copy here omitted the
            // Promise-subclass arm and shipped a MyP.resolve(1) crash).
            // Extra-arg boxing stays on ILEmitter's EmitBoxIfNeeded via the
            // EnsureBoxedArg override.
            if (TryEmitModulePromisesMethodCall(methodGet, c.Arguments))
                return;

            if (TryEmitClassStaticDispatch(c, methodGet))
                return;

            // Instance method dispatch (Array/String/Map/Promise/etc.)
            EmitMethodCall(
                methodGet, c.Arguments, c.TypeArgs,
                _ctx.TypeMap?.Get(c));
            return;
        }

        // All non-Get call patterns — delegate to base class
        base.EmitCall(c);
    }

    private bool TryEmitImmediateLexicalSuperArrow(Expr.Call call)
    {
        if (_ctx.CurrentMethod is not ConstructorBuilder || call.Optional)
            return false;

        Expr callee = call.Callee;
        while (callee is Expr.Grouping grouping)
            callee = grouping.Expression;

        if (callee is not Expr.ArrowFunction
            {
                IsAsync: false,
                HasOwnThis: false,
                ExpressionBody: Expr.Call { Callee: Expr.Super } superCall
            })
            return false;

        // The formal values are unused by this concise body, but actual
        // arguments are still evaluated left-to-right before super().
        foreach (var argument in call.Arguments)
        {
            EmitExpression(argument);
            EmitBoxIfNeeded(argument);
            IL.Emit(OpCodes.Pop);
        }

        return _callHandlers.TryHandle(this, superCall);
    }

    /// <summary>
    /// Detects <c>Object.prototype.toString.call(receiver)</c> and emits
    /// IL that returns the proper ECMA-262 brand string ("[object Math]",
    /// "[object Array]", "[object String]", "[object Null]", "[object Undefined]",
    /// "[object Object]"). Compiled mode doesn't emit a user-callable
    /// Object.prototype.toString, so without this idiom returns `undefined`.
    /// </summary>
    private bool TryEmitObjectPrototypeToStringCall(Expr.Call c)
    {
        // Pattern: Get("call", Get("toString", Get("prototype", Variable("Object"))))
        if (c.Callee is not Expr.Get callGet || callGet.Name.Lexeme != "call")
            return false;
        if (callGet.Object is not Expr.Get toStringGet || toStringGet.Name.Lexeme != "toString")
            return false;
        if (toStringGet.Object is not Expr.Get protoGet || protoGet.Name.Lexeme != "prototype")
            return false;
        if (protoGet.Object is not Expr.Variable objVar || objVar.Name.Lexeme != "Object")
            return false;

        var runtime = _ctx.Runtime!;

        // Push receiver (or undefined if no args)
        if (c.Arguments.Count == 0)
        {
            IL.Emit(OpCodes.Ldsfld, runtime.Sentinels.UndefinedInstance);
        }
        else
        {
            // Syntactic shortcut: `Object.prototype.toString.call(arguments)`
            // — `arguments` is bound as List<object> in compiled mode, which
            // would fall through to "[object Array]" in the runtime ladder.
            // Per ECMA-262 sloppy-arguments brand, emit directly.
            if (c.Arguments[0] is Expr.Variable v && v.Name.Lexeme == "arguments")
            {
                IL.Emit(OpCodes.Ldstr, "[object Arguments]");
                return true;
            }
            EmitExpression(c.Arguments[0]);
            EmitBoxIfNeeded(c.Arguments[0]);
        }

        // Delegate to the emitted $Runtime.ObjectProtoToString helper — the
        // single tag-dispatch ladder (RuntimeEmitter.StringPrototypeStubs.cs).
        // This used to be an inlined copy of that ladder at every call site;
        // the copies drifted (the helper was missing $Arguments, this one was
        // missing the function-classification set, #314) and bloated emitted
        // code. The helper is always emitted, so the call is unconditional.
        IL.Emit(OpCodes.Call, runtime.ObjectPrototypes.ToStringMethod);
        SetStackUnknown();
        return true;
    }

    /// <summary>
    /// Detects <c>Array.prototype.METHOD.call(receiver, ...args)</c> and emits:
    /// <c>ArrayMETHOD($Runtime.LikeMaterialize(receiver), ...args)</c>.
    /// Only non-mutating methods are supported — mutating methods (push/pop/shift/
    /// unshift/splice/sort/reverse/copyWithin/fill) need to write indexed
    /// properties back onto the original receiver, which is out of scope here
    /// (matches the interpreter-side boundary in commit 04c4b2b).
    /// </summary>
    private bool TryEmitArrayPrototypeCall(Expr.Call c)
    {
        // Pattern A: Get("call", Get(METHOD, Get("prototype", Variable("Array"))))
        // Pattern B: Get("call", Get(METHOD, ArrayLiteral([])))
        //   The B form covers test262's idiom `[].find.call(receiver, …)` —
        //   semantically identical to A because Array.prototype is the receiver
        //   either way. The literal must be empty (otherwise its elements
        //   would matter to the inherited method's behavior).
        if (c.Callee is not Expr.Get callGet || callGet.Name.Lexeme != "call")
            return false;
        if (callGet.Object is not Expr.Get methodGet)
            return false;

        bool matchedPrototypeForm =
            methodGet.Object is Expr.Get protoGet
            && protoGet.Name.Lexeme == "prototype"
            && protoGet.Object is Expr.Variable arrayVar
            && arrayVar.Name.Lexeme == "Array";

        bool matchedEmptyArrayLiteral =
            methodGet.Object is Expr.ArrayLiteral arrLit
            && arrLit.Elements.Count == 0;

        if (!matchedPrototypeForm && !matchedEmptyArrayLiteral)
            return false;

        var methodName = methodGet.Name.Lexeme;
        var runtime = _ctx.Runtime!;
        // Map method name → runtime MethodBuilder + calling convention.
        // singleArg = one JS arg passed as `object`; argsArray = all JS args
        // packaged into an `object[]`. boxes describes the return-type boxing.
        // Reverse predicates use the prototype function adapter to search the
        // original receiver with safe-integer indices.
        (MethodInfo Method, string Kind, Type Box)? sig = methodName switch
        {
            "every"         => (runtime.ArrayOperations.Every,      "single",    _ctx.Types.Boolean),
            "some"          => (runtime.ArrayOperations.Some,       "single",    _ctx.Types.Boolean),
            "filter"        => (runtime.ArrayOperations.Filter,     "single",    _ctx.Types.Object),
            "map"           => (runtime.ArrayOperations.Map,        "single",    _ctx.Types.Object),
            "forEach"       => (runtime.ArrayOperations.ForEach,    "single",    _ctx.Types.Object),
            "find"          => (runtime.ArrayOperations.Find,       "single",    _ctx.Types.Object),
            "findIndex"     => (runtime.ArrayOperations.FindIndex,  "single",    _ctx.Types.Double),
            "includes"      => (runtime.ArrayOperations.Includes,   "search",    _ctx.Types.Boolean),
            "join"          => (runtime.ArrayOperations.Join,       "single",    _ctx.Types.Object),
            "concat"        => (runtime.ArrayOperations.Concat,     "argsArray", _ctx.Types.Object),
            "flat"          => (runtime.ArrayOperations.Flat,       "single",    _ctx.Types.Object),
            "flatMap"       => (runtime.ArrayOperations.FlatMap,    "single",    _ctx.Types.Object),
            "at"            => (runtime.ArrayOperations.At,         "single",    _ctx.Types.Object),
            "reduce"        => (runtime.ArrayOperations.Reduce,     "argsArray", _ctx.Types.Object),
            "reduceRight"   => (runtime.ArrayOperations.ReduceRight,"argsArray", _ctx.Types.Object),
            "slice"         => (runtime.ArrayOperations.Slice,      "argsArray", _ctx.Types.Object),
            "indexOf"       => (runtime.ArrayOperations.IndexOf,    "search",    _ctx.Types.Double),
            "lastIndexOf"   => (runtime.ArrayOperations.LastIndexOf,"search",    _ctx.Types.Double),
            "entries"       => (runtime.ArrayOperations.Entries,    "noArg",     _ctx.Types.Object),
            "keys"          => (runtime.ArrayOperations.Keys,       "noArg",     _ctx.Types.Object),
            "values"        => (runtime.ArrayOperations.Values,     "noArg",     _ctx.Types.Object),
            "toReversed"    => (runtime.ArrayOperations.ToReversed, "noArg",     _ctx.Types.Object),
            "sort"          => (runtime.ArrayOperations.SortProto,  "single",    _ctx.Types.Object),
            "toSorted"      => (runtime.ArrayOperations.ToSorted,   "single",    _ctx.Types.Object),
            "toSpliced"     => (runtime.ArrayOperations.ToSplicedProto,"argsArray",_ctx.Types.Object),
            "with"          => (runtime.ArrayOperations.With,       "argsArray", _ctx.Types.Object),
            // These prototype-specific helpers implement the generic
            // array-like algorithms directly against the original receiver
            // (Get/Set/Delete + LengthOfArrayLike). They must not go through
            // ArrayLikeMaterialize, which would mutate only a detached list.
            "push"           => (runtime.ArrayOperations.PushProto,  "argsArray", _ctx.Types.Double),
            "pop"            => (runtime.ArrayOperations.PopProto,   "noArg",     _ctx.Types.Object),
            "shift"          => (runtime.ArrayOperations.ShiftProto, "noArg",     _ctx.Types.Object),
            "unshift"        => (runtime.ArrayOperations.UnshiftProto,"argsArray",_ctx.Types.Double),
            "reverse"        => (runtime.ArrayOperations.ReverseProto,"noArg",    _ctx.Types.Object),
            "fill"           => (runtime.ArrayOperations.FillProto,  "argsArray", _ctx.Types.Object),
            "copyWithin"     => (runtime.ArrayOperations.CopyWithinProto,"argsArray",_ctx.Types.Object),
            _ => null,
        };
        if (sig is null)
            return false;
        var (runtimeMethod, kind, boxType) = sig.Value;

        // args[0] is the thisArg (receiver); the rest are the method's own args.
        if (c.Arguments.Count == 0)
        {
            // Array.prototype.X.call() — spec: this is undefined, throw TypeError.
            IL.Emit(OpCodes.Ldnull);
            IL.Emit(OpCodes.Call, runtime.ReceiverGuard.RequireObjectCoercibleThis);
            IL.Emit(OpCodes.Pop);
            // Unreachable after throw, but keep stack balanced for any dead-code
            // path verification. Load default return and box.
            IL.Emit(OpCodes.Ldnull);
            return true;
        }

        // Save the original receiver into a local, then stash it on the
        // `_currentArrayLikeReceiver` thread-static so `EmitCallbackArgsAndInvoke`
        // reads it as the callback's 3rd arg (O per ECMA-262). Restore after
        // the helper returns so nested calls don't leak.
        var receiverLocal = IL.DeclareLocal(_ctx.Types.Object);
        EmitExpression(c.Arguments[0]);
        EmitBoxIfNeeded(c.Arguments[0]);
        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Stloc, receiverLocal);

        // Every Array.prototype algorithm begins with ToObject(this). Its
        // RequireObjectCoercible step rejects only null/undefined; unlike
        // String.prototype, Symbol receivers are valid and get boxed.
        var receiverCoercible = IL.DefineLabel();
        var receiverNotNull = IL.DefineLabel();
        IL.Emit(OpCodes.Ldloc, receiverLocal);
        IL.Emit(OpCodes.Brtrue, receiverNotNull);
        IL.Emit(OpCodes.Pop); // duplicated receiver retained for the helper call
        GuestErrorEmitter.ThrowTypeError(IL, runtime,
            "Cannot convert undefined or null to object");
        IL.MarkLabel(receiverNotNull);
        IL.Emit(OpCodes.Ldloc, receiverLocal);
        IL.Emit(OpCodes.Isinst, runtime.Sentinels.UndefinedType);
        IL.Emit(OpCodes.Brfalse, receiverCoercible);
        IL.Emit(OpCodes.Pop);
        GuestErrorEmitter.ThrowTypeError(IL, runtime,
            "Cannot convert undefined or null to object");
        IL.MarkLabel(receiverCoercible);

        // toSorted must read the generic receiver's indexed properties exactly
        // once before comparison, and abrupt completion must not leak the
        // observable-receiver thread-static into a later array call. Keep that
        // state management inside one emitted runtime helper.
        if (methodName == "toSorted")
        {
            if (c.Arguments.Count >= 2)
            {
                EmitExpression(c.Arguments[1]);
                EmitBoxIfNeeded(c.Arguments[1]);
            }
            else
            {
                IL.Emit(OpCodes.Ldsfld, runtime.Sentinels.UndefinedInstance);
            }
            IL.Emit(OpCodes.Call, runtime.ArrayOperations.ToSortedGeneric);
            SetStackUnknown();
            return true;
        }

        // sort mutates and returns the original ToObject receiver; its runtime
        // boundary owns observable-receiver scoping and materialization.
        if (methodName == "sort")
        {
            if (c.Arguments.Count >= 2)
            {
                EmitExpression(c.Arguments[1]);
                EmitBoxIfNeeded(c.Arguments[1]);
            }
            else
            {
                IL.Emit(OpCodes.Ldsfld, runtime.Sentinels.UndefinedInstance);
            }
            IL.Emit(OpCodes.Call, runtime.ArrayOperations.SortProto);
            SetStackUnknown();
            return true;
        }

        // The length-changing mutators always perform Set(O, "length", ...,
        // true). String exotic objects expose a non-writable length, including
        // the empty string, so the operation must throw instead of silently
        // falling through the runtime's CLR-string property setter.
        if (methodName is "push" or "pop" or "shift" or "unshift")
        {
            var receiverIsNotString = IL.DefineLabel();
            IL.Emit(OpCodes.Ldloc, receiverLocal);
            IL.Emit(OpCodes.Isinst, _ctx.Types.String);
            IL.Emit(OpCodes.Brfalse, receiverIsNotString);
            IL.Emit(OpCodes.Pop); // duplicated receiver consumed by direct helper otherwise
            GuestErrorEmitter.ThrowTypeError(IL, runtime, "Cannot assign to read only property 'length' of string");
            IL.MarkLabel(receiverIsNotString);
        }

        // ECMA-262: methods that allocate a new array via ArraySpeciesCreate(O, len)
        // must throw RangeError if len > 2^32 - 1 (ArrayCreate length check).
        // Done BEFORE stashing thread-statics so a throw doesn't leak state.
        // NaN comparisons via Ble_Un fall through (no throw) for non-coercible
        // lengths — those get clamped to 0 / 1M by the materializer below.
        // flatMap creates its result with length 0, so its source length does
        // not participate in ArrayCreate and must not be read a second time.
        bool createsNewArrayPre = methodGet.Name.Lexeme is "map" or "filter"
            or "splice" or "with" or "flat"
            or "toReversed" or "toSorted";
        bool usesArguments = _ctx.RuntimeFeatures?.UsesArguments != false;
        bool copiesArgumentsDirectly = usesArguments && methodName is "with" or "toReversed" or "flat";
        bool readsArgumentsLengthInHelper = copiesArgumentsDirectly
            || (usesArguments && methodName is "map" or "filter");
        LocalBuilder? argumentsReceiver = null;
        if (readsArgumentsLengthInHelper)
        {
            argumentsReceiver = IL.DeclareLocal(runtime.Arguments.Type);
            IL.Emit(OpCodes.Ldloc, receiverLocal);
            IL.Emit(OpCodes.Isinst, runtime.Arguments.Type);
            IL.Emit(OpCodes.Stloc, argumentsReceiver);
        }
        if (createsNewArrayPre)
        {
            var lengthOkLabel = IL.DefineLabel();
            if (argumentsReceiver is not null)
            {
                IL.Emit(OpCodes.Ldloc, argumentsReceiver);
                IL.Emit(OpCodes.Brtrue, lengthOkLabel);
            }
            IL.Emit(OpCodes.Ldloc, receiverLocal);
            IL.Emit(OpCodes.Ldstr, "length");
            IL.Emit(OpCodes.Call, runtime.ObjectRead.Property);
            IL.Emit(OpCodes.Call, runtime.NumericCoercion.ToNumber);
            IL.Emit(OpCodes.Ldc_R8, 4294967295.0); // 2^32 - 1
            IL.Emit(OpCodes.Ble_Un, lengthOkLabel);
            // Pop the duplicated receiver since we're going to throw and skip
            // the materialize call that would have consumed it.
            IL.Emit(OpCodes.Pop);
            GuestErrorEmitter.ThrowRangeError(IL, runtime, "Invalid array length");
            IL.MarkLabel(lengthOkLabel);
        }

        var methodArgs = c.Arguments.Skip(1).ToList();

        // ECMA-262 lazy-iteration order: callback validation happens AFTER
        // ToLength(O.length) but BEFORE element reads. For the static-
        // missing-callback case (kind=="single" with no methodArgs), read
        // length to trigger any accessor side effects, then throw TypeError
        // without materializing element accessors. Test262 tests like
        // `Array.prototype.every.call(obj)` (no cb) check this ordering via
        // assert(lengthAccessed) + assert(loopAccessed === false).
        // Only applies to methods whose first arg is a REQUIRED callback —
        // includes/join/concat/flat/at take other arg shapes and don't throw
        // when called with no args.
        bool needsCallableFirstArg = methodName is "every" or "some" or "filter"
            or "map" or "forEach" or "find" or "findIndex" or "flatMap" or "reduce" or "reduceRight";

        // Helper: emit IL that fires length-side-effects without iterating
        // elements. ECMA-262 LengthOfArrayLike calls Get(O, "length") then
        // ToLength → ToInteger → ToNumber → ToPrimitive(value, "number").
        // For test fixtures that set length to a getter returning an object
        // with a custom toString, both the length getter AND the toString
        // must fire before the IsCallable(callbackfn) check throws. We
        // call GetProperty + ToNumber so the number-hint valueOf/toString
        // order and abrupt completions match LengthOfArrayLike.
        void EmitLengthSideEffect()
        {
            IL.Emit(OpCodes.Ldloc, receiverLocal);
            IL.Emit(OpCodes.Ldstr, "length");
            IL.Emit(OpCodes.Call, runtime.ObjectRead.Property);
            IL.Emit(OpCodes.Call, runtime.NumericCoercion.ToNumber);
            IL.Emit(OpCodes.Pop);
        }

        if (methodArgs.Count == 0 && needsCallableFirstArg)
        {
            // Pop the duplicated receiver from the stack — we won't be
            // calling materialize.
            IL.Emit(OpCodes.Pop);
            EmitLengthSideEffect();
            // Throw: TypeError("undefined is not a function")
            GuestErrorEmitter.ThrowTypeError(IL, runtime, "undefined is not a function");
            // Unreachable, but keep stack balanced for any dead-code analysis.
            return true;
        }

        // Runtime null/undefined callback check (when user passes the literal
        // undefined or a null-valued variable). Without this, the materializer
        // fires accessor getters on element indices BEFORE the runtime helper
        // validates callbackfn — but ECMA-262 requires "ToLength(O.length) →
        // throw on bad callback → iterate" order. Test262 tests like
        // `Array.prototype.reduceRight.call(obj, undefined)` set
        // Object.defineProperty(obj, "0", {get: side-effect}) and assert the
        // side effect did NOT fire. Read length + ToJsString first (spec
        // wants this access AND any toString side effects on the returned
        // value), then throw without invoking element getters.
        LocalBuilder? mapCallback = null;
        if (needsCallableFirstArg && methodArgs.Count >= 1)
        {
            var cbLocal = IL.DeclareLocal(_ctx.Types.Object);
            if (methodName == "map" && argumentsReceiver is not null)
                mapCallback = cbLocal;
            EmitExpression(methodArgs[0]);
            EmitBoxIfNeeded(methodArgs[0]);
            IL.Emit(OpCodes.Stloc, cbLocal);

            var throwPath = IL.DefineLabel();
            var cbValid = IL.DefineLabel();
            if (mapCallback is not null)
            {
                // Arguments map validates after evaluating thisArg and
                // reading length, including for nullish callbacks.
                IL.Emit(OpCodes.Ldloc, argumentsReceiver!);
                IL.Emit(OpCodes.Brtrue, cbValid);
            }
            // null → throw
            IL.Emit(OpCodes.Ldloc, cbLocal);
            IL.Emit(OpCodes.Brfalse, throwPath);
            // $Undefined → throw
            IL.Emit(OpCodes.Ldloc, cbLocal);
            IL.Emit(OpCodes.Isinst, runtime.Sentinels.UndefinedType);
            IL.Emit(OpCodes.Brtrue, throwPath);
            IL.Emit(OpCodes.Br, cbValid);

            IL.MarkLabel(throwPath);
            IL.Emit(OpCodes.Pop); // Pop the duplicated receiver.
            EmitLengthSideEffect();
            GuestErrorEmitter.ThrowTypeError(IL, runtime, "undefined is not a function");

            IL.MarkLabel(cbValid);
            // Arguments map reuses this value for validation and invocation.
        }

        // list = ArrayLikeMaterializeForIteration(receiver) for iterator helpers
        // whose IL has been updated to use LoadArrayLikeElement (issue #90).
        // For others (concat / slice / indexOf / includes / etc.), keep the
        // eager ArrayLikeMaterialize — those helpers read list[i] directly and
        // would see null placeholders under lazy mode. The Dup'd receiver is
        // on the stack.
        bool useLazyMaterializer = methodName is "every" or "some" or "filter"
            or "map" or "forEach" or "find" or "findIndex" or "flatMap" or "reduce" or "reduceRight"
            or "at" or "includes" or "indexOf" or "lastIndexOf"
            or "toReversed" or "toSpliced" or "with";
        // concat itself performs IsConcatSpreadable before consulting length;
        // pre-materializing here would erase the receiver's identity and read
        // length even when @@isConcatSpreadable is false.
        bool usesOriginalReceiver = methodName is "push" or "pop" or "shift"
            or "unshift" or "reverse" or "fill" or "copyWithin"
            or "indexOf" or "lastIndexOf" or "slice" or "toSpliced";
        if (methodName != "concat" && !usesOriginalReceiver)
        {
            var materialized = IL.DefineLabel();
            if (usesArguments && methodName is "entries" or "keys" or "values")
            {
                // The iterator can retain the actual arguments object. Its
                // length and indexed values are observed on next(), not here.
                var materializeOtherReceiver = IL.DefineLabel();
                IL.Emit(OpCodes.Ldloc, receiverLocal);
                IL.Emit(OpCodes.Isinst, runtime.Arguments.Type);
                IL.Emit(OpCodes.Brfalse, materializeOtherReceiver);
                IL.Emit(OpCodes.Castclass, _ctx.Types.ListOfObject);
                IL.Emit(OpCodes.Br, materialized);
                IL.MarkLabel(materializeOtherReceiver);
            }
            else if (copiesArgumentsDirectly || mapCallback is not null)
            {
                var copyReceiver = IL.DefineLabel();
                IL.Emit(OpCodes.Ldloc, argumentsReceiver!);
                IL.Emit(OpCodes.Brfalse, copyReceiver);
                IL.Emit(OpCodes.Castclass, _ctx.Types.ListOfObject);
                IL.Emit(OpCodes.Br, materialized);
                IL.MarkLabel(copyReceiver);
            }
            if (useLazyMaterializer)
            {
                bool usesVirtualArgumentsLength = methodName is "some" or "every" or "find" or "findIndex"
                    or "filter";
                IL.Emit(usesVirtualArgumentsLength ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                IL.Emit(OpCodes.Ldnull);
                IL.Emit(OpCodes.Call, runtime.ArrayOperations.MaterializeForIteration);
            }
            else
            {
                IL.Emit(OpCodes.Call, runtime.ArrayOperations.Materialize);
            }
            IL.MarkLabel(materialized);
        }

        // Evaluate thisArg before entering the runtime receiver scope.
        bool hasThisArgSlot = methodName is "every" or "some" or "filter" or "map"
            or "forEach" or "find" or "findIndex" or "flatMap";
        LocalBuilder? callbackThisArg = null;
        if (hasThisArgSlot)
        {
            callbackThisArg = IL.DeclareLocal(_ctx.Types.Object);
            if (methodArgs.Count >= 2)
            {
                EmitExpression(methodArgs[1]);
                EmitBoxIfNeeded(methodArgs[1]);
            }
            else
            {
                IL.Emit(OpCodes.Ldsfld, runtime.Sentinels.UndefinedInstance);
            }
            IL.Emit(OpCodes.Stloc, callbackThisArg);
            if (mapCallback is not null)
            {
                var mapMaterialized = IL.DefineLabel();
                var validationCallbackReady = IL.DefineLabel();
                IL.Emit(OpCodes.Ldloc, argumentsReceiver!);
                IL.Emit(OpCodes.Brfalse, mapMaterialized);

                // Both method argument expressions have now been evaluated.
                // Materialize the raw receiver and validate without changing
                // the enclosing callback's thread-static scopes on failure.
                IL.Emit(OpCodes.Ldc_I4_0);
                IL.Emit(OpCodes.Ldloc, mapCallback);
                IL.Emit(OpCodes.Dup);
                IL.Emit(OpCodes.Brtrue, validationCallbackReady);
                IL.Emit(OpCodes.Pop);
                IL.Emit(OpCodes.Ldsfld, runtime.Sentinels.UndefinedInstance);
                IL.MarkLabel(validationCallbackReady);
                IL.Emit(OpCodes.Call, runtime.ArrayOperations.MaterializeForIteration);
                IL.MarkLabel(mapMaterialized);
            }
        }

        switch (kind)
        {
            case "single":
                if (mapCallback is not null)
                {
                    var evaluateCallback = IL.DefineLabel();
                    var callbackReady = IL.DefineLabel();
                    IL.Emit(OpCodes.Ldloc, argumentsReceiver!);
                    IL.Emit(OpCodes.Brfalse, evaluateCallback);
                    IL.Emit(OpCodes.Ldloc, mapCallback);
                    IL.Emit(OpCodes.Br, callbackReady);
                    IL.MarkLabel(evaluateCallback);
                    EmitExpression(methodArgs[0]);
                    EmitBoxIfNeeded(methodArgs[0]);
                    IL.MarkLabel(callbackReady);
                }
                else if (methodArgs.Count > 0)
                {
                    EmitExpression(methodArgs[0]);
                    EmitBoxIfNeeded(methodArgs[0]);
                }
                else
                {
                    if (methodName is "indexOf" or "lastIndexOf")
                        IL.Emit(OpCodes.Ldsfld, runtime.ArrayStorage.HoleInstance);
                    else if (methodName is "join" or "flat")
                        IL.Emit(OpCodes.Ldsfld, runtime.Sentinels.UndefinedInstance);
                    else
                        IL.Emit(OpCodes.Ldnull);
                }
                break;
            case "search":
                // searchElement + optional fromIndex
                if (methodArgs.Count > 0)
                {
                    EmitExpression(methodArgs[0]);
                    EmitBoxIfNeeded(methodArgs[0]);
                }
                else
                {
                    if (methodName is "includes" or "indexOf" or "lastIndexOf")
                        IL.Emit(OpCodes.Ldsfld, runtime.Sentinels.UndefinedInstance);
                    else
                        IL.Emit(OpCodes.Ldnull);
                }
                if (methodArgs.Count > 1)
                {
                    EmitExpression(methodArgs[1]);
                    EmitBoxIfNeeded(methodArgs[1]);
                }
                else
                {
                    if (methodName is "indexOf" or "lastIndexOf")
                        IL.Emit(OpCodes.Ldsfld, runtime.ArrayStorage.HoleInstance);
                    else
                        IL.Emit(OpCodes.Ldnull);
                }
                break;
            case "argsArray":
                // Push the method args as an object[], flattening any `...spread` arg in
                // place (#952) — identical to the old inline loop when no spread is present,
                // so concat/reduce/slice/toSpliced/with via Array.prototype.X.call all expand
                // spreads the way the generic call path does.
                EmitArgsArrayWithSpread(methodArgs);
                break;
            case "noArg":
                // Helper takes only the materialized list — no extra args
                // (entries/keys/values).
                break;
        }

        if (runtimeMethod is MethodBuilder helper
            && runtime.ArrayOperations.GetPrototypeReceiverScope(helper) is { } scoped)
        {
            if (callbackThisArg is not null)
                IL.Emit(OpCodes.Ldloc, callbackThisArg);
            IL.Emit(OpCodes.Ldloc, receiverLocal);
            IL.Emit(OpCodes.Call, scoped);
        }
        else
        {
            IL.Emit(OpCodes.Call, runtimeMethod);
        }

        // Box numeric returns to match expression-as-value conventions.
        // Void returns (forEach) need a Ldnull pushed so the caller has a
        // value on the stack — otherwise the JIT throws InvalidProgramException.
        // Inspect the actual ReturnType of the helper rather than the boxType
        // sigil so already-boxed `object`-returning helpers (every/some/etc.)
        // don't get a stray extra Box opcode that corrupts strict-equality
        // checks (`Array.prototype.every.call(...) === true` returned false
        // because the double-box yielded a different object identity).
        var rt = runtimeMethod.ReturnType;
        if (rt == typeof(void))
            // Spec: void-returning prototype methods (forEach) return undefined.
            // Push $Undefined.Instance, not C# null — test262 call-with-boolean
            // tests `Array.prototype.forEach.call(true, () => {}) === undefined`.
            IL.Emit(OpCodes.Ldsfld, runtime.Sentinels.UndefinedInstance);
        else if (rt == _ctx.Types.Double)
            IL.Emit(OpCodes.Box, _ctx.Types.Double);
        else if (rt == _ctx.Types.Boolean)
            IL.Emit(OpCodes.Box, _ctx.Types.Boolean);
        // else (already _types.Object / List<object> / etc.) → no boxing.

        SetStackUnknown();
        return true;
    }
}
