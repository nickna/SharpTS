using SharpTS.Compilation;
using SharpTS.Parsing;
using SharpTS.Runtime;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.DotNet;
using SharpTS.Runtime.Types;
using SharpTS.TypeSystem;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SharpTS.Execution;

// Note: This file uses InterpreterException for runtime errors

public partial class Interpreter
{
    /// <summary>
    /// Calls a built-in method with pooled argument list to reduce allocations.
    /// Uses V2 (RuntimeValue) fast path when the method supports it, avoiding
    /// the legacy wrapper overhead.
    /// </summary>
    private async ValueTask<object?> CallBuiltInWithPooledArgs(
        IEvaluationContext ctx,
        ISharpTSCallable method,
        IReadOnlyList<Expr> arguments)
    {
        // Spread args have a runtime-unknown count; expand them into a flat list
        // before dispatch so they don't leak through as a single Object-kind arg
        // (matches the sync CallBuiltInSync path, #951). A span can't cross an
        // await, so all arguments are evaluated into the list first.
        if (HasSpreadArgs(arguments))
        {
            if (method is BuiltInMethod bmSpread && bmSpread.HasV2Implementation)
            {
                var expanded = new List<RuntimeValue>(arguments.Count);
                foreach (var arg in arguments)
                {
                    if (arg is Expr.Spread spread)
                    {
                        var spreadValue = (await ctx.EvaluateExprAsync(spread.Expression)).ToObject();
                        foreach (var el in GetIterableElements(spreadValue))
                            expanded.Add(RuntimeValue.FromBoxed(el));
                    }
                    else
                    {
                        expanded.Add(await ctx.EvaluateExprAsync(arg));
                    }
                }
                return bmSpread.CallV2(this, CollectionsMarshal.AsSpan(expanded)).ToObject();
            }

            var spreadList = ArgumentListPool.Rent();
            try
            {
                foreach (var arg in arguments)
                {
                    if (arg is Expr.Spread spread)
                    {
                        var spreadValue = (await ctx.EvaluateExprAsync(spread.Expression)).ToObject();
                        spreadList.AddRange(GetIterableElements(spreadValue));
                    }
                    else
                    {
                        spreadList.Add((await ctx.EvaluateExprAsync(arg)).ToObject());
                    }
                }
                return method.Call(this, spreadList);
            }
            finally
            {
                ArgumentListPool.Return(spreadList);
            }
        }

        // V2 fast path: use RuntimeValue span instead of List<object?>
        if (method is BuiltInMethod bm && bm.HasV2Implementation)
        {
            var argCount = arguments.Count;
            var rented = ArrayPool<RuntimeValue>.Shared.Rent(Math.Max(argCount, 1));
            try
            {
                for (int i = 0; i < argCount; i++)
                {
                    rented[i] = await ctx.EvaluateExprAsync(arguments[i]);
                }
                return bm.CallV2(this, rented.AsSpan(0, argCount)).ToObject();
            }
            finally
            {
                ArrayPool<RuntimeValue>.Shared.Return(rented);
            }
        }

        // Legacy path
        var pooledList = ArgumentListPool.Rent();
        try
        {
            foreach (var arg in arguments)
            {
                pooledList.Add((await ctx.EvaluateExprAsync(arg)).ToObject());
            }
            return method.Call(this, pooledList);
        }
        finally
        {
            ArgumentListPool.Return(pooledList);
        }
    }

    private static Expr UnwrapMemberReference(Expr expression)
    {
        while (true)
        {
            expression = expression switch
            {
                Expr.Grouping grouping => grouping.Expression,
                Expr.Instantiation instantiation => instantiation.Expression,
                Expr.TypeAssertion assertion => assertion.Expression,
                Expr.Satisfies satisfies => satisfies.Expression,
                Expr.NonNullAssertion assertion => assertion.Expression,
                _ => expression,
            };
            if (expression is not (Expr.Grouping or Expr.Instantiation or Expr.TypeAssertion or Expr.Satisfies or Expr.NonNullAssertion))
                return expression;
        }
    }

    private object? BindNamedCallReceiver(Expr.Get member, object? receiver)
    {
        if (receiver is string primitive
            && GetStringPrototype().GetUnmodifiedMethod(member.Name.Lexeme) is { } intrinsic)
            return intrinsic.Bind(primitive);
        return BindLiveNamedCallReceiver(member, receiver);
    }

    private static bool CanCallArrayIntrinsic(string name, IReadOnlyList<Expr> args) => name switch
    {
        "shift" or "pop" => args.Count == 0,
        "join" or "sort" => args is [] or [not Expr.Spread],
        "push" or "unshift" or "slice" or "includes" or "indexOf" or "lastIndexOf" =>
            args is [] or [not Expr.Spread] or [not Expr.Spread, not Expr.Spread],
        _ => false
    };

    private object? BindLiveNamedCallReceiver(Expr.Get member, object? receiver)
    {
        if (_currentModule is { DotNetExtensionTypes.Count: > 0 }
            && TryBindDotNetExtension(receiver, member.Name.Lexeme, out var extension))
            return BindMemberCallReceiver(extension, receiver);
        if (receiver is SharpTSObjectNamespace objectNamespace
            && objectNamespace.GetUnmodifiedMethod(member.Name.Lexeme) is { } method)
            return method;
        var callee = EvaluateGetOnObject(member, receiver).ToObject();
        // The live lookup resolved the string prototype adapter. For a
        // primitive receiver it calls the inner method without any coercion.
        // Keep the invocation on that method's RuntimeValue argument path.
        if (receiver is string text && callee is StringPrototypeMethodWrapper stringMethod)
            return stringMethod.BindPrimitive(text);
        return BindMemberCallReceiver(callee, receiver);
    }

    // Transparent syntax preserves a property Reference's receiver. Value
    // expressions (including comma, conditional and logical operators) do not.
    // Optional-chain propagation remains a decision of the original call AST.
    private async ValueTask<object?> EvaluateMemberCallReference(IEvaluationContext ctx, Expr expression)
    {
        Expr reference = UnwrapMemberReference(expression);
        object? callee;
        if (reference is Expr.Get memberGet)
        {
            object? receiver = (await ctx.EvaluateExprAsync(memberGet.Object)).ToObject();
            return BindNamedCallReceiver(memberGet, receiver);
        }
        if (reference is Expr.GetIndex memberIndex)
        {
            if (memberIndex.Object is Expr.Super { Method: null } super)
            {
                var environment = ctx.Environment;
                environment.TryGetThis(out var thisValue);
                object? superReceiver = thisValue.ToObject();
                object? superKey = (await ctx.EvaluateExprAsync(memberIndex.Index)).ToObject();
                callee = EvaluateComputedSuperProperty(super, environment, superKey, superReceiver).ToObject();
                return BindSuperCallReceiver(callee, superReceiver);
            }
            object? receiver = (await ctx.EvaluateExprAsync(memberIndex.Object)).ToObject();
            if (memberIndex.Optional && receiver is (null or SharpTSUndefined))
                return SharpTSUndefined.Instance;
            object? key = (await ctx.EvaluateExprAsync(memberIndex.Index)).ToObject();
            callee = PerformIndexGet(memberIndex.Object, receiver, key).ToObject();
            return BindMemberCallReceiver(callee, receiver);
        }
        if (reference is Expr.Super { Method: not null })
        {
            ctx.Environment.TryGetThis(out var thisValue);
            object? receiver = thisValue.ToObject();
            // EvaluateSuper performs the live lexical-home Get. A descriptor's
            // returned function is raw, so this call Reference supplies this.
            callee = (await ctx.EvaluateExprAsync(expression)).ToObject();
            return BindSuperCallReceiver(callee, receiver);
        }
        return (await ctx.EvaluateExprAsync(expression)).ToObject();
    }

    private static object? BindSuperCallReceiver(object? callee, object? receiver) => callee switch
    {
        SharpTSAsyncArrowFunction { HasOwnThis: true } function => function.Bind(receiver!),
        SharpTSProxy proxy => new SuperProxyCall(proxy, receiver),
        _ => BindMemberCallReceiver(callee, receiver)
    };

    private sealed class SuperProxyCall(SharpTSProxy proxy, object? receiver) : ISharpTSNonConstructorCallable
    {
        public int Arity() => proxy.Arity();
        public object? Call(Interpreter interpreter, List<object?> arguments)
        {
            if (!proxy.IsCallable)
                throw new ThrowException(new SharpTSTypeError("object is not a function"));
            return proxy.TrapApply(receiver, arguments, interpreter);
        }
    }

