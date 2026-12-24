using System.Reflection.Emit;
using SharpTS.Parsing;
using SharpTS.Parsing.Visitors;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

internal sealed record PromiseArraySnapshot(BindingSymbol Binding);

public partial class ILEmitter
{
    // A local const snapshots the current publication. Never reload the module
    // field for this alias, even if evaluating a key publishes a different array.
    private bool TryEmitPromiseArraySnapshot(List<Stmt> statements, int index, Stmt.Const declaration)
    {
        if (_ctx.PublishedPromiseArray == null || _ctx.IsModuleTopLevel || _ctx.Locals.IsInNestedScope ||
            declaration.Initializer is not Expr.Variable source || _ctx.TypeMap is not { } types ||
            types.Get(source) is not TypeInfo.Array { ElementType: TypeInfo.Promise } ||
            types.GetValueBinding(declaration.Name) is not { } binding ||
            _ctx.HasLoopBodyBindingAccess(binding.Name) || _ctx.CellBindingLocals.ContainsKey(binding.Name) ||
            _ctx.TryGetParameter(binding.Name, out _) || _evalVarBindings.ContainsKey(binding.Name) ||
            _ctx.StaticDirectEvalStatements is { Count: > 0 } || _staticEvalCompletionCapture != null ||
            !TryGetPublishedField(source.Name, out var field))
            return false;

        var reads = new SnapshotReads(types, binding);
        for (int i = index + 1; i < statements.Count; i++) reads.Visit(statements[i]);
        if (reads.Reference == null ||
            _ctx.ClosureAnalyzer?.IsUncapturedFunctionBinding(reads.Reference, binding, types) != true)
            return false;

        reads.Tokens.Add(declaration.Name);
        var candidates = new Dictionary<BindingSymbol, HashSet<Token>>(ReferenceEqualityComparer.Instance)
        {
            [binding] = reads.Tokens
        };
        types.RemoveBindingsWithUntrackedUses(candidates, tokens => tokens);
        if (candidates.Count == 0) return false;

        EmitPublicationField(source, field);
        var local = _ctx.Locals.DeclareLocal(binding.Name, _ctx.Types.Object, new PromiseArraySnapshot(binding));
        IL.Emit(OpCodes.Stloc, local);
        SetStackUnknown();
        return true;
    }

    private sealed class SnapshotReads(TypeMap types, BindingSymbol binding) : AstVisitorBase
    {
        public HashSet<Token> Tokens { get; } = new(ReferenceEqualityComparer.Instance);
        public Expr.Variable? Reference { get; private set; }

        private void Record(Expr receiver)
        {
            if (receiver is Expr.Variable variable && types.GetValueBinding(variable.Name) == binding)
            {
                Reference ??= variable;
                Tokens.Add(variable.Name);
            }
        }

        protected override void VisitGet(Expr.Get expr)
        {
            if (!expr.Optional && expr.Name.Lexeme == "length") Record(expr.Object);
            base.VisitGet(expr);
        }

        protected override void VisitGetIndex(Expr.GetIndex expr)
        {
            if (!expr.Optional) Record(expr.Object);
            base.VisitGetIndex(expr);
        }

        // These operands may look like reads but can be assignment targets.
        protected override void VisitDelete(Expr.Delete expr) { }
        protected override void VisitPrefixIncrement(Expr.PrefixIncrement expr) { }
        protected override void VisitPostfixIncrement(Expr.PostfixIncrement expr) { }
    }

    private bool TryGetPublishedField(Token variable, out FieldBuilder field)
    {
        field = null!;
        return _ctx.EntryPointDisplayClassStaticField != null &&
            _ctx.EntryPointDisplayClassFields?.TryGetValue(variable.Lexeme, out field!) == true &&
            _ctx.PromiseArrayBindings?.TryGetValue(field, out var binding) == true &&
            _ctx.TypeMap?.GetValueBinding(variable) == binding;
    }

