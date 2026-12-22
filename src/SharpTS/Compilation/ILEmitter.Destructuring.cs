using System.Reflection.Emit;
using SharpTS.Compilation.CallHandlers;
using SharpTS.Compilation.Emitters;
using SharpTS.Parsing;
using SharpTS.Runtime.BuiltIns;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

/// <summary>
/// Stable destructuring-source caches. The parser marks only the synthetic source
/// temporary, allowing positional/property binding reads to reuse one guarded typed
/// receiver and to keep numeric values native through their consuming local.
/// </summary>
public partial class ILEmitter
{
    private sealed record StableArrayDestructureBinding(
        LocalBuilder ObjectLocal,
        LocalBuilder ArrayLocal);

    private sealed record StableRecordDestructureBinding(
        LocalBuilder ObjectLocal,
        LocalBuilder TypedLocal,
        string Fingerprint,
        JsonSerializationShape.Record Shape,
        bool IsExact,
        bool IsProvenStable);

    private readonly Dictionary<LocalBuilder, StableArrayDestructureBinding>
        _stableArrayDestructureBindings = [];
    private readonly Dictionary<string, StableRecordDestructureBinding>
        _stableRecordDestructureBindings = [];
    private readonly HashSet<LocalBuilder> _stableCompactRecordLocals = [];

    private void RegisterStableCompactRecordLocal(Stmt.Var declaration, LocalBuilder local)
    {
        if (declaration.Initializer is Expr.ObjectLiteral literal &&
            _ctx.RuntimeFeatures?.CompactObjectRecordStableLocalLiterals.Contains(literal) == true &&
            JsonSerializationShapeAnalyzer.TryAnalyzeCompactObjectLiteral(literal, _ctx.TypeMap, out _))
        {
            _stableCompactRecordLocals.Add(local);
        }
    }

    private Expr? StableArrayDestructuringSource(Stmt.Var declaration, LocalBuilder local)
    {
        if (local.LocalType != _ctx.Types.Object ||
            declaration.DestructuringSource != DestructuringSourceKind.Array ||
            _ctx.RuntimeFeatures is not { UsesDynamicPropertyDescriptors: false, UsesArrayPrototypeMutation: false })
            return null;

        // A scoped (for-await) cursor belongs to its surrounding completion
        // handler. Only ordinary patterns can consume an array directly.
        Expr? source = declaration.Initializer switch
        {
            Expr.Call { Callee: Expr.Variable { Name.Lexeme: BuiltInNames.ArrayDestructure },
                Arguments: [var value] } => value,
            Expr.Call { Callee: Expr.Variable { Name: { Lexeme: BuiltInNames.ArrayBinding, IsGeneratedTemporary: true } },
                Arguments: [Expr.Literal { Value: "start" }, Expr.Literal { Value: null }, var value] } => value,
            _ => null
        };
        return source is not null && _ctx.TypeMap?.Get(source) is TypeInfo.Array or TypeInfo.Tuple
            ? source : null;
    }

    private void RegisterStableDestructuringSource(Stmt.Var declaration, LocalBuilder objectLocal, bool stableArray)
    {
        if (objectLocal.LocalType != _ctx.Types.Object || declaration.Initializer is null)
            return;

        switch (declaration.DestructuringSource)
        {
            case DestructuringSourceKind.Array when stableArray:
                RegisterStableArrayDestructuringSource(declaration, objectLocal);
                break;
            case DestructuringSourceKind.Object:
                RegisterStableRecordDestructuringSource(declaration, objectLocal);
                break;
        }
    }

