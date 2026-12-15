using System.Reflection.Emit;
using SharpTS.Compilation.Emitters;
using SharpTS.Parsing;
using SharpTS.Runtime.BuiltIns;

namespace SharpTS.Compilation.CallHandlers;

/// <summary>
/// Handles super() and super.constructor() calls in derived class constructors.
/// Resolves the parent constructor from class declarations or class expressions.
/// </summary>
public class SuperConstructorHandler : ICallHandler
{
    public int Priority => 10; // Highest priority — must run before other handlers

    public bool TryHandle(IEmitterContext emitter, Expr.Call call)
    {
        // Must be super() or super.constructor()
        if (call.Callee is not Expr.Super superExpr)
            return false;
        if (superExpr.Method != null && superExpr.Method.Lexeme != "constructor")
            return false;

        var ctx = emitter.Context;
        if (TryEmitLexicalReceiverConstruction(emitter, call)) return true;
        bool intrinsicArray = ctx.IsRuntimeReceiverInitializer
            && ctx.CurrentClassBuilder?.BaseType == ctx.Runtime!.ArrayStorage.Type
            && ctx.CurrentClassExpr is { } arrayExpression
            && ctx.LexicalSuperElementInitializers?.ContainsKey(arrayExpression) == true;
        bool liveParent = ctx.IsRuntimeReceiverInitializer
            && (intrinsicArray || ctx.RuntimeFeatures?.UsesClassPrototypeMutation != false);
        if (ctx.ConstructorSuperBound is { } bound)
        {
            var first = emitter.IL.DefineLabel();
            if (ctx.ClassConstructorThisCell is { } sharedThis)
            {
                emitter.IL.Emit(OpCodes.Ldloc, sharedThis);
                emitter.IL.Emit(OpCodes.Ldc_I4_0); emitter.IL.Emit(OpCodes.Ldelem_Ref);
                emitter.IL.Emit(OpCodes.Isinst, ctx.Runtime!.Sentinels.UndefinedType);
                emitter.IL.Emit(OpCodes.Brtrue, first);
            }
            else
            {
                emitter.IL.Emit(OpCodes.Ldloc, bound);
                emitter.IL.Emit(OpCodes.Brfalse, first);
            }
            // A second super still constructs its own parent object and runs
            // its effects before BindThisValue rejects the already-bound this.
            if (ctx.ClassDefinitionParameterIndex is { } classDefinition)
            {
                emitter.IL.Emit(OpCodes.Ldarg, classDefinition);
                emitter.IL.Emit(OpCodes.Call, liveParent
                    ? ctx.Runtime!.ObjectPrototypes.GetPrototypeOf : ctx.Runtime!.ClassDefinitions.GetParent);
            }
            else if (ctx.CurrentSuperclassName == "Promise")
            {
                emitter.IL.Emit(OpCodes.Ldtoken, ctx.Types.TaskOfObject);
                emitter.IL.Emit(OpCodes.Call, ctx.Types.TypeGetTypeFromHandle);
            }
            else
            {
                emitter.IL.Emit(OpCodes.Ldtoken, ctx.CurrentClassBuilder!);
                emitter.IL.Emit(OpCodes.Call, ctx.Types.TypeGetTypeFromHandle);
                emitter.IL.Emit(OpCodes.Call, ctx.Runtime!.ObjectPrototypes.GetPrototypeOf);
            }
            ConstructorReceiverEmitter.CloseNominalSuperTarget(emitter.IL, ctx);
            emitter.EmitArgsArrayWithSpread(call.Arguments);
            if (ctx.NewTargetParameterIndex is { } newTarget) emitter.IL.Emit(OpCodes.Ldarg, newTarget);
            else
            {
                emitter.IL.Emit(OpCodes.Ldtoken, ctx.CurrentClassBuilder!);
                emitter.IL.Emit(OpCodes.Call, ctx.Types.TypeGetTypeFromHandle);
            }
            emitter.IL.Emit(OpCodes.Call, ctx.Runtime!.DynamicConstruction.ConstructWithNewTarget);
            emitter.IL.Emit(OpCodes.Pop);
            GuestErrorEmitter.ThrowError(emitter.IL, ctx.Runtime.Errors.CreateException,
                ctx.Runtime.Errors.ReferenceErrorConstructor, "Super constructor may only be called once");
            emitter.IL.MarkLabel(first);
        }
        if (ctx.IsRuntimeReceiverInitializer && ctx.ClassDefinitionParameterIndex is { } definitionParameter)
        {
            emitter.IL.Emit(OpCodes.Ldarg, definitionParameter);
            emitter.IL.Emit(OpCodes.Call, liveParent
                ? ctx.Runtime!.ObjectPrototypes.GetPrototypeOf : ctx.Runtime!.ClassDefinitions.GetParent);
            if (liveParent) ConstructorReceiverEmitter.CloseNominalSuperTarget(emitter.IL, ctx);
            if (!liveParent) emitter.IL.Emit(OpCodes.Ldarg_0);
            emitter.EmitArgsArrayWithSpread(call.Arguments);
            if (ctx.NewTargetParameterIndex is { } targetIndex) emitter.IL.Emit(OpCodes.Ldarg, targetIndex);
            else emitter.IL.Emit(OpCodes.Ldsfld, ctx.Runtime.Sentinels.UndefinedInstance);
            emitter.IL.Emit(OpCodes.Call, liveParent
                ? ctx.Runtime.DynamicConstruction.ConstructWithNewTarget : ctx.Runtime.ClassDefinitions.InitializeReceiver);
            // Argument evaluation or the parent body can invoke a lexical super
            // before this call completes. Keep that earlier receiver binding.
            var receiver = emitter.IL.DeclareLocal(ctx.Types.Object);
            emitter.IL.Emit(OpCodes.Stloc, receiver);
            EmitRequireUnboundThis(emitter.IL, ctx, ctx.ClassConstructorThisCell!);
            if (ctx.ConstructorSuperBound is { } completed)
            {
                emitter.IL.Emit(OpCodes.Ldc_I4_1);
                emitter.IL.Emit(OpCodes.Stloc, completed);
            }
            emitter.IL.Emit(OpCodes.Ldloc, receiver);
            emitter.IL.Emit(OpCodes.Stloc, ctx.ClassConstructorReceiver!);
            emitter.IL.Emit(OpCodes.Ldloc, ctx.ClassConstructorThisCell!);
            emitter.IL.Emit(OpCodes.Ldc_I4_0);
            emitter.IL.Emit(OpCodes.Ldloc, ctx.ClassConstructorReceiver!);
            emitter.IL.Emit(OpCodes.Stelem_Ref);
            ctx.EmitConstructorOwnElements?.Invoke();
            emitter.IL.Emit(OpCodes.Ldloc, ctx.ClassConstructorReceiver!);
            emitter.SetStackUnknown();
            return true;
        }

        // The emitted base is chosen from checked declaration identity. Prefer its
        // expression-owned constructor before any same-named lexical declaration.
        if (ctx.CurrentClassExpr != null && ctx.CurrentClassBuilder?.BaseType is { } baseType &&
            ctx.ClassExprConstructors != null)
        {
            var baseDefinition = baseType.IsConstructedGenericType
                ? baseType.GetGenericTypeDefinition() : baseType;
            var expressionCtor = ctx.ClassExprConstructors.Values.FirstOrDefault(
                candidate => candidate.DeclaringType == baseDefinition);
            if (expressionCtor != null)
            {
                EmitSuperCtorCall(emitter, expressionCtor, call.Arguments);
                return true;
            }
        }

        // Try class declaration constructors first
        var parentCtor = ctx.CurrentSuperclassName != null
            ? ctx.ClassRegistry?.GetConstructorByQualifiedName(ctx.ResolveClassName(ctx.CurrentSuperclassName))
            : null;
        if (parentCtor != null)
        {
            EmitSuperCtorCall(emitter, parentCtor, call.Arguments);
            return true;
        }

        // Try built-in Error type constructors
        if (ctx.CurrentSuperclassName != null && BuiltInNames.IsErrorTypeName(ctx.CurrentSuperclassName))
        {
            EmitSuperErrorCtorCall(emitter, call.Arguments, ctx.CurrentSuperclassName);
            CompleteConstructorSuper(emitter);
            return true;
        }

        // Built-in Array (#233): chain to $Array's ctor-args constructor,
        // which applies ECMA-262 Array(...) semantics (single numeric arg
        // sets the length; otherwise args become elements). Only reached when
        // no user class claimed the name via ClassRegistry above.
        if (ctx.CurrentSuperclassName == "Array" && ctx.Runtime?.ArrayStorage.CtorFromCtorArgs != null)
        {
            EmitSuperArrayCtorCall(emitter, call.Arguments);
            CompleteConstructorSuper(emitter);
            return true;
        }

        // Built-in Promise (#242): run the executor through
        // PromiseFromExecutor and chain the resulting Task<object?> to
        // $Promise's constructor.
        if (ctx.CurrentSuperclassName == "Promise" && ctx.Runtime?.Promise is not null)
        {
            EmitSuperPromiseCtorCall(emitter, call.Arguments);
            CompleteConstructorSuper(emitter);
            return true;
        }

        // `class Derived extends class {} { constructor() { super(); } }` has no
        // identifier to resolve through ClassRegistry. The emitted CLR class derives
        // directly from Object and its constructor prologue has already chained to
        // Object..ctor (the CLR verifier cannot accept a conditional/finally-only base
        // call). Preserve argument side effects here, then produce super()'s undefined.
        if (ctx.CurrentSuperclassIsAnonymousEmptyClass)
        {
            foreach (var argument in call.Arguments)
            {
                emitter.EmitExpression(argument);
                emitter.EmitBoxIfNeeded(argument);
                emitter.IL.Emit(OpCodes.Pop);
            }
            CompleteConstructorSuper(emitter);
            emitter.SetStackUnknown();
            return true;
        }

        // Try class expression constructors
        if (ctx.CurrentClassExpr != null &&
            ctx.ClassExprSuperclass?.TryGetValue(ctx.CurrentClassExpr, out var superclassName) == true &&
            superclassName != null)
        {
            ConstructorBuilder? parentExprCtor = null;

            // Check class expression constructors using VarToClassExpr mapping
            if (ctx.VarToClassExpr != null &&
                ctx.VarToClassExpr.TryGetValue(superclassName, out var parentClassExpr) &&
                ctx.ClassExprConstructors != null &&
                ctx.ClassExprConstructors.TryGetValue(parentClassExpr, out var exprCtor))
            {
                parentExprCtor = exprCtor;
            }

            // If not found in class expressions, try class declarations
            parentExprCtor ??= ctx.ClassRegistry?.GetConstructorByQualifiedName(superclassName);

            if (parentExprCtor != null)
            {
                EmitSuperCtorCall(emitter, parentExprCtor, call.Arguments);
                return true;
            }
        }

        return false;
    }