    /// <summary>
    /// Core implementation for evaluating function/method calls, shared between sync and async paths.
    /// Handles all special cases: console.log, built-in methods, Symbol, BigInt, Date, Error, timers, etc.
    /// </summary>
    /// <param name="ctx">The evaluation context for evaluating arguments.</param>
    /// <param name="call">The call expression AST node.</param>
    /// <returns>A ValueTask containing the return value of the called function.</returns>
    private async ValueTask<object?> EvaluateCallCore(IEvaluationContext ctx, Expr.Call call)
    {
        using var errorOrigin = EnterVmErrorOrigin(call);
        // Handle console.* methods
        if (call.Callee is Expr.Variable v && v.Name.Lexeme.StartsWith(BuiltInNames.ConsolePrefix, StringComparison.Ordinal))
        {
            var methodName = v.Name.Lexeme[(BuiltInNames.Console.Length + 1)..];
            var method = BuiltInRegistry.Instance.GetStaticMethod(BuiltInNames.Console, methodName);
            if (method != null)
            {
                return await CallBuiltInWithPooledArgs(ctx, method, call.Arguments);
            }
        }

        // Handle globalThis.console.* calls
        if (call.Callee is Expr.Get chainedGet &&
            chainedGet.Object is Expr.Get innerGet &&
            innerGet.Object is Expr.Variable globalThisVar &&
            globalThisVar.Name.Lexeme == BuiltInNames.GlobalThis &&
            innerGet.Name.Lexeme == BuiltInNames.Console)
        {
            var method = BuiltInRegistry.Instance.GetStaticMethod(BuiltInNames.Console, chainedGet.Name.Lexeme);
            if (method != null)
            {
                return await CallBuiltInWithPooledArgs(ctx, method, call.Arguments);
            }
        }

        // Handle globalThis.<namespace>.<method>() calls (e.g., globalThis.Math.floor())
        if (call.Callee is Expr.Get gtChainedGet &&
            gtChainedGet.Object is Expr.Get gtInnerGet &&
            gtInnerGet.Object is Expr.Variable gtVar &&
            gtVar.Name.Lexeme == BuiltInNames.GlobalThis &&
            CanUseGlobalThisRegistryNamespace(gtVar, gtInnerGet.Name.Lexeme))
        {
            var method = BuiltInRegistry.Instance.GetStaticMethod(gtInnerGet.Name.Lexeme, gtChainedGet.Name.Lexeme);
            if (method != null)
            {
                return await CallBuiltInWithPooledArgs(ctx, method, call.Arguments);
            }
        }

        // Handle built-in static methods: Object.keys(), Array.isArray(), JSON.parse(), etc.
        if (call.Callee is Expr.Get get &&
            get.Object is Expr.Variable nsVar &&
            GetRegistryStaticMethod(nsVar, get.Name.Lexeme) is { } registryMethod)
        {
            return await CallBuiltInWithPooledArgs(ctx, registryMethod, call.Arguments);
        }

        // Handle global functions via registry (Symbol, BigInt, parseInt, setTimeout, Error types, etc.)
        // A lexical binding or a live global-object replacement takes precedence.
        if (call.Callee is Expr.Variable globalVar)
        {
            var gvName = globalVar.Name.Lexeme;
            if (call.IsCapturedIntrinsicEval || CanUseGlobalFunctionHandler(globalVar))
            {
                if (gvName == "eval" && call.EvalObjectEnvironments is { } environments)
                {
                    var argument = RuntimeValue.Undefined;
                    bool hasArgument = false;
                    foreach (var input in call.Arguments)
                    {
                        if (input is Expr.Spread spread)
                        {
                            object? value = (await ctx.EvaluateExprAsync(spread.Expression)).ToObject();
                            var values = spread.IsMaterializedArguments
                                ? (IEnumerable<object?>)(SharpTSArray)value! : GetIterableElements(value);
                            foreach (var item in values)
                            {
                                if (!hasArgument) argument = RuntimeValue.FromBoxed(item);
                                hasArgument = true;
                            }
                        }
                        else
                        {
                            var evaluated = await ctx.EvaluateExprAsync(input);
                            if (!hasArgument) argument = evaluated;
                            hasArgument = true;
                        }
                    }
                    return argument.IsString ? Eval(argument.AsString(), environments) : argument.ToObject();
                }
                if (GlobalFunctionRegistry.Instance.TryGetHandlerV2(gvName, out var handlerV2))
                {
                    Func<Expr, ValueTask<RuntimeValue>> evalWrapper = expr => ctx.EvaluateExprAsync(expr);
                    return await handlerV2!(evalWrapper, call.Arguments, this);
                }
            }
        }

        object? callee = await EvaluateMemberCallReference(ctx, call.Callee);

        // Optional call: return undefined if callee is nullish.
        // Per ECMA-262 §13.3.9, the short-circuit extends to the entire chain.
        if ((call.Optional || HasOptionalInChain(call.Callee))
            && (callee == null || callee is Runtime.Types.SharpTSUndefined))
        {
            return SharpTSUndefined.Instance;
        }

        var argumentsList = ArgumentListPool.Rent();
        try
        {
            foreach (Expr argument in call.Arguments)
            {
                if (argument is Expr.Spread spread)
                {
                    object? spreadValue = (await ctx.EvaluateExprAsync(spread.Expression)).ToObject();
                    // Use GetIterableElements to support custom iterables with Symbol.iterator
                    argumentsList.AddRange(spread.IsMaterializedArguments
                        ? (IEnumerable<object?>)(SharpTSArray)spreadValue! : GetIterableElements(spreadValue));
                }
                else
                {
                    argumentsList.Add((await ctx.EvaluateExprAsync(argument)).ToObject());
                }
            }

            if (callee is not ISharpTSCallable function)
            {
                if ((call.Optional || HasOptionalInChain(call.Callee))
                    && (callee == null || callee is Runtime.Types.SharpTSUndefined))
                {
                    return Runtime.Types.SharpTSUndefined.Instance;
                }
                // ECMA-262: invoking a non-callable surfaces as TypeError.
                // Wrap so guest `try/catch` sees `e.constructor === TypeError`.
                throw new ThrowException(new SharpTSTypeError(
                    $"{GetTypeofString(callee)} is not a function"));
            }

            // Per ECMA-262 §10.2.1: missing arguments become undefined; do not
            // reject calls for user-defined functions. Built-in methods enforce
            // their own min-arity in BuiltInMethod.Call.
            if (function is DotNetMethod dotNetMethod)
            {
                IReadOnlyList<Type>? explicitTypes = call.TypeArgs is { Count: > 0 }
                    ? ResolveDotNetGenericTypeArguments(call.TypeArgs)
                    : null;
                return dotNetMethod.CallWithTypeHints(
                    this,
                    argumentsList,
                    ResolveDotNetArgumentTypeHints(call.Arguments),
                    explicitTypes,
                    ResolveDotNetResultTypeHint(call));
            }
            if (function is SharpTSClass klass)
                klass.ValidateCall();
            return function.Call(this, argumentsList);
        }
        finally
        {
            ArgumentListPool.Return(argumentsList);
        }
    }

    /// <summary>
    /// Walks the expression to determine whether any <c>?.</c> in its postfix
    /// chain could have short-circuited. Per ECMA-262 §13.3.9 OptionalExpression,
    /// the entire chain short-circuits if any optional step returns null/undefined.
    /// </summary>
    private static bool HasOptionalInChain(Expr expr)
    {
        while (true)
        {
            switch (expr)
            {
                case Expr.NonNullAssertion assertion:
                    expr = assertion.Expression;
                    continue;
                case Expr.TypeAssertion assertion:
                    expr = assertion.Expression;
                    continue;
                case Expr.Satisfies satisfies:
                    expr = satisfies.Expression;
                    continue;
                case Expr.Get g:
                    if (g.Optional) return true;
                    expr = g.Object;
                    continue;
                case Expr.GetIndex gi:
                    if (gi.Optional) return true;
                    expr = gi.Object;
                    continue;
                case Expr.Call c:
                    if (c.Optional) return true;
                    expr = c.Callee;
                    continue;
                default:
                    return false;
            }
        }
    }

    /// <summary>
    /// Calls a built-in method with sync evaluation.
    /// Uses V2 (RuntimeValue) fast path when the method supports it.
    /// </summary>
    private RuntimeValue CallBuiltInSync(ISharpTSCallable method, IReadOnlyList<Expr> arguments)
    {
        // Spread args (\`Math.max(...arr)\`) have a runtime-unknown count, so the
        // ArrayPool-by-arity fast path can't hold them. Expand into a flat list
        // (the same GetIterableElements expansion the user-function boxed path
        // uses) before dispatching — otherwise the spread array leaks through as
        // a single Object-kind arg and Math.max's AsNumber() throws (#951).
        if (HasSpreadArgs(arguments))
        {
            if (method is BuiltInMethod bmSpread && bmSpread.HasV2Implementation)
            {
                var expanded = new List<RuntimeValue>(arguments.Count);
                foreach (var arg in arguments)
                {
                    if (arg is Expr.Spread spread)
                    {
                        foreach (var el in GetIterableElements(Evaluate(spread.Expression)))
                            expanded.Add(RuntimeValue.FromBoxed(el));
                    }
                    else
                    {
                        expanded.Add(EvaluateRV(arg));
                    }
                }
                return bmSpread.CallV2(this, CollectionsMarshal.AsSpan(expanded));
            }

            var spreadList = ArgumentListPool.Rent();
            try
            {
                foreach (var arg in arguments)
                {
                    if (arg is Expr.Spread spread)
                        spreadList.AddRange(GetIterableElements(Evaluate(spread.Expression)));
                    else
                        spreadList.Add(Evaluate(arg));
                }
                return RuntimeValue.FromBoxed(method.Call(this, spreadList));
            }
            finally
            {
                ArgumentListPool.Return(spreadList);
            }
        }

        // V2 fast path — no boxing at all
        if (method is BuiltInMethod bm && bm.HasV2Implementation)
        {
            var argCount = arguments.Count;
            var rented = ArrayPool<RuntimeValue>.Shared.Rent(Math.Max(argCount, 1));
            try
            {
                for (int i = 0; i < argCount; i++)
                {
                    rented[i] = EvaluateRV(arguments[i]);
                }
                return bm.CallV2(this, rented.AsSpan(0, argCount));
            }
            finally
            {
                ArrayPool<RuntimeValue>.Shared.Return(rented);
            }
        }

        // Legacy path
        var pooledList = ArgumentListPool.Rent();
        try
        {
            foreach (var arg in arguments)
            {
                pooledList.Add(Evaluate(arg));
            }
            return RuntimeValue.FromBoxed(method.Call(this, pooledList));
        }
        finally
        {
            ArgumentListPool.Return(pooledList);
        }
    }

