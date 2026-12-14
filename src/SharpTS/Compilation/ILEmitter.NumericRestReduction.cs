using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    private bool IsPlainParameter(Expr.Variable variable, Type parameterType, out int slot)
    {
        slot = -1;
        return !_ctx.Locals.HasLocal(variable.Name.Lexeme) &&
            !_ctx.CellBindingLocals.ContainsKey(variable.Name.Lexeme) &&
            _ctx.TryGetParameter(variable.Name.Lexeme, out slot) &&
            _ctx.TryGetParameterType(variable.Name.Lexeme, out var actual) && actual == parameterType &&
            _ctx.TypeMap?.GetValueBinding(variable.Name) is { } symbol &&
            _ctx.ClosureAnalyzer?.IsUncapturedFunctionBinding(variable, symbol, _ctx.TypeMap, requireParameter: true) == true;
    }

    // Version a counted scalar reduction only when every selected callback has
    // a four-Number entry and the seed is a Number. A miss must take the ordinary
    // loop from its beginning: JavaScript + can start concatenating on any call.
    private Label? EmitGuardedNumericRestReduction(Stmt.For loop, string? counterName)
    {
        if (counterName is null || _ctx.ExceptionBlockDepth != 0 || _ctx.TypeMap is not { } types ||
            _ctx.ClosureAnalyzer is not { } closures || _ctx.Runtime is not { } runtime ||
            loop.Initializer is not Stmt.Var { IsVar: false, Initializer: Expr.Literal { Value: 0d } } induction ||
            loop.Increment is not Expr.PostfixIncrement { Operator.Type: TokenType.PLUS_PLUS, Operand: Expr.Variable step } ||
            loop.Condition is not Expr.Binary { Operator.Type: TokenType.LESS, Left: Expr.Variable index, Right: Expr.Variable bound } ||
            types.GetValueBinding(induction.Name) is not { } counterBinding || types.GetValueBinding(index.Name) != counterBinding ||
            types.GetValueBinding(step.Name) != counterBinding || induction.Name.Lexeme != counterName ||
            _ctx.Locals.GetLocal(counterName) is not { } counter || counter.LocalType != _ctx.Types.Int64 ||
            !IsPlainParameter(bound, _ctx.Types.Double, out int boundArg))
            return null;

        List<Stmt> body = loop.Body is Stmt.Block block ? block.Statements : [loop.Body];
        if (body.Count is not (1 or 2) ||
            body[^1] is not Stmt.Expression { Expr: Expr.Assign { Name: var dest, Value: Expr.Binary
                { Operator.Type: TokenType.PLUS, Left: Expr.Variable previous, Right: Expr.Call
                { Optional: false, Callee: Expr.Variable op, Arguments.Count: 4 } call } } } ||
            types.GetValueBinding(dest) is not { } accumulatorBinding || types.GetValueBinding(previous.Name) != accumulatorBinding ||
            !closures.IsUncapturedFunctionBinding(previous, accumulatorBinding, types) ||
            _ctx.Locals.GetLocal(dest.Lexeme) is not { } accumulator || accumulator.LocalType != _ctx.Types.Object ||
            _ctx.HasLoopBodyBindingAccess(dest.Lexeme) || call.Arguments.Any(arg => !IsCounterNumber(arg)))
            return null;

        int firstArg, secondArg = -1;
        MethodBuilder? firstCompanion = null, secondCompanion = null;
        Expr? selection = null;
        if (body.Count == 1)
        {
            if (!IsPlainParameter(op, _ctx.Types.Object, out firstArg)) return null;
        }
        else
        {
            if (body[0] is not Stmt.Const { Name: var name, Initializer: Expr.Ternary
                    { ThenBranch: Expr.Variable first, ElseBranch: Expr.Variable second, Condition: Expr.Binary test } } ||
                types.GetValueBinding(name) is not { } choice || types.GetValueBinding(op.Name) != choice ||
                name.Lexeme == first.Name.Lexeme || name.Lexeme == second.Name.Lexeme ||
                test.Operator.Type is not (TokenType.EQUAL_EQUAL or TokenType.EQUAL_EQUAL_EQUAL or TokenType.BANG_EQUAL or
                    TokenType.BANG_EQUAL_EQUAL or TokenType.LESS or TokenType.LESS_EQUAL or TokenType.GREATER or TokenType.GREATER_EQUAL) ||
                !IsCounterNumber(test.Left) || !IsCounterNumber(test.Right))
                return null;
            if (!IsPlainParameter(first, _ctx.Types.Object, out firstArg) ||
                !IsPlainParameter(second, _ctx.Types.Object, out secondArg))
            {
                firstCompanion = ResolveCompanion(first);
                secondCompanion = ResolveCompanion(second);
                if (firstCompanion == null || secondCompanion == null) return null;
            }
            selection = test;
        }

        var fallback = IL.DefineLabel();
        var complete = _ctx.ILBuilder.DefineLabel("rest_reduction_complete");
        var finish = IL.DefineLabel();
        var sum = IL.DeclareLocal(_ctx.Types.Double);
        var entryType = typeof(Func<double, double, double, double, double>);
        // Above the safe integer limit JavaScript's counter can stop advancing.
        IL.Emit(OpCodes.Ldarg, boundArg);
        IL.Emit(OpCodes.Ldc_R8, (double)MaxSafeInteger);
        IL.Emit(OpCodes.Bgt_Un, fallback);
        IL.Emit(OpCodes.Ldloc, accumulator);
        IL.Emit(OpCodes.Isinst, _ctx.Types.Double);
        IL.Emit(OpCodes.Brfalse, fallback);
        var firstEntry = firstCompanion is null ? GuardEntry(firstArg) : null;
        var secondEntry = selection is not null && secondCompanion is null ? GuardEntry(secondArg) : null;
        IL.Emit(OpCodes.Ldloc, accumulator);
        IL.Emit(OpCodes.Unbox_Any, _ctx.Types.Double);
        IL.Emit(OpCodes.Stloc, sum);
        if (selection is null && types.GetValueBinding(op.Name) is { } parameter &&
            _ctx.NumericRest4Hints?.GetValueOrDefault(parameter) is { } hint)
        {
            // GuardEntry already checked the wrapper's capability. Compare by
            // reference so an unrelated callable can never select this body.
            IL.Emit(OpCodes.Ldarg, firstArg);
            IL.Emit(OpCodes.Castclass, runtime.FunctionValues.Type);
            IL.Emit(OpCodes.Call, runtime.FunctionValues.GetMethodInfo);
            // GetMethodFromHandle can allocate even after warmup. All calls
            // for this declaration share the same immutable expected method.
            var cached = hint.CachedMethod ??= _ctx.ProgramType!.DefineField(
                $"{hint.Method.Name}$numericRest4<Method>", _ctx.Types.MethodInfo, FieldAttributes.Static | FieldAttributes.Private);
            var ready = IL.DefineLabel();
            IL.Emit(OpCodes.Ldsfld, cached);
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Brtrue, ready);
            IL.Emit(OpCodes.Pop);
            _ctx.Types.EmitLoadMethodInfoViaHandle(IL, hint.Method);
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Stsfld, cached);
            IL.MarkLabel(ready);
            var indirect = IL.DefineLabel();
            IL.Emit(OpCodes.Bne_Un, indirect);
            var directStart = BeginReduction();
            EmitCompanionCall(hint.Companion);
            EndReduction(directStart);
            IL.MarkLabel(indirect);
        }

        var start = BeginReduction();
        if (selection is null)
            IL.Emit(OpCodes.Ldloc, firstEntry!);
        else
        {
            var alternate = IL.DefineLabel();
            var selected = IL.DefineLabel();
            EmitConditionCheck(selection);
            IL.Emit(OpCodes.Brfalse, alternate);
            if (firstCompanion != null) EmitCompanionCall(firstCompanion);
            else IL.Emit(OpCodes.Ldloc, firstEntry!);
            IL.Emit(OpCodes.Br, selected);
            IL.MarkLabel(alternate);
            if (secondCompanion != null) EmitCompanionCall(secondCompanion);
            else IL.Emit(OpCodes.Ldloc, secondEntry!);
            IL.MarkLabel(selected);
        }
        if (firstCompanion is null)
        {
            foreach (var argument in call.Arguments) EmitExpressionAsDouble(argument);
            IL.Emit(OpCodes.Callvirt, entryType.GetMethod("Invoke")!);
        }
        EndReduction(start);
        IL.MarkLabel(finish);
        IL.Emit(OpCodes.Ldloc, sum);
        IL.Emit(OpCodes.Box, _ctx.Types.Double);
        IL.Emit(OpCodes.Stloc, accumulator);
        IL.Emit(OpCodes.Br, complete);
        IL.MarkLabel(fallback);
        SetStackUnknown();
        return complete;

        bool IsCounterNumber(Expr expr) => expr switch
        {
            Expr.Literal { Value: double } => true,
            Expr.Variable variable => types.GetValueBinding(variable.Name) == counterBinding,
            Expr.Grouping group => IsCounterNumber(group.Expression),
            Expr.Binary b when b.Operator.Type is TokenType.PLUS or TokenType.MINUS or TokenType.STAR or
                TokenType.SLASH or TokenType.PERCENT => IsCounterNumber(b.Left) && IsCounterNumber(b.Right),
            _ => false
        };

        MethodBuilder? ResolveCompanion(Expr.Variable variable)
        {
            // A local, capture, or live module slot must still resolve as a value.
            // Also match the checked declaration so a same-named method from
            // another scope cannot grant permission to bypass value dispatch.
            string name = variable.Name.Lexeme;
            if (Resolver.HasVariable(name) || TryGetClassDefinitionCaptureSlot(name, out _) ||
                _ctx.HasLoopBodyBindingAccess(name) ||
                !_ctx.Functions.TryGetValue(_ctx.ResolveFunctionName(name), out var method) ||
                _ctx.NumericRest4Companions?.TryGetValue(method, out var target) != true ||
                types.GetValueBinding(variable.Name) is not { } binding ||
                types.GetValueBinding(target.Declaration) != binding)
                return null;
            return target.Companion;
        }

        Label BeginReduction()
        {
            var backEdge = IL.DefineLabel();
            IL.MarkLabel(backEdge);
            EmitCancellationCheck();
            IL.Emit(OpCodes.Ldloc, counter);
            IL.Emit(OpCodes.Conv_R8);
            IL.Emit(OpCodes.Ldarg, boundArg);
            IL.Emit(OpCodes.Bge_Un, finish);
            IL.Emit(OpCodes.Ldloc, sum);
            return backEdge;
        }

        void EndReduction(Label backEdge)
        {
            IL.Emit(OpCodes.Add);
            IL.Emit(OpCodes.Stloc, sum);
            IL.Emit(OpCodes.Ldloc, counter);
            IL.Emit(OpCodes.Ldc_I4_1);
            IL.Emit(OpCodes.Conv_I8);
            IL.Emit(OpCodes.Add);
            IL.Emit(OpCodes.Stloc, counter);
            IL.Emit(OpCodes.Br, backEdge);
        }

        void EmitCompanionCall(MethodBuilder companion)
        {
            foreach (var argument in call.Arguments) EmitExpressionAsDouble(argument);
            // Match the delegate's cancellation poll after argument evaluation.
            IL.Emit(OpCodes.Call, runtime.Cancellation.Check);
            IL.Emit(OpCodes.Call, companion);
        }

        LocalBuilder GuardEntry(int parameter)
        {
            var entry = IL.DeclareLocal(entryType);
            var wrapper = IL.DeclareLocal(runtime.FunctionValues.Type);
            IL.Emit(OpCodes.Ldarg, parameter);
            IL.Emit(OpCodes.Isinst, runtime.FunctionValues.Type);
            IL.Emit(OpCodes.Stloc, wrapper);
            IL.Emit(OpCodes.Ldloc, wrapper);
            IL.Emit(OpCodes.Brfalse, fallback);
            IL.Emit(OpCodes.Ldloc, wrapper);
            IL.Emit(OpCodes.Ldfld, runtime.FunctionValues.NumericRest4Field);
            IL.Emit(OpCodes.Stloc, entry);
            IL.Emit(OpCodes.Ldloc, entry);
            IL.Emit(OpCodes.Brfalse, fallback);
            return entry;
        }
    }
}