    private void EmitPublicationField(Expr.Variable variable, FieldBuilder field)
    {
        _ctx.EmitTopLevelLexicalTdzCheck(IL, variable.Name.Lexeme);
        IL.Emit(OpCodes.Ldsfld, _ctx.EntryPointDisplayClassStaticField!);
        IL.Emit(OpCodes.Ldfld, field);
    }

    private bool TryLoadPublication(Expr receiver)
    {
        if (receiver is not Expr.Variable variable) return false;
        if (_ctx.Locals.TryGetTag(variable.Name.Lexeme, out var tag) && tag is PromiseArraySnapshot snapshot &&
            _ctx.TypeMap?.GetValueBinding(variable.Name) == snapshot.Binding)
        {
            IL.Emit(OpCodes.Ldloc, _ctx.Locals.GetLocal(variable.Name.Lexeme)!);
            return true;
        }
        if (!TryGetPublishedField(variable.Name, out var field)) return false;
        EmitPublicationField(variable, field);
        return true;
    }

    private bool TryEmitPendingPublication(Expr receiver, Label fallback)
    {
        if (_ctx.PublishedPromiseArray is not { } publication || receiver is not Expr.Variable variable ||
            _ctx.TypeMap?.Get(receiver) is not TypeInfo.Array { ElementType: TypeInfo.Promise } ||
            _ctx.TryGetHoistedArray(variable.Name.Lexeme) != null || !TryLoadPublication(receiver))
            return false;

        var holder = IL.DeclareLocal(publication.Constructor.DeclaringType!);
        IL.Emit(OpCodes.Isinst, holder.LocalType);
        IL.Emit(OpCodes.Stloc, holder);
        IL.Emit(OpCodes.Ldloc, holder);
        IL.Emit(OpCodes.Brfalse, fallback);
        IL.Emit(OpCodes.Ldloc, holder);
        IL.Emit(OpCodes.Volatile);
        IL.Emit(OpCodes.Ldfld, publication.Observed);
        IL.Emit(OpCodes.Brtrue, fallback);
        IL.Emit(OpCodes.Ldloc, holder);
        return true;
    }

    private bool TryEmitPublicationLength(Expr.Get get, bool numericConsumer)
    {
        if (_ctx.PublishedPromiseArray is not { } publication || get.Optional || get.Name.Lexeme != "length")
            return false;

        var ordinary = IL.DefineLabel();
        if (!TryEmitPendingPublication(get.Object, ordinary)) return false;
        var pending = IL.DefineLabel();
        var done = IL.DefineLabel();
        IL.Emit(OpCodes.Br, pending);
        IL.MarkLabel(ordinary);
        EmitOrdinaryGet(get, numericConsumer);
        IL.Emit(OpCodes.Br, done);
        IL.MarkLabel(pending);
        IL.Emit(OpCodes.Ldfld, publication.Length);
        IL.Emit(OpCodes.Conv_R8);
        if (StackType != StackType.Double) IL.Emit(OpCodes.Box, _ctx.Types.Double);
        IL.MarkLabel(done);
        return true;
    }

    private bool TryEmitPublicationIndex(Expr.GetIndex get)
    {
        // The ordinary path reevaluates the receiver and key on a miss. Only
        // probe direct bindings and numeric expressions with no guest effects.
        if (_ctx.PublishedPromiseArray is not { } publication || get.Optional || !IsPurePromiseIndex(get.Index))
            return false;

        var ordinary = IL.DefineLabel();
        if (!TryEmitPendingPublication(get.Object, ordinary)) return false;
        var done = IL.DefineLabel();
        EmitExpressionAsDouble(get.Index);
        IL.Emit(OpCodes.Call, publication.TryReadSlot);
        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Brtrue, done);
        IL.Emit(OpCodes.Pop);
        IL.MarkLabel(ordinary);
        SetStackUnknown();
        EmitOrdinaryGetIndex(get);
        EnsureBoxed();
        IL.MarkLabel(done);
        SetStackUnknown();
        return true;
    }
}