    /// <summary>
    /// Evaluates a function or method call expression.
    /// </summary>
    /// <param name="call">The call expression AST node.</param>
    /// <returns>The return value of the called function.</returns>
    /// <remarks>
    /// Handles special cases for <c>console.log</c>, <c>Object.*</c> static methods,
    /// and the internal <c>__objectRest</c> helper. Supports spread arguments.
    /// Validates arity before invoking the callable.
    /// </remarks>
    /// <seealso href="https://www.typescriptlang.org/docs/handbook/2/functions.html">TypeScript Functions</seealso>
    private RuntimeValue EvaluateCall(Expr.Call call)
    {
        if (call.EvalObjectEnvironments is not null)
            return RuntimeValue.FromBoxed(EvaluateCallCore(_syncContext, call).GetAwaiter().GetResult());
        using var errorOrigin = EnterVmErrorOrigin(call);
        // Handle console.* methods
        if (call.Callee is Expr.Variable v && v.Name.Lexeme.StartsWith(BuiltInNames.ConsolePrefix, StringComparison.Ordinal))
        {
            var methodName = v.Name.Lexeme[(BuiltInNames.Console.Length + 1)..];
            var method = BuiltInRegistry.Instance.GetStaticMethod(BuiltInNames.Console, methodName);
            if (method != null)
            {
                return CallBuiltInSync(method, call.Arguments);
            }
        }

        // Handle globalThis.console.* calls
        if (call.Callee is Expr.Get chainedGet &&
            chainedGet.Object is Expr.Get innerGet &&
            innerGet.Object is Expr.Variable globalThisVar &&
            globalThisVar.Name.Lexeme == BuiltInNames.GlobalThis &&
            innerGet.Name.Lexeme == BuiltInNames.Console)
        {
            var method = BuiltInRegistry.Instance.GetStaticMethod(BuiltInNames.Console, chainedGet.Name.Lexeme);
            if (method != null)
            {
                return CallBuiltInSync(method, call.Arguments);
            }
        }

        // Handle globalThis.<namespace>.<method>() calls (e.g., globalThis.Math.floor())
        if (call.Callee is Expr.Get gtChainedGet &&
            gtChainedGet.Object is Expr.Get gtInnerGet &&
            gtInnerGet.Object is Expr.Variable gtVar &&
            gtVar.Name.Lexeme == BuiltInNames.GlobalThis &&
            CanUseGlobalThisRegistryNamespace(gtVar, gtInnerGet.Name.Lexeme))
        {
            var method = BuiltInRegistry.Instance.GetStaticMethod(gtInnerGet.Name.Lexeme, gtChainedGet.Name.Lexeme);
            if (method != null)
            {
                return CallBuiltInSync(method, call.Arguments);
            }
        }

        // Handle built-in static methods: Object.keys(), Array.isArray(), JSON.parse(), etc.
        if (call.Callee is Expr.Get get &&
            get.Object is Expr.Variable nsVar &&
            GetRegistryStaticMethod(nsVar, get.Name.Lexeme) is { } registryMethod)
        {
            return CallBuiltInSync(registryMethod, call.Arguments);
        }

        // Handle global functions via registry (Symbol, BigInt, parseInt, setTimeout, Error types, etc.)
        // A lexical binding or a live global-object replacement takes precedence.
        if (call.Callee is Expr.Variable globalVar)
        {
            var gvName = globalVar.Name.Lexeme;
            if (CanUseGlobalFunctionHandler(globalVar))
            {
                if (GlobalFunctionRegistry.Instance.TryGetHandlerV2(gvName, out var handlerV2))
                {
                    _syncEvalWrapperV2Cached ??= expr => _syncContext.EvaluateExprAsync(expr);
                    return handlerV2!(_syncEvalWrapperV2Cached, call.Arguments, this).GetAwaiter().GetResult();
                }
            }
        }

        // Ordinary named calls never suspend in this evaluator. Keep the same
        // live property lookup and receiver binding without the async frame.
        object? callee;
        if (call.Callee is Expr.Get member)
        {
            object? receiver = Evaluate(member.Object);
            var intrinsic = receiver switch
            {
                string => GetStringPrototype().GetUnmodifiedMethod(member.Name.Lexeme),
                SharpTSGenerator generator when member.Name.Lexeme == "next"
                    && _currentModule is not { DotNetExtensionTypes.Count: > 0 }
                    => GetUnmodifiedGeneratorNext(generator),
                SharpTSRegExp regex when member.Name.Lexeme == "test"
                    && _currentModule is not { DotNetExtensionTypes.Count: > 0 }
                    => RegExpBuiltIns.GetIntrinsicTest(this, regex),
                SharpTSDate { IsPrototype: false } date
                    when _currentModule is not { DotNetExtensionTypes.Count: > 0 }
                    && DateBuiltIns.GetNumericMethod(member.Name.Lexeme) is { } numericMethod
                    && !date.HasExtra(member.Name.Lexeme)
                    && !GetDatePrototype().HasExtra(member.Name.Lexeme)
                    && !GetDatePrototype().IsBuiltInDeleted(member.Name.Lexeme)
                    => numericMethod,
                SharpTSArray array when array.GetType() == typeof(SharpTSArray)
                    && CanCallArrayIntrinsic(member.Name.Lexeme, call.Arguments)
                    && !array.HasExplicitPrototype && !array.HasNamedProperty(member.Name.Lexeme)
                    && _currentModule is not { DotNetExtensionTypes.Count: > 0 }
                    => (array.IntrinsicPrototype ?? GetArrayPrototype()).GetUnmodifiedMethod(member.Name.Lexeme),
                _ => null
            };
            if (intrinsic is not null)
            {
                // Capture the live method before arguments can replace or delete it. Small
                // calls can pass the receiver directly without creating a bound method.
                switch (call.Arguments)
                {
                    case []:
                        return intrinsic.CallWithReceiverV2(this, receiver, []);
                    case [var first] when first is not Expr.Spread:
                        return intrinsic.CallWithReceiverV2(this, receiver, [EvaluateRV(first)]);
                    case [var first, var second] when first is not Expr.Spread && second is not Expr.Spread:
                        return intrinsic.CallWithReceiverV2(this, receiver, [EvaluateRV(first), EvaluateRV(second)]);
                }
                callee = intrinsic.Bind(receiver);
            }
            else callee = BindLiveNamedCallReceiver(member, receiver);
        }
        else if (call.Callee is Expr.Variable variable)
            callee = EvaluateRV(variable).ToObject();
        else callee = EvaluateMemberCallReference(_syncContext, call.Callee).GetAwaiter().GetResult();

        // Optional call: return undefined if callee is nullish.
        // Per ECMA-262 §13.3.9, the short-circuit extends to the entire chain:
        // if any `?.` earlier in the callee expression returned null/undefined,
        // this call must also short-circuit.
        if ((call.Optional || HasOptionalInChain(call.Callee))
            && (callee == null || callee is Runtime.Types.SharpTSUndefined))
        {
            return RuntimeValue.Undefined;
        }

        // V2 fast path: no spread args — zero boxing (CallV2 is on the interface;
        // unmigrated implementors run through the boxing DIM bridge)
        if (callee is ISharpTSCallable v2Callee &&
            callee is not DotNetMethod &&
            !HasSpreadArgs(call.Arguments))
        {
            // Class calls still validate after evaluating every argument.
            if (v2Callee is not SharpTSClass)
            {
                if (call.Arguments.Count == 0)
                    return v2Callee.CallV2(this, []);
                if (call.Arguments is [var argument])
                    return v2Callee.CallV2(this, [EvaluateRV(argument)]);
            }
            int argCount = call.Arguments.Count;
            var rented = ArrayPool<RuntimeValue>.Shared.Rent(Math.Max(argCount, 1));
            try
            {
                for (int i = 0; i < argCount; i++)
                {
                    rented[i] = EvaluateRV(call.Arguments[i]);
                }
                if (v2Callee is SharpTSClass klass)
                    klass.ValidateCall();
                return v2Callee.CallV2(this, rented.AsSpan(0, argCount));
            }
            finally
            {
                ArrayPool<RuntimeValue>.Shared.Return(rented);
            }
        }

        // Boxed path: spread args (element lists come from object? iterables) or
        // non-callable callee (TypeError reporting below)
        var argumentsList = ArgumentListPool.Rent();
        try
        {
            foreach (Expr argument in call.Arguments)
            {
                if (argument is Expr.Spread spread)
                {
                    object? spreadValue = Evaluate(spread.Expression);
                    // Use GetIterableElements to support custom iterables with Symbol.iterator
                    argumentsList.AddRange(spread.IsMaterializedArguments
                        ? (IEnumerable<object?>)(SharpTSArray)spreadValue! : GetIterableElements(spreadValue));
                }
                else
                {
                    argumentsList.Add(Evaluate(argument));
                }
            }

            if (callee is not ISharpTSCallable function)
            {
                if ((call.Optional || HasOptionalInChain(call.Callee))
                    && (callee == null || callee is Runtime.Types.SharpTSUndefined))
                {
                    return RuntimeValue.Undefined;
                }
                // ECMA-262: invoking a non-callable surfaces as TypeError.
                throw new ThrowException(new SharpTSTypeError(
                    $"{GetTypeofString(callee)} is not a function"));
            }

            // Per ECMA-262 §10.2.1: missing arguments become undefined; do not
            // reject calls for user-defined functions.
            object? result;
            if (function is DotNetMethod dotNetMethod)
            {
                IReadOnlyList<Type>? explicitTypes = call.TypeArgs is { Count: > 0 }
                    ? ResolveDotNetGenericTypeArguments(call.TypeArgs)
                    : null;
                result = dotNetMethod.CallWithTypeHints(
                    this,
                    argumentsList,
                    ResolveDotNetArgumentTypeHints(call.Arguments),
                    explicitTypes,
                    ResolveDotNetResultTypeHint(call));
            }
            else
            {
                if (function is SharpTSClass klass)
                    klass.ValidateCall();
                result = function.Call(this, argumentsList);
            }
            return RuntimeValue.FromBoxed(result);
        }
        finally
        {
            ArgumentListPool.Return(argumentsList);
        }
    }

