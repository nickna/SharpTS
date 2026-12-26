using System.Reflection.Emit;
using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

public partial class ILCompiler
{
    private readonly PromiseObserverBindings _promiseObservers = new();
}

// Keep checker identities as well as storage identities. In particular, a
// local in the caller can shadow a binding used inside the observer.
internal sealed partial class PromiseObserverBindings
{
    internal Dictionary<BindingSymbol, Stmt.Function> Functions { get; } = [];
    internal Dictionary<BindingSymbol, FieldBuilder> Captures { get; } = [];

    internal void Register(List<Stmt> statements, TypeMap types, IReadOnlySet<Stmt.Function> stable,
        Dictionary<string, FieldBuilder> fields)
    {
        foreach (var statement in statements)
        {
            if (statement is Stmt.Function { IsAsync: false, IsGenerator: false, HasDynamicThis: false,
                    ThisType: null, Decorators: null or { Count: 0 }, TypeParams: null or { Count: 0 },
                    Parameters: [{ IsRest: false, IsOptional: false, DefaultValue: null, HasBindingExpressions: false,
                        DestructuredProperties: null, Decorators: null or { Count: 0 } }],
                    Body.Count: > 0 } function &&
                stable.Contains(function) && types.GetValueBinding(function.Name) is { } binding)
            {
                Functions[binding] = function;
                if (AppendLog(types, function.Parameters[0], null, function.Body) is { } log)
                    NamedAppends.Add((function, log));
            }

            Token? token = statement switch
            {
                Stmt.Const c => c.Name,
                Stmt.Var { IsVar: false, IsDeclare: false, IsSourceConst: false } v => v.Name,
                _ => null
            };
            if (token != null && fields.TryGetValue(token.Lexeme, out var slot) &&
                types.GetValueBinding(token) is { } symbol)
                Captures[symbol] = slot;
        }
    }
}

public partial class ILEmitter
{
    private enum ObserverUse { Input, Counter, Output, InOut }
    private sealed record ObserverSlot(FieldBuilder Field, FieldBuilder Initialized, ObserverUse Use);
    private sealed record PromiseObserver(List<Stmt> Body, BindingSymbol Parameter,
        Dictionary<BindingSymbol, ObserverSlot> Slots, bool ChangesField);

    // Inline only closed synchronous observers. A call, a coercion, an
    // unknown store or a read of mutable state outside the loop-carried
    // field disqualifies the entire body, including both sides of branches.
    private PromiseObserver? BindPromiseObserver(Expr.Call call, Expr.Variable reader,
        GuestDataField field, Expr.Variable? even, Expr.Variable? odd, Stmt.Function? function = null)
    {
        if (_ctx.PromiseObservers is not { } known || _ctx.TypeMap is not { } types ||
            _ctx.EntryPointDisplayClassStaticField == null || _ctx.TopLevelLexicalInitFields == null ||
            _ctx.EntryPointDisplayClassFields == null ||
            !types.IsConstBinding(reader.Name) || types.GetValueBinding(reader.Name) is not { } holder ||
            !known.Captures.ContainsKey(holder))
            return null;
        if (function == null &&
            (call.Callee is not Expr.Variable callee || types.GetValueBinding(callee.Name) is not { } target ||
             !known.Functions.TryGetValue(target, out function) ||
             _resolver.HasVariable(callee.Name.Lexeme) || _ctx.HasLoopBodyBindingAccess(callee.Name.Lexeme) ||
             !_ctx.Functions.TryGetValue(_ctx.GetQualifiedFunctionName(callee.Name.Lexeme), out var method) ||
             _ctx.ResolveFunctionName(callee.Name.Lexeme) != method.Name))
            return null;
        if (types.GetValueBinding(function.Parameters[0].Name) is not { } parameter) return null;

        // One transparent forwarding call to another stable declaration
        // still uses the identical argument. Validate the destination body
        // normally and do not recursively expand further calls.
        if (function.Body is [Stmt.Expression { Expr: Expr.Call { Optional: false,
                IsCapturedIntrinsicEval: false, PreparedEvalStatements: null, Callee: Expr.Variable next,
                Arguments: [Expr.Variable input] } }] && types.GetValueBinding(input.Name) == parameter &&
            types.GetValueBinding(next.Name) is { } binding && known.Functions.TryGetValue(binding, out var destination) &&
            known.Methods.TryGetValue(destination, out var entry) &&
            _ctx.Functions.GetValueOrDefault(_ctx.GetQualifiedFunctionName(next.Name.Lexeme)) == entry &&
            types.GetValueBinding(destination.Parameters[0].Name) is { } forwarded)
            (function, parameter) = (destination, forwarded);

        Dictionary<BindingSymbol, ObserverSlot> slots = [];
        bool changes = even != null;
        if ((even != null && !Use(even.Name, ObserverUse.Input)) ||
            (odd != null && !Use(odd.Name, ObserverUse.Input)) || !function.Body!.TrueForAll(Valid))
            return null;
        return new(function.Body, parameter, slots, changes);

        bool Use(Token name, ObserverUse use)
        {
            if (types.GetValueBinding(name) is not { } binding ||
                types.IsConstBinding(name) != (use == ObserverUse.Input) ||
                !known.Captures.TryGetValue(binding, out var capture) ||
                _ctx.EntryPointDisplayClassFields.GetValueOrDefault(name.Lexeme) != capture ||
                !_ctx.TopLevelLexicalInitFields.TryGetValue(name.Lexeme, out var initialized) || initialized.IsStatic)
                return false;
            if (slots.TryGetValue(binding, out var existing))
            {
                if (existing.Use == use) return true;
                if (existing.Use is not (ObserverUse.Output or ObserverUse.InOut) ||
                    use is not (ObserverUse.Output or ObserverUse.InOut)) return false;
                use = ObserverUse.InOut;
            }
            slots[binding] = new(capture, initialized, use);
            return true;
        }

        bool Valid(Stmt statement)
        {
            switch (statement)
            {
                case Stmt.Block block:
                    return block.Statements.TrueForAll(Valid);
                case Stmt.If { Condition: Expr.Binary { Left: Expr.Variable left, Right: Expr.Variable right,
                    Operator.Type: TokenType.EQUAL_EQUAL_EQUAL or TokenType.BANG_EQUAL_EQUAL } } branch:
                    return types.GetValueBinding(left.Name) == parameter && Use(right.Name, ObserverUse.Input) &&
                        Valid(branch.ThenBranch) && (branch.ElseBranch == null || Valid(branch.ElseBranch));
                case Stmt.Expression { Expr: Expr.PostfixIncrement { Operator.Type: TokenType.PLUS_PLUS,
                    Operand: Expr.Variable count } }:
                    return Use(count.Name, ObserverUse.Counter);
                case Stmt.Expression { Expr: Expr.Assign { IsLexicalInitialization: false, IsVarRedeclaration: false,
                    Value: Expr.Variable value } save }:
                    return (types.GetValueBinding(value.Name) == parameter ||
                            Use(value.Name, types.IsConstBinding(value.Name) ? ObserverUse.Input : ObserverUse.InOut))
                        && Use(save.Name, ObserverUse.Output);
                case Stmt.Expression { Expr: Expr.Set { Object: Expr.Variable receiver, Value: Expr.Variable source } set }:
                    changes = true;
                    return field.NativeSetter != null && !field.Source.IsReadonly && field.SourceName == set.Name.Lexeme &&
                        types.GetValueBinding(receiver.Name) == holder && Use(source.Name, ObserverUse.Input);
                default:
                    return false;
            }
        }
    }

