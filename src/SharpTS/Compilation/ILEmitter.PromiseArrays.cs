using System.Reflection.Emit;
using System.Runtime.InteropServices;
using SharpTS.Parsing;
using SharpTS.Parsing.Visitors;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    private Dictionary<Expr.Binary, (LocalBuilder List, LocalBuilder? Publication, LocalBuilder Count)>? _promiseIdentityComparisons;

    // A sequential fill immediately after [] can reserve its storage once.
    // Only a proven, effect-free producer may bypass the ordinary indexed write.
    private bool TryEmitPromiseArrayFill(List<Stmt> statements, int index, Stmt.For loop, out bool published)
    {
        published = false;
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
            !IsPlainLoopNumberParameter(fill.Bound, out int bound) || HasRawNumericValue(fill.Bound))
            return false;

        if (fill.Value is Expr.Variable shared)
        {
            if (_ctx.Locals.SymbolSink != null || _ctx.RuntimeFeatures is not { UsesWithEnvironment: false } ||
                shared.Name.Lexeme == counter.Name.Lexeme || types.Get(shared) is not TypeInfo.Promise ||
                types.GetConstInitializer(shared.Name) == null)
                return false;

            // A repeated reference must never enter the distinct-identity
            // analysis, even when the array is immediately published.
            EmitSharedPromiseFill(loop, shared, local, bound);
            return true;
        }
        if (ResolvePureAsyncCall(fill.Value) is not { Value: null })
            return false;

        var uses = new PromiseArrayUses(types, binding);
        uses.Tokens.Add(declaration.Name);
        uses.Tokens.Add(fill.Array.Name);
        FieldBuilder? target = null;
        if (_ctx.PublishedPromiseArray != null &&
            index + 1 < statements.Count &&
            statements[index + 1] is Stmt.Expression { Expr: Expr.Assign { Value: Expr.Variable source } store } &&
            types.GetValueBinding(source.Name) == binding &&
            TryGetPublishedField(store.Name, out var field))
        {
            uses.Tokens.Add(source.Name);
            target = field;
        }
        for (int i = index + 1; i < statements.Count; i++) uses.Visit(statements[i]);
        var candidates = new Dictionary<BindingSymbol, HashSet<Token>>(ReferenceEqualityComparer.Instance)
        {
            [binding] = uses.Tokens
        };
        types.RemoveBindingsWithUntrackedUses(candidates, tracked => tracked);
        bool privateIdentities = candidates.Count != 0;
        published = privateIdentities && target != null;
        var publication = published ? IL.DeclareLocal(_ctx.PublishedPromiseArray!.Constructor.DeclaringType!) : null;

        var fallback = IL.DefineLabel();
        var done = IL.DefineLabel();
        var (list, count) = EmitPromiseFillBounds(local, bound, fallback);
        var next = IL.DefineLabel();
        var position = IL.DeclareLocal(_ctx.Types.Int32);
        if (privateIdentities && uses.Comparisons.Count != 0)
        {
            _promiseIdentityComparisons ??= new(ReferenceEqualityComparer.Instance);
            foreach (var comparison in uses.Comparisons)
                _promiseIdentityComparisons[comparison] = (list, publication, count);
        }

        if (!published)
        {
            IL.Emit(OpCodes.Ldloc, list);
            IL.Emit(OpCodes.Ldloc, count);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(list.LocalType, "EnsureCapacity", _ctx.Types.Int32));
            IL.Emit(OpCodes.Pop);
        }
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Stloc, position);
        IL.MarkLabel(next);
        EmitCancellationCheck();
        IL.Emit(OpCodes.Ldloc, position);
        IL.Emit(OpCodes.Ldloc, count);
        IL.Emit(OpCodes.Bge, done);
        if (!published)
        {
            IL.Emit(OpCodes.Ldloc, list);
            if (privateIdentities)
            {
                IL.Emit(OpCodes.Ldnull);
                IL.Emit(OpCodes.Call, _ctx.Runtime!.RequirePromise().TypeResolve);
            }
            else
            {
                EmitExpression(fill.Value);
                EnsureBoxed();
            }
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(list.LocalType, "Add", _ctx.Types.Object));
        }
        IL.Emit(OpCodes.Ldloc, position);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, position);
        IL.Emit(OpCodes.Br, next);
        IL.MarkLabel(fallback);
        SetStackUnknown();
        EmitStatement(loop);
        if (published)
        {
            IL.Emit(OpCodes.Ldnull);
            IL.Emit(OpCodes.Stloc, publication!);
            EmitStatement(statements[index + 1]);
            var end = IL.DefineLabel();
            IL.Emit(OpCodes.Br, end);
            IL.MarkLabel(done);
            var assignment = (Expr.Assign)((Stmt.Expression)statements[index + 1]).Expr;
            _ctx.EmitTopLevelLexicalTdzCheck(IL, assignment.Name.Lexeme);
            IL.Emit(OpCodes.Ldsfld, _ctx.EntryPointDisplayClassStaticField!);
            IL.Emit(OpCodes.Ldloc, list);
            IL.Emit(OpCodes.Ldloc, count);
            IL.Emit(OpCodes.Newobj, _ctx.PublishedPromiseArray!.Constructor);
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Stloc, publication!);
            IL.Emit(OpCodes.Stfld, target!);
            done = end;
        }
        IL.MarkLabel(done);
        SetStackUnknown();
        return true;
    }

    private (LocalBuilder List, LocalBuilder Count) EmitPromiseFillBounds(LocalBuilder local, int bound, Label fallback)
    {
        var listType = _ctx.Types.ListOfObject;
        var list = IL.DeclareLocal(listType);
        var count = IL.DeclareLocal(_ctx.Types.Int32);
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
        IL.Emit(OpCodes.Ldarg, bound);
        IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(_ctx.Types.Math, "Ceiling", _ctx.Types.Double));
        IL.Emit(OpCodes.Conv_I4);
        IL.Emit(OpCodes.Stloc, count);
        return (list, count);
    }

    private void EmitSharedPromiseFill(Stmt.For loop, Expr.Variable shared, LocalBuilder local, int bound)
    {
        var fallback = IL.DefineLabel();
        var done = IL.DefineLabel();
        var (list, count) = EmitPromiseFillBounds(local, bound, fallback);
        // A zero-trip loop must not touch an uninitialized binding.
        EmitCancellationCheck();
        IL.Emit(OpCodes.Ldloc, count);
        IL.Emit(OpCodes.Brfalse, done);
        var value = IL.DeclareLocal(_ctx.Types.Object);
        EmitExpression(shared);
        EnsureBoxed();
        IL.Emit(OpCodes.Stloc, value);

        // SetCount grows the new list as needed. No guest code can observe
        // its storage until all slots hold the original reference.
        IL.Emit(OpCodes.Ldloc, list);
        IL.Emit(OpCodes.Ldloc, count);
        IL.Emit(OpCodes.Call, EmitGenerics.MakeGenericMethod(
            typeof(CollectionsMarshal).GetMethod(nameof(CollectionsMarshal.SetCount))!, typeof(object)));
        var span = IL.DeclareLocal(typeof(Span<object>));
        IL.Emit(OpCodes.Ldloc, list);
        IL.Emit(OpCodes.Call, ObjectListAsSpan);
        IL.Emit(OpCodes.Stloc, span);
        var next = IL.DefineLabel();
        var position = IL.DeclareLocal(_ctx.Types.Int32);
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Stloc, position);
        IL.MarkLabel(next);
        IL.Emit(OpCodes.Ldloca, span);
        IL.Emit(OpCodes.Ldloc, position);
        IL.Emit(OpCodes.Call, typeof(Span<object>).GetProperty("Item")!.GetMethod!);
        IL.Emit(OpCodes.Ldloc, value);
        IL.Emit(OpCodes.Stind_Ref);
        IL.Emit(OpCodes.Ldloc, position);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, position);
        EmitCancellationCheck();
        IL.Emit(OpCodes.Ldloc, position);
        IL.Emit(OpCodes.Ldloc, count);
        IL.Emit(OpCodes.Blt, next);
        IL.Emit(OpCodes.Br, done);
        IL.MarkLabel(fallback);
        SetStackUnknown();
        EmitStatement(loop);
        IL.MarkLabel(done);
        SetStackUnknown();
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

    private bool IsPurePromiseIndex(Expr value) => value switch
    {
        Expr.Literal { Value: double } => true,
        Expr.Variable variable => IsPlainLoopNumberParameter(variable, out _) && !HasRawNumericValue(variable) ||
            _integerCounterLoop?.Initializer is Stmt.Var counter && IsIntegerCounterLocal(variable.Name.Lexeme) &&
            _ctx.TypeMap?.GetValueBinding(counter.Name) is { } symbol &&
            _ctx.TypeMap.GetValueBinding(variable.Name) == symbol,
        Expr.Binary { Operator.Type: TokenType.MINUS or TokenType.PLUS } offset =>
            IsPurePromiseIndex(offset.Left) && IsPurePromiseIndex(offset.Right),
        _ => false
    };

    // Before the array escapes each dense slot denotes a distinct Promise.
    // A non-integral or out-of-bounds property must use normal JS lookup.
    private Label? EmitPromiseIdentityComparison(Expr.Binary comparison)
    {
        if (comparison.Left is not Expr.GetIndex left || comparison.Right is not Expr.GetIndex right)
            return null;
        if (_promiseIdentityComparisons == null || !_promiseIdentityComparisons.TryGetValue(comparison, out var storage))
            return EmitSnapshotIdentityComparison(left, right);

        var (list, publication, count) = storage;
        if (!IsPurePromiseIndex(left.Index) || !IsPurePromiseIndex(right.Index))
        {
            Materialize();
            return null;
        }
        var fallback = IL.DefineLabel();
        if (publication != null)
        {
            // A reader may have changed the contents, including holes or aliases.
            IL.Emit(OpCodes.Ldloc, publication);
            IL.Emit(OpCodes.Brfalse, fallback);
            IL.Emit(OpCodes.Ldloc, publication);
            IL.Emit(OpCodes.Volatile);
            IL.Emit(OpCodes.Ldfld, _ctx.PublishedPromiseArray!.Observed);
            IL.Emit(OpCodes.Brtrue, fallback);
        }
        IL.Emit(OpCodes.Ldloc, list);
        IL.Emit(OpCodes.Brfalse, fallback);
        var done = EmitPromisePair(left, right, fallback, publication == null ? list : null, count);
        Materialize();
        return done;

        // Generic property/index operations may run user code and observe
        // the published binding in the middle of the comparison.
        void Materialize()
        {
            if (publication == null) return;
            IL.Emit(OpCodes.Ldloc, publication);
            IL.Emit(OpCodes.Call, _ctx.PublishedPromiseArray!.Read);
            IL.Emit(OpCodes.Pop);
        }
    }

    // A private publication has a logical length and unique slot identities.
    // A local list may contain shared promises, so compare its actual elements.
    private Label EmitPromisePair(Expr.GetIndex left, Expr.GetIndex right, Label fallback,
        LocalBuilder? list, LocalBuilder count)
    {
        var done = IL.DefineLabel();
        var first = Index(left.Index);
        var second = Index(right.Index);
        if (list == null)
        {
            IL.Emit(OpCodes.Ldloc, first);
            IL.Emit(OpCodes.Ldloc, second);
        }
        else
        {
            var get = _ctx.Types.GetMethod(list.LocalType, "get_Item", _ctx.Types.Int32);
            IL.Emit(OpCodes.Ldloc, list);
            IL.Emit(OpCodes.Ldloc, first);
            IL.Emit(OpCodes.Callvirt, get);
            IL.Emit(OpCodes.Ldloc, list);
            IL.Emit(OpCodes.Ldloc, second);
            IL.Emit(OpCodes.Callvirt, get);
        }
        IL.Emit(OpCodes.Ceq);
        IL.Emit(OpCodes.Br, done);
        IL.MarkLabel(fallback);
        SetStackUnknown();
        return done;

        void LoadCount()
        {
            if (list == null) IL.Emit(OpCodes.Ldloc, count);
            else
            {
                IL.Emit(OpCodes.Ldloc, list);
                IL.Emit(OpCodes.Callvirt, _ctx.Types.GetProperty(list.LocalType, "Count").GetGetMethod()!);
            }
        }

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
                LoadCount();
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
            LoadCount();
            IL.Emit(OpCodes.Bge_Un, fallback);
            return slot;
        }
    }
}