    private bool TryBindDotNetExtension(
        object? receiver,
        string memberName,
        out DotNetExtensionMethod extension)
    {
        if (receiver is DotNetInstance instance &&
            _currentModule is { DotNetExtensionTypes.Count: > 0 } module &&
            DotNetTypeRegistry.GetMethods(
                instance.Type, memberName, isStatic: false).Length == 0 &&
            DotNetExtensionMethodResolver.GetReceiverClosedCandidates(
                module.DotNetExtensionTypes, memberName, instance.Type).Length > 0)
        {
            extension = new DotNetExtensionMethod(
                instance, module.DotNetExtensionTypes, memberName);
            return true;
        }

        extension = null!;
        return false;
    }

    private Type[] ResolveDotNetGenericTypeArguments(IReadOnlyList<string> typeArguments)
    {
        var resolved = new Type[typeArguments.Count];
        for (int i = 0; i < typeArguments.Count; i++)
        {
            string typeArgument = typeArguments[i];
            Type? importedType = _environment.TryGet(typeArgument, out var value) &&
                                 value.ToObject() is DotNetClass dotNetClass
                ? dotNetClass.Type
                : null;
            resolved[i] = importedType ?? DotNetTypeRegistry.ResolveFriendly(typeArgument)
                ?? throw new InvalidOperationException(
                    $"Could not resolve CLR generic type argument '{typeArgument}'.");
        }
        return resolved;
    }

    private Type?[]? ResolveDotNetArgumentTypeHints(IReadOnlyList<Expr> arguments)
    {
        if (_typeMap == null || HasSpreadArgs(arguments))
            return null;

        var result = new Type?[arguments.Count];
        for (int i = 0; i < arguments.Count; i++)
        {
            if (_typeMap.Get(arguments[i]) is { } type &&
                DotNetTypeSynthesizer.TryGetClrArgumentType(type, out var clr))
            {
                result[i] = clr;
            }
        }
        return result;
    }

    private Type? ResolveDotNetResultTypeHint(Expr.Call call) =>
        _typeMap?.Get(call) is { } type &&
        DotNetTypeSynthesizer.TryGetClrArgumentType(type, out var clr)
            ? clr
            : null;

    /// <summary>
    /// Checks if any arguments are spread expressions.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasSpreadArgs(IReadOnlyList<Expr> arguments)
    {
        for (int i = 0; i < arguments.Count; i++)
        {
            if (arguments[i] is Expr.Spread) return true;
        }
        return false;
    }

    /// <summary>
    /// Evaluates a binary operator expression.
    /// </summary>
    /// <param name="binary">The binary expression AST node.</param>
    /// <returns>The result of applying the operator to both operands.</returns>
    /// <remarks>
    /// Supports arithmetic (+, -, *, /, %, **), comparison (&gt;, &lt;, &gt;=, &lt;=, ==, ===, !=, !==),
    /// bitwise (&amp;, |, ^, &lt;&lt;, &gt;&gt;, &gt;&gt;&gt;), and special operators (in, instanceof).
    /// </remarks>
    /// <seealso href="https://developer.mozilla.org/en-US/docs/Web/JavaScript/Guide/Expressions_and_operators">MDN Expressions and Operators</seealso>
    private RuntimeValue EvaluateBinary(Expr.Binary binary)
    {
        var leftRV = EvaluateRV(binary.Left);
        var rightRV = EvaluateRV(binary.Right);

        // Fast path: both operands are numbers — avoid boxing entirely
        if (leftRV.IsNumber && rightRV.IsNumber)
        {
            double l = leftRV.AsNumber(), r = rightRV.AsNumber();
            var desc = SemanticOperatorResolver.Resolve(binary.Operator.Type);
            switch (desc)
            {
                case OperatorDescriptor.Plus:
                    return RuntimeValue.FromNumber(l + r);
                case OperatorDescriptor.Arithmetic:
                    return RuntimeValue.FromNumber(EvaluateArithmetic(binary.Operator.Type, l, r));
                case OperatorDescriptor.Power:
                    return RuntimeValue.FromNumber(Math.Pow(l, r));
                case OperatorDescriptor.Comparison:
                    return RuntimeValue.FromBoolean(EvaluateComparison(binary.Operator.Type, l, r));
                case OperatorDescriptor.Equality eq:
                    // ECMA-262 7.2.16: NaN is never strictly equal to anything
                    // (including itself). Use IEEE 754 `==` which returns false
                    // for NaN comparisons; Double.Equals is .NET-specific and
                    // treats NaN as equal to itself.
                    bool equal = l == r;
                    return RuntimeValue.FromBoolean(eq.IsNegated ? !equal : equal);
                case OperatorDescriptor.Bitwise or OperatorDescriptor.BitwiseShift:
                    return RuntimeValue.FromNumber(EvaluateBitwise(binary.Operator.Type, JsToInt32(l), JsToInt32(r)));
                case OperatorDescriptor.UnsignedRightShift:
                    return RuntimeValue.FromNumber((double)(JsToUint32(l) >> (JsToInt32(r) & 0x1F)));
            }
        }

        // Slow path: BigInt, string concatenation, mixed types, in, instanceof
        return EvaluateBinaryOperationRV(binary.Operator, leftRV, rightRV);
    }

