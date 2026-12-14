using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    // Specialize sum = sum + rows[i].field for the numeric prefix of an array
    // of typed JSON records. The annotations only select a candidate layout.
    // Each load still has to prove the actual receiver and its current state.
    private Label? EmitGuardedJsonRecordSum(Stmt.For loop, AscendingIntegerLoop? ascending)
    {
        if (ascending is not { From: 0, Bound: Expr.Get
                { Optional: false, Defaulted: false, Name.Lexeme: "length", Object: Expr.Variable rows } } range ||
            _ctx.Locals.SymbolSink != null || _staticEvalCompletionCapture != null ||
            _ctx.RuntimeFeatures is not { UsesJSON: true, UsesWithEnvironment: false } features ||
            _ctx.Runtime is not { } runtime || _ctx.TypeMap is not { } types ||
            loop.Initializer is not Stmt.Var induction)
            return null;

        var body = loop.Body is Stmt.Block { Statements: [var only] } ? only : loop.Body;
        if (body is not Stmt.Expression { Expr: Expr.Assign
                { IsVarRedeclaration: false, IsLexicalInitialization: false, Name: var target, Value: Expr.Binary
                { Left: Expr.Variable sum, Operator.Type: TokenType.PLUS, Right: Expr.Get
                { Optional: false, Defaulted: false, Name: var field, Object: Expr.GetIndex
                { Optional: false, Object: Expr.Variable source, Index: Expr.Variable index } read } } } } ||
            types.GetValueBinding(index.Name) != types.GetValueBinding(induction.Name) ||
            types.GetValueBinding(rows.Name) != types.GetValueBinding(source.Name) ||
            types.GetValueBinding(target) != types.GetValueBinding(sum.Name) || types.IsConstBinding(target) ||
            GetPrivateLoopLocal(rows) is not { } receiver || receiver.LocalType != _ctx.Types.Object ||
            GetPrivateLoopLocal(sum) is not { } accumulator || accumulator == receiver ||
            (accumulator.LocalType != _ctx.Types.Object && accumulator.LocalType != _ctx.Types.Double) ||
            !JsonSerializationShapeAnalyzer.TryAnalyze(types.Get(read), out var shape) ||
            shape is not JsonSerializationShape.Record record)
            return null;

        string fingerprint = JsonSerializationShapeAnalyzer.Fingerprint(record);
        if (!runtime.Records.TypedScalarTypes.TryGetValue(fingerprint, out var carrier))
            return null;
        int slot = 0;
        while (slot < record.Fields.Count && record.Fields[slot].Key != field.Lexeme) slot++;
        if (!runtime.Records.TypedScalarValueFields.TryGetValue((fingerprint, slot), out var value) ||
            value.FieldType != _ctx.Types.Double)
            return null;

        var fallback = IL.DefineLabel();
        var complete = _ctx.ILBuilder.DefineLabel("json_record_sum_complete");
        var start = IL.DefineLabel();
        var publish = IL.DefineLabel();
        var array = IL.DeclareLocal(runtime.ArrayStorage.Type);
        var length = IL.DeclareLocal(_ctx.Types.Int64);
        var row = IL.DeclareLocal(carrier);
        bool boxed = accumulator.LocalType == _ctx.Types.Object;
        var total = boxed ? IL.DeclareLocal(_ctx.Types.Double) : accumulator;

        // Nothing below can call guest code until the ordinary loop resumes.
        // Reject sparse tails and indexed accessors. An interior hole, proxy
        // or replacement fails the exact element test at its original index.
        IL.Emit(OpCodes.Ldloc, receiver);
        IL.Emit(OpCodes.Isinst, array.LocalType);
        IL.Emit(OpCodes.Stloc, array);
        IL.Emit(OpCodes.Ldloc, array);
        IL.Emit(OpCodes.Brfalse, fallback);
        IL.Emit(OpCodes.Ldloc, array);
        IL.Emit(OpCodes.Call, runtime.DescriptorStorage.HasPropertyDescriptors);
        IL.Emit(OpCodes.Brtrue, fallback);
        IL.Emit(OpCodes.Ldloc, array);
        IL.Emit(OpCodes.Callvirt, runtime.ArrayStorage.IsNumericGetter);
        IL.Emit(OpCodes.Brtrue, fallback);
        IL.Emit(OpCodes.Ldloc, array);
        IL.Emit(OpCodes.Callvirt, runtime.ArrayStorage.LongLengthGetter);
        IL.Emit(OpCodes.Stloc, length);
        IL.Emit(OpCodes.Ldloc, length);
        IL.Emit(OpCodes.Ldloc, array);
        IL.Emit(OpCodes.Callvirt, _ctx.Types.GetProperty(_ctx.Types.ListOfObject, "Count").GetGetMethod()!);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Bne_Un, fallback);
        if (boxed)
        {
            IL.Emit(OpCodes.Ldloc, accumulator);
            IL.Emit(OpCodes.Isinst, _ctx.Types.Double);
            IL.Emit(OpCodes.Brfalse, fallback);
            IL.Emit(OpCodes.Ldloc, accumulator);
            IL.Emit(OpCodes.Unbox_Any, _ctx.Types.Double);
            IL.Emit(OpCodes.Stloc, total);
        }

        IL.MarkLabel(start);
        EmitCancellationCheck(Publish);
        IL.Emit(OpCodes.Ldloc, range.Counter);
        IL.Emit(OpCodes.Ldloc, length);
        IL.Emit(OpCodes.Bge, publish);
        IL.Emit(OpCodes.Ldloc, array);
        IL.Emit(OpCodes.Ldloc, range.Counter);
        IL.Emit(OpCodes.Conv_I4);
        IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(_ctx.Types.ListOfObject, "get_Item", _ctx.Types.Int32));
        IL.Emit(OpCodes.Isinst, carrier);
        IL.Emit(OpCodes.Stloc, row);
        IL.Emit(OpCodes.Ldloc, row);
        IL.Emit(OpCodes.Brfalse, publish);
        IL.Emit(OpCodes.Ldloc, row);
        IL.Emit(OpCodes.Callvirt, runtime.Records.RequireScalars().IsMaterializedGetter);
        IL.Emit(OpCodes.Brtrue, publish);
        if (features.UsesDynamicPropertyDescriptors)
        {
            IL.Emit(OpCodes.Ldloc, row);
            IL.Emit(OpCodes.Call, runtime.DescriptorStorage.HasPropertyDescriptors);
            IL.Emit(OpCodes.Brtrue, publish);
        }
        IL.Emit(OpCodes.Ldloc, total);
        IL.Emit(OpCodes.Ldloc, row);
        IL.Emit(OpCodes.Ldfld, value);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, total);
        IL.Emit(OpCodes.Ldloc, range.Counter);
        IL.Emit(OpCodes.Ldc_I8, 1L);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, range.Counter);
        IL.Emit(OpCodes.Br, start);

        // The generic loop shares the induction variable. On a miss, resume
        // before the first uncertain property read with all prior adds intact.
        IL.MarkLabel(publish);
        Publish();
        IL.Emit(OpCodes.Ldloc, range.Counter);
        IL.Emit(OpCodes.Ldloc, length);
        IL.Emit(OpCodes.Beq, complete);
        IL.MarkLabel(fallback);
        SetStackUnknown();
        return complete;

        void Publish()
        {
            if (!boxed) return;
            IL.Emit(OpCodes.Ldloc, total);
            IL.Emit(OpCodes.Box, _ctx.Types.Double);
            IL.Emit(OpCodes.Stloc, accumulator);
        }
    }
}
