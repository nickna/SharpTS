using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Parsing;
using SharpTS.TypeSystem;
using TypeInfo = SharpTS.TypeSystem.TypeInfo;

namespace SharpTS.Compilation;

internal sealed partial class PromiseObserverBindings
{
    internal MethodBuilder? AppendContract { get; private set; }
    internal List<(Stmt.Function Function, Expr.Variable Log)> NamedAppends { get; } = [];

    // The field loop discards the result. Returning the new length, returning
    // the assigned reference and discarding either one have the same effect.
    private static Expr.Variable? AppendLog(TypeMap types, Stmt.Parameter parameter,
        Expr? expression, List<Stmt>? body)
    {
        expression ??= body switch
        {
            [Stmt.Expression statement] => statement.Expr,
            [Stmt.Return result] => result.Value,
            _ => null
        };
        if (expression == null || types.GetValueBinding(parameter.Name) is not { } input)
            return null;
        expression = ExpressionUnwrapper.Unwrap(expression);
        if (expression is Expr.Unary { Operator.Type: TokenType.VOID } discard)
            expression = ExpressionUnwrapper.Unwrap(discard.Right);

        Expr.Variable? log;
        Expr.Variable value;
        if (expression is Expr.Call { Optional: false, Arguments: [Expr.Variable argument] } call)
        {
            log = call.Callee switch
            {
                Expr.Get { Object: Expr.Variable array, Optional: false, Name.Lexeme: "push" } => array,
                Expr.GetIndex { Object: Expr.Variable array, Optional: false,
                    Index: Expr.Literal { Value: "push" } } => array,
                _ => null
            };
            value = argument;
        }
        else if (expression is Expr.SetIndex { Object: Expr.Variable destination, Value: Expr.Variable item,
            Index: Expr.Get { Object: Expr.Variable source, Optional: false, Name.Lexeme: "length" } } &&
            types.GetValueBinding(source.Name) == types.GetValueBinding(destination.Name))
        {
            log = destination;
            value = item;
        }
        else return null;

        // The loop verifies the actual Promise and array representation.
        // A widened element type does not change which reference gets stored.
        return log != null && types.GetValueBinding(value.Name) == input &&
            types.GetValueBinding(log.Name) is { } capture && capture != input &&
            RuntimeFeatureDetector.IsArrayView(types.Get(log)) ? log : null;
    }

    internal void RegisterAppend(ModuleBuilder module, CompilationContext ctx, MethodBuilder invoke,
        Stmt.Parameter parameter, Expr? expression, List<Stmt>? body)
    {
        if (ctx.RuntimeFeatures is not { UsesPromiseFieldCallback: true, UsesWithEnvironment: false } features ||
            features.AssignedMemberNames.Contains("push") || ctx.TypeMap is not { } types ||
            parameter is not { IsRest: false, IsOptional: false, DefaultValue: null, HasBindingExpressions: false,
                DestructuredProperties: null, Decorators: null or { Count: 0 } } ||
            AppendLog(types, parameter, expression, body) is not { } log ||
            ctx.HasLoopBodyBindingAccess(log.Name.Lexeme) || ctx.CellCapturedFieldNames?.Contains(log.Name.Lexeme) == true)
            return;

        // Use the same live capture as the callback. In particular, a factory
        // argument or let binding may refer to a different array on each call.
        string name = log.Name.Lexeme;
        string key = ctx.ResolveFunctionDCFieldName(name);
        if (ctx.CapturedFunctionLocals?.Contains(key) == true &&
            ctx.CurrentArrowFunctionDCField is { } environment &&
            ctx.FunctionDisplayClassFields?.GetValueOrDefault(key) is { } local)
            Implement(environment, local);
        else if (ctx.ParentArrowCapturedLocals?.Contains(name) == true &&
            ctx.CurrentArrowScopeDCField is { } parent &&
            ctx.ParentArrowScopeDisplayClassFields?.GetValueOrDefault(name) is { } outer)
            Implement(parent, outer);
        else if (ctx.CurrentArrowEntryPointDCField is { } entry &&
            types.GetValueBinding(log.Name) is { } binding && Captures.TryGetValue(binding, out var global) &&
            ctx.EntryPointDisplayClassFields?.GetValueOrDefault(name) == global &&
            ctx.TopLevelLexicalInitFields?.GetValueOrDefault(name) is { IsStatic: false } initialized)
            Implement(entry, global, initialized);

        // A single interface probe at the call site handles any number of
        // distinct closures. Check the wrapper's method as well as its target.
        void Implement(FieldBuilder owner, FieldBuilder array, FieldBuilder? initialized = null)
        {
            if (array.FieldType != ctx.Types.Object) return;
            AppendContract ??= DefineContract(module, ctx.Types);
            var display = (TypeBuilder)invoke.DeclaringType!;
            EmitTypeDefinitions.AddInterfaceImplementation(display, AppendContract.DeclaringType!);
            var expected = display.DefineField("$appendInvoke", ctx.Types.MethodInfo,
                FieldAttributes.Static | FieldAttributes.Private | FieldAttributes.InitOnly);
            var init = display.DefineTypeInitializer().GetILGenerator();
            ctx.Types.EmitLoadMethodInfoViaHandle(init, invoke);
            init.Emit(OpCodes.Stsfld, expected);
            init.Emit(OpCodes.Ret);

            var method = display.DefineMethod(AppendContract.Name,
                MethodAttributes.Private | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot,
                ctx.Types.Object, [ctx.Types.MethodInfo]);
            display.DefineMethodOverride(method, AppendContract);
            var il = method.GetILGenerator();
            var miss = il.DefineLabel();
            var dc = il.DeclareLocal(owner.FieldType);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldsfld, expected);
            il.Emit(OpCodes.Bne_Un, miss);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, owner);
            il.Emit(OpCodes.Stloc, dc);
            il.Emit(OpCodes.Ldloc, dc);
            il.Emit(OpCodes.Brfalse, miss);
            if (initialized != null)
            {
                il.Emit(OpCodes.Ldloc, dc);
                il.Emit(OpCodes.Ldfld, initialized);
                il.Emit(OpCodes.Brfalse, miss);
            }
            il.Emit(OpCodes.Ldloc, dc);
            il.Emit(OpCodes.Ldfld, array);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(miss);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ret);
        }
    }

    private static MethodBuilder DefineContract(ModuleBuilder module, TypeProvider types)
    {
        var contract = EmitTypeDefinitions.DefineType(module, "$IPromiseAppender",
            TypeAttributes.Interface | TypeAttributes.Abstract);
        var method = contract.DefineMethod("TryGetPromiseLog",
            MethodAttributes.Public | MethodAttributes.Abstract | MethodAttributes.Virtual | MethodAttributes.NewSlot,
            types.Object, [types.MethodInfo]);
        contract.CreateType();
        return method;
    }
}