    /// <summary>
    /// RuntimeValue-native binary operation — avoids boxing for BigInt, string concat, equality, etc.
    /// </summary>
    internal RuntimeValue EvaluateBinaryOperationRV(Token op, RuntimeValue leftRV, RuntimeValue rightRV)
    {
        var desc = SemanticOperatorResolver.Resolve(op.Type);
        bool numericOperator = desc is OperatorDescriptor.Plus or OperatorDescriptor.Arithmetic
            or OperatorDescriptor.Power or OperatorDescriptor.Bitwise
            or OperatorDescriptor.BitwiseShift or OperatorDescriptor.UnsignedRightShift;
        // instanceof/in are valid with any operand — fall through to the normal path below
        // so a bigint operand gets unboxed to object and reaches EvaluateInstanceof/EvaluateIn.
        // Numeric operators must convert both operands before selecting their kind.
        if (!numericOperator && desc is not OperatorDescriptor.Comparison
            && op.Type is not (TokenType.INSTANCEOF or TokenType.IN))
        {
            // Check for BigInt (Kind == BigInt, not Object)
            System.Numerics.BigInteger? leftBigInt = leftRV.IsBigInt ? leftRV.AsBigInt().Value : null;
            System.Numerics.BigInteger? rightBigInt = rightRV.IsBigInt ? rightRV.AsBigInt().Value : null;

            if (leftBigInt.HasValue || rightBigInt.HasValue)
            {
                return EvaluateBigIntBinaryRV(op.Type, leftRV, rightRV, leftBigInt, rightBigInt);
            }
        }

        // The JSON construction workload creates labels such as "item-" + i.
        // For safe integer-valued doubles, append the number span directly into
        // the one result string instead of allocating an intermediate numeric
        // string. Both operands are already primitives, so no ToPrimitive hook
        // or Symbol error can be skipped by this specialization.
        if (op.Type == TokenType.PLUS)
        {
            if (leftRV.IsString && rightRV.IsString)
                return RuntimeValue.ConcatStrings(leftRV, rightRV);
            if (leftRV.IsString && rightRV.IsNumber)
            {
                return RuntimeValue.FromString(ConcatStringAndNumber(
                    leftRV.AsString(), rightRV.AsNumber(), numberFirst: false));
            }
            if (leftRV.IsNumber && rightRV.IsString)
            {
                return RuntimeValue.FromString(ConcatStringAndNumber(
                    rightRV.AsString(), leftRV.AsNumber(), numberFirst: true));
            }
        }

        object? left = leftRV.ToObject();
        object? right = rightRV.ToObject();

        if (TryEvaluateDotNetBinary(op.Type, left, right, out var clrResult))
            return clrResult;

        return desc switch
        {
            OperatorDescriptor.Plus or OperatorDescriptor.Arithmetic or OperatorDescriptor.Power
                or OperatorDescriptor.Bitwise or OperatorDescriptor.BitwiseShift
                or OperatorDescriptor.UnsignedRightShift => EvaluateNumericBinaryRV(op.Type, leftRV, rightRV),
            OperatorDescriptor.Comparison => EvaluateRelationalComparison(op.Type, left, right),
            OperatorDescriptor.Equality eq => RuntimeValue.FromBoolean(EvaluateEquality(left, right, eq.IsStrict, eq.IsNegated)),
            OperatorDescriptor.In => RuntimeValue.FromBoxed(EvaluateIn(left, right)),
            OperatorDescriptor.InstanceOf => RuntimeValue.FromBoxed(EvaluateInstanceof(left, right)),
            _ => RuntimeValue.Undefined
        };
    }

    private RuntimeValue EvaluateRelationalComparison(TokenType op, object? left, object? right)
    {
        // Relational operators convert both operands in source order, even for > and <=.
        left = ToPrimitive(left, PrimitiveHint.Number);
        right = ToPrimitive(right, PrimitiveHint.Number);
        if (left is string leftText && right is string rightText)
            return RuntimeValue.FromBoolean(EvaluateStringComparison(op, leftText, rightText));

        var leftValue = RuntimeValue.FromBoxed(left);
        var rightValue = RuntimeValue.FromBoxed(right);
        if (leftValue.IsBigInt && rightValue.IsBigInt)
            return BigIntOperatorHelper.EvaluateBinaryRV(
                op, leftValue.AsBigInt().Value, rightValue.AsBigInt().Value);
        if (leftValue.IsBigInt || rightValue.IsBigInt)
        {
            var bigint = leftValue.IsBigInt ? leftValue.AsBigInt().Value : rightValue.AsBigInt().Value;
            var other = leftValue.IsBigInt ? rightValue : leftValue;
            int? comparison;
            if (other.IsString)
            {
                try
                {
                    comparison = bigint.CompareTo(BigIntBuiltIns.ParseBigIntString(other.AsString()));
                }
                catch (ThrowException)
                {
                    return RuntimeValue.False;
                }
            }
            else
            {
                comparison = CompareBigIntAndNumber(bigint, CoerceToNumber(other));
            }
            return comparison is int order
                ? RuntimeValue.FromBoolean(EvaluateComparison(op, leftValue.IsBigInt ? order : -order, 0))
                : RuntimeValue.False;
        }

        return RuntimeValue.FromBoolean(EvaluateComparison(op, CoerceToNumber(leftValue), CoerceToNumber(rightValue)));
    }

    private static string ConcatStringAndNumber(
        string text,
        double number,
        bool numberFirst)
    {
        if (number == Math.Floor(number)
            && Math.Abs(number) < 9007199254740992.0)
        {
            Span<char> buffer = stackalloc char[20];
            ((long)number).TryFormat(
                buffer,
                out int charsWritten,
                provider: System.Globalization.CultureInfo.InvariantCulture);
            return numberFirst
                ? string.Concat(buffer[..charsWritten], text.AsSpan())
                : string.Concat(text.AsSpan(), buffer[..charsWritten]);
        }

        string formatted = Compilation.RuntimeTypes.FormatNumber(number);
        return numberFirst
            ? string.Concat(formatted, text)
            : string.Concat(text, formatted);
    }

    private bool TryEvaluateDotNetBinary(
        TokenType token,
        object? left,
        object? right,
        out RuntimeValue result)
    {
        Type? leftType = left is DotNetInstance leftInstance ? leftInstance.Type : null;
        Type? rightType = right is DotNetInstance rightInstance ? rightInstance.Type : null;
        var methods = DotNetOperatorResolver.GetBinaryCandidates(token, leftType, rightType);
        if (methods.Length == 0)
        {
            result = default;
            return false;
        }

        result = InvokeDotNetOperator(methods, [left, right]);
        return true;
    }

    // Keep the reflection callback's captured locals out of the candidate
    // checks. Even a primitive i++ would otherwise allocate a closure.
    private RuntimeValue InvokeDotNetOperator(System.Reflection.MethodInfo[] methods, List<object?> arguments)
    {
        var candidate = DotNetMethodResolver.ResolveMethod(methods, arguments);
        var method = (System.Reflection.MethodInfo)candidate.Method;
        var invokeArgs = DotNetMethod.BuildInvokeArgs(
            method.GetParameters(), arguments, candidate, this);
        object? value = DotNetInstance.InvokeWithMapping(() => method.Invoke(null, invokeArgs));
        return RuntimeValue.FromBoxed(DotNetMarshaller.WrapReturn(value, method.ReturnType));
    }

    /// <summary>
    /// Evaluates arithmetic operators (-, *, /, %).
    /// </summary>
    private static double EvaluateArithmetic(TokenType op, double left, double right) => op switch
    {
        TokenType.MINUS => left - right,
        TokenType.STAR => left * right,
        TokenType.SLASH => left / right,
        TokenType.PERCENT => left % right,
        _ => throw new InterpreterException($"Unknown arithmetic operator: {op}")
    };

    /// <summary>
    /// Evaluates comparison operators (&lt;, &gt;, &lt;=, &gt;=).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool EvaluateComparison(TokenType op, double left, double right) => op switch
    {
        TokenType.LESS => left < right,
        TokenType.GREATER => left > right,
        TokenType.LESS_EQUAL => left <= right,
        TokenType.GREATER_EQUAL => left >= right,
        _ => ThrowUnknownComparison(op)
    };

    private static bool ThrowUnknownComparison(TokenType op) =>
        throw new InterpreterException($"Unknown comparison operator: {op}");

    /// <summary>
    /// Evaluates string relational comparison using lexicographic ordering
    /// (JS AbstractRelationalComparison when both operands are strings).
    /// </summary>
    private static bool EvaluateStringComparison(TokenType op, string left, string right)
    {
        int cmp = string.CompareOrdinal(left, right);
        return op switch
        {
            TokenType.LESS => cmp < 0,
            TokenType.GREATER => cmp > 0,
            TokenType.LESS_EQUAL => cmp <= 0,
            TokenType.GREATER_EQUAL => cmp >= 0,
            _ => throw new InterpreterException($"Unknown comparison operator: {op}")
        };
    }

    /// <summary>
    /// Evaluates equality operators (==, ===, !=, !==).
    /// </summary>
    private bool EvaluateEquality(object? left, object? right, bool isStrict, bool isNegated)
    {
        bool result = isStrict ? IsStrictEqual(left, right) : IsEqual(left, right);
        return isNegated ? !result : result;
    }

    /// <summary>
    /// Evaluates bitwise operators (&amp;, |, ^, &lt;&lt;, &gt;&gt;).
    /// </summary>
    private static double EvaluateBitwise(TokenType op, int left, int right) => op switch
    {
        TokenType.AMPERSAND => left & right,
        TokenType.PIPE => left | right,
        TokenType.CARET => left ^ right,
        TokenType.LESS_LESS => left << (right & 0x1F),
        TokenType.GREATER_GREATER => left >> (right & 0x1F),
        _ => throw new InterpreterException($"Unknown bitwise operator: {op}")
    };

