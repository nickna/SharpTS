using System.Reflection.Emit;
using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    // Count a strict comparison whose operands are stable throughout a
    // synchronous loop. An alternating store gives two stable comparisons,
    // one for each parity. No guest calls or suspension may cross the reads.
    private Label? EmitPromiseFieldCount(Stmt.For loop, AscendingIntegerLoop? ascending)
    {
        if (ascending is not { From: 0 } range || range.FixedLimit is < 2 || loop.Initializer is not Stmt.Var induction ||
            _ctx.Locals.SymbolSink != null || _ctx.ExceptionBlockDepth != 0 || _staticEvalCompletionCapture != null ||
            _ctx.TypeMap is not { } types || _ctx.RuntimeFeatures is not { } features ||
            features.PromiseFieldReads.Count == 0)
            return null;

        static Stmt Single(Stmt body) => body is Stmt.Block { Statements: [var only] } ? only : body;
        Stmt test = Single(loop.Body);
        Expr.Set? store = null;
        if (test is Stmt.Block { Statements: [Stmt.Expression { Expr: Expr.Set write }, var last] })
            (store, test) = (write, last);

        if (test is not Stmt.If { Condition: Expr.Binary comparison, ElseBranch: null } branch ||
            comparison.Operator.Type is not (TokenType.EQUAL_EQUAL_EQUAL or TokenType.BANG_EQUAL_EQUAL) ||
            !features.PromiseFieldReads.TryGetValue(comparison.Left, out var plan) || plan.RequiresGuard ||
            comparison.Right is not Expr.Variable expected || !types.IsConstBinding(expected.Name) ||
            types.Get(expected) is not (TypeInfo.Promise or TypeInfo.Any) ||
            Single(branch.ThenBranch) is not Stmt.Expression { Expr: Expr.PostfixIncrement {
                Operator.Type: TokenType.PLUS_PLUS, Operand: Expr.Variable sum } } ||
            types.IsConstBinding(sum.Name) || GetPrivateLoopLocal(sum) is not { } total ||
            total.LocalType != _ctx.Types.Double || HasRawNumericValue(sum))
            return null;

        var member = comparison.Left is Expr.Call call ? call.Callee : comparison.Left;
        string name = plan.Source.Name.Lexeme;
        if (member is not Expr.Get { Object: Expr.Variable receiver } ||
            types.Get(receiver) is not TypeInfo.Instance { ResolvedClassType: TypeInfo.Class cls } instance ||
            !_ctx.Classes.TryGetValue(_ctx.ResolveClassName(instance, cls.Name), out var owner) ||
            owner.IsGenericType || _ctx.ClassRegistry is not { } registry ||
            registry.NativeOwnProperties?.ContainsOwner(owner) == true ||
            !registry.TryGetOwnGuestDataField(owner, name, out var field) ||
            !ReferenceEquals(field.Source, plan.Source) || field.NativeType != _ctx.Types.Object ||
            field.NativeGetter == null || registry.HasOwnGuestAccessorBarrier(owner, name))
            return null;

        Expr.Variable? even = null, odd = null;
        if (store != null)
        {
            if (field.NativeSetter == null || plan.Source.IsReadonly ||
                store.Object is not Expr.Variable writer || store.Name.Lexeme != name ||
                types.GetValueBinding(writer.Name) != types.GetValueBinding(receiver.Name) ||
                store.Value is not Expr.Ternary { Condition: Expr.Binary {
                    Left: var mask, Operator.Type: TokenType.EQUAL_EQUAL_EQUAL, Right: Expr.Literal { Value: 0d } },
                    ThenBranch: Expr.Variable first, ElseBranch: Expr.Variable second } ||
                ExpressionUnwrapper.Unwrap(mask) is not Expr.Binary { Left: Expr.Variable index,
                    Operator.Type: TokenType.AMPERSAND, Right: Expr.Literal { Value: 1d } } ||
                types.GetValueBinding(index.Name) != types.GetValueBinding(induction.Name) ||
                !types.IsConstBinding(first.Name) || !types.IsConstBinding(second.Name) ||
                types.Get(first) is not (TypeInfo.Promise or TypeInfo.Any) ||
                types.Get(second) is not (TypeInfo.Promise or TypeInfo.Any))
                return null;
            (even, odd) = (first, second);
        }

        int argument = 0;
        if (range.FixedLimit == null && (range.Bound is not Expr.Variable bound ||
            !IsPlainLoopNumberParameter(bound, out argument) || HasRawNumericValue(bound)))
            return null;

        return EmitGuardedFieldCount(range, argument, total, receiver, field, expected,
            comparison.Operator.Type == TokenType.EQUAL_EQUAL_EQUAL, even, odd);
    }

    private Label EmitGuardedFieldCount(AscendingIntegerLoop range, int argument, LocalBuilder total,
        Expr.Variable receiver, GuestDataField field, Expr.Variable expected, bool equal,
        Expr.Variable? even, Expr.Variable? odd)
    {
        var fallback = IL.DefineLabel();
        var complete = _ctx.ILBuilder.DefineLabel("promise_count_complete");
        var trips = IL.DeclareLocal(_ctx.Types.Int32);
        // Leave zero trips, one trip, coercion and precision boundaries to
        // the original loop. In particular, do not touch an unchosen operand.
        if (range.FixedLimit is { } limit)
        {
            IL.Emit(OpCodes.Ldc_I4, limit);
        }
        else
        {
            IL.Emit(OpCodes.Ldarg, argument);
            IL.Emit(OpCodes.Ldc_R8, 1d);
            IL.Emit(OpCodes.Ble_Un, fallback);
            IL.Emit(OpCodes.Ldarg, argument);
            IL.Emit(OpCodes.Ldc_R8, (double)int.MaxValue);
            IL.Emit(OpCodes.Bgt, fallback);
            IL.Emit(OpCodes.Ldarg, argument);
            IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(_ctx.Types.Math, "Ceiling", _ctx.Types.Double));
            IL.Emit(OpCodes.Conv_I4);
        }
        IL.Emit(OpCodes.Stloc, trips);
        EmitExactIntegerGuard(total, int.MinValue, int.MaxValue, fallback);
        EmitCancellationCheck();

        var holder = IL.DeclareLocal(field.DeclaringType);
        Load(receiver);
        IL.Emit(OpCodes.Isinst, holder.LocalType);
        IL.Emit(OpCodes.Stloc, holder);
        IL.Emit(OpCodes.Ldloc, holder);
        IL.Emit(OpCodes.Brfalse, fallback);

        if (even == null)
        {
            IL.Emit(OpCodes.Ldloc, holder);
            IL.Emit(OpCodes.Callvirt, field.NativeGetter!);
        }
        else Load(even);
        var value = CheckTask(fallback);
        // Preserve the first store if a later lexical read throws. Subsequent
        // stores target this same private, installed data field.
        if (even != null) Write(value);
        var target = IL.DeclareLocal(_ctx.Types.Object);
        Load(expected);
        IL.Emit(OpCodes.Stloc, target);
        if (odd == null)
        {
            AddMatches(value, trips);
        }
        else
        {
            var resume = IL.DefineLabel();
            var finish = IL.DefineLabel();
            Load(odd);
            var other = CheckTask(resume);
            // The first value is already installed. Only even-length loops
            // finish on the other value. The two references can be identical.
            IL.Emit(OpCodes.Ldloc, trips);
            IL.Emit(OpCodes.Ldc_I4_1);
            IL.Emit(OpCodes.And);
            IL.Emit(OpCodes.Brtrue, finish);
            Write(other);
            IL.MarkLabel(finish);
            var pairs = IL.DeclareLocal(_ctx.Types.Int32);
            IL.Emit(OpCodes.Ldloc, trips);
            IL.Emit(OpCodes.Ldc_I4_1);
            IL.Emit(OpCodes.Shr);
            IL.Emit(OpCodes.Stloc, pairs);
            IL.Emit(OpCodes.Ldloc, trips);
            IL.Emit(OpCodes.Ldloc, pairs);
            IL.Emit(OpCodes.Sub);
            IL.Emit(OpCodes.Stloc, trips);
            AddMatches(other, pairs);
            AddMatches(value, trips);
            var done = IL.DefineLabel();
            IL.Emit(OpCodes.Br, done);
            IL.MarkLabel(resume);
            // Only the first assignment has executed. Count it and resume
            // before the first non-task value, using normal strict equality.
            IL.Emit(OpCodes.Ldc_I4_1);
            IL.Emit(OpCodes.Stloc, trips);
            AddMatches(value, trips);
            IL.Emit(OpCodes.Ldc_I8, 1L);
            IL.Emit(OpCodes.Stloc, range.Counter);
            IL.Emit(OpCodes.Br, fallback);
            IL.MarkLabel(done);
        }
        EmitCancellationCheck();
        IL.Emit(OpCodes.Br, complete);
        IL.MarkLabel(fallback);
        SetStackUnknown();
        return complete;

        void Load(Expr.Variable variable)
        {
            EmitExpression(variable);
            EnsureBoxed();
        }

        LocalBuilder CheckTask(Label miss)
        {
            var task = IL.DeclareLocal(_ctx.Types.Object);
            IL.Emit(OpCodes.Stloc, task);
            IL.Emit(OpCodes.Ldloc, task);
            IL.Emit(OpCodes.Brfalse, miss);
            IL.Emit(OpCodes.Ldloc, task);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethodNoParams(_ctx.Types.Object, "GetType"));
            IL.Emit(OpCodes.Ldtoken, _ctx.Types.TaskOfObject);
            IL.Emit(OpCodes.Call, _ctx.Types.TypeGetTypeFromHandle);
            IL.Emit(OpCodes.Bne_Un, miss);
            return task;
        }

        void Write(LocalBuilder source)
        {
            IL.Emit(OpCodes.Ldloc, holder);
            IL.Emit(OpCodes.Ldloc, source);
            IL.Emit(OpCodes.Callvirt, field.NativeSetter!);
        }

        void AddMatches(LocalBuilder source, LocalBuilder count)
        {
            // Skipping a miss preserves a negative zero seed.
            var miss = IL.DefineLabel();
            IL.Emit(OpCodes.Ldloc, source);
            IL.Emit(OpCodes.Ldloc, target);
            IL.Emit(equal ? OpCodes.Bne_Un : OpCodes.Beq, miss);
            IL.Emit(OpCodes.Ldloc, total);
            IL.Emit(OpCodes.Ldloc, count);
            IL.Emit(OpCodes.Conv_R8);
            IL.Emit(OpCodes.Add);
            IL.Emit(OpCodes.Stloc, total);
            IL.MarkLabel(miss);
        }
    }
}