    private void RegisterStableArrayDestructuringSource(
        Stmt.Var declaration, LocalBuilder objectLocal)
    {
        var arrayLocal = IL.DeclareLocal(_ctx.Runtime!.ArrayStorage.Type);
        IL.Emit(OpCodes.Ldloc, objectLocal);
        IL.Emit(OpCodes.Isinst, _ctx.Runtime.ArrayStorage.Type);
        IL.Emit(OpCodes.Stloc, arrayLocal);
        _stableArrayDestructureBindings[objectLocal] =
            new StableArrayDestructureBinding(objectLocal, arrayLocal);

        if (declaration.Initializer is Expr.Call { Arguments: [Expr.Literal { Value: "start" }, _, _] })
        {
            // A cast or an unchecked caller can supply a different iterable.
            // Start a real cursor from the saved value without evaluating it twice.
            var ready = IL.DefineLabel();
            IL.Emit(OpCodes.Ldloc, arrayLocal);
            IL.Emit(OpCodes.Brtrue, ready);
            // ArrayBinding(["start", null, source]). Use the local directly:
            // a synthesized variable reference has no resolver binding.
            IL.Emit(OpCodes.Ldc_I4_3);
            IL.Emit(OpCodes.Newarr, _ctx.Types.Object);
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Ldc_I4_0);
            IL.Emit(OpCodes.Ldstr, "start");
            IL.Emit(OpCodes.Stelem_Ref);
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Ldc_I4_2);
            IL.Emit(OpCodes.Ldloc, objectLocal);
            IL.Emit(OpCodes.Stelem_Ref);
            IL.Emit(OpCodes.Call, _ctx.Runtime.ArrayOperations.RequireBinding());
            IL.Emit(OpCodes.Stloc, objectLocal);
            IL.MarkLabel(ready);
        }
    }

    private void RegisterStableRecordDestructuringSource(
        Stmt.Var declaration, LocalBuilder objectLocal)
    {
        if (_ctx.RuntimeFeatures?.UsesDynamicPropertyDescriptors == true ||
            _ctx.RuntimeFeatures is not { } features ||
            _ctx.TypeMap?.Get(declaration.Initializer!) is not { } sourceType ||
            !ILCompiler.TryGetCompactRecordShape(sourceType, out var shape))
            return;

        string fingerprint = JsonSerializationShapeAnalyzer.Fingerprint(shape);
        if (!_ctx.Runtime!.Records.CompactTypes.TryGetValue(
                fingerprint, out var carrierType) ||
            !_ctx.Runtime.Records.CompactIsMaterializedGetters.ContainsKey(fingerprint))
            return;

        LocalBuilder typedLocal;
        bool isExact = false;
        if (declaration.Initializer is Expr.Variable sourceVariable &&
            _ctx.HoistedCompactRecordParameters.TryGetValue(
                sourceVariable.Name.Lexeme, out var hoisted) &&
            hoisted.Fingerprint == fingerprint)
        {
            typedLocal = hoisted.TypedLocal;
            isExact = hoisted.IsExact;
        }
        else
        {
            typedLocal = IL.DeclareLocal(carrierType);
            IL.Emit(OpCodes.Ldloc, objectLocal);
            IL.Emit(OpCodes.Isinst, carrierType);
            IL.Emit(OpCodes.Stloc, typedLocal);
        }

        _stableRecordDestructureBindings[declaration.Name.Lexeme] =
            new StableRecordDestructureBinding(
                objectLocal,
                typedLocal,
                fingerprint,
                shape,
                isExact,
                declaration.Initializer is Expr.Variable source &&
                _ctx.Locals.GetLocal(source.Name.Lexeme) is { } sourceLocal &&
                _stableCompactRecordLocals.Contains(sourceLocal));
    }

    internal bool TryEmitStableArrayDestructureGet(Expr expression, bool numeric = false)
    {
        Expr.Variable source;
        double index;
        bool read = true;
        switch (expression)
        {
            case Expr.GetIndex { Optional: false, Object: Expr.Variable array, Index: Expr.Literal { Value: double key } }:
                (source, index) = (array, key);
                break;
            case Expr.Call { Callee: Expr.Variable { Name: { Lexeme: BuiltInNames.ArrayBinding, IsGeneratedTemporary: true } },
                Arguments: [Expr.Literal { Value: "next" }, Expr.Variable cursor,
                    Expr.Literal { Value: double position }, Expr.Literal { Value: bool readValue }] }:
                (source, index, read) = (cursor, position, readValue);
                break;
            case Expr.Call { Callee: Expr.Variable { Name: { Lexeme: BuiltInNames.ArrayBinding, IsGeneratedTemporary: true } },
                Arguments: [Expr.Literal { Value: "close" }, Expr.Variable closing] }:
                (source, index, read) = (closing, 0, false);
                break;
            default:
                return false;
        }

        if (index < 0 || index != Math.Truncate(index) || index > int.MaxValue ||
            _ctx.Locals.GetLocal(source.Name.Lexeme) is not { } local ||
            !_stableArrayDestructureBindings.TryGetValue(local, out var binding))
            return false;

        var fallback = IL.DefineLabel();
        var end = IL.DefineLabel();
        var storage = _ctx.Runtime!.ArrayStorage;
        IL.Emit(OpCodes.Ldloc, binding.ArrayLocal);
        IL.Emit(OpCodes.Brfalse, fallback);
        if (!read)
        {
            // Elisions and close have no observable effect on a stable array.
            EmitUndefinedConstant();
        }
        else
        {
            if (numeric)
            {
                var boxed = IL.DefineLabel();
                IL.Emit(OpCodes.Ldloc, binding.ArrayLocal);
                IL.Emit(OpCodes.Ldc_I4, (int)index);
                IL.Emit(OpCodes.Callvirt, storage.CanGetDouble);
                IL.Emit(OpCodes.Brfalse, boxed);
                IL.Emit(OpCodes.Ldloc, binding.ArrayLocal);
                IL.Emit(OpCodes.Ldc_I4, (int)index);
                IL.Emit(OpCodes.Callvirt, storage.GetDouble);
                IL.Emit(OpCodes.Br, end);
                IL.MarkLabel(boxed);
            }
            IL.Emit(OpCodes.Ldloc, binding.ArrayLocal);
            IL.Emit(OpCodes.Ldc_I8, (long)index);
            IL.Emit(OpCodes.Callvirt, storage.GetLong);
        }
        if (numeric)
            IL.Emit(OpCodes.Call, _ctx.Runtime.NumericCoercion.ConvertToNumber);
        IL.Emit(OpCodes.Br, end);

        IL.MarkLabel(fallback);
        if (expression is Expr.Call operation)
        {
            ArrayDestructureHandler.EmitBindingOperation(this, operation);
        }
        else
        {
            IL.Emit(OpCodes.Ldloc, binding.ObjectLocal);
            EmitDoubleConstant(index);
            IL.Emit(OpCodes.Box, _ctx.Types.Double);
            IL.Emit(OpCodes.Call, _ctx.Runtime.ObjectRead.Index);
        }
        if (numeric)
            IL.Emit(OpCodes.Call, _ctx.Runtime.NumericCoercion.ConvertToNumber);
        IL.MarkLabel(end);
        if (numeric) SetStackType(StackType.Double);
        else SetStackUnknown();
        return true;
    }

    private bool TryEmitStableRecordDestructureGet(Expr.Get expression)
    {
        if (TryEmitNumericDestructuringLoad(expression, boxed: true))
            return true;
        if (expression.Optional ||
            expression.Object is not Expr.Variable source ||
            !_stableRecordDestructureBindings.TryGetValue(
                source.Name.Lexeme, out var binding) ||
            !TryGetStableRecordField(binding, expression.Name.Lexeme, out var field))
            return false;

        if (binding.IsExact)
        {
            IL.Emit(OpCodes.Ldloc, binding.TypedLocal);
            IL.Emit(OpCodes.Ldfld, field);
            SetStackTypeForFieldType(field.FieldType);
            return true;
        }

        var fallback = IL.DefineLabel();
        var end = IL.DefineLabel();
        IL.Emit(OpCodes.Ldloc, binding.TypedLocal);
        IL.Emit(OpCodes.Brfalse, fallback);
        if (!binding.IsProvenStable &&
            !_ctx.RuntimeFeatures!.CanAssumeCompactObjectRecordIsUnmaterialized(
                binding.Fingerprint))
        {
            IL.Emit(OpCodes.Ldloc, binding.TypedLocal);
            IL.Emit(OpCodes.Call,
                _ctx.Runtime!.Records.CompactIsMaterializedGetters[
                    binding.Fingerprint]);
            IL.Emit(OpCodes.Brtrue, fallback);
        }
        IL.Emit(OpCodes.Ldloc, binding.TypedLocal);
        IL.Emit(OpCodes.Ldfld, field);
        if (field.FieldType.IsValueType)
            IL.Emit(OpCodes.Box, field.FieldType);
        IL.Emit(OpCodes.Br, end);
        IL.MarkLabel(fallback);
        IL.Emit(OpCodes.Ldloc, binding.ObjectLocal);
        IL.Emit(OpCodes.Ldstr, expression.Name.Lexeme);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectRead.Property);
        IL.MarkLabel(end);
        SetStackUnknown();
        return true;
    }

    private bool TryEmitStableRecordDestructureGetAsDouble(Expr.Get expression)
    {
        if (TryEmitNumericDestructuringLoad(expression, boxed: false))
            return true;
        if (expression.Optional ||
            expression.Object is not Expr.Variable source ||
            !_stableRecordDestructureBindings.TryGetValue(
                source.Name.Lexeme, out var binding) ||
            !TryGetStableRecordField(binding, expression.Name.Lexeme, out var field) ||
            field.FieldType != _ctx.Types.Double)
            return false;

        if (binding.IsExact)
        {
            IL.Emit(OpCodes.Ldloc, binding.TypedLocal);
            IL.Emit(OpCodes.Ldfld, field);
            SetStackType(StackType.Double);
            return true;
        }

        var fallback = IL.DefineLabel();
        var end = IL.DefineLabel();
        var result = IL.DeclareLocal(_ctx.Types.Double);
        IL.Emit(OpCodes.Ldloc, binding.TypedLocal);
        IL.Emit(OpCodes.Brfalse, fallback);
        if (!binding.IsProvenStable &&
            !_ctx.RuntimeFeatures!.CanAssumeCompactObjectRecordIsUnmaterialized(
                binding.Fingerprint))
        {
            IL.Emit(OpCodes.Ldloc, binding.TypedLocal);
            IL.Emit(OpCodes.Call,
                _ctx.Runtime!.Records.CompactIsMaterializedGetters[
                    binding.Fingerprint]);
            IL.Emit(OpCodes.Brtrue, fallback);
        }
        IL.Emit(OpCodes.Ldloc, binding.TypedLocal);
        IL.Emit(OpCodes.Ldfld, field);
        IL.Emit(OpCodes.Stloc, result);
        IL.Emit(OpCodes.Br, end);
        IL.MarkLabel(fallback);
        IL.Emit(OpCodes.Ldloc, binding.ObjectLocal);
        IL.Emit(OpCodes.Ldstr, expression.Name.Lexeme);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectRead.Property);
        IL.Emit(OpCodes.Call, _ctx.Runtime.NumericCoercion.ConvertToNumber);
        IL.Emit(OpCodes.Stloc, result);
        IL.MarkLabel(end);
        IL.Emit(OpCodes.Ldloc, result);
        SetStackType(StackType.Double);
        return true;
    }

    private bool TryGetStableRecordField(
        StableRecordDestructureBinding binding,
        string property,
        out FieldBuilder field)
    {
        for (int index = 0; index < binding.Shape.Fields.Count; index++)
        {
            if (binding.Shape.Fields[index].Key != property)
                continue;
            return _ctx.Runtime!.Records.CompactValueFields.TryGetValue(
                (binding.Fingerprint, index), out field!);
        }

        field = null!;
        return false;
    }
}