    private RuntimeValue EvaluateBigIntBinaryRV(TokenType op, RuntimeValue leftRV, RuntimeValue rightRV,
        System.Numerics.BigInteger? leftBi, System.Numerics.BigInteger? rightBi)
    {
        // `+` with a string operand is string concatenation, not numeric add
        // (ECMA-262 13.15.3: ToPrimitive both, and if either is a String, concat).
        // bigint is already primitive; ToString(bigint) is the bare numeric form.
        if (op == TokenType.PLUS && (leftRV.IsString || rightRV.IsString))
        {
            object? l = leftRV.ToObject();
            object? r = rightRV.ToObject();
            return RuntimeValue.FromString(string.Concat(
                l as string ?? Stringify(l),
                r as string ?? Stringify(r)));
        }

        // Equality operators allow mixed types (bigint with anything).
        if (BigIntOperatorHelper.IsEqualityOperator(op))
        {
            if (leftBi.HasValue && rightBi.HasValue)
                return BigIntOperatorHelper.EvaluateBinaryRV(op, leftBi.Value, rightBi.Value);

            bool isNegated = op is TokenType.BANG_EQUAL or TokenType.BANG_EQUAL_EQUAL;
            bool equal;
            if (op is TokenType.EQUAL_EQUAL_EQUAL or TokenType.BANG_EQUAL_EQUAL)
            {
                // Strict ===/!==: a bigint is never the same type as a non-bigint.
                equal = false;
            }
            else
            {
                // Loose ==/!=: ECMA-262 7.2.15 bigint-vs-(number|string|boolean|object).
                var bi = leftBi ?? rightBi!.Value;
                var other = leftBi.HasValue ? rightRV.ToObject() : leftRV.ToObject();
                equal = LooseEqualsBigInt(bi, other);
            }
            return RuntimeValue.FromBoolean(isNegated ? !equal : equal);
        }

        // All other operators require both to be bigint.
        if (!leftBi.HasValue || !rightBi.HasValue)
            throw new InterpreterException("Cannot mix bigint and other types in operations.");

        return BigIntOperatorHelper.EvaluateBinaryRV(op, leftBi.Value, rightBi.Value);
    }

    private static int? CompareBigIntAndNumber(
        System.Numerics.BigInteger bigint, double number)
    {
        if (double.IsNaN(number)) return null;
        if (double.IsPositiveInfinity(number)) return -1;
        if (double.IsNegativeInfinity(number)) return 1;

        var integerPart = TruncateDoubleToBigInteger(number);
        int comparison = bigint.CompareTo(integerPart);
        if (comparison != 0 || number == Math.Truncate(number))
            return comparison;

        // BigInteger(double) truncates toward zero. If the integer values tie,
        // the fractional sign determines which mathematical value is larger.
        return number > 0 ? -1 : 1;
    }

    private static System.Numerics.BigInteger TruncateDoubleToBigInteger(double number)
    {
        long bits = BitConverter.DoubleToInt64Bits(number);
        bool negative = bits < 0;
        int exponentBits = (int)((bits >> 52) & 0x7ff);
        if (exponentBits == 0)
            return System.Numerics.BigInteger.Zero;

        int exponent = exponentBits - 1023;
        if (exponent < 0)
            return System.Numerics.BigInteger.Zero;
        ulong significand = ((ulong)bits & 0x000f_ffff_ffff_ffffUL)
            | 0x0010_0000_0000_0000UL;
        System.Numerics.BigInteger integer = exponent >= 52
            ? new System.Numerics.BigInteger(significand) << (exponent - 52)
            : new System.Numerics.BigInteger(significand >> (52 - exponent));
        return negative ? -integer : integer;
    }

    /// <summary>
    /// ECMA-262 7.2.15 IsLooselyEqual for a bigint vs a non-bigint operand:
    /// bigint==Number compares mathematical values (false for NaN/±Infinity and any
    /// non-integral double); bigint==String parses the string as an integer literal
    /// (false when it is not a valid one); bigint==Boolean coerces the boolean to
    /// 0n/1n; an Object operand is reduced via ToPrimitive and retried; null/undefined
    /// (and any other type) are never loosely equal to a bigint.
    /// </summary>
    private bool LooseEqualsBigInt(System.Numerics.BigInteger bi, object? other)
    {
        switch (other)
        {
            case SharpTSBigInt sbi:
                return bi == sbi.Value;
            case System.Numerics.BigInteger obi:
                return bi == obi;
            case double d:
                if (double.IsNaN(d) || double.IsInfinity(d) || d != Math.Floor(d))
                    return false;
                return new System.Numerics.BigInteger(d) == bi;
            case bool b:
                return bi == (b ? System.Numerics.BigInteger.One : System.Numerics.BigInteger.Zero);
            case string s:
                return TryStringToBigInt(s, out var parsed) && bi == parsed;
            case SharpTSObject:
                return LooseEqualsBigInt(bi, ToPrimitive(other, PrimitiveHint.Default));
            default:
                return false;
        }
    }

    /// <summary>
    /// ECMA-262 7.1.14 StringToBigInt (decimal subset): a trimmed integer literal,
    /// optionally signed; an empty/whitespace string is 0n. Returns false (the spec's
    /// "undefined") when the string is not a valid literal. Uses the same BCL
    /// <c>BigInteger.TryParse</c> the compiled <c>$Runtime.BigIntLooseEquals</c> emits,
    /// so both modes coerce identically (radix-prefixed string literals like "0xa" are
    /// a shared, documented gap — they compare unequal in both modes).
    /// </summary>
    private static bool TryStringToBigInt(string s, out System.Numerics.BigInteger value)
    {
        string t = s.Trim();
        if (t.Length == 0) { value = System.Numerics.BigInteger.Zero; return true; }
        return System.Numerics.BigInteger.TryParse(t, out value);
    }

    /// <summary>
    /// Converts a boxed double to a 32-bit unsigned integer per ECMA-262 ToUint32.
    /// </summary>
    /// <seealso href="https://tc39.es/ecma262/#sec-touint32">ECMAScript ToUint32</seealso>
    internal uint ToUint32(object? value) => JsToUint32(ToNumberWithPrimitive(value));

    // ECMA-262 ToInt32 / ToUint32 on a double. Unlike C#'s saturating (int) cast,
    // non-finite → 0 and out-of-range doubles wrap modulo 2^32. Mirrors JsToInt32 in
    // Compilation/RuntimeEmitter.Coercion.cs so interpreted and compiled modes agree.
    internal static int JsToInt32(double n)
    {
        if (n is >= int.MinValue and <= int.MaxValue) return (int)n;
        if (!double.IsFinite(n)) return 0;
        double t = n >= 0 ? Math.Floor(n) : Math.Ceiling(n);
        double mod = t - Math.Floor(t / 4294967296.0) * 4294967296.0;
        return mod >= 2147483648.0 ? (int)(mod - 4294967296.0) : (int)mod;
    }

    private static uint JsToUint32(double n)
    {
        if (!double.IsFinite(n)) return 0;
        double t = n >= 0 ? Math.Floor(n) : Math.Ceiling(n);
        return (uint)(t - Math.Floor(t / 4294967296.0) * 4294967296.0);
    }

    /// <summary>
    /// ECMA-262 §7.3.21 OrdinaryHasInstance — walks <paramref name="left"/>'s
    /// __proto__ chain looking for a link === <paramref name="ctor"/>.prototype.
    /// A proxy can report a cycle, but acyclic chains may have arbitrary depth.
    /// </summary>
    private bool InstanceOfByPrototype(object? left, ISharpTSCallable ctor)
    {
        if (!IsJsObject(left)) return false;
        object? protoObj = GetPropertyValue(ctor, "prototype");
        if (!IsJsObject(protoObj))
            throw new ThrowException(new SharpTSTypeError("Function has non-object prototype in instanceof check"));
        HashSet<object>? visited = null;
        object? current = left;
        while (current is not (null or SharpTSUndefined))
        {
            current = ObjectBuiltIns.PrototypeOf(this, current);
            if (ReferenceEquals(current, protoObj)) return true;
            if (current is not null && !(visited ??= new(System.Collections.Generic.ReferenceEqualityComparer.Instance)).Add(current))
                break;
        }
        return false;
    }

    /// <summary>
    /// True when <paramref name="value"/> is a guest Object (non-primitive).
    /// The primitives (undefined,
    /// null, boolean, number, string, symbol, bigint) are the only values that
    /// are NOT objects; callables/arrays/typed-arrays/namespaces are all objects.
    /// </summary>
    private static bool IsJsObject(object? value) => value switch
    {
        null => false,                                   // `null instanceof Object` === false
        SharpTSUndefined => false,
        bool or double or int or long or float or decimal or string => false,
        SharpTSSymbol or SharpTSBigInt or System.Numerics.BigInteger => false,
        _ => true,
    };

    private static bool IsBoxedPrimitiveOfType(object? value, string typeTag) =>
        value is SharpTSObject obj
        && obj.HasProperty("__primitiveType")
        && obj.GetProperty("__primitiveType") is string pt
        && pt == typeTag;

    private object EvaluateInstanceof(object? left, object? right)
    {
        if (!IsJsObject(right))
            throw new ThrowException(new SharpTSTypeError("Right-hand side of instanceof is not an object"));
        var handler = GetSymbolPropertyValue(right!, SharpTSSymbol.HasInstance);
        if (handler is not (null or SharpTSUndefined))
        {
            if (handler is not ISharpTSCallable callable
                || handler is SharpTSProxy { IsCallable: false })
                throw new ThrowException(new SharpTSTypeError("Symbol.hasInstance is not a function"));
            return IsTruthy(FunctionBuiltIns.CallWithThis(this, callable, right, [left]));
        }
        // Buffer's callable namespace uses a specialized constructor sentinel.
        if (right is not (ISharpTSCallable or SharpTSBufferConstructor)
            || right is SharpTSProxy { IsCallable: false })
            throw new ThrowException(new SharpTSTypeError("Right-hand side of instanceof is not callable"));

        return OrdinaryHasInstance(left, right);
    }