    private static bool TryEmitLexicalReceiverConstruction(IEmitterContext emitter, Expr.Call call)
    {
        var ctx = emitter.Context;
        var captures = emitter is AsyncArrowMoveNextEmitter arrow
            ? arrow.StandaloneCaptureFields : ctx.CapturedFields;
        // Bind the shared receiver, then run the same class-owned element
        // operation used by direct super.
        if (!ctx.CapturesConstructorThisCell || ctx.CurrentClassExpr is not { } expression
            || captures?.TryGetValue("this", out var thisCell) != true
            || !captures.TryGetValue(CompilationContext.SuperOwnerCaptureName, out var owner)
            || !captures.TryGetValue(CompilationContext.NewTargetCaptureName, out var newTarget))
            return false;
        MethodBuilder? elements = null;
        if ((expression.Fields.Any(field => !field.IsStatic && !field.IsDeclare)
                || expression.AutoAccessors?.Any(accessor => !accessor.IsStatic) == true
                || expression.Methods.Any(method => !method.IsStatic && method.IsPrivate)
                || expression.Accessors?.Any(accessor => !accessor.IsStatic && accessor.Name.Type == TokenType.PRIVATE_IDENTIFIER) == true)
            && ctx.LexicalSuperElementInitializers?.TryGetValue(expression, out elements) != true)
            return false;

        var il = emitter.IL;
        var result = il.DeclareLocal(ctx.Types.Object);
        var cell = il.DeclareLocal(ctx.Types.ObjectArray);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, owner);
        il.Emit(OpCodes.Call, ctx.Runtime!.ObjectPrototypes.GetPrototypeOf);
        var closedOwner = elements?.DeclaringType?.IsGenericTypeDefinition == true
            ? ctx.ClassExprFactories![expression].Template : null;
        if (closedOwner != null)
            ConstructorReceiverEmitter.CloseNominalSuperTarget(il, ctx, closedOwner.BaseType);
        var parent = emitter.ArgsContainSuspension(call.Arguments) ? emitter.SpillStackToObjectLocal() : null;
        emitter.EmitArgsArrayWithSpread(call.Arguments);
        if (parent != null)
        {
            var arguments = il.DeclareLocal(ctx.Types.ObjectArray);
            il.Emit(OpCodes.Stloc, arguments);
            il.Emit(OpCodes.Ldloc, parent);
            il.Emit(OpCodes.Ldloc, arguments);
        }
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, newTarget);
        il.Emit(OpCodes.Call, ctx.Runtime.DynamicConstruction.ConstructWithNewTarget);
        il.Emit(OpCodes.Stloc, result);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, thisCell!);
        il.Emit(OpCodes.Castclass, ctx.Types.ObjectArray); il.Emit(OpCodes.Stloc, cell);
        EmitRequireUnboundThis(il, ctx, cell);
        il.Emit(OpCodes.Ldloc, cell); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Stelem_Ref);
        if (elements != null)
        {
            il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, owner);
            il.Emit(OpCodes.Ldloc, cell);
            var parameters = expression.Methods.FirstOrDefault(method =>
                !method.IsStatic && method.Name.Lexeme == "constructor")?.Parameters
                .Where(parameter => parameter.IsParameterProperty).ToList() ?? [];
            if (parameters.Count == 0) il.Emit(OpCodes.Ldnull);
            else
            {
                il.Emit(OpCodes.Ldc_I4, parameters.Count); il.Emit(OpCodes.Newarr, ctx.Types.Object);
                for (int index = 0; index < parameters.Count; index++)
                {
                    il.Emit(OpCodes.Dup); il.Emit(OpCodes.Ldc_I4, index);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, captures[CompilationContext.ConstructorParameterCaptureName(parameters[index].Name.Lexeme)]);
                    il.Emit(OpCodes.Stelem_Ref);
                }
            }
            // Class-expression factories execute on the canonical closed CLR
            // owner. The arrow's display class has no owner type parameters.
            var target = closedOwner == null ? elements : EmitterTypeHelpers.ResolveMethod(closedOwner, elements);
            il.Emit(OpCodes.Call, target);
        }
        il.Emit(OpCodes.Ldloc, result);
        emitter.SetStackUnknown();
        return true;
    }

    private static void EmitRequireUnboundThis(ILGenerator il, CompilationContext context, LocalBuilder cell)
    {
        var unbound = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, cell);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Isinst, context.Runtime!.Sentinels.UndefinedType);
        il.Emit(OpCodes.Brtrue, unbound);
        GuestErrorEmitter.ThrowError(il, context.Runtime.Errors.CreateException,
            context.Runtime.Errors.ReferenceErrorConstructor, "Super constructor may only be called once");
        il.MarkLabel(unbound);
    }

    // The receiver is on the stack. Implicit constructors forward the three
    // native argument slots. Explicit super calls have already expanded spreads.
    internal static void EmitAggregateErrorBaseCall(ILGenerator il, EmittedErrorRuntime errors, LocalBuilder? values = null)
    {
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Call, errors.AggregateErrorConstructor);
        il.Emit(OpCodes.Ldarg_0);
        if (values != null)
            il.Emit(OpCodes.Ldloc, values);
        else
        {
            il.Emit(OpCodes.Ldc_I4_3);
            il.Emit(OpCodes.Newarr, typeof(object));
            for (int i = 0; i < 3; i++)
            {
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4, i);
                il.Emit(OpCodes.Ldarg, i + 1);
                il.Emit(OpCodes.Stelem_Ref);
            }
        }
        il.Emit(OpCodes.Call, errors.InitializeAggregateError);
    }

    /// <summary>
    /// Emits a super() call that chains to a built-in Error constructor.
    /// The emitted $Error/$TypeError etc. constructors take (string? message).
    /// </summary>
    private static void EmitSuperErrorCtorCall(IEmitterContext emitter, List<Expr> arguments, string errorTypeName)
    {
        var il = emitter.IL;
        var ctx = emitter.Context;

        if (errorTypeName == "AggregateError")
        {
            var values = il.DeclareLocal(ctx.Types.ObjectArray);
            emitter.EmitArgsArrayWithSpread(arguments);
            il.Emit(OpCodes.Stloc, values);
            il.Emit(OpCodes.Ldarg_0);
            EmitAggregateErrorBaseCall(il, ctx.Runtime!.Errors, values);
            return;
        }

        // Resolve the parent constructor from the emitted error types
        var baseType = ctx.CurrentClassBuilder?.BaseType;
        if (baseType == null)
        {
            il.Emit(OpCodes.Ldnull);
            emitter.SetStackUnknown();
            return;
        }

        // Find the single-param (string? message) constructor on the error base type
        var ctorParams = new[] { typeof(string) };
        var baseCtor = ctx.Types.TryGetConstructor(baseType, ctorParams);

        if (baseCtor == null)
        {
            // Fallback: try the (string name, string? message) constructor on $Error
            ctorParams = [typeof(string), typeof(string)];
            baseCtor = ctx.Types.TryGetConstructor(baseType, ctorParams);
        }

        if (baseCtor == null)
        {
            il.Emit(OpCodes.Ldnull);
            emitter.SetStackUnknown();
            return;
        }

        var messageLocal = il.DeclareLocal(typeof(string));
        var hasMessageLocal = il.DeclareLocal(typeof(bool));
        if (arguments.Count > 0)
        {
            var rawMessageLocal = il.DeclareLocal(typeof(object));
            emitter.EmitExpression(arguments[0]);
            emitter.EmitBoxIfNeeded(arguments[0]);
            il.Emit(OpCodes.Stloc, rawMessageLocal);

            var convertMessageLabel = il.DefineLabel();
            var haveMessageLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, rawMessageLocal);
            il.Emit(OpCodes.Isinst, ctx.Runtime!.Sentinels.UndefinedType);
            il.Emit(OpCodes.Brfalse, convertMessageLabel);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, hasMessageLocal);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Br, haveMessageLabel);
            il.MarkLabel(convertMessageLabel);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stloc, hasMessageLocal);
            il.Emit(OpCodes.Ldloc, rawMessageLocal);
            il.Emit(OpCodes.Call, ctx.Runtime.StringCoercion.ToJsString);
            il.MarkLabel(haveMessageLabel);
            il.Emit(OpCodes.Stloc, messageLocal);
        }

        il.Emit(OpCodes.Ldarg_0); // this

        if (baseCtor.GetParameters().Length == 1)
        {
            // (string? message) constructor
            il.Emit(OpCodes.Ldloc, messageLocal);
        }
        else
        {
            // (string name, string? message) constructor
            il.Emit(OpCodes.Ldstr, errorTypeName);
            il.Emit(OpCodes.Ldloc, messageLocal);
        }

        il.Emit(OpCodes.Call, baseCtor);

        var skipMessageDescriptorLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, hasMessageLocal);
        il.Emit(OpCodes.Brfalse, skipMessageDescriptorLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, messageLocal);
        il.Emit(OpCodes.Call, ctx.Runtime!.Errors.DefineMessageProperty);
        il.MarkLabel(skipMessageDescriptorLabel);

    }

    /// <summary>
    /// Emits a super(...) call that chains to $Array's ctor-args constructor:
    /// builds an object[] from the evaluated arguments and calls
    /// $Array(object?[] ctorArgs).
    /// </summary>
    private static void EmitSuperArrayCtorCall(IEmitterContext emitter, List<Expr> arguments)
    {
        var il = emitter.IL;
        var ctx = emitter.Context;

        il.Emit(OpCodes.Ldarg_0); // this
        il.Emit(OpCodes.Ldc_I4, arguments.Count);
        il.Emit(OpCodes.Newarr, typeof(object));
        for (int i = 0; i < arguments.Count; i++)
        {
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4, i);
            emitter.EmitExpression(arguments[i]);
            emitter.EmitBoxIfNeeded(arguments[i]);
            il.Emit(OpCodes.Stelem_Ref);
        }
        il.Emit(OpCodes.Call, ctx.Runtime!.ArrayStorage.CtorFromCtorArgs);

    }

    /// <summary>
    /// Emits a super(executor) call that chains to $Promise's constructor:
    /// PromiseFromExecutor(executor) produces the Task&lt;object?&gt; the base
    /// wraps. PromiseFromExecutor also adopts a raw Task passed in place of
    /// an executor — that's how derived-promise construction (inherited
    /// statics, subclass-typed then results) reuses this same constructor.
    /// </summary>
    private static void EmitSuperPromiseCtorCall(IEmitterContext emitter, List<Expr> arguments)
    {
        var il = emitter.IL;
        var ctx = emitter.Context;

        il.Emit(OpCodes.Ldarg_0); // this
        if (arguments.Count > 0)
        {
            emitter.EmitExpression(arguments[0]);
            emitter.EmitBoxIfNeeded(arguments[0]);
        }
        else
        {
            il.Emit(OpCodes.Ldnull);
        }
        il.Emit(OpCodes.Call, ctx.Runtime!.RequirePromise().FromExecutor);
        il.Emit(OpCodes.Call, ctx.Runtime!.RequirePromise().Ctor);

    }

    private static void EmitSuperCtorCall(IEmitterContext emitter, ConstructorBuilder parentCtor, List<Expr> arguments)
    {
        var il = emitter.IL;
        var ctx = emitter.Context;

        il.Emit(OpCodes.Ldarg_0);
        // Reuse ordinary statically-resolved method argument lowering. Besides
        // evaluating and discarding surplus values safely, it publishes the
        // exact caller list when the base constructor binds `arguments`.
        var parentParameters = parentCtor.GetParameters();
        if (ctx.CurrentClassExpr is { } expression
            && ctx.ClassExprDefinitionFields?.TryGetValue(expression, out var definitionField) == true
            && parentParameters.LastOrDefault()?.ParameterType == ctx.Runtime!.ClassDefinitions.Type)
        {
            // The trailing definition is metadata, never a guest argument slot.
            // Keep parentCtor's identity so its raw arguments snapshot is published.
            emitter.EmitStaticCallArguments(arguments, parentCtor, parentParameters[..^1]);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, EmitterTypeHelpers.SelfFieldReference(definitionField));
            il.Emit(OpCodes.Castclass, ctx.Runtime.ClassDefinitions.Type);
            il.Emit(OpCodes.Ldfld, ctx.Runtime.ClassDefinitions.Parent);
            il.Emit(OpCodes.Isinst, ctx.Runtime.ClassDefinitions.Type);
        }
        else
            emitter.EmitStaticCallArguments(arguments, parentCtor, parentParameters);

        var bodyConstructor = ctx.NewTargetConstructorBodies?.GetValueOrDefault(parentCtor) ?? parentCtor;
        if (bodyConstructor != parentCtor)
        {
            if (ctx.NewTargetParameterIndex is { } index) il.Emit(OpCodes.Ldarg, index);
            else il.Emit(OpCodes.Ldsfld, ctx.Runtime!.Sentinels.UndefinedInstance);
        }
        System.Reflection.ConstructorInfo ctorToCall = bodyConstructor;
        Type? baseType = ctx.CurrentClassBuilder?.BaseType;
        if (baseType != null && baseType.IsGenericType && baseType.IsConstructedGenericType)
            ctorToCall = EmitterTypeHelpers.ResolveConstructor(baseType, bodyConstructor);

        il.Emit(OpCodes.Call, ctorToCall);
        CompleteConstructorSuper(emitter);
    }

    private static void CompleteConstructorSuper(IEmitterContext emitter)
    {
        var ctx = emitter.Context;
        if (ctx.ConstructorSuperBound is { } bound)
        {
            emitter.IL.Emit(OpCodes.Ldc_I4_1);
            emitter.IL.Emit(OpCodes.Stloc, bound);
        }
        if (ctx.ClassConstructorReceiver != null)
        {
            emitter.IL.Emit(OpCodes.Ldarg_0);
            emitter.IL.Emit(OpCodes.Call, ctx.Runtime!.DynamicConstruction.ResolveClassReturn);
            emitter.IL.Emit(OpCodes.Stloc, ctx.ClassConstructorReceiver);
            if (ctx.ClassConstructorThisCell is { } cell)
            {
                emitter.IL.Emit(OpCodes.Ldloc, cell);
                emitter.IL.Emit(OpCodes.Ldc_I4_0);
                emitter.IL.Emit(OpCodes.Ldloc, ctx.ClassConstructorReceiver);
                emitter.IL.Emit(OpCodes.Stelem_Ref);
            }
        }
        ctx.EmitConstructorOwnElements?.Invoke();
        if (ctx.ClassConstructorReceiver is { } receiver) emitter.IL.Emit(OpCodes.Ldloc, receiver);
        else emitter.IL.Emit(OpCodes.Ldarg_0);
        emitter.SetStackUnknown();
    }
}
