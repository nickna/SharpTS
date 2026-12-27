using SharpTS.Compilation;
using SharpTS.Parsing;
using SharpTS.Runtime;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;
using DotNet = SharpTS.Runtime.DotNet;

namespace SharpTS.Execution;

// Note: This file uses InterpreterException for runtime errors

public partial class Interpreter
{
    // A getter or string conversion may synchronously resume a generator on
    // another CLR thread while it is still part of this interpreter's join.
    private HashSet<SharpTSArray>? _joiningArrays;

    internal bool IsJoiningArray(SharpTSArray array)
        => _joiningArrays is { Count: > 0 } active && active.Contains(array);

    internal HashSet<SharpTSArray> GetJoiningArrays()
        => _joiningArrays ??= new(System.Collections.Generic.ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Evaluates a compound assignment expression on a variable (e.g., <c>x += 1</c>).
    /// </summary>
    /// <param name="compound">The compound assignment expression AST node.</param>
    /// <returns>The new value after the operation.</returns>
    /// <remarks>
    /// Retrieves the current value, applies the compound operator via
    /// <see cref="ApplyCompoundOperatorRV"/>, and stores the result.
    /// </remarks>
    /// <seealso href="https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Operators/Addition_assignment">MDN Compound Assignment</seealso>
    private RuntimeValue EvaluateCompoundAssign(Expr.CompoundAssign compound)
        => EvaluateCompoundAssignCore(_syncContext, compound).GetAwaiter().GetResult();

    /// <summary>
    /// Core compound-assignment logic shared by the sync and async evaluators; the evaluation
    /// context supplies the operand-evaluation strategy so a single body serves both paths.
    /// </summary>
    private async ValueTask<RuntimeValue> EvaluateCompoundAssignCore(IEvaluationContext ctx, Expr.CompoundAssign compound)
    {
        var selected = SelectVariableAssignment(compound.Name, compound);
        RuntimeValue currentValue = ReadSelectedVariable(selected, compound.Name, compound);
        RuntimeValue addValue = await ctx.EvaluateExprAsync(compound.Value);
        RuntimeValue newValue = ApplyCompoundOperatorRV(compound.Operator.Type, currentValue, addValue);
        AssignSelectedVariable(selected, compound.Name, newValue);
        return newValue;
    }

    /// <summary>
    /// Evaluates a compound assignment expression on an object property (e.g., <c>obj.x += 1</c>).
    /// </summary>
    /// <param name="compound">The compound property assignment expression AST node.</param>
    /// <returns>The new value after the operation.</returns>
    /// <remarks>
    /// Works with both class instances (<see cref="SharpTSInstance"/>) and
    /// plain objects (<see cref="SharpTSObject"/>).
    /// </remarks>
    /// <seealso href="https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Operators/Addition_assignment">MDN Compound Assignment</seealso>
    private RuntimeValue EvaluateCompoundSet(Expr.CompoundSet compound)
        => EvaluateCompoundSetCore(_syncContext, compound).GetAwaiter().GetResult();

    /// <summary>
    /// Core property compound-assignment logic shared by the sync and async evaluators.
    /// </summary>
    private async ValueTask<RuntimeValue> EvaluateCompoundSetCore(IEvaluationContext ctx, Expr.CompoundSet compound)
    {
        object? obj = (await ctx.EvaluateExprAsync(compound.Object)).ToObject();

        // ECMA-262: a compound assignment reads first (GetValue), so a nullish base
        // throws the *read*-worded guest TypeError before any operation (#733).
        if (obj is null or SharpTSUndefined)
        {
            ThrowCannotReadProperty(obj, compound.Name.Lexeme);
        }

        if (TryGetPropertyRV(obj, compound.Name, out RuntimeValue currentRV))
        {
            RuntimeValue addValue = await ctx.EvaluateExprAsync(compound.Value);
            RuntimeValue newValue = ApplyCompoundOperatorRV(compound.Operator.Type, currentRV, addValue);
            if (TrySetProperty(obj, compound.Name, newValue.ToObject()))
            {
                return newValue;
            }
        }

        throw new InterpreterException($"Only instances and objects have fields. Cannot compound-set '{compound.Name.Lexeme}' on {obj?.GetType().Name ?? "null"}.");
    }

    /// <summary>
    /// Resolves and reads one private reference before the RHS, retaining its
    /// lexical owner and receiver even when the RHS suspends or mutates them.
    /// </summary>
    private async ValueTask<RuntimeValue> EvaluateCompoundSetPrivateCore(IEvaluationContext ctx, Expr.CompoundSetPrivate compound)
    {
        object? receiver = (await ctx.EvaluateExprAsync(compound.Object)).ToObject();
        string name = compound.Name.Lexeme;
        var owner = ctx.Environment.FindPrivateClass(name);
        if (owner is null)
            throw new ThrowException(new SharpTSTypeError($"Private member {name} is not declared in this scope"));

        bool isStatic = owner.HasStaticPrivateField(name);
        bool isMethod = owner.GetPrivateMethod(name) is not null || owner.GetStaticPrivateMethod(name) is not null;
        bool isAccessor = owner.TryGetPrivateAccessor(name, out bool isStaticAccessor, out var getter, out var setter);
        RuntimeValue current;
        if (isAccessor)
        {
            current = InvokePrivateAccessor(owner, receiver, name, isStaticAccessor, getter);
        }
        else if (isMethod)
        {
            current = GetPrivateCore(receiver, name);
        }
        else if (isStatic)
        {
            if (!ReferenceEquals(receiver, owner) || !owner.HasInstalledStaticPrivateField(name))
                throw new ThrowException(new SharpTSTypeError($"Cannot access private member {name} from an object whose class did not declare it or before initialization"));
            current = owner.GetStaticPrivateFieldRV(name);
        }
        else
        {
            if (receiver is null || !owner.HasInstalledPrivateField(receiver, name))
                throw new ThrowException(new SharpTSTypeError($"Cannot access private member {name} from an object whose class did not declare it or before initialization"));
            current = owner.GetPrivateFieldRV(receiver, name);
        }

        RuntimeValue right = await ctx.EvaluateExprAsync(compound.Value);
        TokenType binaryType = DotNet.DotNetOperatorResolver.GetBinaryTokenForCompound(compound.Operator.Type)
            ?? throw new InterpreterException($"Unknown compound operator: {compound.Operator.Type}");
        var binaryOperator = new Token(binaryType, compound.Operator.Lexeme[..^1], null, compound.Operator.Line, compound.Operator.Start);
        RuntimeValue result = EvaluateBinaryOperationRV(binaryOperator, current, right);
        if (isAccessor)
            return InvokePrivateAccessor(owner, receiver, name, isStaticAccessor, setter, result);
        if (isMethod)
            throw new ThrowException(new SharpTSTypeError($"Private method {name} is not writable"));
        if (isStatic)
            owner.SetStaticPrivateField(name, result.ToObject());
        else
            owner.SetPrivateField(receiver!, name, result.ToObject());
        return result;
    }

    /// <summary>
    /// Evaluates a compound assignment expression on an array element (e.g., <c>arr[i] += 1</c>).
    /// </summary>
    /// <param name="compound">The compound index assignment expression AST node.</param>
    /// <returns>The new value after the operation.</returns>
    /// <remarks>
    /// Retains the current element value before evaluating the right-hand side.
    /// </remarks>
    /// <seealso href="https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Operators/Addition_assignment">MDN Compound Assignment</seealso>
    private RuntimeValue EvaluateCompoundSetIndex(Expr.CompoundSetIndex compound)
    {
        object? obj = EvaluateRV(compound.Object).ToObject();
        RuntimeValue index = EvaluateRV(compound.Index);
        if (obj is SharpTSTypedArray array && index.IsNumber)
        {
            double key = index.AsNumberUnsafe();
            RuntimeValue current = array.ReadNumericIndex(key);
            RuntimeValue right = EvaluateRV(compound.Value);
            RuntimeValue result = ApplyCompoundOperatorRV(compound.Operator.Type, current, right);
            return SetTypedArrayNumericIndex(array, key, result);
        }
        return FinishCompoundSetIndex(_syncContext, compound, obj, index.ToObject()).GetAwaiter().GetResult();
    }

    private RuntimeValue SetTypedArrayNumericIndex(SharpTSTypedArray target, double key, RuntimeValue value)
    {
        if (value.IsNumber && target is not (SharpTSBigInt64Array or SharpTSBigUint64Array))
            target.WriteNumericIndex(key, value.AsNumberUnsafe());
        else
            WriteTypedArrayReferenceValue(target, key, value.ToObject(), _environment.IsStrictMode);
        return value;
    }

    /// <summary>
    /// Evaluate each part of the reference once, before reading the current value.
    /// </summary>
    private async ValueTask<RuntimeValue> EvaluateCompoundSetIndexCore(IEvaluationContext ctx, Expr.CompoundSetIndex compound)
    {
        object? obj = (await ctx.EvaluateExprAsync(compound.Object)).ToObject();
        object? index = (await ctx.EvaluateExprAsync(compound.Index)).ToObject();
        return await FinishCompoundSetIndex(ctx, compound, obj, index);
    }

    private async ValueTask<RuntimeValue> FinishCompoundSetIndex(
        IEvaluationContext ctx, Expr.CompoundSetIndex compound, object? obj, object? index)
    {
        // Nullish base reads first → *read*-worded guest TypeError (#733).
        if (obj is null or SharpTSUndefined)
        {
            ThrowCannotReadProperty(obj, index?.ToString() ?? "");
        }

        var inputView = obj as VmInputPropertyView;
        if (inputView is { CanWrite: false })
        {
            obj = inputView.Original;
            inputView = null;
        }
        bool arrayReferenceKey = UsesArrayRawIndexReference(obj, index);
        var globalTarget = ResolveGlobalIndexTarget(obj, index);
        var typedArrayStringTarget = index is string ? obj as SharpTSTypedArray : null;
        if (arrayReferenceKey || inputView is not null || globalTarget is not null || HasCanonicalIndexProperties(obj)
            || (obj is SharpTSArray && index is string arrayName
                && !PropertySemantics.TryGetArrayIndex(arrayName, out _))
            || typedArrayStringTarget is not null
            || UsesPrimitivePrototypePropertyReads(obj)
            || UsesNonextensibleBuiltInPrototypeStringIndex(obj, index)
            || UsesTypedArrayOrdinaryIndex(obj, index)
            || obj is BuiltInMethod or SharpTSObject or SharpTSInstance)
        {
            object key = globalTarget is null ? ToPropertyKey(index) : globalTarget.Key;
            RuntimeValue current = RuntimeValue.FromBoxed(inputView is not null
                ? key is string name ? inputView.Read(name) : throw new InterpreterException("Compound index assignment not supported on this type.")
                : typedArrayStringTarget is not null
                    ? ReadTypedArrayReferenceValue(typedArrayStringTarget, key)
                    : GetOwnPropertyObjectValue(obj, key));
            RuntimeValue addValue = await ctx.EvaluateExprAsync(compound.Value);
            RuntimeValue newValue = ApplyCompoundOperatorRV(compound.Operator.Type, current, addValue);
            // GetValue and PutValue each convert the retained raw key. Guest
            // coercion may select a different property after the RHS runs.
            if (typedArrayStringTarget is not null)
                WriteTypedArrayReferenceValue(typedArrayStringTarget, TypedArrayReferenceKey(index),
                    newValue.ToObject(), _environment.IsStrictMode);
            else if (arrayReferenceKey || globalTarget is not null || inputView is not null || obj is SharpTSObjectPrototype)
                PerformIndexSet(obj, index, newValue.ToObject());
            else SetOwnPropertyObjectValue(obj, ToPropertyKey(index), newValue.ToObject(), _environment.IsStrictMode);
            return newValue;
        }

        if (obj is SharpTSArray array && index is string arrayKey
            && PropertySemantics.TryGetArrayIndex(arrayKey, out uint arrayIndex))
        {
            bool strictMode = _environment.IsStrictMode;
            RuntimeValue current = GetArrayIndexValue(array, arrayIndex);
            RuntimeValue addValue = await ctx.EvaluateExprAsync(compound.Value);
            RuntimeValue newValue = ApplyCompoundOperatorRV(compound.Operator.Type, current, addValue);
            // Re-read descriptors after the RHS and retain the original receiver.
            if (!SharpTSProxy.OrdinarySet(this, array, arrayKey, newValue.ToObject(), array)
                && strictMode)
                throw new ThrowException(new SharpTSTypeError(
                    $"Cannot assign to array index '{arrayKey}'"));
            return newValue;
        }

        if (obj is SharpTSTypedArray typedArray && (index is double || RuntimeValue.FromBoxed(index).IsObject))
        {
            RuntimeValue current = RuntimeValue.FromBoxed(
                ReadTypedArrayReferenceValue(typedArray, TypedArrayReferenceKey(index)));
            RuntimeValue addValue = await ctx.EvaluateExprAsync(compound.Value);
            RuntimeValue newValue = ApplyCompoundOperatorRV(compound.Operator.Type, current, addValue);
            WriteTypedArrayReferenceValue(typedArray, TypedArrayReferenceKey(index),
                newValue.ToObject(), _environment.IsStrictMode);
            return newValue;
        }

        if (obj is DotNet.DotNetInstance external && external.HasReadableIndexer)
        {
            RuntimeValue current = RuntimeValue.FromBoxed(external.GetIndex(index, this));
            RuntimeValue addValue = await ctx.EvaluateExprAsync(compound.Value);
            RuntimeValue newValue = ApplyCompoundOperatorRV(
                compound.Operator.Type, current, addValue);
            external.SetIndex(index, newValue.ToObject(), this);
            return newValue;
        }

        throw new InterpreterException("Compound index assignment not supported on this type.");
    }

    // Every Number already denotes a canonical numeric key. Keep its original
    // box through the reference operation, including numeric -0 (element 0).
    private object TypedArrayReferenceKey(object? index) =>
        index is double ? index : ToPropertyKey(index);

    private int ResolveTypedArrayIndex(SharpTSTypedArray target, object key)
    {
        if (key is not double numeric)
        {
            if (key is not string name)
                throw new InterpreterException("Compound index assignment not supported on this type.");
            if (name == "-0") return -1;
            numeric = ToNumber(name);
            if (Stringify(numeric) != name)
                throw new InterpreterException("Compound index assignment not supported on this type.");
        }
        return target.NumericIndex(numeric);
    }

    private static bool IsTypedArrayOrdinaryReferenceKey(object key)
        => key is SharpTSSymbol
            || key is string name && SharpTSTypedArray.IsOrdinaryNamedPropertyKey(name);

    // Callers pass a Number or this reference phase's normalized string/Symbol.
    private object? ReadTypedArrayReferenceValue(SharpTSTypedArray target, object key)
    {
        if (IsTypedArrayOrdinaryReferenceKey(key))
            return GetOwnPropertyObjectValue(target, key);
        int index = ResolveTypedArrayIndex(target, key);
        return index >= 0 ? target[index] : SharpTSUndefined.Instance;
    }

    internal void WriteTypedArrayReferenceValue(
        SharpTSTypedArray target, object key, object? value, bool strictMode)
    {
        if (IsTypedArrayOrdinaryReferenceKey(key))
        {
            SetOwnPropertyObjectValue(target, key, value, strictMode);
            return;
        }

        // Integer-indexed writes convert even for invalid numeric indices.
        // Ordinary named/Symbol slots retain their values without narrowing.
        object? stored = ConvertTypedArrayElementValue(target, value);
        int index = ResolveTypedArrayIndex(target, key);
        if (index >= 0) target[index] = stored;
    }

    internal object? ConvertTypedArrayElementValue(SharpTSTypedArray target, object? value)
    {
        if (target is SharpTSBigInt64Array or SharpTSBigUint64Array)
        {
            object? primitive = ToPrimitive(value, PrimitiveHint.Number);
            _ = SharpTSTypedArray.ToBigInt64Bits(primitive);
            return primitive;
        }
        return ToNumberWithPrimitive(value);
    }

    /// <summary>
    /// Evaluates a logical assignment expression on a variable (e.g., <c>x &&= y</c>, <c>x ||= y</c>, <c>x ??= y</c>).
    /// </summary>
    /// <param name="logical">The logical assignment expression AST node.</param>
    /// <returns>The result of the logical assignment (the final value of x).</returns>
    /// <remarks>
    /// Unlike compound assignment, logical assignment has short-circuit semantics:
    /// - <c>x &&= y</c>: Only assigns y to x if x is truthy
    /// - <c>x ||= y</c>: Only assigns y to x if x is falsy
    /// - <c>x ??= y</c>: Only assigns y to x if x is null/undefined
    /// </remarks>
    private RuntimeValue EvaluateLogicalAssign(Expr.LogicalAssign logical)
        => EvaluateLogicalAssignCore(_syncContext, logical).GetAwaiter().GetResult();

    /// <summary>
    /// Core variable logical-assignment logic shared by the sync and async evaluators.
    /// Short-circuits before evaluating the right-hand side per ECMA-262.
    /// </summary>
    private async ValueTask<RuntimeValue> EvaluateLogicalAssignCore(IEvaluationContext ctx, Expr.LogicalAssign logical)
    {
        var selected = SelectVariableAssignment(logical.Name, logical);
        RuntimeValue currentValue = ReadSelectedVariable(selected, logical.Name, logical);

        switch (logical.Operator.Type)
        {
            case TokenType.AND_AND_EQUAL:
                if (!currentValue.IsTruthy()) return currentValue;
                break;
            case TokenType.OR_OR_EQUAL:
                if (currentValue.IsTruthy()) return currentValue;
                break;
            case TokenType.QUESTION_QUESTION_EQUAL:
                if (!currentValue.IsNullish) return currentValue;
                break;
        }

        // Short-circuit condition not met, evaluate and assign
        RuntimeValue newValue = await ctx.EvaluateExprAsync(logical.Value);
        AssignSelectedVariable(selected, logical.Name, newValue);
        return newValue;
    }

    /// <summary>
    /// Evaluates a logical assignment expression on an object property (e.g., <c>obj.x &&= y</c>).
    /// </summary>
    private RuntimeValue EvaluateLogicalSet(Expr.LogicalSet logical)
        => EvaluateLogicalSetCore(_syncContext, logical).GetAwaiter().GetResult();

    /// <summary>
    /// Core property logical-assignment logic shared by the sync and async evaluators.
    /// </summary>
    private async ValueTask<RuntimeValue> EvaluateLogicalSetCore(IEvaluationContext ctx, Expr.LogicalSet logical)
    {
        object? obj = (await ctx.EvaluateExprAsync(logical.Object)).ToObject();

        // Logical assignment reads first → nullish base throws the *read*-worded
        // guest TypeError before the short-circuit check (#733).
        if (obj is null or SharpTSUndefined)
        {
            ThrowCannotReadProperty(obj, logical.Name.Lexeme);
        }

        if (!TryGetPropertyRV(obj, logical.Name, out RuntimeValue currentRV))
        {
            throw new InterpreterException($"Only instances and objects have fields. Cannot logical-get '{logical.Name.Lexeme}' on {obj?.GetType().Name ?? "null"}.");
        }

        switch (logical.Operator.Type)
        {
            case TokenType.AND_AND_EQUAL:
                if (!currentRV.IsTruthy()) return currentRV;
                break;
            case TokenType.OR_OR_EQUAL:
                if (currentRV.IsTruthy()) return currentRV;
                break;
            case TokenType.QUESTION_QUESTION_EQUAL:
                if (!currentRV.IsNullish) return currentRV;
                break;
        }

        // Short-circuit condition not met, evaluate and assign
        RuntimeValue newValue = await ctx.EvaluateExprAsync(logical.Value);
        if (!TrySetProperty(obj, logical.Name, newValue.ToObject()))
        {
            throw new InterpreterException($"Only instances and objects have fields. Cannot logical-set '{logical.Name.Lexeme}' on {obj?.GetType().Name ?? "null"}.");
        }
        return newValue;
    }

    /// <summary>
    /// Evaluates a logical assignment expression on an array element (e.g., <c>arr[i] &&= y</c>).
    /// </summary>
    private RuntimeValue EvaluateLogicalSetIndex(Expr.LogicalSetIndex logical)
        => EvaluateLogicalSetIndexCore(_syncContext, logical).GetAwaiter().GetResult();

    /// <summary>
    /// Core indexed logical-assignment logic shared by the sync and async evaluators.
    /// </summary>
    private async ValueTask<RuntimeValue> EvaluateLogicalSetIndexCore(IEvaluationContext ctx, Expr.LogicalSetIndex logical)
    {
        object? obj = (await ctx.EvaluateExprAsync(logical.Object)).ToObject();
        object? index = (await ctx.EvaluateExprAsync(logical.Index)).ToObject();

        // Nullish base reads first → *read*-worded guest TypeError (#733).
        if (obj is null or SharpTSUndefined)
        {
            ThrowCannotReadProperty(obj, index?.ToString() ?? "");
        }

        var inputView = obj as VmInputPropertyView;
        if (inputView is { CanWrite: false })
        {
            obj = inputView.Original;
            inputView = null;
        }
        bool arrayReferenceKey = UsesArrayUpdateReference(obj, index);
        var globalTarget = ResolveGlobalIndexTarget(obj, index);
        var typedArrayStringTarget = index is string or double || RuntimeValue.FromBoxed(index).IsObject
            ? obj as SharpTSTypedArray : null;
        if (arrayReferenceKey || inputView is not null || globalTarget is not null
            || typedArrayStringTarget is not null
            || UsesPrimitivePrototypePropertyReads(obj)
            || UsesNonextensibleBuiltInPrototypeStringIndex(obj, index)
            || UsesTypedArrayOrdinaryIndex(obj, index)
            || obj is ISharpTSOwnPropertyObject or BuiltInMethod or SharpTSObjectNamespace or SharpTSObjectPrototype)
        {
            object key = typedArrayStringTarget is not null ? TypedArrayReferenceKey(index)
                : globalTarget is null ? ToPropertyKey(index) : globalTarget.Key;
            RuntimeValue currentRV = RuntimeValue.FromBoxed(inputView is not null
                ? key is string name ? inputView.Read(name) : throw new InterpreterException("Logical index assignment not supported on this type.")
                : typedArrayStringTarget is not null
                    ? ReadTypedArrayReferenceValue(typedArrayStringTarget, key)
                    : GetOwnPropertyObjectValue(obj, key));
            switch (logical.Operator.Type)
            {
                case TokenType.AND_AND_EQUAL:
                    if (!currentRV.IsTruthy()) return currentRV;
                    break;
                case TokenType.OR_OR_EQUAL:
                    if (currentRV.IsTruthy()) return currentRV;
                    break;
                case TokenType.QUESTION_QUESTION_EQUAL:
                    if (!currentRV.IsNullish) return currentRV;
                    break;
            }

            RuntimeValue newValue = await ctx.EvaluateExprAsync(logical.Value);
            if (typedArrayStringTarget is not null)
                WriteTypedArrayReferenceValue(typedArrayStringTarget, TypedArrayReferenceKey(index),
                    newValue.ToObject(), _environment.IsStrictMode);
            else if (arrayReferenceKey || globalTarget is not null || inputView is not null || obj is SharpTSObjectPrototype)
                PerformIndexSet(obj, index, newValue.ToObject());
            else SetOwnPropertyObjectValue(obj, ToPropertyKey(index), newValue.ToObject(), _environment.IsStrictMode);
            return newValue;
        }

        throw new InterpreterException("Logical index assignment not supported on this type.");
    }

    /// <summary>
    /// Evaluates a prefix increment or decrement expression (<c>++x</c> or <c>--x</c>).
    /// </summary>
    /// <param name="prefix">The prefix increment expression AST node.</param>
    /// <returns>The new value after incrementing/decrementing.</returns>
    /// <remarks>
    /// Prefix operators modify the value and return the new value.
    /// Supports variables, property access, and index access as operands.
    /// </remarks>
    /// <seealso href="https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Operators/Increment">MDN Increment Operator</seealso>
    private RuntimeValue EvaluatePrefixIncrement(Expr.PrefixIncrement prefix)
    {
        double delta = prefix.Operator.Type == TokenType.PLUS_PLUS ? 1 : -1;
        return EvaluateIncrement(prefix.Operand, delta, returnOld: false);
    }

    /// <summary>
    /// Evaluates a postfix increment or decrement expression (<c>x++</c> or <c>x--</c>).
    /// </summary>
    /// <param name="postfix">The postfix increment expression AST node.</param>
    /// <returns>The original value before incrementing/decrementing.</returns>
    /// <remarks>
    /// Postfix operators modify the value but return the old value.
    /// Supports variables, property access, and index access as operands.
    /// </remarks>
    /// <seealso href="https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Operators/Increment">MDN Increment Operator</seealso>
    private RuntimeValue EvaluatePostfixIncrement(Expr.PostfixIncrement postfix)
    {
        double delta = postfix.Operator.Type == TokenType.PLUS_PLUS ? 1 : -1;
        return EvaluateIncrement(postfix.Operand, delta, returnOld: true);
    }

    /// <summary>
    /// Async counterpart of <see cref="EvaluatePrefixIncrement"/>; resolves an
    /// <c>await</c>/thenable in the operand's receiver or index (issue #451).
    /// </summary>
    private ValueTask<RuntimeValue> EvaluatePrefixIncrementAsync(Expr.PrefixIncrement prefix)
    {
        double delta = prefix.Operator.Type == TokenType.PLUS_PLUS ? 1 : -1;
        return EvaluateIncrementAsync(prefix.Operand, delta, returnOld: false);
    }

    /// <summary>
    /// Async counterpart of <see cref="EvaluatePostfixIncrement"/>; resolves an
    /// <c>await</c>/thenable in the operand's receiver or index (issue #451).
    /// </summary>
    private ValueTask<RuntimeValue> EvaluatePostfixIncrementAsync(Expr.PostfixIncrement postfix)
    {
        double delta = postfix.Operator.Type == TokenType.PLUS_PLUS ? 1 : -1;
        return EvaluateIncrementAsync(postfix.Operand, delta, returnOld: true);
    }

    /// <summary>
    /// Evaluates the plus operator, handling both addition and string concatenation.
    /// </summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The right operand.</param>
    /// <returns>The sum if both are numbers; otherwise the concatenated string.</returns>
    /// <remarks>
    /// If either operand is a string, performs string concatenation.
    /// Otherwise performs numeric addition.
    /// </remarks>
    /// <seealso href="https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Operators/Addition">MDN Addition Operator</seealso>
    internal object EvaluatePlus(object? left, object? right)
    {
        // ECMA-262 §13.15.3 ApplyStringOrNumericBinaryOperator: ToPrimitive both
        // operands (default hint) before deciding string-concat vs numeric add.
        // Reduces boxed Number/String/Boolean wrappers (and objects with an own
        // valueOf/toString) to their primitive so `"x" + new Number(5)` → "x5"
        // and `new Number(5) + 1` → 6 (#708). No-op for other values.
        left = ToPrimitive(left, PrimitiveHint.Default);
        right = ToPrimitive(right, PrimitiveHint.Default);
        if (left is double l && right is double r) return l + r;
        if (left is string || right is string)
        {
            // ECMA-262 §7.1.17: a Symbol operand cannot be coerced to a string.
            ThrowIfSymbolStringCoercion(left);
            ThrowIfSymbolStringCoercion(right);
            // Avoid calling Stringify on values that are already strings
            return string.Concat(
                left as string ?? Stringify(left),
                right as string ?? Stringify(right));
        }
        // ECMA-262 §13.15.3: with an object operand, ToPrimitive (default hint)
        // yields a string for arrays/plain objects, so `+` concatenates.
        if (IsObjectLike(left) || IsObjectLike(right))
        {
            ThrowIfSymbolStringCoercion(left);
            ThrowIfSymbolStringCoercion(right);
            return string.Concat(Stringify(left), Stringify(right));
        }
        // Both primitives, neither a string: numeric addition with ToNumber
        // coercion (undefined→NaN, null→0, booleans→0/1) per #190.
        return CoerceToNumber(left) + CoerceToNumber(right);
    }

    /// <summary>
    /// True for guest object values — anything that is not a JS primitive
    /// (number, string, boolean, null, undefined, bigint, symbol).
    /// </summary>
    private static bool IsObjectLike(object? value) =>
        value is not (null or double or string or bool or SharpTSUndefined or SharpTSBigInt or SharpTSSymbol);

    /// <summary>
    /// ECMA-262 §7.1.17 ToString: Symbol values throw a TypeError when
    /// implicitly coerced to a string (template-literal interpolation,
    /// <c>+</c> concatenation). Only the explicit <c>String()</c> call form and
    /// <c>Symbol.prototype.toString()</c> are exempt — those route through
    /// dedicated paths, not this guard. <c>console.log</c> formatting also
    /// bypasses this (it is not a language-level coercion).
    /// </summary>
    internal static void ThrowIfSymbolStringCoercion(object? value)
    {
        if (value is SharpTSSymbol)
            throw new ThrowException(new SharpTSTypeError(
                "Cannot convert a Symbol value to a string"));
    }

    /// <summary>
    /// Evaluates a unary operator expression.
    /// </summary>
    /// <param name="unary">The unary expression AST node.</param>
    /// <returns>The result of applying the unary operator.</returns>
    /// <remarks>
    /// Supports logical NOT (<c>!</c>), numeric negation (<c>-</c>),
    /// typeof operator, and bitwise NOT (<c>~</c>).
    /// </remarks>
    /// <seealso href="https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Operators/typeof">MDN typeof</seealso>
    /// <seealso href="https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Operators/Logical_NOT">MDN Logical NOT</seealso>
    private RuntimeValue EvaluateUnary(Expr.Unary unary)
    {
        // Parentheses preserve an identifier Reference for typeof's unresolvable exemption.
        if (unary.Operator.Type == TokenType.TYPEOF)
        {
            Expr reference = unary.Right;
            while (reference is Expr.Grouping grouping) reference = grouping.Expression;
            if (reference is Expr.Variable variable)
            {
                var right = LookupVariableRV(variable.Name, variable, allowUnresolvable: true);
                return RuntimeValue.FromString(right.TypeofString());
            }
        }

        // Fast path for common unary operations on RuntimeValue
        var rv = EvaluateRV(unary.Right);
        return EvaluateUnaryOperationRV(unary.Operator, rv);
    }

    /// <summary>
    /// RuntimeValue-native unary operation — avoids boxing for all cases including BigInt.
    /// </summary>
    private RuntimeValue EvaluateUnaryOperationRV(Token op, RuntimeValue rv)
    {
        if (op.Type == TokenType.INTERNAL_TO_PROPERTY_KEY)
            return RuntimeValue.FromBoxed(ToPropertyKey(rv.ToObject()));

        if (rv.ToObject() is DotNet.DotNetInstance instance)
        {
            var methods = DotNet.DotNetOperatorResolver.GetUnaryCandidates(
                op.Type, instance.Type);
            if (methods.Length > 0)
            {
                var arguments = new List<object?> { instance };
                var candidate = DotNet.DotNetMethodResolver.ResolveMethod(
                    methods, arguments);
                var method = (System.Reflection.MethodInfo)candidate.Method;
                var invokeArgs = DotNet.DotNetMethod.BuildInvokeArgs(
                    method.GetParameters(), arguments, candidate, this);
                object? value = DotNet.DotNetInstance.InvokeWithMapping(
                    () => method.Invoke(null, invokeArgs));
                return RuntimeValue.FromBoxed(
                    DotNet.DotNetMarshaller.WrapReturn(value, method.ReturnType));
            }
        }

        // CLR operators resolve first. Guest numeric operators retain the
        // observable number-hint ToPrimitive step and its Number/BigInt kind.
        if (op.Type is TokenType.MINUS or TokenType.TILDE)
            rv = ToNumericRV(rv);
        switch (op.Type)
        {
            case TokenType.BANG:
                return RuntimeValue.FromBoolean(!rv.IsTruthy());
            case TokenType.PLUS when rv.IsNumber:
                return rv;
            case TokenType.PLUS when rv.IsBigInt:
                // Unary `+` on BigInt throws TypeError in JS.
                throw new InterpreterException("TypeError: Cannot convert a BigInt value to a number");
            case TokenType.PLUS:
                return RuntimeValue.FromNumber(ToNumberWithPrimitive(rv.ToObject()));
            case TokenType.MINUS when rv.IsNumber:
                return RuntimeValue.FromNumber(-rv.AsNumber());
            case TokenType.MINUS when rv.IsBigInt:
                return RuntimeValue.FromBigInt(new SharpTSBigInt(-rv.AsBigInt().Value));
            case TokenType.TYPEOF:
                return RuntimeValue.FromString(rv.TypeofString());
            case TokenType.VOID:
                return RuntimeValue.Undefined;
            case TokenType.TILDE when rv.IsNumber:
                return RuntimeValue.FromNumber(~JsToInt32(rv.AsNumber()));
            case TokenType.TILDE when rv.IsBigInt:
                return RuntimeValue.FromBigInt(new SharpTSBigInt(~rv.AsBigInt().Value));
            default:
                return RuntimeValue.Undefined;
        }
    }

    /// <summary>
    /// JS ToNumber coercion for a RuntimeValue. Mirrors the ECMAScript
    /// abstract operation: null→0, undefined→NaN, true→1, false→0,
    /// strings parsed (empty/whitespace→0, otherwise NaN on parse failure).
    /// Numbers pass through unchanged.
    /// </summary>
    /// <summary>
    /// Boxed-value overload of <see cref="CoerceToNumber(RuntimeValue)"/> for the
    /// legacy object?-based slow paths.
    /// </summary>
    private static double CoerceToNumber(object? value) => CoerceToNumber(RuntimeValue.FromBoxed(value));

    /// <summary>
    /// JS ToNumber for a boxed value, unwrapping a boxed Number/String/Boolean
    /// wrapper to its primitive first (#708). Exposed for numeric built-ins
    /// (e.g. <c>String.fromCharCode</c>) that otherwise hard-crash on a wrapper
    /// argument via <see cref="RuntimeValue.AsNumber"/>.
    /// </summary>
    internal static double ToNumber(object? value) => CoerceToNumber(RuntimeValue.FromBoxed(value));

    /// <summary>
    /// JS ToNumber for an unboxed <see cref="RuntimeValue"/>. Built-ins reading a
    /// guest-supplied numeric argument must go through this rather than
    /// <see cref="RuntimeValue.AsNumber"/>, which is a kind *assertion*: it hard-fails on
    /// the string / boolean / wrapper arguments ECMA-262 requires to be coerced
    /// (<c>Math.abs("-5")</c> is 5, not a crash).
    /// </summary>
    internal static double ToNumber(RuntimeValue value) => CoerceToNumber(value);

    private static double CoerceToNumber(RuntimeValue rv)
    {
        if (rv.IsNumber) return rv.AsNumber();
        if (rv.IsBoolean) return rv.AsBoolean() ? 1.0 : 0.0;
        // ECMA-262 §7.1.4 ToNumber: a Symbol argument is a TypeError, not NaN.
        if (rv.Kind == ValueKind.Symbol)
            throw new ThrowException(new SharpTSTypeError(
                "Cannot convert a Symbol value to a number"));
        if (rv.Kind == ValueKind.BigInt)
            throw new ThrowException(new SharpTSTypeError(
                "Cannot convert a BigInt value to a number"));
        if (rv.Kind == ValueKind.Null) return 0.0;
        if (rv.Kind == ValueKind.Undefined) return double.NaN;
        if (rv.IsString)
        {
            var s = TrimStrWhiteSpace(rv.AsString());
            if (s.Length == 0) return 0.0;
            if (s.Length >= 2 && s[0] == '0')
            {
                int radix = s[1] switch
                {
                    'x' or 'X' => 16,
                    'b' or 'B' => 2,
                    'o' or 'O' => 8,
                    _ => 0,
                };
                if (radix != 0)
                    return TryParseUnsignedInteger(s.AsSpan(2), radix, out var integer)
                        ? integer
                        : double.NaN;
            }
            if (s is "Infinity" or "+Infinity") return double.PositiveInfinity;
            if (s == "-Infinity") return double.NegativeInfinity;
            if (s.Equals("Infinity", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("+Infinity", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("-Infinity", StringComparison.OrdinalIgnoreCase))
                return double.NaN;
            if (double.TryParse(s, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var d))
                return d;
            return double.NaN;
        }
        // ECMA-262 ToNumber on an object goes through ToPrimitive (number hint).
        // For a boxed Number/String/Boolean wrapper that reduces to its
        // [[PrimitiveValue]]; without this `new Number(5) * 2`, comparisons, and
        // bitwise ops on wrappers coerce to NaN (#708). A user-overridden valueOf
        // is honored on the instance ToPrimitive paths (+, ==, templates, JSON).
        if (rv.Kind == ValueKind.Object && TryGetBoxedPrimitiveValue(rv.ToObject(), out var prim))
            return CoerceToNumber(RuntimeValue.FromBoxed(prim));
        return double.NaN;
    }

    private static bool TryParseUnsignedInteger(
        ReadOnlySpan<char> digits, int radix, out double value)
    {
        value = 0;
        if (digits.IsEmpty) return false;

        foreach (char c in digits)
        {
            int digit = c switch
            {
                >= '0' and <= '9' => c - '0',
                >= 'a' and <= 'f' => c - 'a' + 10,
                >= 'A' and <= 'F' => c - 'A' + 10,
                _ => -1,
            };
            if (digit < 0 || digit >= radix) return false;
            value = value * radix + digit;
        }
        return true;
    }

    /// <summary>
    /// Trims ECMAScript's <c>StrWhiteSpace</c> (WhiteSpace plus LineTerminator,
    /// ECMA-262) from both ends of a numeric-string coercion. The set is fixed
    /// by the spec, not by <see cref="char.IsWhiteSpace"/>: NEL (U+0085) and
    /// ZWSP (U+200B) are NOT StrWhiteSpace, while ZWNBSP (U+FEFF) IS.
    /// </summary>
    internal static string TrimStrWhiteSpace(string value)
    {
        int start = 0;
        while (start < value.Length && IsStrWhiteSpace(value[start])) start++;
        int end = value.Length;
        while (end > start && IsStrWhiteSpace(value[end - 1])) end--;
        return start == 0 && end == value.Length ? value : value[start..end];
    }

    // ECMAScript StrWhiteSpace: TAB VT FF SP NBSP <USP> plus LF CR LS PS —
    // exactly U+0009 U+000A U+000B U+000C U+000D U+0020 U+00A0 U+1680
    // U+2000..U+200A U+2028 U+2029 U+202F U+205F U+3000 U+FEFF (25 code points).
    private static bool IsStrWhiteSpace(char c) =>
        c is (char)0x0009 or (char)0x000A or (char)0x000B or (char)0x000C or (char)0x000D
            or (char)0x0020 or (char)0x00A0 or (char)0x1680
            or (>= (char)0x2000 and <= (char)0x200A)
            or (char)0x2028 or (char)0x2029 or (char)0x202F or (char)0x205F
            or (char)0x3000 or (char)0xFEFF;

    /// <summary>
    /// ToNumber including the object-to-primitive step. Array length
    /// descriptors use this before validating the uint32 result.
    /// </summary>
    internal double ToNumberWithPrimitive(object? value)
    {
        if (value is double number) return number;
        object? primitive = ToPrimitive(value, PrimitiveHint.Number);
        return CoerceToNumber(RuntimeValue.FromBoxed(primitive));
    }

    private bool TryCallConversion(SharpTSObject receiver, string name, out object? result)
    {
        result = null;
        if (GetProperty(receiver, name) is not ISharpTSCallable callable)
            return false;

        var converted = FunctionBuiltIns.CallWithThis(this, callable, receiver, []);
        if (IsObjectLike(converted))
            return false;

        result = converted;
        return true;
    }

    private enum PrimitiveHint { Default, Number, String }

    /// <summary>
    /// True when <paramref name="value"/> is a boxed <c>new Number/String/Boolean</c>
    /// wrapper (carries a <c>__primitiveType</c> tag); yields its <c>__primitiveValue</c>.
    /// </summary>
    internal static bool TryGetBoxedPrimitiveValue(object? value, out object? primitive)
    {
        primitive = null;
        if (value is SharpTSObject obj
            && obj.GetProperty("__primitiveType") is string pt
            && pt is "Number" or "String" or "Boolean" or "BigInt"
            && obj.HasProperty("__primitiveValue"))
        {
            primitive = obj.GetProperty("__primitiveValue");
            return true;
        }
        return false;
    }

    /// <summary>
    /// ECMA-262 §7.1.1 ToPrimitive(O, hint) for every object kind: a conversion
    /// hook — @@toPrimitive, then <c>valueOf</c>/<c>toString</c> in hint order —
    /// resolves through ordinary (inherited) property lookup and converts before
    /// that kind's fast path, so own or prototype-level reassignments (e.g.
    /// <c>Array.prototype.valueOf</c>) are honored (#574). Each fast path below
    /// runs only when no hook resolves and keeps its pre-fix observable result;
    /// a boxed wrapper converts through its inherited
    /// Number/String/Boolean.prototype methods, whose valueOf unwraps the
    /// <c>__primitiveValue</c> (#708). Primitive values pass through unchanged.
    /// </summary>
    private object? ToPrimitive(object? value, PrimitiveHint hint)
    {
        // Preserve the existing Date string/default conversion path; number
        // conversions use the same hook machinery as other object kinds.
        if (value is SharpTSDate && hint != PrimitiveHint.Number)
            return value;

        // Full hook machinery for every kind whose intrinsic chain converts
        // exactly like its fast path. Arrays and arguments are excluded: their
        // fast paths differ from the chain's resolution (join via
        // Array.prototype.toString, "[object Arguments]" via its brand), so
        // they gate the machinery on a hook actually being present below.
        if (IsObjectLike(value))
        {
            // GetMethod(@@toPrimitive) can invoke a getter, so perform this
            // lookup exactly once, even when the ordinary array fast path wins.
            if (TryCallExoticToPrimitive(value!, hint, out var exotic))
                return exotic;
            if (value is not SharpTSArray
                && TryOrdinaryToPrimitive(value!, hint, out var hooked))
                return hooked;
        }

        // Number.prototype is itself a Number object with [[NumberData]] +0.
        if (value is SharpTSNumberPrototype) return 0.0;
        // String.prototype is itself a String object with [[StringData]] "".
        if (value is SharpTSStringPrototype) return "";
        // Boolean.prototype is itself a Boolean object with [[BooleanData]] false.
        if (value is SharpTSBooleanPrototype) return false;

        // Arguments stringify as "[object Arguments]" (Object.prototype.toString's
        // brand form), never through Array.prototype's join, so the machinery
        // runs only when a conversion hook is actually present.
        if (value is SharpTSArguments arguments)
        {
            if (!CarriesConversionHook(arguments))
                return "[object Arguments]";
            return OrdinaryToPrimitiveObject(arguments, hint);
        }

        // Arrays inherit Array.prototype.toString (= join(',')), so a hook-less
        // array keeps the direct join fast path; e.g. `'' + [1,2,3]` -> "1,2,3"
        // and `[1,2,3] == "1,2,3"` -> true. The console/debug ToString
        // ("[1, 2, 3]") is intentionally NOT used here.
        if (value is SharpTSArray array)
        {
            if (!CarriesConversionHook(array))
                return ArrayBuiltIns.ToJsString(this, array);
            return OrdinaryToPrimitiveObject(array, hint);
        }

        // No conversion hook resolved: globalThis, callables and instances
        // threw TypeError here before the hook-first rework (OrdinaryToPrimitive's
        // exhausted-hooks arm); keep that observable behavior.
        if (value is SharpTSGlobalThis or ISharpTSCallable or SharpTSInstance)
            throw new ThrowException(new SharpTSTypeError(
                "Cannot convert object to primitive value"));
        if (value is not SharpTSObject) return value;
        throw new ThrowException(new SharpTSTypeError(
            "Cannot convert object to primitive value"));
    }

    // The VM boundary has already proved the actual object and owner. Use the
    // real JavaScript conversion protocol rather than the compatibility fast
    // paths used by unrelated CLR values in the general interpreter entry.
    internal object? ToPrimitiveForVmValue(object value, string hint)
    {
        var preferred = hint switch
        {
            "default" => PrimitiveHint.Default,
            "number" => PrimitiveHint.Number,
            "string" => PrimitiveHint.String,
            _ => throw new ArgumentException("Expected default, number or string conversion hint.", nameof(hint))
        };
        if (TryCallExoticToPrimitive(value, preferred, out var primitive)) return primitive;
        return OrdinaryToPrimitiveObject(value, preferred);
    }

    /// <summary>
    /// ECMA-262 §7.1.1 OrdinaryToPrimitive(O, hint) when it succeeds: the first
    /// hint-ordered method (<c>valueOf</c> for number/default, <c>toString</c>
    /// for string) whose inherited resolution is callable and returns a
    /// primitive. Reports false instead of throwing when no method yields one;
    /// the throwing form is <see cref="OrdinaryToPrimitiveObject"/>.
    /// </summary>
    private bool TryOrdinaryToPrimitive(object receiver, PrimitiveHint hint, out object? result)
    {
        result = null;
        string first = hint == PrimitiveHint.String ? "toString" : "valueOf";
        string second = hint == PrimitiveHint.String ? "valueOf" : "toString";
        ReadOnlySpan<string> order = [first, second];
        foreach (string name in order)
        {
            if (GetPropertyValue(receiver, name) is not ISharpTSCallable callable
                || callable is SharpTSProxy { IsCallable: false })
                continue;
            var converted = FunctionBuiltIns.CallWithThis(this, callable, receiver, []);
            if (!IsObjectLike(converted))
            {
                result = converted;
                return true;
            }
        }
        return false;
    }

    private object? OrdinaryToPrimitiveObject(object receiver, PrimitiveHint hint)
        => TryOrdinaryToPrimitive(receiver, hint, out var result)
            ? result
            : throw new ThrowException(new SharpTSTypeError(
                "Cannot convert object to primitive value"));

    /// <summary>
    /// True when an array or arguments object carries a conversion hook beyond
    /// its kind's intrinsic stringify (join / "[object Arguments]"): an own
    /// <c>valueOf</c>/<c>toString</c>, an
    /// Array.prototype override of either method, or an Object.prototype-level
    /// override (arrays have no Array.prototype.valueOf to shadow it, so that
    /// override IS the chain's valueOf resolution). Hook-less receivers keep
    /// their fast path byte-for-byte.
    /// </summary>
    private bool CarriesConversionHook(SharpTSArray array)
        => array.HasOwnProperty("valueOf")
            || array.HasOwnProperty("toString")
            || GetArrayPrototype().HasExtra("valueOf")
            || GetArrayPrototype().HasExtra("toString")
            || GetObjectPrototype().HasExtra("valueOf")
            || GetObjectPrototype().HasExtra("toString");

    /// <summary>
    /// String-coerces a class instance by resolving and invoking its
    /// <c>toString</c> through the class chain (e.g. Error.prototype.toString or
    /// a user override). Succeeds only when a callable <c>toString</c> resolves
    /// and returns a primitive — otherwise the caller falls back to the
    /// <c>[object &lt;Class&gt;]</c> brand form. Used by <see cref="Stringify"/> so
    /// templates / <c>+</c> / <c>String()</c> on an instance match Node.
    /// </summary>
    private bool TryStringifyInstanceViaToString(SharpTSInstance instance, out string result)
    {
        result = "";
        var resolved = instance.Get(new Token(TokenType.IDENTIFIER, "toString", null, 0));
        if (resolved is not ISharpTSCallable toString) return false;
        var coerced = FunctionBuiltIns.CallWithThis(this, toString, instance, []);
        if (IsObjectLike(coerced)) return false;
        result = coerced as string ?? Stringify(coerced);
        return true;
    }

    /// <summary>
    /// ECMA-262 §25.5.2.2 SerializeJSONProperty step 4: coerce a boxed
    /// Number/String/Boolean/BigInt wrapper to the primitive JSON serializes. Number→
    /// ToNumber, String→ToString (both via <see cref="ToPrimitive"/>, so a user
    /// override of valueOf/toString is honored — #574); Boolean→its
    /// [[BooleanData]] (no coercion per spec). Returns false for any non-wrapper.
    /// </summary>
    internal bool TryCoerceBoxedPrimitiveForJson(object? value, out object? primitive)
    {
        primitive = null;
        if (value is not SharpTSObject obj
            || obj.GetProperty("__primitiveType") is not string tag)
            return false;
        switch (tag)
        {
            case "Number":
                primitive = CoerceToNumber(RuntimeValue.FromBoxed(ToPrimitive(obj, PrimitiveHint.Number)));
                return true;
            case "String":
                var sp = ToPrimitive(obj, PrimitiveHint.String);
                primitive = sp as string ?? Stringify(sp);
                return true;
            case "Boolean":
                primitive = obj.GetProperty("__primitiveValue");
                return true;
            case "BigInt":
                primitive = obj.GetProperty("__primitiveValue");
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// ECMA-262 ToString abstract operation for an object argument, used by the
    /// <c>String(value)</c> call form: ToPrimitive(value, "string") then the
    /// string form — so an own <c>toString</c> override on a boxed wrapper is
    /// honored and a bare wrapper yields its primitive's natural string
    /// (#574 / boxed-wrapper string coercion). Primitives pass straight to
    /// <see cref="Stringify"/>.
    /// </summary>
    internal string ToStringForStringCall(object? value)
        => Stringify(IsObjectLike(value) ? ToPrimitive(value, PrimitiveHint.String) : value);

    /// <summary>
    /// ECMA-262 ToString for built-in algorithm arguments. Unlike the
    /// compatibility-oriented String() call path, this performs the complete
    /// OrdinaryToPrimitive fallback and throws when both conversion methods
    /// return objects.
    /// </summary>
    internal string ToStringForBuiltInArgument(object? value)
    {
        ThrowIfSymbolStringCoercion(value);
        if (value is SharpTSArguments)
            return "[object Arguments]";
        if (value is SharpTSArray array)
            return ArrayBuiltIns.ToJsString(this, array);
        if (value is ISharpTSCallable or SharpTSGlobalThis or SharpTSRegExp or SharpTSInstance or SharpTSPromise)
        {
            var primitive = TryCallExoticToPrimitive(value, PrimitiveHint.String, out var exotic)
                ? exotic : OrdinaryToPrimitiveObject(value, PrimitiveHint.String);
            ThrowIfSymbolStringCoercion(primitive);
            return Stringify(primitive);
        }
        if (value is not SharpTSObject obj)
            return Stringify(value);

        if (obj.GetProperty("__primitiveType") is "Symbol"
            && obj.GetProperty("__primitiveValue") is SharpTSSymbol boxedSymbol)
        {
            ThrowIfSymbolStringCoercion(boxedSymbol);
        }

        if (TryGetBoxedPrimitiveValue(obj, out _))
        {
            var primitive = ToPrimitive(obj, PrimitiveHint.String);
            ThrowIfSymbolStringCoercion(primitive);
            return Stringify(primitive);
        }

        if (TryCallExoticToPrimitive(obj, PrimitiveHint.String, out var exoticResult))
        {
            ThrowIfSymbolStringCoercion(exoticResult);
            return Stringify(exoticResult);
        }

        if (TryCallConversion(obj, "toString", out var stringResult))
        {
            ThrowIfSymbolStringCoercion(stringResult);
            return Stringify(stringResult);
        }
        if (TryCallConversion(obj, "valueOf", out var valueResult))
        {
            ThrowIfSymbolStringCoercion(valueResult);
            return Stringify(valueResult);
        }

        throw new ThrowException(new SharpTSTypeError(
            "Cannot convert object to primitive value"));
    }

    internal object? ToPrimitiveForBuiltIn(object? value)
        => ToPrimitive(value, PrimitiveHint.Number);

    /// <summary>
    /// ECMA-262 §7.1.1: consults an object's @@toPrimitive method before
    /// OrdinaryToPrimitive. An explicitly undefined method is treated as absent;
    /// a non-callable method or an object result throws TypeError.
    /// </summary>
    private bool TryCallExoticToPrimitive(
        object receiver, PrimitiveHint hint, out object? result)
    {
        result = null;
        object? method = GetSymbolPropertyValue(receiver, SharpTSSymbol.ToPrimitive);
        if (method is null or SharpTSUndefined)
            return false;
        if (method is not ISharpTSCallable callable)
        {
            throw new ThrowException(new SharpTSTypeError(
                "Symbol.toPrimitive is not callable"));
        }

        string hintName = hint switch
        {
            PrimitiveHint.String => "string",
            PrimitiveHint.Number => "number",
            _ => "default",
        };
        result = FunctionBuiltIns.CallWithThis(
            this, callable, receiver, [hintName]);
        if (IsObjectLike(result))
        {
            throw new ThrowException(new SharpTSTypeError(
                "Cannot convert object to primitive value"));
        }
        return true;
    }

    /// <summary>ECMA-262 §7.1.19 ToPropertyKey, preserving Symbol results.</summary>
    internal object ToPropertyKey(object? value)
        => PropertyKeyConverter.ToPropertyKey(
            IsObjectLike(value) ? ToPrimitive(value, PrimitiveHint.String) : value);

    /// <summary>
    /// ECMA-262 §7.1.19 ToPropertyKey for non-Symbol values. Property-key
    /// coercion uses the string hint, so arrays use their comma-joined form,
    /// boxed primitives unwrap, and user-defined toString/valueOf methods run
    /// in the required order.
    /// </summary>
    internal string ToPropertyKeyString(object? value)
    {
        if (!IsObjectLike(value))
            return PropertyKeyConverter.ToPropertyKeyString(value);

        // Boxed String/Number/Boolean objects carry their primitive in an
        // interpreter-only internal slot. Their prototype conversion methods
        // expect the unboxed receiver, so use the wrapper-aware coercion path.
        if (TryGetBoxedPrimitiveValue(value, out _))
            return PropertyKeyConverter.ToPropertyKeyString(
                ToPrimitive(value, PrimitiveHint.String));

        foreach (var methodName in new[] { "toString", "valueOf" })
        {
            var method = GetProperty(value, methodName);
            if (method is not ISharpTSCallable callable)
                continue;

            var primitive = FunctionBuiltIns.CallWithThis(this, callable, value, []);
            if (!IsObjectLike(primitive))
                return PropertyKeyConverter.ToPropertyKeyString(primitive);
        }

        throw new ThrowException(new SharpTSTypeError(
            "Cannot convert object to primitive value"));
    }

    /// <summary>
    /// ECMA-262 §25.5.2.1 step 4.b: coerce a replacer-array element to a
    /// PropertyList key. A String stays as-is; a Number coerces via ToString;
    /// an Object carrying a [[StringData]]/[[NumberData]] slot (a boxed
    /// <c>new String</c>/<c>new Number</c> wrapper) coerces via ToString too —
    /// honoring an own <c>toString</c>/<c>valueOf</c> override (#574, string hint
    /// so <c>toString</c> is tried first). Any other element is ignored (returns
    /// false). The interpreter and compiled JSON.stringify build their allowed-key
    /// set through this rule.
    /// </summary>
    internal bool TryCoerceReplacerArrayKey(object? value, out string key)
    {
        key = "";
        switch (value)
        {
            case string s:
                key = s;
                return true;
            case double d:
                key = Stringify(d);
                return true;
            case SharpTSObject obj when obj.GetProperty("__primitiveType") is "String" or "Number":
                var sp = ToPrimitive(obj, PrimitiveHint.String);
                key = sp as string ?? Stringify(sp);
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Evaluates the delete operator.
    /// </summary>
    /// <param name="delete">The delete expression AST node.</param>
    /// <returns>true if deletion succeeded, false otherwise.</returns>
    /// <remarks>
    /// - delete obj.prop: removes property from object, returns true
    /// - delete obj[key]: removes computed property from object, returns true
    /// - delete variable: throws SyntaxError in strict mode, returns false in sloppy mode
    /// - delete on non-existent property: returns true
    /// </remarks>
    private RuntimeValue EvaluateDelete(Expr.Delete delete)
        => RuntimeValue.FromBoolean(DeleteCore(_syncContext, delete).GetAwaiter().GetResult());

    /// <summary>
    /// Core delete logic shared by the sync and async evaluators. The evaluation context
    /// supplies the operand-evaluation strategy (synchronous or awaiting), so a single body
    /// serves both paths — there is no separate async twin to keep in lockstep.
    /// </summary>
    private async ValueTask<bool> DeleteCore(IEvaluationContext ctx, Expr.Delete delete)
    {
        bool strictMode = _environment.IsStrictMode;
        var operand = delete.Operand;
        while (operand is Expr.Grouping grouping) operand = grouping.Expression;
        switch (operand)
        {
            case Expr.Get get:
                return await DeletePropertyCore(ctx, get, strictMode);
            case Expr.GetIndex getIndex:
                return await DeleteIndexedPropertyCore(ctx, getIndex, strictMode);
            case Expr.Variable v when strictMode:
                throw StrictModeErrors.SyntaxError($"Delete of unqualified identifier '{v.Name.Lexeme}' in strict mode");
            case Expr.Variable v:
                return DeleteIdentifier(v.Name.Lexeme)
                    || SloppyModeWarnings.WarnAndReturn(false, "delete variable", $"delete {v.Name.Lexeme} returns false in sloppy mode");
            default:
                await ctx.EvaluateExprAsync(operand);
                return true;
        }
    }

    private bool DeleteIdentifier(string name)
    {
        var global = _environment.VmGlobalObject ?? GlobalThis;
        for (var scope = _environment; scope is not null; scope = scope.Enclosing)
        {
            if (scope.HasVariableScopeLexical(name)) return false;
            if (scope.IsDefinedLocally(name))
                return scope.DeleteLocalBinding(name, global);
        }

        if (name is BuiltInNames.Undefined or BuiltInNames.NaN or BuiltInNames.Infinity)
            return false;
        // An unresolvable reference also deletes successfully. Avoid creating
        // a deletion marker on the global object for a name it never exposed.
        if (global.HasProperty(name) || IsMutableGlobalObjectBinding(name) || name == "global")
            return global.DeleteProperty(name);
        return true;
    }

    /// <summary>
    /// Deletes a property from an object (delete obj.prop).
    /// In strict mode, throws TypeError for frozen/sealed objects.
    /// </summary>
    private async ValueTask<bool> DeletePropertyCore(IEvaluationContext ctx, Expr.Get get, bool strictMode)
    {
        object? obj = (await ctx.EvaluateExprAsync(get.Object)).ToObject();
        string name = get.Name.Lexeme;

        return DeleteProperty(obj, name, strictMode);
    }

    /// <summary>
    /// ECMA-262 DeletePropertyOrThrow dispatch for already-evaluated operands.
    /// Shared by delete expressions and built-in algorithms that must delete a
    /// receiver property without synthesizing an AST node.
    /// </summary>
    internal bool DeleteProperty(object? obj, string name, bool strictMode = true)
    {
        if (obj is SharpTSProxy proxy)
        {
            bool deleted = proxy.TrapDeleteProperty(name, this);
            if (!deleted && strictMode)
                throw new ThrowException(new SharpTSTypeError(
                    $"Cannot delete property '{name}' through proxy"));
            return deleted;
        }

        return obj switch
        {
            string text when name == "length"
                || (PropertySemantics.TryGetArrayIndex(name, out uint index) && index < text.Length) =>
                    strictMode
                        ? throw StrictModeErrors.TypeError($"Cannot delete non-configurable string property '{name}'")
                        : false,
            ISharpTSOwnPropertyObject ownPropertyObject => ownPropertyObject.OwnProperties.GetOwnPropertyDescriptor(name) is null
                || ownPropertyObject.OwnProperties.DeletePropertyStrict(name, strictMode),
            SharpTSArray array => array.DeletePropertyStrict(name, strictMode),
            SharpTSTypedArray typedArray when PropertySemantics.TryGetArrayIndex(name, out uint typedIndex)
                && typedIndex < typedArray.Length => strictMode
                    ? throw StrictModeErrors.TypeError($"Cannot delete typed-array element '{name}'")
                    : false,
            SharpTSTypedArray typedArray when SharpTSTypedArray.IsOrdinaryNamedPropertyKey(name)
                => typedArray.DeleteNamedProperty(name, strictMode),
            SharpTSObject tsObj => tsObj.DeletePropertyStrict(name, strictMode),
            ISharpTSFunctionObject function => FunctionObjectProperties.GetProperties(function, this)
                .GetOwnPropertyDescriptor(name) is null || FunctionObjectProperties.GetProperties(function, this)
                .DeletePropertyStrict(name, strictMode),
            BoundFunction bound => bound.DeleteProperty(name, strictMode),
            SharpTSInstance tsInst => tsInst.DeleteFieldStrict(name, strictMode),
            SharpTSMath math => DeleteMathProperty(math, name, strictMode),
            SharpTSJSON json => json.DeleteExtra(name),
            SharpTSDate date => date.DeleteExtra(name),
            SharpTSRegExp regex => regex.DeleteProperty(name),
            SharpTSArrayGlobal arrayGlobal => arrayGlobal.DeleteProperty(name),
            SharpTSObjectNamespace objectNamespace => objectNamespace.DeleteProperty(name),
            SharpTSGlobalThis globalThis =>
                CompletePropertyDeletion(globalThis.DeleteProperty(name), name, strictMode, "global object"),
            ISharpTSPrimitiveConstructor constructor => constructor.DeletePropertyStrict(name, strictMode),
            SharpTSFunctionPrototype functionPrototype => functionPrototype.DeleteProperty(name),
            SharpTSArrayPrototype arrayPrototype => arrayPrototype.DeleteProperty(name),
            SharpTSStringPrototype stringPrototype => stringPrototype.DeleteProperty(name),
            SharpTSNumberPrototype numberPrototype => numberPrototype.DeleteProperty(name),
            SharpTSBooleanPrototype booleanPrototype => booleanPrototype.DeleteProperty(name),
            SharpTSBigIntPrototype bigIntPrototype => bigIntPrototype.DeleteProperty(name),
            SharpTSSymbolPrototype symbolPrototype => symbolPrototype.DeleteProperty(name),
            SharpTSObjectPrototype objectPrototype => objectPrototype.DeleteProperty(name),
            SharpTSClassPrototype classPrototype => DeleteClassPrototypeProperty(classPrototype, name, strictMode),
            SharpTSPromisePrototype promisePrototype => promisePrototype.DeleteProperty(name),
            SharpTSClass when name == "prototype" =>
                DeleteNonConfigurableClassPrototype(name, strictMode),
            SharpTSClass klass => klass.DeleteStaticProperty(name),
            SharpTSBuiltInConstructor
                { Name: BuiltInNames.Promise or BuiltInNames.RegExp }
                when name == "prototype" =>
                    DeleteNonConfigurableClassPrototype(name, strictMode),
            SharpTSBuiltInConstructor constructor =>
                CompletePropertyDeletion(
                    DeleteBuiltInConstructorProperty(constructor, name), name, strictMode),
            IBuiltInFunctionMetadata builtInFn => builtInFn.DeleteMetadataProperty(name),
            SharpTSFunction function => function.GetOwnPropertyDescriptor(name) is null
                || CompletePropertyDeletion(function.DeleteProperty(name), name, strictMode),
            SharpTSArrowFunction arrow => arrow.GetOwnPropertyDescriptor(name) is null
                || CompletePropertyDeletion(arrow.DeleteProperty(name), name, strictMode),
            Dictionary<string, object?> dict => dict.Remove(name),
            _ => true // Deleting non-existent property on primitive returns true
        };
    }

    /// <summary>
    /// Deletes a computed property from an object (delete obj[key]).
    /// In strict mode, throws TypeError for frozen/sealed objects.
    /// </summary>
    private async ValueTask<bool> DeleteIndexedPropertyCore(IEvaluationContext ctx, Expr.GetIndex getIndex, bool strictMode)
    {
        object? obj = (await ctx.EvaluateExprAsync(getIndex.Object)).ToObject();
        object? key = (await ctx.EvaluateExprAsync(getIndex.Index)).ToObject();

        // RequireObjectCoercible precedes ToPropertyKey, while evaluation of
        // the key expression still belongs to creating the property reference.
        if (obj is null or SharpTSUndefined)
            throw new ThrowException(new SharpTSTypeError(
                "Cannot delete property of null or undefined"));
        key = ToPropertyKey(key);

        if (obj is ISharpTSOwnPropertyObject carrier)
        {
            var propertyKey = key;
            return propertyKey is SharpTSSymbol ownSymbol
                ? !carrier.OwnProperties.HasSymbolProperty(ownSymbol)
                    || carrier.OwnProperties.DeleteBySymbolStrict(ownSymbol, strictMode)
                : DeleteProperty(obj, (string)propertyKey, strictMode);
        }

        // Handle proxy
        if (obj is SharpTSProxy proxy)
        {
            object proxyKey = key is SharpTSSymbol ? key : Stringify(key);
            bool deleted = proxyKey is SharpTSSymbol proxySymbol
                ? proxy.TrapDeleteProperty(proxySymbol, this)
                : proxy.TrapDeleteProperty((string)proxyKey, this);
            if (!deleted && strictMode)
                throw new ThrowException(new SharpTSTypeError(
                    $"Cannot delete property '{proxyKey}' through proxy"));
            return deleted;
        }

        // Handle symbol keys
        if (key is SharpTSSymbol symbol)
            return DeleteSymbolProperty(obj, symbol, strictMode);

        string keyStr = Stringify(key);
        return DeleteProperty(obj, keyStr, strictMode);
    }

    internal bool DeleteSymbolProperty(object? target, SharpTSSymbol symbol, bool strictMode)
    {
        if (TryGetPromiseConstructorSymbolProperties(target, out var intrinsicProperties))
            return intrinsicProperties.DeleteBySymbolStrict(symbol, strictMode);
        if (target is SharpTSProxy proxy)
        {
            bool deleted = proxy.TrapDeleteProperty(symbol, this);
            if (!deleted && strictMode)
                throw new ThrowException(new SharpTSTypeError($"Cannot delete property '{symbol}' through proxy"));
            return deleted;
        }
        if (target is ISharpTSOwnPropertyObject carrier)
            return !carrier.OwnProperties.HasSymbolProperty(symbol)
                || carrier.OwnProperties.DeleteBySymbolStrict(symbol, strictMode);
        if (FunctionObjectProperties.TryGetStorage(target, this, out var properties))
            return !properties.HasSymbolProperty(symbol)
                || properties.DeleteBySymbolStrict(symbol, strictMode);
        return target switch
        {
            SharpTSObject obj => obj.DeleteBySymbolStrict(symbol, strictMode),
            SharpTSObjectNamespace objectNamespace => objectNamespace.DeleteBySymbolStrict(symbol, strictMode),
            SharpTSInstance instance => instance.DeleteBySymbolStrict(symbol, strictMode),
            SharpTSClass klass => klass.DeleteStaticSymbolProperty(symbol, strictMode),
            SharpTSClassPrototype prototype => prototype.DeleteBySymbolStrict(symbol, strictMode),
            SharpTSArray array => array.DeleteBySymbolStrict(symbol, strictMode),
            SharpTSArrayPrototype prototype => prototype.DeleteBySymbolStrict(symbol, strictMode),
            SharpTSTypedArray typedArray => typedArray.DeleteBySymbolStrict(symbol, strictMode),
            SharpTSDate date => date.DeleteBySymbolStrict(symbol, strictMode),
            SharpTSMath math => math.DeleteBySymbolStrict(symbol, strictMode),
            ISharpTSPrimitiveConstructor constructor => constructor.DeleteBySymbolStrict(symbol, strictMode),
            SharpTSStringPrototype prototype => prototype.DeleteBySymbolStrict(symbol, strictMode),
            SharpTSNumberPrototype prototype => prototype.DeleteBySymbolStrict(symbol, strictMode),
            SharpTSBooleanPrototype prototype => prototype.DeleteBySymbolStrict(symbol, strictMode),
            SharpTSObjectPrototype prototype => prototype.DeleteBySymbolStrict(symbol, strictMode),
            SharpTSJSON json => json.DeleteBySymbolStrict(symbol, strictMode),
            SharpTSBigIntPrototype prototype => prototype.DeleteBySymbolStrict(symbol, strictMode),
            SharpTSFunctionPrototype prototype => prototype.DeleteBySymbolStrict(symbol, strictMode),
            _ => true
        };
    }

    private static bool DeleteMathProperty(SharpTSMath math, string name, bool strictMode)
    {
        bool deleted = math.DeleteExtra(name);
        if (!deleted && strictMode)
            throw StrictModeErrors.TypeError($"Cannot delete non-configurable property '{name}' of Math");
        return deleted;
    }

    private static bool CompletePropertyDeletion(bool deleted, string name, bool strictMode, string owner = "function")
    {
        if (!deleted && strictMode)
            throw new ThrowException(new SharpTSTypeError(
                $"Cannot delete non-configurable property '{name}' of {owner}"));
        return deleted;
    }

    private static bool DeleteClassPrototypeProperty(
        SharpTSClassPrototype prototype, string name, bool strictMode)
    {
        bool deleted = prototype.DeleteProperty(name);
        if (!deleted && strictMode)
            throw StrictModeErrors.TypeError($"Cannot delete property '{name}' of class prototype");
        return deleted;
    }

    private static bool DeleteNonConfigurableClassPrototype(
        string propertyName, bool strictMode)
    {
        if (strictMode)
            throw StrictModeErrors.TypeError(
                $"Cannot delete property '{propertyName}' of class constructor");
        return false;
    }

    /// <summary>
    /// Returns the typeof string for a runtime value.
    /// </summary>
    /// <param name="value">The value to get the type of.</param>
    /// <returns>The JavaScript/TypeScript type string ("undefined", "boolean", "number", "string", "function", or "object").</returns>
    /// <remarks>
    /// Maps runtime types to JavaScript typeof results. Null returns "undefined",
    /// functions and classes return "function", everything else returns "object".
    /// </remarks>
    /// <seealso href="https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Operators/typeof">MDN typeof</seealso>
    private string GetTypeofString(object? value) => value switch
    {
        null => "object",  // JavaScript quirk: typeof null === "object"
        SharpTSUndefined => "undefined",
        bool => "boolean",
        double => "number",
        string => "string",
        SharpTSSymbol => "symbol",
        SharpTSBigInt or System.Numerics.BigInteger => "bigint",
        SharpTSProxy proxy => proxy.IsCallable ? "function" : "object",
        SharpTSFunction or SharpTSArrowFunction or SharpTSClass or BuiltInMethod or ISharpTSCallable => "function",
        // Node/JS quirk: `typeof Buffer === 'function'` even though our Buffer
        // is a singleton namespace object. Match this explicitly so bare
        // references behave like the other global constructors.
        Runtime.Types.SharpTSBufferConstructor => "function",
        _ => "object"
    };

    /// <summary>
    /// Determines if a value is truthy in JavaScript/TypeScript semantics.
    /// </summary>
    /// <param name="obj">The value to check.</param>
    /// <returns><c>true</c> if the value is truthy; otherwise <c>false</c>.</returns>
    /// <remarks>
    /// Falsy values include null, undefined, false, 0, NaN, and "".
    /// All other values are truthy.
    /// </remarks>
    /// <seealso href="https://developer.mozilla.org/en-US/docs/Glossary/Truthy">MDN Truthy</seealso>
    private static bool IsTruthy(object? obj) => RuntimeTypes.IsTruthy(obj);
    private static bool IsTruthy(RuntimeValue rv) => rv.IsTruthy();

    /// <summary>
    /// Determines if two values are equal using loose equality (<c>==</c>).
    /// </summary>
    /// <param name="a">The first value.</param>
    /// <param name="b">The second value.</param>
    /// <returns><c>true</c> if the values are loosely equal; otherwise <c>false</c>.</returns>
    /// <remarks>
    /// Preserves nullish and object identity rules, then applies primitive coercion.
    /// </remarks>
    /// <seealso href="https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Operators/Equality">MDN Equality</seealso>
    private bool IsEqual(object? a, object? b)
    {
        // null == null, undefined == undefined, null == undefined (loose equality)
        bool aIsNullish = a == null || a is SharpTSUndefined;
        bool bIsNullish = b == null || b is SharpTSUndefined;
        if (aIsNullish && bIsNullish) return true;
        if (aIsNullish || bIsNullish) return false;
        // ECMA-262 §7.2.15 steps 10-11: Object vs primitive coerces the object
        // through ToPrimitive, so `new Number(0) == 0` is true (#708). Only when
        // the other operand is a primitive — object == object stays reference-based.
        if (a is SharpTSObject or SharpTSNumberPrototype or SharpTSStringPrototype
                or SharpTSBooleanPrototype
            && IsPrimitiveOperand(b))
            a = ToPrimitive(a, PrimitiveHint.Default);
        else if (b is SharpTSObject or SharpTSNumberPrototype or SharpTSStringPrototype
                or SharpTSBooleanPrototype
            && IsPrimitiveOperand(a))
            b = ToPrimitive(b, PrimitiveHint.Default);
        // Boolean conversion precedes Number/String comparison. Strings on both
        // sides keep lexical equality, and Symbol/BigInt never enter ToNumber.
        if (a is bool leftBoolean) a = leftBoolean ? 1d : 0d;
        if (b is bool rightBoolean) b = rightBoolean ? 1d : 0d;
        if (a is double && b is string || a is string && b is double)
            return ToNumber(a) == ToNumber(b);
        // Double.Equals considers NaN equal to itself; JS uses IEEE equality.
        if (a is double leftNumber && b is double rightNumber)
            return leftNumber == rightNumber;
        // A ToPrimitive hook can produce null even though neither original
        // operand was nullish.
        return object.Equals(a, b);
    }

    /// <summary>
    /// True for JS primitive operands that trigger object→primitive coercion on
    /// the other side of loose <c>==</c> (number, string, boolean, bigint).
    /// </summary>
    private static bool IsPrimitiveOperand(object? value) =>
        value is double or string or bool or SharpTSBigInt;

    /// <summary>
    /// Determines if two values are equal using strict equality (<c>===</c>).
    /// </summary>
    /// <param name="a">The first value.</param>
    /// <param name="b">The second value.</param>
    /// <returns><c>true</c> if the values are strictly equal (same type and value); otherwise <c>false</c>.</returns>
    /// <remarks>
    /// Checks type equality first, then value equality. No type coercion is performed.
    /// </remarks>
    /// <seealso href="https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Operators/Strict_equality">MDN Strict Equality</seealso>
    private bool IsStrictEqual(object? a, object? b)
    {
        // In TypeScript/JS, === checks both value and type
        // null === null and undefined === undefined, but NOT null === undefined
        if (a == null && b == null) return true;
        if (a is SharpTSUndefined && b is SharpTSUndefined) return true;
        if (a == null || b == null || a is SharpTSUndefined || b is SharpTSUndefined) return false;
        if (a.GetType() != b.GetType()) return false;
        // ECMA-262 7.2.16 IsStrictlyEqual: NaN is never equal to anything,
        // including itself. Object.Equals defers to Double.Equals which
        // treats NaN as equal to itself; check explicitly.
        if (a is double da && b is double db && (double.IsNaN(da) || double.IsNaN(db)))
            return false;
        return a.Equals(b);
    }

    /// <summary>
    /// Evaluates the <c>in</c> operator to check property existence.
    /// </summary>
    /// <param name="left">The property name to check for.</param>
    /// <param name="right">The object to check in.</param>
    /// <returns><c>true</c> if the property exists; otherwise <c>false</c>.</returns>
    /// <remarks>
    /// Works with objects, instances, and arrays (checking index existence).
    /// </remarks>
    /// <seealso href="https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Operators/in">MDN in Operator</seealso>
    private object EvaluateIn(object? left, object? right)
    {
        // 'in' operator checks if a property exists in an object
        // Handle proxy has trap
        if (right is SharpTSProxy proxy)
        {
            return left is SharpTSSymbol proxySymbol
                ? proxy.TrapHas(proxySymbol, this)
                : proxy.TrapHas(left?.ToString() ?? "", this);
        }

        // Handle symbol keys specially
        if (left is SharpTSSymbol symbol)
        {
            if (RuntimeValue.FromBoxed(right).IsObject)
                return HasSymbolProperty(right, symbol);
            throw new ThrowException(new SharpTSTypeError(
                "'in' operator requires an object on the right side."));
        }

        string key = left?.ToString() ?? "";

        if (RuntimeValue.FromBoxed(right).IsObject)
            return HasProperty(right, key);

        throw new ThrowException(new SharpTSTypeError(
            "'in' operator requires an object on the right side."));
    }

    /// <summary>
    /// Converts a runtime value to its string representation.
    /// </summary>
    /// <param name="obj">The value to stringify.</param>
    /// <returns>The string representation of the value.</returns>
    internal string Stringify(object? obj)
    {
        if (obj == null) return "null";
        if (obj is SharpTSUndefined) return "undefined";
        if (obj is bool b) return b ? "true" : "false";
        if (obj is double d)
        {
            return Compilation.RuntimeTypes.FormatNumber(d);
        }

        if (obj is SharpTSArray array)
        {
            var sb = new System.Text.StringBuilder("[");
            for (int i = 0; i < array.Length; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(Stringify(array[i]));
            }
            sb.Append(']');
            return sb.ToString();
        }

        if (obj is SharpTSObject sharpObj)
        {
            // ECMA-262 §7.1.17 ToString of an object goes through ToPrimitive,
            // which (for hint "string") tries the object's own toString
            // method first. The previous shortcut returned "[object Object]"
            // unconditionally, which silently swallowed throwing user
            // toStrings — test262 patterns like
            // `{toString: () => { throw }}` rely on the abrupt completion
            // propagating up. Only invoke the user-installed toString;
            // skip the prototype to preserve the cheap default for plain
            // records (which would otherwise spin up a call frame for
            // every Stringify).
            if (sharpObj.HasProperty("toString")
                && sharpObj.GetProperty("toString") is ISharpTSCallable userToString)
            {
                var coerced = FunctionBuiltIns.CallWithThis(this, userToString, sharpObj, []);
                if (coerced is string strRes) return strRes;
                return Stringify(coerced);
            }
            return "[object Object]";
        }

        if (obj is SharpTSInstance instance)
        {
            // ECMA-262 §7.1.17 ToString of an object goes through ToPrimitive,
            // which (for hint "string") invokes the object's toString. A class
            // instance resolves toString through its class chain — e.g.
            // Error.prototype.toString -> "TypeError: msg", or a user-defined
            // override. Invoke it so string coercion (templates, `+`, String())
            // matches Node/compiled mode instead of yielding "<Class> instance"
            // (#921/#922). Fall back to "[object Object]" only when no callable
            // toString resolves (e.g. a plain class) — Node's Object.prototype.toString
            // brand for an ordinary object, matching compiled mode (#931).
            if (TryStringifyInstanceViaToString(instance, out var instanceStr))
                return instanceStr;
            return "[object Object]";
        }

        // ECMA-262 7.1.17 ToString(bigint) = bare numeric form ("42"). The "42n"
        // debug form belongs to console.log / util.inspect (ConsoleBuiltIns), not
        // language-level string coercion (`+` concat, template literals).
        if (obj is SharpTSBigInt bigint)
        {
            return bigint.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return obj.ToString()!;
    }
}
