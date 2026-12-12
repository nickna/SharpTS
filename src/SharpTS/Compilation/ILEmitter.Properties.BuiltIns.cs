using System.Reflection.Emit;
using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    #region Category-Based Built-in Type Property Access

    /// <summary>
    /// Attempts to emit IL for built-in type property access using TypeCategoryResolver.
    /// Returns true if the property was handled, false to fall back to runtime dispatch.
    /// </summary>
    private bool TryEmitBuiltInTypePropertyGet(Expr.Get g, TypeInfo objType)
    {
        var category = TypeCategoryResolver.Classify(objType);
        string propName = g.Name.Lexeme;

        return category switch
        {
            TypeCategory.Map => TryEmitMapPropertyGet(g, propName),
            TypeCategory.Set => TryEmitSetPropertyGet(g, propName),
            TypeCategory.RegExp => Emitters.RegExpEmitter.TryEmitRegExpPropertyGet(this, g.Object, propName),
            TypeCategory.Error => TryEmitErrorPropertyGet(g, propName),
            TypeCategory.Timeout => TryEmitTimeoutPropertyGet(g, propName),
            TypeCategory.Buffer => TryEmitBufferPropertyGet(g, propName),
            TypeCategory.Symbol => TryEmitSymbolPropertyGet(g, propName),
            // Function name/length are configurable own properties.
            TypeCategory.Function => false,
            _ => false
        };
    }

    private bool TryEmitMapPropertyGet(Expr.Get g, string propName)
    {
        if (propName != "size") return false;

        EmitExpression(g.Object);
        EmitBoxIfNeeded(g.Object);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.RequireMap().Size);
        IL.Emit(OpCodes.Box, _ctx.Types.Double);
        SetStackUnknown();
        return true;
    }

    private bool TryEmitSetPropertyGet(Expr.Get g, string propName)
    {
        if (propName != "size") return false;

        EmitExpression(g.Object);
        EmitBoxIfNeeded(g.Object);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.RequireSet().Size);
        IL.Emit(OpCodes.Box, _ctx.Types.Double);
        SetStackUnknown();
        return true;
    }

    private bool TryEmitErrorPropertyGet(Expr.Get g, string propName)
    {
        switch (propName)
        {
            case "name":
                EmitExpression(g.Object);
                EmitBoxIfNeeded(g.Object);
                IL.Emit(OpCodes.Call, _ctx.Runtime!.Errors.GetName);
                SetStackType(StackType.String);
                return true;
            case "message":
                EmitExpression(g.Object);
                EmitBoxIfNeeded(g.Object);
                IL.Emit(OpCodes.Call, _ctx.Runtime!.Errors.GetMessage);
                SetStackType(StackType.String);
                return true;
            case "stack":
                EmitExpression(g.Object);
                EmitBoxIfNeeded(g.Object);
                IL.Emit(OpCodes.Call, _ctx.Runtime!.Errors.GetStack);
                SetStackType(StackType.String);
                return true;
            case "cause":
                EmitExpression(g.Object);
                EmitBoxIfNeeded(g.Object);
                IL.Emit(OpCodes.Call, _ctx.Runtime!.Errors.GetCause);
                SetStackUnknown();
                return true;
            case "errors":
                EmitExpression(g.Object);
                EmitBoxIfNeeded(g.Object);
                IL.Emit(OpCodes.Call, _ctx.Runtime!.Errors.AggregateErrorGetErrors);
                SetStackUnknown();
                return true;
            default:
                return false;
        }
    }

    private bool TryEmitTimeoutPropertyGet(Expr.Get g, string propName)
    {
        if (propName != "hasRef") return false;

        EmitExpression(g.Object);
        EmitBoxIfNeeded(g.Object);
        IL.Emit(OpCodes.Castclass, _ctx.Runtime!.Timers.TimeoutType);
        IL.Emit(OpCodes.Callvirt, _ctx.Runtime!.Timers.TimeoutHasRefGetter);
        IL.Emit(OpCodes.Box, _ctx.Types.Boolean);
        SetStackUnknown();
        return true;
    }

    private bool TryEmitBufferPropertyGet(Expr.Get g, string propName)
    {
        if (propName != "length") return false;

        EmitExpression(g.Object);
        EmitBoxIfNeeded(g.Object);
        IL.Emit(OpCodes.Castclass, _ctx.Runtime!.RequireBuffer().Type);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.RequireBuffer().LengthGetter);
        IL.Emit(OpCodes.Conv_R8);  // Convert to double for TypeScript number
        IL.Emit(OpCodes.Box, _ctx.Types.Double);
        SetStackUnknown();
        return true;
    }

    private bool TryEmitSymbolPropertyGet(Expr.Get g, string propName)
    {
        if (propName != "description") return false;

        EmitExpression(g.Object);
        EmitBoxIfNeeded(g.Object);
        IL.Emit(OpCodes.Castclass, _ctx.Runtime!.Symbols.Type);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.Symbols.DescriptionGetter);
        SetStackUnknown();
        return true;
    }

    #endregion
}
