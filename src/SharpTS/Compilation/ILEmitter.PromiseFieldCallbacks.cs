using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    // Only the callback binding and the receiver are invariant. The callback
    // can observe every store and change the value read on the next trip.
    private LocalBuilder? EmitPromiseFieldCallbackLoop(int parameter, Expr.Call call, Expr.Variable reader,
        LocalBuilder holder, GuestDataField field,
        LocalBuilder trips, Expr.Variable? even, Expr.Variable? odd, FieldBuilder? invalidated,
        LocalBuilder counter, Label fallback, Label complete, Label append)
    {
        var runtime = _ctx.Runtime!;
        var functions = runtime.FunctionValues;
        var wrapper = IL.DeclareLocal(functions.Type);
        var entry = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Ldarg, parameter);
        IL.Emit(OpCodes.Isinst, wrapper.LocalType);
        IL.Emit(OpCodes.Stloc, wrapper);
        IL.Emit(OpCodes.Ldloc, wrapper);
        IL.Emit(OpCodes.Brfalse, fallback);
        LocalBuilder? log = null;
        if (CanWriteArrayStorageDirectly && _ctx.PromiseObservers is { Appends.Count: > 0 } bindings)
        {
            // These closures have no guest effects except the append. A
            // matching method alone cannot identify a particular capture.
            log = IL.DeclareLocal(_ctx.Types.ListOfObject);
            var ordinary = IL.DefineLabel();
            // Bound generated code even for programs containing many
            // different logging closures. Other targets use normal calls.
            foreach (var plan in bindings.Appends.Take(4))
            {
                var next = IL.DefineLabel();
                var target = IL.DeclareLocal(plan.Environment.DeclaringType!);
                var environment = IL.DeclareLocal(plan.Environment.FieldType);
                IL.Emit(OpCodes.Ldloc, wrapper);
                IL.Emit(OpCodes.Call, functions.GetTarget);
                IL.Emit(OpCodes.Isinst, target.LocalType);
                IL.Emit(OpCodes.Stloc, target);
                IL.Emit(OpCodes.Ldloc, target);
                IL.Emit(OpCodes.Brfalse, next);
                CheckMethod(plan.Invoke, bindings, next);
                IL.Emit(OpCodes.Ldloc, target);
                IL.Emit(OpCodes.Ldfld, plan.Environment);
                IL.Emit(OpCodes.Stloc, environment);
                IL.Emit(OpCodes.Ldloc, environment);
                IL.Emit(OpCodes.Brfalse, ordinary);
                if (plan.Initialized != null)
                {
                    IL.Emit(OpCodes.Ldloc, environment);
                    IL.Emit(OpCodes.Ldfld, plan.Initialized);
                    IL.Emit(OpCodes.Brfalse, ordinary);
                }
                IL.Emit(OpCodes.Ldloc, environment);
                IL.Emit(OpCodes.Ldfld, plan.Array);
                var dense = CheckPromiseArrayStorage(ordinary);
                IL.Emit(OpCodes.Ldloc, dense);
                IL.Emit(OpCodes.Stloc, log);
                IL.Emit(OpCodes.Br, append);
                IL.MarkLabel(next);
            }
            IL.MarkLabel(ordinary);
        }
        LocalBuilder? repeatable = null;
        if (_ctx.PromiseObservers is { } known && call.Callee is Expr.Variable callee &&
            _ctx.TypeMap!.GetValueBinding(callee.Name) is { } symbol &&
            known.Arguments.TryGetValue(symbol, out var candidates))
        {
            int emitted = 0;
            foreach (var candidate in candidates)
            {
                if (known.Histories.TryGetValue(candidate, out var closure) &&
                    _ctx.ArrowMethods.TryGetValue(closure.Arrow, out var invoke))
                {
                    if (repeatable == null)
                    {
                        repeatable = IL.DeclareLocal(_ctx.Types.Int32);
                        IL.Emit(OpCodes.Ldc_I4_0);
                        IL.Emit(OpCodes.Stloc, repeatable);
                    }
                    var miss = IL.DefineLabel();
                    CheckMethod(invoke, known, miss);
                    IL.Emit(OpCodes.Ldc_I4, closure.Length);
                    IL.Emit(OpCodes.Stloc, repeatable);
                    IL.MarkLabel(miss);
                    continue;
                }
                if (emitted >= 4) continue;
                if (!known.Functions.TryGetValue(candidate, out var declaration) ||
                    !known.Methods.TryGetValue(declaration, out var method) ||
                    BindPromiseObserver(call, reader, field, even, odd, declaration) is not { } observer)
                    continue;
                var next = IL.DefineLabel();
                IL.Emit(OpCodes.Ldloc, wrapper);
                IL.Emit(OpCodes.Call, functions.GetTarget);
                IL.Emit(OpCodes.Brtrue, next);
                CheckMethod(method, known, next);
                EmitPromiseObserver(observer, holder, field, trips, even, odd, fallback);
                IL.Emit(OpCodes.Br, complete);
                IL.MarkLabel(next);
                emitted++;
            }
        }
        IL.Emit(OpCodes.Ldloc, wrapper);
        IL.Emit(OpCodes.Call, functions.GetPromiseFieldCallback!);
        IL.Emit(OpCodes.Stloc, entry);
        IL.Emit(OpCodes.Ldloc, entry);
        IL.Emit(OpCodes.Brfalse, fallback);

        RuntimeEmitter.EmitStackGuard(IL, new(runtime.Cancellation.Check, runtime.Errors));
        var position = IL.DeclareLocal(_ctx.Types.Int32);
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Stloc, position);
        var prior = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Ldsfld, functions.CurrentThisField);
        IL.Emit(OpCodes.Stloc, prior);
        IL.Emit(OpCodes.Ldsfld, runtime.Sentinels.UndefinedInstance);
        IL.Emit(OpCodes.Stsfld, functions.CurrentThisField);
        IL.BeginExceptionBlock();
        var returnsValue = IL.DefineLabel();
        var done = IL.DefineLabel();
        EmitCalls(typeof(Action<object>), false);
        IL.Emit(OpCodes.Br, done);
        IL.MarkLabel(returnsValue);
        EmitCalls(typeof(Func<object, object>), true);
        IL.MarkLabel(done);
        IL.BeginFinallyBlock();
        IL.Emit(OpCodes.Ldloc, prior);
        IL.Emit(OpCodes.Stsfld, functions.CurrentThisField);
        IL.EndExceptionBlock();
        IL.Emit(OpCodes.Br, complete);
        return log;

        void CheckMethod(MethodBuilder method, PromiseObserverBindings bindings, Label miss)
        {
            IL.Emit(OpCodes.Ldloc, wrapper);
            IL.Emit(OpCodes.Call, functions.GetMethodInfo);
            if (!bindings.CachedMethods.TryGetValue(method, out var cached))
                bindings.CachedMethods[method] = cached = _ctx.ProgramType!.DefineField(
                    $"<promiseObserver>{bindings.CachedMethods.Count}", _ctx.Types.MethodInfo,
                    FieldAttributes.Static | FieldAttributes.Assembly);
            var ready = IL.DefineLabel();
            IL.Emit(OpCodes.Ldsfld, cached);
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Brtrue, ready);
            IL.Emit(OpCodes.Pop);
            _ctx.Types.EmitLoadMethodInfoViaHandle(IL, method);
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Stsfld, cached);
            IL.MarkLabel(ready);
            IL.Emit(OpCodes.Bne_Un, miss);
        }

        void EmitCalls(Type signature, bool discard)
        {
            var invoke = IL.DeclareLocal(signature);
            IL.Emit(OpCodes.Ldloc, entry);
            IL.Emit(discard ? OpCodes.Castclass : OpCodes.Isinst, signature);
            IL.Emit(OpCodes.Stloc, invoke);
            if (!discard)
            {
                IL.Emit(OpCodes.Ldloc, invoke);
                IL.Emit(OpCodes.Brfalse, returnsValue);
            }
            var loop = IL.DefineLabel();
            IL.MarkLabel(loop);
            EmitCancellationCheck();
            if (invalidated != null)
            {
                // Resume *before* the next store, without replaying a callback.
                var valid = IL.DefineLabel();
                IL.Emit(OpCodes.Volatile);
                IL.Emit(OpCodes.Ldsfld, invalidated);
                IL.Emit(OpCodes.Brfalse, valid);
                IL.Emit(OpCodes.Ldloc, position);
                IL.Emit(OpCodes.Conv_I8);
                IL.Emit(OpCodes.Stloc, counter);
                IL.Emit(OpCodes.Leave, fallback);
                IL.MarkLabel(valid);
            }
            if (even != null)
            {
                var store = _ctx.ClassRegistry!.GuardedStore(field.DeclaringType, field.BackingField!, field.SourceName);
                IL.Emit(OpCodes.Ldloc, holder);
                if (odd == null) Load(even);
                else
                {
                    var second = IL.DefineLabel();
                    var write = IL.DefineLabel();
                    IL.Emit(OpCodes.Ldloc, position);
                    IL.Emit(OpCodes.Ldc_I4_1);
                    IL.Emit(OpCodes.And);
                    IL.Emit(OpCodes.Brtrue, second);
                    Load(even);
                    IL.Emit(OpCodes.Br, write);
                    IL.MarkLabel(second);
                    Load(odd);
                    IL.MarkLabel(write);
                }
                IL.Emit(OpCodes.Call, store);
            }
            IL.Emit(OpCodes.Ldloc, invoke);
            IL.Emit(OpCodes.Ldloc, holder);
            IL.Emit(OpCodes.Callvirt, field.NativeGetter!);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(signature, "Invoke", _ctx.Types.Object));
            if (discard) IL.Emit(OpCodes.Pop);
            if (repeatable != null)
            {
                // After k complete periods, the k-slot history consists
                // entirely of the actual inputs. Omit only further complete
                // periods. Preserve the first calls, exceptions and odd tail.
                var ordinary = IL.DefineLabel();
                var disable = IL.DefineLabel();
                IL.Emit(OpCodes.Ldloc, repeatable);
                IL.Emit(OpCodes.Brfalse, ordinary);
                var task = IL.DeclareLocal(_ctx.Types.TaskOfObject);
                IL.Emit(OpCodes.Ldloc, holder);
                IL.Emit(OpCodes.Callvirt, field.NativeGetter!);
                IL.Emit(OpCodes.Isinst, task.LocalType);
                IL.Emit(OpCodes.Stloc, task);
                IL.Emit(OpCodes.Ldloc, task);
                IL.Emit(OpCodes.Brfalse, disable);
                IL.Emit(OpCodes.Ldloc, task);
                IL.Emit(OpCodes.Callvirt, _ctx.Types.GetPropertyGetter(task.LocalType, "IsCompletedSuccessfully"));
                IL.Emit(OpCodes.Brfalse, disable);
                if (odd != null)
                {
                    IL.Emit(OpCodes.Ldloc, position);
                    IL.Emit(OpCodes.Brfalse, ordinary);
                    IL.Emit(OpCodes.Ldloc, trips);
                    IL.Emit(OpCodes.Ldc_I4_1);
                    IL.Emit(OpCodes.And);
                    IL.Emit(OpCodes.Ldloc, repeatable);
                    IL.Emit(OpCodes.Ldc_I4_1);
                    IL.Emit(OpCodes.Shl);
                    IL.Emit(OpCodes.Add);
                }
                else IL.Emit(OpCodes.Ldloc, repeatable);
                IL.Emit(OpCodes.Ldloc, trips);
                IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(_ctx.Types.Math, "Min", _ctx.Types.Int32, _ctx.Types.Int32));
                IL.Emit(OpCodes.Stloc, trips);
                EmitCancellationCheck();
                IL.MarkLabel(disable);
                IL.Emit(OpCodes.Ldc_I4_0);
                IL.Emit(OpCodes.Stloc, repeatable);
                IL.MarkLabel(ordinary);
            }
            IL.Emit(OpCodes.Ldloc, position);
            IL.Emit(OpCodes.Ldc_I4_1);
            IL.Emit(OpCodes.Add);
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Stloc, position);
            IL.Emit(OpCodes.Ldloc, trips);
            IL.Emit(OpCodes.Blt, loop);
        }

        void Load(Expr.Variable value)
        {
            EmitExpression(value);
            EnsureBoxed();
        }
    }
}
