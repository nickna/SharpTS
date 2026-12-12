using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    // For sum = (sum + i) % m the intermediate remainders are unobservable
    // when the only statement updates a private local. Reduce once on exit.
    private Label? EmitGuardedModularSum(Stmt.For loop, AscendingIntegerLoop? ascending)
    {
        if (ascending is not { From: >= 0 } range || !ForLoopAnalyzer.IntegerModuloEnabled ||
            _ctx.Locals.SymbolSink != null || _ctx.ExceptionBlockDepth != 0 ||
            _ctx.TypeMap is not { } types || _ctx.ClosureAnalyzer is not { } closures ||
            loop.Initializer is not Stmt.Var induction ||
            types.GetValueBinding(induction.Name) is not { } counterBinding)
            return null;

        var body = loop.Body is Stmt.Block { Statements: [var single] } ? single : loop.Body;
        if (body is not Stmt.Expression { Expr: Expr.Assign
                { IsVarRedeclaration: false, IsLexicalInitialization: false, Name: var target } assign } ||
            ExpressionUnwrapper.Unwrap(assign.Value) is not Expr.Binary { Operator.Type: TokenType.PERCENT } remainder ||
            !TryGetInt32Literal(ExpressionUnwrapper.Unwrap(remainder.Right), out int divisor) || divisor <= 0 ||
            ExpressionUnwrapper.Unwrap(remainder.Left) is not Expr.Binary { Operator.Type: TokenType.PLUS } addition ||
            ExpressionUnwrapper.Unwrap(addition.Left) is not Expr.Variable sum ||
            ExpressionUnwrapper.Unwrap(addition.Right) is not Expr.Variable index ||
            types.GetValueBinding(target) is not { } destination || destination == counterBinding)
            return null;

        if (types.GetValueBinding(sum.Name) == counterBinding) (index, sum) = (sum, index);
        if (types.GetValueBinding(index.Name) != counterBinding || types.GetValueBinding(sum.Name) != destination ||
            !closures.IsUncapturedFunctionBinding(sum, destination, types) ||
            types.IsConstBinding(target) || types.IsRawNumericStorage(target) ||
            !IsPrimitiveNumericStorage(target.Lexeme) || _ctx.TryGetParameter(target.Lexeme, out _) ||
            _ctx.Locals.GetLocal(target.Lexeme) is not { } accumulator || accumulator.LocalType != _ctx.Types.Double)
            return null;

        int boundArg = -1;
        if (range.FixedLimit == null && (range.Bound is not Expr.Variable bound ||
            !IsPlainParameter(bound, _ctx.Types.Double, out boundArg) || !IsPrimitiveNumericStorage(bound.Name.Lexeme)))
            return null;

        // Short invocations can spend the entire loop in instrumented Tier 0.
        // The guarded integer loop needs no receiver profile to optimize.
        if (_ctx.CurrentMethod is MethodBuilder method)
            method.SetImplementationFlags(method.GetMethodImplementationFlags() | MethodImplAttributes.AggressiveOptimization);

        var fallback = IL.DefineLabel();
        var complete = _ctx.ILBuilder.DefineLabel("modular_sum_complete");
        var start = IL.DefineLabel();
        var finish = IL.DefineLabel();
        var end = IL.DeclareLocal(_ctx.Types.Int64);
        var total = IL.DeclareLocal(_ctx.Types.Int64);

        if (range.FixedLimit is { } limit)
        {
            IL.Emit(OpCodes.Ldc_I8, (long)limit);
            IL.Emit(OpCodes.Stloc, end);
        }
        else
        {
            // Require an exact Int32 bound and at least one iteration. An empty
            // loop must preserve the original seed, including -0 and values >= m.
            IL.Emit(OpCodes.Ldarg, boundArg);
            IL.Emit(OpCodes.Conv_I4);
            IL.Emit(OpCodes.Conv_I8);
            IL.Emit(OpCodes.Stloc, end);
            IL.Emit(OpCodes.Ldloc, end);
            IL.Emit(OpCodes.Conv_R8);
            IL.Emit(OpCodes.Ldarg, boundArg);
            IL.Emit(OpCodes.Bne_Un, fallback);
            IL.Emit(OpCodes.Ldloc, end);
            IL.Emit(OpCodes.Ldloc, range.Counter);
            IL.Emit(OpCodes.Ble, fallback);
        }

        // Each original dividend is at most twice Int32.MaxValue, exact in
        // binary64. The unreduced sum of all counters plus the seed fits in
        // Int64 even at the largest admitted bound. Keep polling on every trip.
        EmitExactIntegerGuard(accumulator, 0, int.MaxValue, fallback);
        IL.Emit(OpCodes.Ldloc, accumulator);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Stloc, total);
        IL.MarkLabel(start);
        EmitCancellationCheck();
        IL.Emit(OpCodes.Ldloc, range.Counter);
        IL.Emit(OpCodes.Ldloc, end);
        IL.Emit(OpCodes.Bge, finish);
        IL.Emit(OpCodes.Ldloc, total);
        IL.Emit(OpCodes.Ldloc, range.Counter);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, total);
        IL.Emit(OpCodes.Ldloc, range.Counter);
        IL.Emit(OpCodes.Ldc_I8, 1L);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, range.Counter);
        IL.Emit(OpCodes.Br, start);
        IL.MarkLabel(finish);
        IL.Emit(OpCodes.Ldloc, total);
        IL.Emit(OpCodes.Ldc_I8, (long)divisor);
        IL.Emit(OpCodes.Rem_Un);
        IL.Emit(OpCodes.Conv_R8);
        IL.Emit(OpCodes.Stloc, accumulator);
        IL.Emit(OpCodes.Br, complete);
        IL.MarkLabel(fallback);
        SetStackUnknown();
        return complete;
    }

    // For a fixed number of iterations of x += step; sum += x % divisor,
    // prove the entire progression fits once, before touching either local.
    private Label? EmitGuardedRemainderReduction(Stmt.For loop, long? tripCount)
    {
        // Debug builds need the body sequence points and live source locals on every iteration.
        if (tripCount is not { } count || !ForLoopAnalyzer.IntegerModuloEnabled ||
            _ctx.Locals.SymbolSink != null || _ctx.ExceptionBlockDepth != 0 ||
            _ctx.TypeMap is not { } types || _ctx.ClosureAnalyzer is not { } closures ||
            loop.Body is not Stmt.Block { Statements: [var advance, var reduce] } ||
            LocalAddition(advance) is not { } update || !TryGetInt32Literal(update.Term, out int step) || step <= 0 ||
            LocalAddition(reduce) is not { } sum || sum.Local == update.Local ||
            sum.Term is not Expr.Binary { Operator.Type: TokenType.PERCENT, Left: Expr.Variable dividend } modulo ||
            types.GetValueBinding(dividend.Name) is not { } binding || types.GetValueBinding(update.Name) != binding ||
            !closures.IsUncapturedFunctionBinding(dividend, binding, types) ||
            !TryGetInt32Literal(modulo.Right, out int divisor) || divisor <= 0)
            return null;

        long distance = count * step;
        if (distance > int.MaxValue) return null;

        var fallback = IL.DefineLabel();
        var complete = _ctx.ILBuilder.DefineLabel("remainder_reduction_complete");
        var start = IL.DefineLabel();
        var finish = IL.DefineLabel();
        var current = IL.DeclareLocal(_ctx.Types.Int32);
        var end = IL.DeclareLocal(_ctx.Types.Int32);

        // Every dividend is strictly positive (including when the seed is -0).
        // The loop-local counter is otherwise unused, so stop at the exact final x.
        EmitExactIntegerGuard(update.Local, 0, int.MaxValue - distance, fallback);
        IL.Emit(OpCodes.Ldloc, update.Local);
        IL.Emit(OpCodes.Conv_I4);
        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Stloc, current);
        IL.Emit(OpCodes.Ldc_I4, (int)distance);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, end);
        IL.MarkLabel(start);
        EmitCancellationCheck();
        IL.Emit(OpCodes.Ldloc, current);
        IL.Emit(OpCodes.Ldloc, end);
        IL.Emit(OpCodes.Beq, finish);
        IL.Emit(OpCodes.Ldloc, current);
        IL.Emit(OpCodes.Ldc_I4, step);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, current);
        // Keep each Number addition, even for fractional or very large sums.
        IL.Emit(OpCodes.Ldloc, sum.Local);
        IL.Emit(OpCodes.Ldloc, current);
        IL.Emit(OpCodes.Ldc_I4, divisor);
        IL.Emit(OpCodes.Rem_Un);
        IL.Emit(OpCodes.Conv_R8);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, sum.Local);
        IL.Emit(OpCodes.Br, start);
        IL.MarkLabel(finish);
        IL.Emit(OpCodes.Ldloc, current);
        IL.Emit(OpCodes.Conv_R8);
        IL.Emit(OpCodes.Stloc, update.Local);
        IL.Emit(OpCodes.Br, complete);
        IL.MarkLabel(fallback);
        SetStackUnknown();
        return complete;

        (Token Name, LocalBuilder Local, Expr Term)? LocalAddition(Stmt statement)
        {
            if (statement is not Stmt.Expression expression) return null;
            Token target;
            Expr term;
            switch (expression.Expr)
            {
                case Expr.Assign { IsVarRedeclaration: false, IsLexicalInitialization: false, Name: var name } assign
                    when ExpressionUnwrapper.Unwrap(assign.Value) is Expr.Binary
                        { Operator.Type: TokenType.PLUS, Left: Expr.Variable read, Right: var addend } &&
                    types.GetValueBinding(name) is { } symbol && types.GetValueBinding(read.Name) == symbol &&
                    closures.IsUncapturedFunctionBinding(read, symbol, types):
                    (target, term) = (name, addend);
                    break;
                case Expr.CompoundAssign { Operator.Type: TokenType.PLUS_EQUAL } compound:
                    (target, term) = (compound.Name, compound.Value);
                    break;
                default:
                    return null;
            }
            if (types.GetValueBinding(target) is null || types.IsConstBinding(target) || types.IsRawNumericStorage(target) ||
                !IsPrimitiveNumericStorage(target.Lexeme) || _ctx.TryGetParameter(target.Lexeme, out _) ||
                _ctx.Locals.GetLocal(target.Lexeme) is not { } local || local.LocalType != _ctx.Types.Double)
                return null;
            return (target, local, ExpressionUnwrapper.Unwrap(term));
        }
    }
}
