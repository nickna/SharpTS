using System.Reflection.Emit;
using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

internal sealed partial class PromiseObserverBindings
{
    internal sealed record Append(MethodBuilder Invoke, FieldBuilder Environment, FieldBuilder Array,
        FieldBuilder? Initialized);

    internal List<Append> Appends { get; } = [];

    // Resolve captures in the arrow's own context. Loading the same name
    // in the loop would select the wrong array for shadows or factories.
    internal void RegisterAppend(CompilationContext ctx, Expr.ArrowFunction arrow, MethodBuilder invoke)
    {
        if (ctx.RuntimeFeatures?.PromiseCallbackWrites is not { } writes ||
            ctx.RuntimeFeatures.AssignedMemberNames.Contains("push") || ctx.TypeMap is not { } types ||
            arrow is not { IsAsync: false, IsGenerator: false, HasOwnThis: false, TypeParams: null or { Count: 0 },
                Parameters: [{ IsRest: false, IsOptional: false, DefaultValue: null, HasBindingExpressions: false,
                    DestructuredProperties: null } parameter],
                BlockBody: [Stmt.Expression { Expr: Expr.Call { Optional: false, Arguments: [Expr.Variable value],
                    Callee: Expr.Get { Object: Expr.Variable log, Optional: false, Name.Lexeme: "push" } } }] } ||
            types.GetValueBinding(parameter.Name) is not { } input || types.GetValueBinding(value.Name) != input ||
            types.Get(log) is not TypeInfo.Array { ElementType: TypeInfo.Promise } ||
            types.GetConstInitializer(log.Name) is not Expr.ArrayLiteral ||
            writes.Contains(log.Name.Lexeme) || types.GetValueBinding(log.Name) is not { } binding)
            return;

        string name = log.Name.Lexeme;
        string key = ctx.ResolveFunctionDCFieldName(name);
        if (ctx.CapturedFunctionLocals?.Contains(key) == true &&
            ctx.CurrentArrowFunctionDCField is { } environment &&
            ctx.FunctionDisplayClassFields?.GetValueOrDefault(key) is { } local &&
            local.FieldType == ctx.Types.Object)
            Appends.Add(new(invoke, environment, local, null));
        else if (ctx.CurrentArrowEntryPointDCField is { } entry &&
            Captures.TryGetValue(binding, out var global) &&
            ctx.EntryPointDisplayClassFields?.GetValueOrDefault(name) == global &&
            ctx.TopLevelLexicalInitFields?.GetValueOrDefault(name) is { IsStatic: false } initialized)
            Appends.Add(new(invoke, entry, global, initialized));
    }
}