    private void EmitPromiseObserver(PromiseObserver observer, LocalBuilder holder, GuestDataField field,
        LocalBuilder trips, Expr.Variable? even, Expr.Variable? odd, Label fallback)
    {
        // Speculative capture loads never throw. If any binding is still in
        // its TDZ, let ordinary evaluation determine if and when to throw.
        var display = _ctx.EntryPointDisplayClassStaticField!;
        Dictionary<BindingSymbol, LocalBuilder> locals = [];
        foreach (var (binding, slot) in observer.Slots)
        {
            IL.Emit(OpCodes.Ldsfld, display);
            IL.Emit(OpCodes.Ldfld, slot.Initialized);
            IL.Emit(OpCodes.Brfalse, fallback);
            IL.Emit(OpCodes.Ldsfld, display);
            IL.Emit(OpCodes.Ldfld, slot.Field);
            if (slot.Use == ObserverUse.Counter)
            {
                var number = IL.DeclareLocal(_ctx.Types.Object);
                IL.Emit(OpCodes.Stloc, number);
                IL.Emit(OpCodes.Ldloc, number);
                IL.Emit(OpCodes.Isinst, _ctx.Types.Double);
                IL.Emit(OpCodes.Brfalse, fallback);
                IL.Emit(OpCodes.Ldloc, number);
                IL.Emit(OpCodes.Unbox_Any, _ctx.Types.Double);
                locals[binding] = IL.DeclareLocal(_ctx.Types.Double);
                IL.Emit(OpCodes.Stloc, locals[binding]);
            }
            else
            {
                locals[binding] = IL.DeclareLocal(_ctx.Types.Object);
                IL.Emit(OpCodes.Stloc, locals[binding]);
                if (slot.Use is ObserverUse.Input or ObserverUse.InOut) GuardFulfilled(locals[binding]);
            }
        }

        var current = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Ldloc, holder);
        IL.Emit(OpCodes.Callvirt, field.NativeGetter!);
        IL.Emit(OpCodes.Stloc, current);
        GuardFulfilled(current);