    // Separate from the handler-aware operator: the inherited intrinsic must
    // not look up that same intrinsic again on its own receiver.
    internal bool OrdinaryHasInstance(object? left, object? right)
    {
        if (right is not (ISharpTSCallable or SharpTSBufferConstructor)
            || right is SharpTSProxy { IsCallable: false })
            return false;

        // Bound functions delegate to their target, including through repeated
        // bindings. Their own prototype property does not participate.
        if (right is BoundFunction bound)
            return IsTruthy(EvaluateInstanceof(left, bound.Target));

        if (!IsJsObject(left)) return false;

        // Namespace-style constructors still require their prototype to occur
        // in the candidate's actual chain. A null-rooted object or callable
        // does not inherit Object.prototype or Function.prototype.
        if (right is SharpTSObjectNamespace or SharpTSFunctionGlobal or SharpTSArrayGlobal)
            return InstanceOfByPrototype(left, (ISharpTSCallable)right);

        // `x instanceof Number/String/Boolean` — the RHS resolves to the namespace
        // singleton. A boxed wrapper produced by `new Number/String/Boolean` has
        // a __primitiveType marker; primitive values (bare doubles, strings, bools)
        // are NOT instances per ECMA-262 §20.3.3.3 / §21.1.3 / §22.1.3.
        if (right is SharpTSNumberNamespace)
            return IsBoxedPrimitiveOfType(left, "Number");
        if (right is SharpTSStringNamespace)
            return IsBoxedPrimitiveOfType(left, "String");
        if (right is SharpTSBooleanNamespace)
            return IsBoxedPrimitiveOfType(left, "Boolean");
        if (right is SharpTSGlobalFunction { Name: BuiltInNames.BigInt })
            return IsBoxedPrimitiveOfType(left, "BigInt");

        // Bare-value constructors for the built-in binary types (ArrayBuffer,
        // SharedArrayBuffer, DataView, typed arrays) are plain ISharpTSCallables,
        // so they carry their own instance predicate (#334).
        if (right is IBuiltInTypeConstructor binaryCtor)
            return binaryCtor.IsInstance(left);

        // Built-in constructor instanceof: val instanceof Map, val instanceof Set, etc.
        if (right is SharpTSBuiltInConstructor ctor)
        {
            return ctor.Name switch
            {
                "Map" => left is SharpTSMap,
                "Set" => left is SharpTSSet,
                "WeakMap" => left is SharpTSWeakMap,
                "WeakSet" => left is SharpTSWeakSet,
                "Date" => left is SharpTSDate,
                "RegExp" => InstanceOfByPrototype(left, ctor),
                "TextEncoder" => left is SharpTSTextEncoder,
                "TextDecoder" => left is SharpTSTextDecoder,
                "Promise" => left is SharpTSPromise || left is System.Threading.Tasks.Task,
                "Buffer" => left is SharpTSBuffer,
                // The AbortSignal global is a namespace-style sentinel (no public
                // constructor) — brand-check the runtime instance type (#246).
                "AbortSignal" => left is SharpTSAbortSignal,
                "AbortController" => left is SharpTSAbortController,
                // A boxed Symbol wrapper (`Object(sym)`) carries the __primitiveType
                // marker; a bare SharpTSSymbol is not a SharpTSObject so stays false,
                // per ECMA-262 OrdinaryHasInstance (#449).
                "Symbol" => IsBoxedPrimitiveOfType(left, "Symbol"),
                _ => false
            };
        }

        // Buffer is registered as a namespace singleton (SharpTSBufferConstructor),
        // not as a SharpTSBuiltInConstructor, so `x instanceof Buffer` lands here
        // with the singleton object on the RHS. Match it explicitly.
        if (right is SharpTSBufferConstructor)
            return left is SharpTSBuffer;

        // Web-streams constructor wrapper singletons (the same values
        // stream/web exports and the ReadableStream/WritableStream/
        // TransformStream globals bind — #208).
        if (right is SharpTSReadableStreamConstructor)
            return left is SharpTSReadableStream;
        if (right is SharpTSWritableStreamConstructor)
            return left is SharpTSWritableStream;
        if (right is SharpTSTransformStreamConstructor)
            return left is SharpTSTransformStream;

        // Constructor-function instanceof (JS `new Func()` pattern).
        // An object is `instanceof Func` when any link in its prototype
        // chain === Func.prototype.
        if (right is SharpTSFunction ctorFn)
            return InstanceOfByPrototype(left, ctorFn);
        // Function expressions (SharpTSArrowFunction with HasOwnThis) work
        // the same way — the test262 RegExp Symbol.split species-* tests
        // install function expressions as their species, and their
        // [[Construct]] result is checked via `instanceof species`.
        if (right is SharpTSArrowFunction arrCtor)
            return InstanceOfByPrototype(left, arrCtor);
        if (right is ISharpTSGeneratorFunctionValue generatorConstructor)
            return InstanceOfByPrototype(left, generatorConstructor);
        if (right is BuiltInMethod { OwnProperties: { } own } intrinsicConstructor
            && own.ContainsKey("prototype"))
            return InstanceOfByPrototype(left, intrinsicConstructor);

        if (right is not SharpTSClass targetClass)
            return InstanceOfByPrototype(left, (ISharpTSCallable)right);

        // Array storage and the nominal class remain intact when a guest changes
        // the instance or class prototype. Membership follows those live links,
        // including for ordinary objects inheriting an Array subclass prototype.
        if (left is SharpTSArray || targetClass is SharpTSArrayClass)
            return InstanceOfByPrototype(left, targetClass);

        // Standard path: SharpTSInstance — walk the class chain
        if (left is SharpTSInstance instance)
        {
            if (instance.UsesDynamicPrototypeChain)
                return InstanceOfByPrototype(left, targetClass);
            SharpTSClass? current = instance.GetClass();
            while (current != null)
            {
                if (ReferenceEquals(current, targetClass)) return true;
                current = current.Superclass;
            }
            return false;
        }

        // Promise subclass instances (#242): real SharpTSPromises carrying a
        // guest class — walk its chain (`p instanceof Promise` is handled by
        // the SharpTSBuiltInConstructor arm above via `left is SharpTSPromise`).
        if (left is SharpTSPromiseSubclassInstance subclassPromise)
        {
            SharpTSClass? current = subclassPromise.Klass;
            while (current != null)
            {
                if (ReferenceEquals(current, targetClass)) return true;
                current = current.Superclass;
            }
            return false;
        }

        // Legacy path: SharpTSError instances created via BuiltInConstructorFactory
        // (not SharpTSInstance, but should still pass instanceof Error/TypeError/etc.)
        if (left is SharpTSError error && targetClass is SharpTSErrorClass)
        {
            // Walk the error type hierarchy: TypeError extends Error, etc.
            var errorName = error.ErrorTypeName; // e.g. "TypeError"
            var targetName = targetClass.Name; // e.g. "Error"
            if (errorName == targetName) return true;
            // All built-in error subtypes extend Error
            if (targetName == "Error") return true;
            return false;
        }

        return false;
    }

    /// <summary>
    /// Evaluates a logical operator expression (AND/OR) with short-circuit evaluation.
    /// Uses RuntimeValue throughout to avoid boxing on the fast path.
    /// </summary>
    private RuntimeValue EvaluateLogical(Expr.Logical logical)
    {
        var left = EvaluateRV(logical.Left);
        if (logical.Operator.Type == TokenType.OR_OR)
            return IsTruthy(left) ? left : EvaluateRV(logical.Right);
        return !IsTruthy(left) ? left : EvaluateRV(logical.Right);
    }

    /// <summary>
    /// Evaluates the nullish coalescing operator (<c>??</c>).
    /// Uses RuntimeValue throughout — IsNullish check avoids boxing.
    /// </summary>
    private RuntimeValue EvaluateNullishCoalescing(Expr.NullishCoalescing nc)
    {
        var left = EvaluateRV(nc.Left);
        return left.IsNullish ? EvaluateRV(nc.Right) : left;
    }

    /// <summary>
    /// Evaluates a ternary conditional expression (<c>?:</c>).
    /// Uses RuntimeValue — IsTruthy check on condition avoids boxing.
    /// </summary>
    private RuntimeValue EvaluateTernary(Expr.Ternary ternary)
    {
        var condition = EvaluateRV(ternary.Condition);
        return IsTruthy(condition) ? EvaluateRV(ternary.ThenBranch) : EvaluateRV(ternary.ElseBranch);
    }

    // ===================== Async Core Methods =====================

    /// <summary>
    /// Async version of logical operation core logic.
    /// Uses lazy evaluation via Func delegate to preserve short-circuit semantics.
    /// </summary>
    private async ValueTask<RuntimeValue> EvaluateLogicalCoreAsync(
        TokenType op,
        ValueTask<RuntimeValue> leftTask,
        Func<ValueTask<RuntimeValue>> evaluateRightAsync)
    {
        var left = await leftTask;
        if (op == TokenType.OR_OR)
            return IsTruthy(left) ? left : await evaluateRightAsync();
        return !IsTruthy(left) ? left : await evaluateRightAsync();
    }

