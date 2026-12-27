using System.Reflection.Emit;
using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    // Reduce a synchronous loop over a plain Promise field. An alternating
    // store gives two stable inputs, one for each parity. The callback
    // path re-reads the field across arbitrary guest calls.
    private Label? EmitPromiseFieldLoop(Stmt.For loop, AscendingIntegerLoop? ascending)
    {
        if (ascending is not { From: 0 } range || range.FixedLimit is < 2 || loop.Initializer is not Stmt.Var induction ||
            _ctx.Locals.SymbolSink != null || _ctx.ExceptionBlockDepth != 0 || _staticEvalCompletionCapture != null ||
            _ctx.TypeMap is not { } types || _ctx.RuntimeFeatures is not { } features ||
            features.PromiseFieldReads.Count == 0 || PromiseFieldLoop.Match(loop) is not { } body ||
            !features.PromiseFieldReads.TryGetValue(body.Operation, out var plan))
            return null;

        // Uncaptured parameter slots are stable across a callback.
        bool Stable(Expr.Variable value) =>
            types.Get(value) is TypeInfo.Promise or TypeInfo.Any &&
            (types.IsConstBinding(value.Name) || IsPlainLoopParameter(value, _ctx.Types.Object, out _));

        LocalBuilder? total = null;
        if (body.Count is { } sum)
        {
            if (body.Comparison?.Right is not Expr.Variable expected || !Stable(expected) ||
                types.IsConstBinding(sum.Name) || GetPrivateLoopLocal(sum) is not { } local ||
                local.LocalType != _ctx.Types.Double || HasRawNumericValue(sum))
                return null;
            total = local;
        }

        Expr? reader = body.Operation switch
        {
            Expr.Get { Optional: false, Defaulted: false } read => read.Object,
            Expr.Call { Optional: false, Arguments: [], Callee: Expr.Get { Optional: false } method } =>
                method.Object,
            Expr.Set write => write.Object,
            _ => null
        };
        string name = plan.Source.Name.Lexeme;
        if (reader is not (Expr.Variable or Expr.This) ||
            reader is Expr.Variable variable && types.GetValueBinding(variable.Name) == null ||
            types.Get(reader) is not TypeInfo.Instance { ResolvedClassType: TypeInfo.Class cls } instance ||
            _ctx.TypeMapper.IsDynamicClassInstance(instance) ||
            !_ctx.Classes.TryGetValue(_ctx.ResolveClassName(instance, cls.Name), out var owner) ||
            owner.IsGenericType || _ctx.ClassRegistry is not { } registry ||
            registry.NativeOwnProperties?.ContainsOwner(owner) == true ||
            !registry.TryGetOwnGuestDataField(owner, name, out var field) ||
            !ReferenceEquals(field.Source, plan.Source) || field.NativeType != _ctx.Types.Object ||
            field.NativeGetter == null || registry.HasOwnGuestAccessorBarrier(owner, name))
            return null;

        var invalidated = plan.RequiresGuard ? _ctx.Runtime?.GuestOwnProperties?.InvalidatedFieldReads : null;
        if (plan.RequiresGuard && (invalidated == null || features.MayRedefineClassFields))
            return null;

        if (body.Snapshot is { } snapshot &&
            (!CanWriteArrayStorageDirectly || features.MayRedefineClassFields || features.UsesPropertyDeletion ||
             snapshot.Object is not Expr.Variable output || types.Get(output) is not TypeInfo.Array { ElementType: TypeInfo.Promise } ||
             types.GetConstInitializer(output.Name) is not Expr.ArrayLiteral ||
             snapshot.Index is not Expr.Variable position || types.GetValueBinding(position.Name) is not { } counter ||
             counter != types.GetValueBinding(induction.Name)))
            return null;

        if (body.Copy is { } copy &&
            (types.IsConstBinding(copy.Name) || _ctx.LexicalInitializerTdzName == copy.Name.Lexeme ||
             GetPrivateLoopLocal(copy, copy.Name)?.LocalType != _ctx.Types.Object ||
             reader is Expr.Variable source && types.GetValueBinding(source.Name) == types.GetValueBinding(copy.Name)))
            return null;

        Expr.Variable? even = null, odd = null;
        if (body.Store is { } store)
        {
            if (field.NativeSetter == null || plan.Source.IsReadonly || store.Name.Lexeme != name)
                return null;
            if (reader is Expr.Variable read)
            {
                if (store.Object is not Expr.Variable write || types.GetValueBinding(write.Name) is not { } binding ||
                    binding != types.GetValueBinding(read.Name) &&
                    (body.Snapshot != null || body.Observer != null || !plan.RequiresGuard ||
                     types.Get(write) is not TypeInfo.Instance { ResolvedClassType: TypeInfo.Class writer } ||
                     !ReferenceEquals(writer, cls)))
                    return null;
            }
            else if (store.Object is not Expr.This)
                return null;
            if (store.Value is Expr.Variable constant && Stable(constant))
                even = constant;
            else if (store.Value is Expr.Ternary { Condition: Expr.Binary {
                    Left: var mask, Operator.Type: TokenType.EQUAL_EQUAL_EQUAL, Right: Expr.Literal { Value: 0d } },
                    ThenBranch: Expr.Variable first, ElseBranch: Expr.Variable second } &&
                ExpressionUnwrapper.Unwrap(mask) is Expr.Binary { Left: Expr.Variable index,
                    Operator.Type: TokenType.AMPERSAND, Right: Expr.Literal { Value: 1d } } &&
                types.GetValueBinding(index.Name) == types.GetValueBinding(induction.Name) &&
                Stable(first) && Stable(second))
                (even, odd) = (first, second);
            else return null;
        }

        bool boxed = false;
        int argument = 0;
        if (range.FixedLimit == null)
        {
            if (range.Bound is not Expr.Variable bound) return null;
            boxed = IsPlainLoopParameter(bound, _ctx.Types.Object, out argument);
            if (!boxed && (!IsPlainLoopNumberParameter(bound, out argument) || HasRawNumericValue(bound)))
                return null;
        }

        PromiseObserver? observer = null;
        int callback = -1;
        if (body.Observer is { } call)
        {
            if (reader is not Expr.Variable sourceHolder || features.MayRedefineClassFields || features.UsesPropertyDeletion)
                return null;
            observer = BindPromiseObserver(call, sourceHolder, field, even, odd);
            if (observer == null &&
                (call.Callee is not Expr.Variable callee || !IsPlainLoopParameter(callee, _ctx.Types.Object, out callback) ||
                 _ctx.Runtime?.FunctionValues.GetPromiseFieldCallback == null ||
                 features.PromiseCallbackWrites?.Contains(sourceHolder.Name.Lexeme) != false ||
                 !types.IsConstBinding(sourceHolder.Name) && !IsPlainLoopParameter(sourceHolder, _ctx.Types.Object, out _) ||
                 body.Operation is Expr.Call && (features.UsesComputedClassMemberWrites || features.UsesReflect) ||
                 even != null && field.BackingField == null))
                return null;
        }

        return EmitGuardedFieldLoop(range, argument, boxed, total, reader, field, body, invalidated, even, odd, observer, callback);
    }

    private Label EmitGuardedFieldLoop(AscendingIntegerLoop range, int argument, bool boxed, LocalBuilder? total,
        Expr reader, GuestDataField field, PromiseFieldLoop body, FieldBuilder? invalidated,
        Expr.Variable? even, Expr.Variable? odd, PromiseObserver? observer, int callback)
    {
        var fallback = IL.DefineLabel();
        var complete = _ctx.ILBuilder.DefineLabel("promise_field_complete");
        var trips = IL.DeclareLocal(_ctx.Types.Int32);
        // Leave zero trips, one trip, coercion and precision boundaries to
        // the original loop. In particular, do not touch an unchosen operand.
        if (range.FixedLimit is { } limit)
        {
            IL.Emit(OpCodes.Ldc_I4, limit);
        }
        else
        {
            if (boxed)
            {
                IL.Emit(OpCodes.Ldarg, argument);
                IL.Emit(OpCodes.Isinst, _ctx.Types.Double);
                IL.Emit(OpCodes.Brfalse, fallback);
            }
            LoadBound();
            IL.Emit(OpCodes.Ldc_R8, 1d);
            IL.Emit(OpCodes.Ble_Un, fallback);
            LoadBound();
            IL.Emit(OpCodes.Ldc_R8, (double)int.MaxValue);
            IL.Emit(OpCodes.Bgt, fallback);
            LoadBound();
            IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(_ctx.Types.Math, "Ceiling", _ctx.Types.Double));
            IL.Emit(OpCodes.Conv_I4);
        }
        IL.Emit(OpCodes.Stloc, trips);
        if (total != null) EmitExactIntegerGuard(total, int.MinValue, int.MaxValue, fallback);
        EmitCancellationCheck();

        // In out[i] = h.p the destination binding is evaluated first.
        // With a preceding replacement it is evaluated after the first store.
        var output = body.Snapshot is { } reads && even == null
            ? PreparePromiseSnapshot(reads, trips, null, fallback) : null;
        var holder = IL.DeclareLocal(field.DeclaringType);
        var receiver = body.Store?.Object ?? reader;
        Load(receiver);
        IL.Emit(OpCodes.Isinst, holder.LocalType);
        IL.Emit(OpCodes.Stloc, holder);
        IL.Emit(OpCodes.Ldloc, holder);
        IL.Emit(OpCodes.Brfalse, fallback);

        if (invalidated != null)
        {
            // Shared receivers can be subclasses, have a replaced method or
            // be visible before their field initializer has run.
            IL.Emit(OpCodes.Volatile);
            IL.Emit(OpCodes.Ldsfld, invalidated);
            IL.Emit(OpCodes.Brtrue, fallback);
            IL.Emit(OpCodes.Ldloc, holder);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethodNoParams(_ctx.Types.Object, "GetType"));
            IL.Emit(OpCodes.Ldtoken, holder.LocalType);
            IL.Emit(OpCodes.Call, _ctx.Types.TypeGetTypeFromHandle);
            IL.Emit(OpCodes.Bne_Un, fallback);
            if (_ctx.RuntimeFeatures!.UsesClassPrototypeMutation)
            {
                // The prototype shares its CLR carrier with instances. Require
                // an initialized own data field before reusing the callback loop.
                IL.Emit(OpCodes.Ldloc, holder);
                IL.Emit(OpCodes.Call, _ctx.Runtime!.ClassPrototypes.IsPrototype);
                IL.Emit(OpCodes.Brtrue, fallback);
                IL.Emit(OpCodes.Ldloc, holder);
                IL.Emit(OpCodes.Ldstr, field.SourceName);
                IL.Emit(OpCodes.Call, _ctx.Runtime.GuestOwnProperties!.ActiveSourceField);
                IL.Emit(OpCodes.Ldstr, ILCompiler.NativeOwnFieldIdentity(field));
                IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(_ctx.Types.Object, "Equals", _ctx.Types.Object, _ctx.Types.Object));
                IL.Emit(OpCodes.Brfalse, fallback);
            }
            if (body.Operation is Expr.Call { Callee: Expr.Get method })
            {
                IL.Emit(OpCodes.Ldloc, holder);
                IL.Emit(OpCodes.Ldstr, method.Name.Lexeme);
                IL.Emit(OpCodes.Call, _ctx.Runtime!.GuestOwnProperties!.HasOwn);
                IL.Emit(OpCodes.Brtrue, fallback);
            }
            if (even != null || callback >= 0)
            {
                IL.Emit(OpCodes.Ldloc, holder);
                IL.Emit(OpCodes.Callvirt, field.NativeGetter!);
                IL.Emit(OpCodes.Brfalse, fallback);
            }
        }

        LocalBuilder? offset = null;
        if (callback >= 0)
        {
            var append = IL.DefineLabel();
            output = EmitPromiseFieldCallbackLoop(callback, body.Observer!, (Expr.Variable)reader, holder, field,
                trips, even, odd, invalidated, range.Counter, fallback, complete, append);
            IL.MarkLabel(append);
            if (output == null)
            {
                IL.MarkLabel(fallback);
                SetStackUnknown();
                return complete;
            }
            offset = IL.DeclareLocal(_ctx.Types.Int32);
            IL.Emit(OpCodes.Ldloc, output);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetProperty(output.LocalType, "Count").GetMethod!);
            IL.Emit(OpCodes.Stloc, offset);
            IL.Emit(OpCodes.Ldloc, trips);
            IL.Emit(OpCodes.Ldc_I4, 1_000_000);
            IL.Emit(OpCodes.Ldloc, offset);
            IL.Emit(OpCodes.Sub);
            IL.Emit(OpCodes.Bgt, fallback);
        }
        if (observer != null)
        {
            EmitPromiseObserver(observer, holder, field, trips, even, odd, fallback);
            IL.Emit(OpCodes.Br, complete);
            IL.MarkLabel(fallback);
            SetStackUnknown();
            return complete;
        }
        if (even == null)
        {
            IL.Emit(OpCodes.Ldloc, holder);
            IL.Emit(OpCodes.Callvirt, field.NativeGetter!);
        }
        else Load(even);
        var value = CheckTask(fallback);
        // Preserve the first store if a later lexical read throws. A distinct
        // reader is evaluated only after that write. On a mismatch the original
        // loop can repeat this identical write to a proven plain data slot.
        if (even != null) Write(value);
        if (offset != null && odd != null)
        {
            // The second lexical load can throw. Publish the first entry
            // now, then resume at index 1 on a failed second value guard.
            IL.Emit(OpCodes.Ldloc, output!);
            IL.Emit(OpCodes.Ldloc, value);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(output!.LocalType, "Add", _ctx.Types.Object));
        }
        if (even != null && body.Snapshot is { } snapshot)
            output = PreparePromiseSnapshot(snapshot, trips, odd != null ? value : null, fallback);
        LocalBuilder? target = null;
        if (body.Comparison?.Right is Expr.Variable expected)
        {
            if (receiver is Expr.Variable writer && reader is Expr.Variable otherReader &&
                _ctx.TypeMap!.GetValueBinding(writer.Name) != _ctx.TypeMap.GetValueBinding(otherReader.Name))
            {
                Load(reader);
                IL.Emit(OpCodes.Ldloc, holder);
                IL.Emit(OpCodes.Bne_Un, fallback);
            }
            target = IL.DeclareLocal(_ctx.Types.Object);
            Load(expected);
            IL.Emit(OpCodes.Stloc, target);
        }
        if (body.Copy is { } copy)
        {
            EmitLexicalAssignmentTdzGuard(copy.Name.Lexeme);
            IL.Emit(OpCodes.Ldloc, value);
            IL.Emit(OpCodes.Stloc, _ctx.Locals.GetLocal(copy.Name.Lexeme)!);
        }
        else if (odd == null)
        {
            if (output != null) EmitPromiseSnapshot(output, trips, value, null, offset);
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
            if (output != null) EmitPromiseSnapshot(output, trips, value, other, offset);
            if (total != null)
            {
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
            }
            var done = IL.DefineLabel();
            IL.Emit(OpCodes.Br, done);
            IL.MarkLabel(resume);
            // Only the first assignment has executed. Count it and resume
            // before the first non-task value, using normal strict equality.
            if (total != null)
            {
                IL.Emit(OpCodes.Ldc_I4_1);
                IL.Emit(OpCodes.Stloc, trips);
                AddMatches(value, trips);
            }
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

        void LoadBound()
        {
            IL.Emit(OpCodes.Ldarg, argument);
            if (boxed) IL.Emit(OpCodes.Unbox_Any, _ctx.Types.Double);
        }

        void Load(Expr variable)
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
            if (total == null || target == null) return;
            bool equal = body.Comparison!.Operator.Type == TokenType.EQUAL_EQUAL_EQUAL;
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
