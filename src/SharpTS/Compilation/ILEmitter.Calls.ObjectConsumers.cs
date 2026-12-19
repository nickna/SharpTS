using System.Reflection.Emit;
using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    private readonly Dictionary<LocalBuilder, (Dictionary<string, LocalBuilder> Fields,
        IReadOnlyDictionary<Expr.Get, ObjectConsumerInfo> Methods)> _privateLoopReceivers = [];

    private bool TryInitializePrivateLoopReceiver(Stmt.Var declaration, LocalBuilder receiver, bool constructed)
    {
        if (declaration.Initializer is not Expr.New { Callee: Expr.Variable name } construction
            || _ctx.TypeMap?.GetPrivateLoopReceiver(construction) is not { } plan
            || _ctx.ClassRegistry is not { } classes)
            return false;

        // A private method lifetime alone doesn't make the constructor pure.
        // Keep the ordinary initialization for dynamic or debugger-visible
        // receivers, then copy their fields as before.
        if (!constructed && (plan.InitialValues is null || _ctx.Locals.SymbolSink != null
            || _ctx.TypeMapper.RequiresReceiverConstruction(_ctx.TypeMap.Get(construction))
            || _ctx.TypeMapper.IsDynamicClassInstance(_ctx.TypeMap.Get(construction))
            || _ctx.TypeMapper.HeldClassConstructions?.HasCanonicalReference(name) != true
            || IsRuntimeClassDeclarationReference(name)))
            return false;

        string owner = _ctx.ResolveClassName(_ctx.TypeMap.Get(construction), name.Name.Lexeme);
        if (!_ctx.Classes.TryGetValue(owner, out var receiverType)) return false;
        var getters = new List<PrimitiveGuestField>();
        foreach (var fieldName in plan.Methods.Values.SelectMany(method => method.NumericFields).Distinct(StringComparer.Ordinal))
        {
            if (!classes.TryGetPrimitiveGuestField(owner, fieldName, out var field)
                || !_ctx.Types.IsDouble(field.NativeType) || !classes.CanUseNativePrimitiveField(field)
                || (!constructed && !plan.InitialValues!.ContainsKey(field.SourceName)))
                return false;
            getters.Add(field);
        }
        Dictionary<string, LocalBuilder> fields = new(StringComparer.Ordinal);
        foreach (var field in getters)
        {
            var slot = IL.DeclareLocal(_ctx.Types.Double);
            if (constructed)
            {
                IL.Emit(OpCodes.Ldloc, receiver);
                IL.Emit(OpCodes.Castclass, receiverType);
                IL.Emit(OpCodes.Callvirt, field.NativeGetter);
            }
            else
                IL.Emit(OpCodes.Ldc_R8, plan.InitialValues![field.SourceName]);
            IL.Emit(OpCodes.Stloc, slot);
            fields.Add(field.SourceName, slot);
        }
        _privateLoopReceivers[receiver] = (fields, plan.Methods);
        return true;
    }

    private bool TryEmitPromotedObjectConsumer(Expr.Call call)
    {
        if (TryEmitRetainedRecordConsumer(call)) return true;
        if (call is { Callee: Expr.Get { Object: Expr.Variable target } access, Arguments.Count: 0 }
            && _ctx.Locals.GetLocal(target.Name.Lexeme) is { } slot
            && _privateLoopReceivers.TryGetValue(slot, out var copied)
            && copied.Methods.TryGetValue(access, out var method))
        {
            void ReadField(string field) => IL.Emit(OpCodes.Ldloc, copied.Fields[field]);
            foreach (var write in method.Writes)
            {
                EmitConsumerNumber(write.Value, ReadField);
                IL.Emit(OpCodes.Stloc, copied.Fields[write.Name.Lexeme]);
            }
            EmitConsumerNumber(method.Result, ReadField);
            SetStackType(StackType.Double);
            return true;
        }

        if (_ctx.TypeMap?.TryGetPromotedObjectCall(call, out var summary) != true
            || call.Arguments is not [Expr.Variable argument]
            || _ctx.TryGetPromotedObjectLocal(argument.Name.Lexeme) is not { } receiver)
            return false;

        EmitShapeConsumer(summary, receiver);
        return true;
    }

    private void EmitShapeConsumer(ObjectConsumerInfo summary, (LocalBuilder Local, ObjectShapeTypeInfo Shape) receiver)
    {
        void ReadShapeField(string name)
        {
            IL.Emit(OpCodes.Ldloca, receiver.Local);
            IL.Emit(OpCodes.Ldfld, receiver.Shape.FieldBuilders[name]);
        }

        // Each write must be visible to subsequent reads in the same consumer.
        foreach (var write in summary.Writes)
        {
            IL.Emit(OpCodes.Ldloca, receiver.Local);
            EmitConsumerNumber(write.Value, ReadShapeField);
            IL.Emit(OpCodes.Stfld, receiver.Shape.FieldBuilders[write.Name.Lexeme]);
        }
        EmitConsumerNumber(summary.Result, ReadShapeField);
        SetStackType(StackType.Double);
    }

    private void EmitConsumerNumber(Expr expression, Action<string> readField)
    {
        switch (expression)
        {
            case Expr.Literal { Value: double value }:
                IL.Emit(OpCodes.Ldc_R8, value);
                break;
            case Expr.Get read:
                readField(read.Name.Lexeme);
                break;
            case Expr.Grouping grouping:
                EmitConsumerNumber(grouping.Expression, readField);
                break;
            case Expr.Unary unary:
                EmitConsumerNumber(unary.Right, readField);
                if (unary.Operator.Type == TokenType.MINUS) IL.Emit(OpCodes.Neg);
                break;
            case Expr.Binary binary:
                EmitConsumerNumber(binary.Left, readField);
                EmitConsumerNumber(binary.Right, readField);
                IL.Emit(binary.Operator.Type switch
                {
                    TokenType.PLUS => OpCodes.Add,
                    TokenType.MINUS => OpCodes.Sub,
                    TokenType.STAR => OpCodes.Mul,
                    TokenType.SLASH => OpCodes.Div,
                    TokenType.PERCENT => OpCodes.Rem,
                    _ => throw new InvalidOperationException("Invalid numeric object-consumer operator")
                });
                break;
            default:
                throw new InvalidOperationException("Invalid numeric object-consumer expression");
        }
    }
}
