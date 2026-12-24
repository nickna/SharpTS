using System.Reflection.Emit;
using SharpTS.Parsing;
using SharpTS.Parsing.Visitors;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    private Dictionary<Expr.Binary, LocalBuilder>? _promiseIdentityComparisons;

    // A sequential fill immediately after [] can reserve once and append.
    // Only a proven, effect-free producer may bypass the ordinary indexed write.
    private bool TryEmitPromiseArrayFill(List<Stmt> statements, int index, Stmt.For loop)
    {
        if (statements[index - 1] is not Stmt.Const { Initializer: Expr.ArrayLiteral { Elements.Count: 0 } } declaration ||
            loop.Initializer is not Stmt.Var { IsVar: false, IsSourceConst: false, IsDeclare: false,
                TypeAnnotation: null or "number" } counter ||
            !CountedIndexWriteLoopAnalyzer.TryMatch(loop, out var fill) ||
            _ctx.IsModuleTopLevel || !CanWriteArrayStorageDirectly || _ctx.TypeMap is not { } types ||
            _ctx.StaticDirectEvalStatements is { Count: > 0 } || _staticEvalCompletionCapture != null ||
            _ctx.ClosureAnalyzer is not { } closures || closures.GetForLoopCells(loop).Count != 0 ||
            types.GetValueBinding(declaration.Name) is not { } binding ||
            types.GetValueBinding(fill.Array.Name) != binding ||
            types.Get(fill.Array) is not TypeInfo.Array { ElementType: TypeInfo.Promise } ||
            counter.Name.Lexeme == fill.Bound.Name.Lexeme || counter.Name.Lexeme == fill.Array.Name.Lexeme ||
            GetPrivateLoopLocal(fill.Array) is not { } local || local.LocalType != _ctx.Types.Object ||
            !IsPlainLoopNumberParameter(fill.Bound, out int bound) || HasRawNumericValue(fill.Bound) ||
            ResolvePureAsyncCall(fill.Value) is not { Value: null })
            return false;

        var uses = new PromiseArrayUses(types, binding);
        uses.Tokens.Add(declaration.Name);
        uses.Tokens.Add(fill.Array.Name);
        for (int i = index + 1; i < statements.Count; i++) uses.Visit(statements[i]);
        var candidates = new Dictionary<BindingSymbol, HashSet<Token>>(ReferenceEqualityComparer.Instance)
        {
            [binding] = uses.Tokens
        };
        types.RemoveBindingsWithUntrackedUses(candidates, tracked => tracked);
        bool privateIdentities = candidates.Count != 0;

        var fallback = IL.DefineLabel();
        var next = IL.DefineLabel();
        var done = IL.DefineLabel();
        var listType = _ctx.Types.ListOfObject;
        var list = IL.DeclareLocal(listType);
        var count = IL.DeclareLocal(_ctx.Types.Int32);
        var position = IL.DeclareLocal(_ctx.Types.Int32);
        if (privateIdentities && uses.Comparisons.Count != 0)
        {
            _promiseIdentityComparisons ??= new(ReferenceEqualityComparer.Instance);
            foreach (var comparison in uses.Comparisons)
                _promiseIdentityComparisons[comparison] = list;
        }

        IL.Emit(OpCodes.Ldloc, local);
        IL.Emit(OpCodes.Isinst, listType);
        IL.Emit(OpCodes.Stloc, list);
        IL.Emit(OpCodes.Ldloc, list);
        IL.Emit(OpCodes.Brfalse, fallback);
        // Bound speculative allocation like other counted array reservations.
        // For positive fractional bounds, i < n visits exactly ceil(n) slots.
        IL.Emit(OpCodes.Ldarg, bound);
        IL.Emit(OpCodes.Ldc_R8, 0d);
        IL.Emit(OpCodes.Blt_Un, fallback);
        IL.Emit(OpCodes.Ldarg, bound);
        IL.Emit(OpCodes.Ldc_R8, 1_000_000d);
        IL.Emit(OpCodes.Bgt, fallback);
        IL.Emit(OpCodes.Ldloc, list);
        IL.Emit(OpCodes.Ldarg, bound);
        IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(_ctx.Types.Math, "Ceiling", _ctx.Types.Double));
        IL.Emit(OpCodes.Conv_I4);
        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Stloc, count);
        IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(listType, "EnsureCapacity", _ctx.Types.Int32));
        IL.Emit(OpCodes.Pop);
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Stloc, position);
        IL.MarkLabel(next);
        EmitCancellationCheck();
        IL.Emit(OpCodes.Ldloc, position);
        IL.Emit(OpCodes.Ldloc, count);
        IL.Emit(OpCodes.Bge, done);
        IL.Emit(OpCodes.Ldloc, list);
        if (privateIdentities)
        {
            // Each $Promise has its own reference. Its immutable completion can
            // be shared only when neither the array nor any element can escape.
            IL.Emit(OpCodes.Ldnull);
            IL.Emit(OpCodes.Call, _ctx.Runtime!.RequirePromise().TypeResolve);
        }
        else
        {
            EmitExpression(fill.Value);
            EnsureBoxed();
        }
        IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(listType, "Add", _ctx.Types.Object));
        IL.Emit(OpCodes.Ldloc, position);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, position);
        IL.Emit(OpCodes.Br, next);
        IL.MarkLabel(fallback);
        SetStackUnknown();
        EmitStatement(loop);
        IL.MarkLabel(done);
        SetStackUnknown();
        return true;
    }

    // Collect only identity observations. A single unaccounted reference
    // (alias, return, mutation, then, await, etc.) forces ordinary fresh tasks.
    private sealed class PromiseArrayUses(TypeMap types, BindingSymbol binding) : AstVisitorBase
    {
        public HashSet<Token> Tokens { get; } = new(ReferenceEqualityComparer.Instance);
        public List<Expr.Binary> Comparisons { get; } = [];

        protected override void VisitBinary(Expr.Binary expr)
        {
            if (expr.Operator.Type is TokenType.EQUAL_EQUAL_EQUAL or TokenType.BANG_EQUAL_EQUAL &&
                expr.Left is Expr.GetIndex { Optional: false, Object: Expr.Variable a } &&
                expr.Right is Expr.GetIndex { Optional: false, Object: Expr.Variable b } &&
                types.GetValueBinding(a.Name) == binding && types.GetValueBinding(b.Name) == binding)
            {
                Tokens.Add(a.Name);
                Tokens.Add(b.Name);
                Comparisons.Add(expr);
            }
            base.VisitBinary(expr);
        }
    }

    // Read actual references, including repeated reads of the same slot.
    // A non-integral or out-of-bounds property must use normal JS lookup.
    private Label? EmitPromiseIdentityComparison(Expr.Binary comparison)
    {
        if (_promiseIdentityComparisons == null || !_promiseIdentityComparisons.TryGetValue(comparison, out var list) ||
            comparison.Left is not Expr.GetIndex left || comparison.Right is not Expr.GetIndex right ||
            !PureNumber(left.Index) || !PureNumber(right.Index))
            return null;

        var fallback = IL.DefineLabel();
        var done = IL.DefineLabel();
        IL.Emit(OpCodes.Ldloc, list);
        IL.Emit(OpCodes.Brfalse, fallback);
        var first = Index(left.Index);
        var second = Index(right.Index);
        var get = _ctx.Types.GetMethod(list.LocalType, "get_Item", _ctx.Types.Int32);
        IL.Emit(OpCodes.Ldloc, list);
        IL.Emit(OpCodes.Ldloc, first);
        IL.Emit(OpCodes.Callvirt, get);
        IL.Emit(OpCodes.Ldloc, list);
        IL.Emit(OpCodes.Ldloc, second);
        IL.Emit(OpCodes.Callvirt, get);
        IL.Emit(OpCodes.Ceq);
        IL.Emit(OpCodes.Br, done);
        IL.MarkLabel(fallback);
        SetStackUnknown();
        return done;

        bool PureNumber(Expr value) => value switch
        {
            Expr.Literal { Value: double } => true,
            Expr.Variable variable => IsPlainLoopNumberParameter(variable, out _) && !HasRawNumericValue(variable) ||
                _integerCounterLoop?.Initializer is Stmt.Var counter && IsIntegerCounterLocal(variable.Name.Lexeme) &&
                _ctx.TypeMap?.GetValueBinding(counter.Name) is { } symbol &&
                _ctx.TypeMap.GetValueBinding(variable.Name) == symbol,
            Expr.Binary { Operator.Type: TokenType.MINUS or TokenType.PLUS } offset =>
                PureNumber(offset.Left) && PureNumber(offset.Right),
            _ => false
        };

        LocalBuilder Index(Expr index)
        {
            var slot = IL.DeclareLocal(_ctx.Types.Int32);
            if (ArrayHoistAnalyzer.IsSimpleListIndex(index) && TryEmitIntegerCounterValueI8(index))
            {
                // Keep the full counter width through the bounds check, so an
                // index outside Int32 cannot wrap back onto a valid element.
                IL.Emit(OpCodes.Dup);
                IL.Emit(OpCodes.Conv_I4);
                IL.Emit(OpCodes.Stloc, slot);
                IL.Emit(OpCodes.Ldloc, list);
                IL.Emit(OpCodes.Callvirt, _ctx.Types.GetProperty(list.LocalType, "Count").GetGetMethod()!);
                IL.Emit(OpCodes.Conv_I8);
                IL.Emit(OpCodes.Bge_Un, fallback);
                return slot;
            }
            var number = IL.DeclareLocal(_ctx.Types.Double);
            EmitExpressionAsDouble(index);
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Stloc, number);
            IL.Emit(OpCodes.Conv_I4);
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Stloc, slot);
            IL.Emit(OpCodes.Conv_R8);
            IL.Emit(OpCodes.Ldloc, number);
            IL.Emit(OpCodes.Bne_Un, fallback);
            IL.Emit(OpCodes.Ldloc, slot);
            IL.Emit(OpCodes.Ldloc, list);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetProperty(list.LocalType, "Count").GetGetMethod()!);
            IL.Emit(OpCodes.Bge_Un, fallback);
            return slot;
        }
    }
}
