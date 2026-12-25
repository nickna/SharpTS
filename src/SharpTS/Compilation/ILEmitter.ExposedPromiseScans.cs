using System.Reflection.Emit;
using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    private static readonly System.Reflection.MethodInfo ObjectListAsSpan = EmitGenerics.MakeGenericMethod(
        typeof(System.Runtime.InteropServices.CollectionsMarshal)
            .GetMethod(nameof(System.Runtime.InteropServices.CollectionsMarshal.AsSpan))!, typeof(object));

    // A public array can contain repeated tasks and arbitrary replacements.
    // Carry the previous reference only across iterations with no guest code.
    private Label? EmitExposedPromiseScan(Stmt.For loop, AscendingIntegerLoop? ascending)
    {
        if (ascending is not { From: 1 } range || loop.Initializer is not Stmt.Var induction ||
            _ctx.Locals.SymbolSink != null || _staticEvalCompletionCapture != null ||
            _ctx.RuntimeFeatures is not { UsesWithEnvironment: false, UsesDynamicPropertyDescriptors: false,
                UsesArrayPrototypeMutation: false } || _ctx.TypeMap is not { } types ||
            Single(loop.Body) is not Stmt.If { Condition: Expr.Binary comparison, ElseBranch: null } branch ||
            comparison.Operator.Type is not (TokenType.EQUAL_EQUAL_EQUAL or TokenType.BANG_EQUAL_EQUAL) ||
            _promiseIdentityComparisons?.ContainsKey(comparison) == true ||
            comparison.Left is not Expr.GetIndex { Optional: false, Object: Expr.Variable array } left ||
            comparison.Right is not Expr.GetIndex { Optional: false, Object: Expr.Variable other } right ||
            types.Get(array) is not TypeInfo.Array { ElementType: TypeInfo.Promise } ||
            types.GetValueBinding(array.Name) is not { } binding || types.GetValueBinding(other.Name) != binding ||
            types.GetValueBinding(induction.Name) is not { } counter ||
            !(Adjacent(left.Index, right.Index) || Adjacent(right.Index, left.Index)))
            return null;

        bool Adjacent(Expr current, Expr previous) =>
            current is Expr.Variable i && types.GetValueBinding(i.Name) == counter &&
            previous is Expr.Binary { Left: Expr.Variable j, Operator.Type: TokenType.MINUS,
                Right: Expr.Literal { Value: 1d } } && types.GetValueBinding(j.Name) == counter;
        static Stmt Single(Stmt body) => body is Stmt.Block { Statements: [var only] } ? only : body;

        var action = Single(branch.ThenBranch);
        LocalBuilder? total = null;
        if (action is not (Stmt.Throw or Stmt.Return))
        {
            if (action is not Stmt.Expression { Expr: Expr.PostfixIncrement
                    { Operator.Type: TokenType.PLUS_PLUS, Operand: Expr.Variable sum } } ||
                types.IsConstBinding(sum.Name) || GetPrivateLoopLocal(sum) is not { } local ||
                local.LocalType != _ctx.Types.Double || HasRawNumericValue(sum))
                return null;
            total = local;
        }

        int argument = 0;
        bool boxed = false;
        bool useLength = range.Bound is Expr.Get { Name.Lexeme: "length", Optional: false, Defaulted: false,
            Object: Expr.Variable receiver } && types.GetValueBinding(receiver.Name) == binding;
        if (!useLength && range.FixedLimit == null)
        {
            if (range.Bound is not Expr.Variable bound) return null;
            boxed = IsPlainLoopParameter(bound, _ctx.Types.Object, out argument);
            // The guarded numeric entry has already tested the argument,
            // even when the shared type map records a raw value at the call.
            if (!boxed && (!IsPlainLoopNumberParameter(bound, out argument) ||
                HasRawNumericValue(bound) && _ctx.NumericLoopBounds?.IsNumeric(bound) != true))
                return null;
        }

        var cache = _ctx.TryGetHoistedArray(array.Name.Lexeme, binding) ?? _ctx.TryGetHoistedArray(array.Name.Lexeme);
        if (cache is not { Descriptor.Kind: ArrayElementsKind.Object } entry) return null;
        var list = entry.TypedLocal;
        var fallback = IL.DefineLabel();
        var complete = _ctx.ILBuilder.DefineLabel("promise_scan_complete");
        if (GetPromiseSnapshot(array) != null)
        {
            // A private snapshot already has a cheaper slot comparison. Do
            // not obtain the public list until another reader has exposed it.
            var publication = _ctx.PublishedPromiseArray!;
            var holder = IL.DeclareLocal(publication.Constructor.DeclaringType!);
            var raw = _ctx.Locals.GetLocal(array.Name.Lexeme)!;
            var exposed = IL.DefineLabel();
            var ordinary = IL.DeclareLocal(_ctx.Runtime!.ArrayStorage.Type);
            IL.Emit(OpCodes.Ldloc, raw);
            IL.Emit(OpCodes.Isinst, ordinary.LocalType);
            IL.Emit(OpCodes.Stloc, ordinary);
            IL.Emit(OpCodes.Ldloc, ordinary);
            IL.Emit(OpCodes.Brtrue, exposed);
            IL.Emit(OpCodes.Ldloc, raw);
            IL.Emit(OpCodes.Isinst, holder.LocalType);
            IL.Emit(OpCodes.Stloc, holder);
            IL.Emit(OpCodes.Ldloc, holder);
            IL.Emit(OpCodes.Brfalse, fallback);
            IL.Emit(OpCodes.Ldloc, holder);
            IL.Emit(OpCodes.Volatile);
            IL.Emit(OpCodes.Ldfld, publication.Observed);
            IL.Emit(OpCodes.Brfalse, fallback);
            IL.Emit(OpCodes.Ldloc, holder);
            IL.Emit(OpCodes.Call, publication.Read);
            IL.Emit(OpCodes.Isinst, ordinary.LocalType);
            IL.Emit(OpCodes.Stloc, ordinary);
            IL.Emit(OpCodes.Ldloc, ordinary);
            IL.Emit(OpCodes.Brfalse, fallback);
            // An ordinary producer may have stored the actual array directly.
            IL.MarkLabel(exposed);
            IL.Emit(OpCodes.Ldloc, ordinary);
            IL.Emit(OpCodes.Callvirt, _ctx.Runtime.ArrayStorage.IsNumericGetter);
            IL.Emit(OpCodes.Brtrue, fallback);
            IL.Emit(OpCodes.Ldloc, ordinary);
            IL.Emit(OpCodes.Stloc, list);
        }
        IL.Emit(OpCodes.Ldloc, list);
        IL.Emit(OpCodes.Brfalse, fallback);

        var span = IL.DeclareLocal(typeof(Span<object>));
        var length = typeof(Span<object>).GetProperty("Length")!.GetMethod!;
        IL.Emit(OpCodes.Ldloc, list);
        IL.Emit(OpCodes.Call, ObjectListAsSpan);
        IL.Emit(OpCodes.Stloc, span);
        if (useLength)
        {
            // An arguments object or a sparse tail can have an independent
            // length. Require an ordinary array whose entire length is dense.
            var arrayType = _ctx.Runtime!.ArrayStorage.Type;
            IL.Emit(OpCodes.Ldloc, list);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(_ctx.Types.Object, "GetType"));
            IL.Emit(OpCodes.Ldtoken, arrayType);
            IL.Emit(OpCodes.Call, _ctx.Types.TypeGetTypeFromHandle);
            IL.Emit(OpCodes.Bne_Un, fallback);
            IL.Emit(OpCodes.Ldloc, list);
            IL.Emit(OpCodes.Castclass, arrayType);
            IL.Emit(OpCodes.Callvirt, _ctx.Runtime.ArrayStorage.LongLengthGetter);
            IL.Emit(OpCodes.Ldloca, span);
            IL.Emit(OpCodes.Call, length);
            IL.Emit(OpCodes.Conv_I8);
            IL.Emit(OpCodes.Bne_Un, fallback);
            IL.Emit(OpCodes.Ldloca, span);
            IL.Emit(OpCodes.Call, length);
            IL.Emit(OpCodes.Ldc_I4_1);
            IL.Emit(OpCodes.Ble, fallback);
        }
        else
        {
            // Slice only after proving that the original loop would visit at
            // least one pair and that all indices fit the physical storage.
            var limit = IL.DeclareLocal(_ctx.Types.Int32);
            var full = IL.DefineLabel();
            if (range.FixedLimit is { } fixedLimit)
                IL.Emit(OpCodes.Ldc_I4, fixedLimit);
            else
            {
                // A boxed Number is stable. A user conversion must still run
                // on every test of the original loop condition.
                var number = IL.DeclareLocal(_ctx.Types.Double);
                IL.Emit(OpCodes.Ldarg, argument);
                if (boxed)
                {
                    IL.Emit(OpCodes.Isinst, _ctx.Types.Double);
                    IL.Emit(OpCodes.Brfalse, fallback);
                    IL.Emit(OpCodes.Ldarg, argument);
                    IL.Emit(OpCodes.Unbox_Any, _ctx.Types.Double);
                }
                IL.Emit(OpCodes.Stloc, number);
                IL.Emit(OpCodes.Ldloc, number);
                IL.Emit(OpCodes.Ldc_R8, 1d);
                IL.Emit(OpCodes.Ble_Un, fallback);
                // When the bound is the entire dense prefix, the span
                // already has the required length.
                IL.Emit(OpCodes.Ldloc, number);
                IL.Emit(OpCodes.Ldloca, span);
                IL.Emit(OpCodes.Call, length);
                IL.Emit(OpCodes.Conv_R8);
                IL.Emit(OpCodes.Beq, full);
                IL.Emit(OpCodes.Ldloc, number);
                IL.Emit(OpCodes.Ldloca, span);
                IL.Emit(OpCodes.Call, length);
                IL.Emit(OpCodes.Conv_R8);
                IL.Emit(OpCodes.Bgt, fallback);
                IL.Emit(OpCodes.Ldloc, number);
                IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(_ctx.Types.Math, "Ceiling", _ctx.Types.Double));
                IL.Emit(OpCodes.Conv_I4);
            }
            IL.Emit(OpCodes.Stloc, limit);
            IL.Emit(OpCodes.Ldloca, span);
            IL.Emit(OpCodes.Call, length);
            IL.Emit(OpCodes.Ldloc, limit);
            IL.Emit(OpCodes.Blt, fallback);
            IL.Emit(OpCodes.Ldloca, span);
            IL.Emit(OpCodes.Ldc_I4_0);
            IL.Emit(OpCodes.Ldloc, limit);
            IL.Emit(OpCodes.Call, typeof(Span<object>).GetMethod("Slice", [typeof(int), typeof(int)])!);
            IL.Emit(OpCodes.Stloc, span);
            IL.MarkLabel(full);
        }

        // Every adjacent pair has one odd index. Proving that this element is
        // a real task makes strict equality a reference comparison with either
        // neighbor, even if that neighbor has been replaced with a primitive.
        var neighbor = IL.DeclareLocal(_ctx.Types.Object);
        var task = IL.DeclareLocal(_ctx.Types.Object);
        var index = IL.DeclareLocal(_ctx.Types.Int32);
        bool equal = comparison.Operator.Type == TokenType.EQUAL_EQUAL_EQUAL;
        var matches = total == null ? null : IL.DeclareLocal(_ctx.Types.Int32);
        var finish = IL.DefineLabel();
        if (matches != null)
        {
            // An Int32 seed plus at most Int32.MaxValue unit increments is
            // exact as a Number. Other seeds may round after each increment.
            IL.Emit(OpCodes.Ldloc, total!);
            IL.Emit(OpCodes.Conv_I4);
            IL.Emit(OpCodes.Conv_R8);
            IL.Emit(OpCodes.Ldloc, total!);
            IL.Emit(OpCodes.Bne_Un, fallback);
            IL.Emit(OpCodes.Ldc_I4_0);
            IL.Emit(OpCodes.Stloc, matches);
        }
        var resume = IL.DefineLabel();
        var start = IL.DefineLabel();
        var get = typeof(Span<object>).GetProperty("Item")!.GetMethod!;
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Stloc, index);
        Read(neighbor, first: true);
        IL.MarkLabel(start);
        CompareNext(task);
        CompareNext(neighbor);
        IL.Emit(OpCodes.Br, start);
        IL.MarkLabel(finish);
        Publish();
        IL.Emit(OpCodes.Br, complete);
        // Resume at the first uncertain pair or taken exit. This leaves any
        // return or throw expression to ordinary emission at the actual index.
        IL.MarkLabel(resume);
        Publish();
        IL.Emit(OpCodes.Ldloc, index);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Stloc, range.Counter);
        IL.MarkLabel(fallback);
        SetStackUnknown();
        return complete;

        void Publish()
        {
            if (matches == null) return;
            // Pairs [1, index) have been compared. A miss must leave this
            // pair for ordinary evaluation. Keep a -0 seed if no ++ ran.
            var unchanged = IL.DefineLabel();
            var delta = IL.DeclareLocal(_ctx.Types.Int32);
            if (!equal)
            {
                IL.Emit(OpCodes.Ldloc, index);
                IL.Emit(OpCodes.Ldc_I4_1);
                IL.Emit(OpCodes.Sub);
            }
            IL.Emit(OpCodes.Ldloc, matches);
            if (!equal) IL.Emit(OpCodes.Sub);
            IL.Emit(OpCodes.Stloc, delta);
            IL.Emit(OpCodes.Ldloc, delta);
            IL.Emit(OpCodes.Brfalse, unchanged);
            IL.Emit(OpCodes.Ldloc, total!);
            IL.Emit(OpCodes.Ldloc, delta);
            IL.Emit(OpCodes.Conv_R8);
            IL.Emit(OpCodes.Add);
            IL.Emit(OpCodes.Stloc, total!);
            IL.MarkLabel(unchanged);
        }

        void CompareNext(LocalBuilder slot)
        {
            EmitCancellationCheck(Publish);
            IL.Emit(OpCodes.Ldloc, index);
            IL.Emit(OpCodes.Ldloca, span);
            IL.Emit(OpCodes.Call, length);
            IL.Emit(OpCodes.Bge_Un, finish);
            Read(slot);
            if (matches != null) IL.Emit(OpCodes.Ldloc, matches);
            IL.Emit(OpCodes.Ldloc, task);
            IL.Emit(OpCodes.Ldloc, neighbor);
            if (matches == null)
                IL.Emit(equal ? OpCodes.Beq : OpCodes.Bne_Un, resume);
            else
            {
                IL.Emit(OpCodes.Ceq);
                IL.Emit(OpCodes.Add);
                IL.Emit(OpCodes.Stloc, matches);
            }
            IL.Emit(OpCodes.Ldloc, index);
            IL.Emit(OpCodes.Ldc_I4_1);
            IL.Emit(OpCodes.Add);
            IL.Emit(OpCodes.Stloc, index);
        }

        void Read(LocalBuilder slot, bool first = false)
        {
            IL.Emit(OpCodes.Ldloca, span);
            if (first) IL.Emit(OpCodes.Ldc_I4_0);
            else IL.Emit(OpCodes.Ldloc, index);
            IL.Emit(OpCodes.Call, get);
            IL.Emit(OpCodes.Ldind_Ref);
            IL.Emit(OpCodes.Stloc, slot);
            IL.Emit(OpCodes.Ldloc, slot);
            if (slot == neighbor)
            {
                IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.ArrayStorage.HoleInstance);
                IL.Emit(OpCodes.Beq, resume);
                return;
            }
            IL.Emit(OpCodes.Brfalse, resume);
            IL.Emit(OpCodes.Ldloc, slot);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(_ctx.Types.Object, "GetType"));
            IL.Emit(OpCodes.Ldtoken, _ctx.Types.TaskOfObject);
            IL.Emit(OpCodes.Call, _ctx.Types.TypeGetTypeFromHandle);
            IL.Emit(OpCodes.Bne_Un, resume);
        }
    }
}