        // Keep the incoming argument distinct from the field. A replacement
        // affects the next call, never the argument of the current one.
        var argument = IL.DeclareLocal(_ctx.Types.Object);
        var index = IL.DeclareLocal(_ctx.Types.Int32);
        var next = IL.DefineLabel();
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Stloc, index);
        IL.MarkLabel(next);
        if (even != null)
        {
            if (odd != null)
            {
                var useEven = IL.DefineLabel();
                var ready = IL.DefineLabel();
                IL.Emit(OpCodes.Ldloc, index);
                IL.Emit(OpCodes.Ldc_I4_1);
                IL.Emit(OpCodes.And);
                IL.Emit(OpCodes.Brfalse, useEven);
                IL.Emit(OpCodes.Ldloc, Slot(odd.Name));
                IL.Emit(OpCodes.Br, ready);
                IL.MarkLabel(useEven);
                IL.Emit(OpCodes.Ldloc, Slot(even.Name));
                IL.MarkLabel(ready);
            }
            else IL.Emit(OpCodes.Ldloc, Slot(even.Name));
            IL.Emit(OpCodes.Stloc, current);
        }
        IL.Emit(OpCodes.Ldloc, current);
        IL.Emit(OpCodes.Stloc, argument);
        foreach (var statement in observer.Body) EmitStep(statement);
        EmitCancellationCheck(Commit);
        IL.Emit(OpCodes.Ldloc, index);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Stloc, index);
        IL.Emit(OpCodes.Ldloc, trips);
        IL.Emit(OpCodes.Blt, next);
        Commit();

        LocalBuilder Slot(Token token) => locals[_ctx.TypeMap!.GetValueBinding(token)!];

        void GuardFulfilled(LocalBuilder value)
        {
            // Publishing pending or rejected Promises may attach a rejection
            // observer. Those assignments must keep their normal timing.
            IL.Emit(OpCodes.Ldloc, value);
            IL.Emit(OpCodes.Brfalse, fallback);
            IL.Emit(OpCodes.Ldloc, value);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethodNoParams(_ctx.Types.Object, "GetType"));
            IL.Emit(OpCodes.Ldtoken, _ctx.Types.TaskOfObject);
            IL.Emit(OpCodes.Call, _ctx.Types.TypeGetTypeFromHandle);
            IL.Emit(OpCodes.Bne_Un, fallback);
            IL.Emit(OpCodes.Ldloc, value);
            IL.Emit(OpCodes.Castclass, _ctx.Types.TaskOfObject);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetPropertyGetter(_ctx.Types.TaskOfObject, "IsCompletedSuccessfully"));
            IL.Emit(OpCodes.Brfalse, fallback);
        }

        void EmitStep(Stmt statement)
        {
            switch (statement)
            {
                case Stmt.Block block:
                    foreach (var child in block.Statements) EmitStep(child);
                    break;
                case Stmt.If { Condition: Expr.Binary { Right: Expr.Variable right } test } branch:
                    var miss = IL.DefineLabel();
                    var done = IL.DefineLabel();
                    IL.Emit(OpCodes.Ldloc, argument);
                    IL.Emit(OpCodes.Ldloc, Slot(right.Name));
                    IL.Emit(test.Operator.Type == TokenType.EQUAL_EQUAL_EQUAL ? OpCodes.Bne_Un : OpCodes.Beq, miss);
                    EmitStep(branch.ThenBranch);
                    IL.Emit(OpCodes.Br, done);
                    IL.MarkLabel(miss);
                    if (branch.ElseBranch != null) EmitStep(branch.ElseBranch);
                    IL.MarkLabel(done);
                    break;
                case Stmt.Expression { Expr: Expr.PostfixIncrement { Operand: Expr.Variable count } }:
                    IL.Emit(OpCodes.Ldloc, Slot(count.Name));
                    IL.Emit(OpCodes.Ldc_R8, 1d);
                    IL.Emit(OpCodes.Add);
                    IL.Emit(OpCodes.Stloc, Slot(count.Name));
                    break;
                case Stmt.Expression { Expr: Expr.Assign { Value: Expr.Variable value } save }:
                    IL.Emit(OpCodes.Ldloc, _ctx.TypeMap!.GetValueBinding(value.Name) == observer.Parameter
                        ? argument : Slot(value.Name));
                    IL.Emit(OpCodes.Stloc, Slot(save.Name));
                    break;
                case Stmt.Expression { Expr: Expr.Set { Value: Expr.Variable source } }:
                    IL.Emit(OpCodes.Ldloc, Slot(source.Name));
                    IL.Emit(OpCodes.Stloc, current);
                    break;
                default:
                    throw new InvalidOperationException("Unexpected Promise observer statement");
            }
        }

        void Commit()
        {
            foreach (var (binding, slot) in observer.Slots)
            {
                if (slot.Use == ObserverUse.Input) continue;
                IL.Emit(OpCodes.Ldsfld, display);
                IL.Emit(OpCodes.Ldloc, locals[binding]);
                if (slot.Use == ObserverUse.Counter) IL.Emit(OpCodes.Box, _ctx.Types.Double);
                IL.Emit(OpCodes.Stfld, slot.Field);
            }
            if (!observer.ChangesField) return;
            IL.Emit(OpCodes.Ldloc, holder);
            IL.Emit(OpCodes.Ldloc, current);
            IL.Emit(OpCodes.Callvirt, field.NativeSetter!);
        }
    }
}
