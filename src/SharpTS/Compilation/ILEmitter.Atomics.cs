using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    private readonly record struct DiscardedAtomicAdd(Expr Receiver, Expr Index, Expr Value, bool Unsigned);

    private DiscardedAtomicAdd? GetDiscardedAtomicAdd(Expr expression) =>
        expression is Expr.Call
        {
            Optional: false,
            Callee: Expr.Get { Optional: false, Object: Expr.Variable { Name.Lexeme: "Atomics" }, Name.Lexeme: "add" },
            Arguments: [var receiver, var index, var value]
        } && !Resolver.HasVariable("Atomics") && !_ctx.HasVisibleValueBinding("Atomics") &&
        !_ctx.HasLoopBodyBindingAccess("Atomics") &&
        _ctx.TypeMap?.Get(receiver) is TypeSystem.TypeInfo.TypedArray { ElementType: "Int32" or "Uint32" } array
            ? new(receiver, index, value, array.ElementType == "Uint32")
            : null;

    // Worker messages supply boxed values even for locals annotated as number. Check
    // their actual representation once. A failed guard must leave the counter untouched
    // so the ordinary loop still performs any observable conversions on each iteration.
    private Label? EmitGuardedAtomicIncrementLoop(Stmt.For loop, AscendingIntegerLoop? ascending)
    {
        var body = loop.Body is Stmt.Block { Statements: [var single] } ? single : loop.Body;
        if (ascending is not { Bound: Expr.Variable bound } range || _ctx.Locals.SymbolSink != null ||
            _ctx.ExceptionBlockDepth != 0 || _staticEvalCompletionCapture is not null || _ctx.Runtime is not { } runtime ||
            _ctx.TypeMap is not { } types || _ctx.ClosureAnalyzer is not { } closures ||
            body is not Stmt.Expression { Expr: Expr.Call { EvalObjectEnvironments: null } call } ||
            GetDiscardedAtomicAdd(call) is not
                { Receiver: Expr.Variable receiver, Value: Expr.Literal { Value: 1d } } atomic ||
            Local(receiver) is not { } view || view.LocalType != _ctx.Types.Object ||
            NumericLocal(bound) is not { } limit)
            return null;

        var position = atomic.Index is Expr.Variable index ? NumericLocal(index) : null;
        if (!TryGetInt32Literal(atomic.Index, out int fixedIndex) && position is null)
            return null;

        var fallback = IL.DefineLabel();
        var complete = _ctx.ILBuilder.DefineLabel("atomic_increment_complete");
        var start = IL.DefineLabel();
        var arrays = runtime.TypedArrays.RequireImplementation();
        var typedView = IL.DeclareLocal(arrays.BaseType);
        var end = GuardInt32(limit);
        var offset = position is null ? null : GuardInt32(position);
        IL.Emit(OpCodes.Ldloc, view);
        IL.Emit(OpCodes.Isinst, atomic.Unsigned ? arrays.Uint32ArrayType : arrays.Int32ArrayType);
        IL.Emit(OpCodes.Stloc, typedView);
        IL.Emit(OpCodes.Ldloc, typedView);
        IL.Emit(OpCodes.Brfalse, fallback);

        // Neither testing the local types nor checking integer exactness touches
        // the view. Leave range checks in the helper, after the first trip test.
        IL.MarkLabel(start);
        EmitCancellationCheck();
        IL.Emit(OpCodes.Ldloc, range.Counter);
        IL.Emit(OpCodes.Ldloc, end);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Bge, complete);
        IL.Emit(OpCodes.Ldloc, typedView);
        if (offset is null) IL.Emit(OpCodes.Ldc_I4, fixedIndex);
        else IL.Emit(OpCodes.Ldloc, offset);
        IL.Emit(OpCodes.Call, runtime.RequireAtomics().IncrementInt32Discarded);
        IL.Emit(OpCodes.Ldloc, range.Counter);
        IL.Emit(OpCodes.Ldc_I8, 1L);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, range.Counter);
        IL.Emit(OpCodes.Br, start);
        IL.MarkLabel(fallback);
        SetStackUnknown();
        return complete;

        LocalBuilder? Local(Expr.Variable variable)
        {
            string name = variable.Name.Lexeme;
            return !_ctx.HasLoopBodyBindingAccess(name) && !_ctx.CellBindingLocals.ContainsKey(name) &&
                !_ctx.TryGetParameter(name, out _) && !_evalVarBindings.ContainsKey(name) &&
                types.GetValueBinding(variable.Name) is { } symbol &&
                closures.IsUncapturedFunctionBinding(variable, symbol, types) ? _ctx.Locals.GetLocal(name) : null;
        }

        LocalBuilder? NumericLocal(Expr.Variable variable) =>
            Local(variable) is { } local && (local.LocalType == _ctx.Types.Object || local.LocalType == _ctx.Types.Double)
                ? local : null;

        LocalBuilder GuardInt32(LocalBuilder source)
        {
            if (source.LocalType == _ctx.Types.Object)
            {
                IL.Emit(OpCodes.Ldloc, source);
                IL.Emit(OpCodes.Isinst, _ctx.Types.Double);
                IL.Emit(OpCodes.Brfalse, fallback);
                IL.Emit(OpCodes.Ldloc, source);
                IL.Emit(OpCodes.Unbox_Any, _ctx.Types.Double);
            }
            else IL.Emit(OpCodes.Ldloc, source);
            var integer = IL.DeclareLocal(_ctx.Types.Int32);
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Conv_I4);
            IL.Emit(OpCodes.Stloc, integer);
            IL.Emit(OpCodes.Ldloc, integer);
            IL.Emit(OpCodes.Conv_R8);
            IL.Emit(OpCodes.Bne_Un, fallback);
            return integer;
        }
    }
}