    /// <summary>
    /// Async version of nullish coalescing core logic.
    /// Uses lazy evaluation via Func delegate to preserve short-circuit semantics.
    /// </summary>
    private async ValueTask<RuntimeValue> EvaluateNullishCoalescingCoreAsync(
        ValueTask<RuntimeValue> leftTask,
        Func<ValueTask<RuntimeValue>> evaluateRightAsync)
    {
        var left = await leftTask;
        return left.IsNullish
            ? await evaluateRightAsync()
            : left;
    }

    /// <summary>
    /// Async version of ternary operation core logic.
    /// Uses lazy evaluation via Func delegates to ensure only one branch is evaluated.
    /// </summary>
    private async ValueTask<RuntimeValue> EvaluateTernaryCoreAsync(
        ValueTask<RuntimeValue> conditionTask,
        Func<ValueTask<RuntimeValue>> evalThenAsync,
        Func<ValueTask<RuntimeValue>> evalElseAsync)
    {
        var condition = await conditionTask;
        return IsTruthy(condition)
            ? await evalThenAsync()
            : await evalElseAsync();
    }

    /// <summary>
    /// RuntimeValue-native compound operator — avoids boxing for numeric operations.
    /// Supports arithmetic (+=, -=, *=, /=, %=) and bitwise (&amp;=, |=, ^=, &lt;&lt;=, &gt;&gt;=, &gt;&gt;&gt;=)
    /// compound operators; string concatenation is handled for +=.
    /// </summary>
    private RuntimeValue ApplyCompoundOperatorRV(TokenType op, RuntimeValue left, RuntimeValue right)
    {
        if (op == TokenType.PLUS_EQUAL && left.IsString && right.IsString)
            return RuntimeValue.ConcatStrings(left, right);
        TokenType binaryToken = DotNetOperatorResolver.GetBinaryTokenForCompound(op)
            ?? throw new InterpreterException($"Unknown compound operator: {op}");
        if ((left.IsObject || right.IsObject) && TryEvaluateDotNetBinary(
                binaryToken, left.ToObject(), right.ToObject(), out var clrResult))
        {
            return clrResult;
        }

        return EvaluateNumericBinaryRV(binaryToken, left, right);
    }

    // Both binary and compound arithmetic use the same ordered conversions.
    // Addition first reduces both operands with the default hint; all other
    // numeric operators complete left ToNumeric before starting the right.
    private RuntimeValue EvaluateNumericBinaryRV(TokenType op, RuntimeValue left, RuntimeValue right)
    {
        if (!left.IsNumber || !right.IsNumber)
        {
            if (op == TokenType.PLUS)
            {
                // Addition reduces both operands with the default hint before
                // deciding whether to concatenate or perform numeric addition.
                object? leftPrimitive = ToPrimitive(left.ToObject(), PrimitiveHint.Default);
                object? rightPrimitive = ToPrimitive(right.ToObject(), PrimitiveHint.Default);
                if (leftPrimitive is string || rightPrimitive is string
                    || IsObjectLike(leftPrimitive) || IsObjectLike(rightPrimitive))
                    return RuntimeValue.FromBoxed(EvaluatePlus(leftPrimitive, rightPrimitive));
                left = RuntimeValue.FromBoxed(leftPrimitive);
                right = RuntimeValue.FromBoxed(rightPrimitive);
            }

            // ToNumeric must finish on the left before converting the right:
            // a left-hand Symbol failure must not invoke a right-hand hook.
            left = ToNumericRV(left);
            right = ToNumericRV(right);
            if (left.IsBigInt || right.IsBigInt)
            {
                if (!left.IsBigInt || !right.IsBigInt)
                    throw new ThrowException(new SharpTSTypeError(
                        "Cannot mix BigInt and other types in operations"));
                if (op == TokenType.GREATER_GREATER_GREATER)
                    throw new ThrowException(new SharpTSTypeError(
                        "BigInts have no unsigned right shift"));
                if (op == TokenType.STAR_STAR && right.AsBigInt().Value.Sign < 0)
                    throw new ThrowException(new SharpTSRangeError("BigInt exponent must be non-negative"));
                try
                {
                    return BigIntOperatorHelper.EvaluateBinaryRV(
                        op, left.AsBigInt().Value, right.AsBigInt().Value);
                }
                catch (DivideByZeroException)
                {
                    throw new ThrowException(new SharpTSRangeError("Division by zero"));
                }
            }
        }

        // Fast path: both Number primitives.
        if (left.IsNumber && right.IsNumber)
        {
            double l = left.AsNumberUnsafe(), r = right.AsNumberUnsafe();
            return op switch
            {
                TokenType.PLUS => RuntimeValue.FromNumber(l + r),
                TokenType.MINUS => RuntimeValue.FromNumber(l - r),
                TokenType.STAR => RuntimeValue.FromNumber(l * r),
                TokenType.SLASH => RuntimeValue.FromNumber(l / r),
                TokenType.PERCENT => RuntimeValue.FromNumber(l % r),
                TokenType.STAR_STAR => RuntimeValue.FromNumber(Math.Pow(l, r)),
                TokenType.AMPERSAND => RuntimeValue.FromNumber(JsToInt32(l) & JsToInt32(r)),
                TokenType.PIPE => RuntimeValue.FromNumber(JsToInt32(l) | JsToInt32(r)),
                TokenType.CARET => RuntimeValue.FromNumber(JsToInt32(l) ^ JsToInt32(r)),
                TokenType.LESS_LESS => RuntimeValue.FromNumber(JsToInt32(l) << (JsToInt32(r) & 0x1F)),
                TokenType.GREATER_GREATER => RuntimeValue.FromNumber(JsToInt32(l) >> (JsToInt32(r) & 0x1F)),
                TokenType.GREATER_GREATER_GREATER => RuntimeValue.FromNumber(JsToUint32(l) >> (JsToInt32(r) & 0x1F)),
                _ => throw new InterpreterException($"Unknown numeric operator: {op}")
            };
        }

        throw new InterpreterException($"Unknown numeric operator: {op}");
    }

    private RuntimeValue ToNumericRV(RuntimeValue value)
    {
        if (value.IsNumber || value.IsBigInt) return value;
        object? primitive = ToPrimitive(value.ToObject(), PrimitiveHint.Number);
        return primitive is SharpTSBigInt bigint
            ? RuntimeValue.FromBigInt(bigint)
            : RuntimeValue.FromNumber(CoerceToNumber(primitive));
    }

    // ===================== Shared Builder Helpers =====================

    /// <summary>
    /// Builds a SharpTSArray from evaluated elements, handling spread elements.
    /// Shared between sync and async array evaluation paths.
    /// </summary>
    /// <param name="evaluatedElements">Tuples of (isSpread, evaluatedValue).</param>
    /// <returns>A new SharpTSArray containing all elements.</returns>
    private SharpTSArray BuildArrayFromElements(IEnumerable<(bool isSpread, object? value)> evaluatedElements)
    {
        List<object?> elements = [];
        foreach (var (isSpread, value) in evaluatedElements)
        {
            if (isSpread)
            {
                // Use GetIterableElements to support custom iterables with Symbol.iterator
                elements.AddRange(GetIterableElements(value));
            }
            else
            {
                elements.Add(value);
            }
        }
        return new SharpTSArray(elements) { IntrinsicPrototype = GetArrayPrototype() };
    }

    /// <summary>
    /// Builds a SharpTSObject from evaluated properties.
    /// Shared between sync and async object evaluation paths.
    /// </summary>
    /// <param name="stringFields">String-keyed properties.</param>
    /// <param name="symbolFields">Symbol-keyed properties.</param>
    /// <returns>A new SharpTSObject with all properties set.</returns>
    private static SharpTSObject BuildObjectFromFields(
        Dictionary<string, object?> stringFields,
        Dictionary<SharpTSSymbol, object?>? symbolFields)
    {
        var result = new SharpTSObject(stringFields);
        if (symbolFields is null)
            return result;

        foreach (var (sym, val) in symbolFields)
        {
            result.SetBySymbol(sym, val);
        }
        return result;
    }

    // Complete ToString before the next substitution is evaluated. In
    // particular, a hook returning a Symbol must abort the template here.
    private string TemplateSubstitution(object? value)
    {
        var primitive = ToPrimitive(value, PrimitiveHint.String);
        ThrowIfSymbolStringCoercion(primitive);
        return Stringify(primitive);
    }

    /// <summary>
    /// Builds a template literal string from strings and evaluated expressions.
    /// Shared between sync and async template literal evaluation paths.
    /// </summary>
    /// <param name="strings">The static string parts of the template.</param>
    /// <param name="evaluatedExprs">The evaluated expression values.</param>
    /// <returns>The interpolated string result.</returns>
    private static string BuildTemplateLiteralString(IReadOnlyList<string> strings, IReadOnlyList<string> evaluatedExprs)
    {
        var result = new System.Text.StringBuilder();
        for (int i = 0; i < strings.Count; i++)
        {
            result.Append(strings[i]);
            if (i < evaluatedExprs.Count)
                result.Append(evaluatedExprs[i]);
        }
        return result.ToString();
    }
}
