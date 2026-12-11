using System.Reflection.Emit;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using SharpTS.Declaration;
using SharpTS.Diagnostics.Exceptions;
using SharpTS.Parsing;
using SharpTS.Runtime.DotNet;
using SharpTS.TypeSystem;
using static SharpTS.TypeSystem.OperatorDescriptor;
using BindingFlags = System.Reflection.BindingFlags;
using FieldInfo = System.Reflection.FieldInfo;
using MemberInfo = System.Reflection.MemberInfo;
using MethodInfo = System.Reflection.MethodInfo;
using PropertyInfo = System.Reflection.PropertyInfo;

namespace SharpTS.Compilation;

/// <summary>
/// Operator emission methods for the IL emitter.
/// </summary>
public partial class ILEmitter
{
    protected override void EmitBinary(Expr.Binary b)
    {
        // A source number annotation does not prove the guest field currently
        // contains a Number. In the boxed body, '+' must retain default-hint
        // conversion and string concatenation rather than coercing on field read.
        if (b.Operator.Type == TokenType.PLUS && !_ctx.NativePrimitiveFieldReads &&
            PrimitiveFieldValueAnalysis.Reads(b, _ctx.TypeMap).Count > 0 && !NativeFieldFactsCover(b))
        {
            base.EmitBinary(b);
            return;
        }
        // Try constant folding first
        if (TryEmitConstantFolded(b))
            return;

        if (TryEmitExternalBinaryOperator(b))
            return;

        if ((HasRawNumericValue(b.Left) || HasRawNumericValue(b.Right)) &&
            !(_ctx.NumericLoopBounds is { } bounds && bounds.IsNumeric(b.Left) && bounds.IsNumeric(b.Right)))
        {
            // The guarded body can prove a Number operand even when its ordinary
            // ABI admits raw values. A string literal supplies the other operand.
            if (_ctx.NumericLoopBounds?.IsNumberAndStringLiteralConcat(b) == true && TryEmitPrimitiveNumberStringConcat(b))
                return;

            // Checked `number` does not exclude a retained BigInt. The existing
            // boxed operator path preserves numeric-kind dispatch and errors.
            base.EmitBinary(b);
            return;
        }

        if (TryEmitDirectTypedArrayStencil(b))
            return;

        // instanceof/in are valid with any operand type — bypass bigint-arithmetic path
        // so a bigint LHS gets boxed and flows through the normal InstanceOf/HasIn runtime call.
        if (IsBigIntOperation(b) && b.Operator.Type is not (TokenType.IN or TokenType.INSTANCEOF))
        {
            if (IsBothBigInt(b))
            {
                EmitBigIntBinary(b);
                return;
            }
            // Mixed bigint/non-bigint: only equality (==/===/!=/!==) and string-concat
            // `+` are well-typed here (the type checker rejects all other mixed bigint
            // operators). Equality is handled below; mixed `+` falls through to the
            // general string-concat path.
            if (TryEmitMixedBigIntEquality(b))
                return;
        }

        var desc = SemanticOperatorResolver.Resolve(b.Operator.Type);

        switch (desc)
        {
            case Plus:
                // Try string concatenation chain optimization first
                if (TryEmitStringConcatChain(b))
                    return;

                // If both operands are known numeric, emit direct IL add (no Runtime.Add overhead)
                if (IsNumericPlusOperation(b))
                {
                    EmitExpressionAsDouble(b.Left);
                    EmitExpressionAsDouble(b.Right);
                    IL.Emit(OpCodes.Add);
                    SetStackType(StackType.Double);
                    break;
                }

                // A proven integer loop counter already has native Int64
                // storage. Format it directly into the final string, avoiding
                // boxing and $Runtime.Add. Other statically narrowed numbers
                // can still be object-backed (for example a number|string
                // parameter after typeof narrowing), so they stay on the
                // sound dynamic path.
                if (TryEmitIntegerCounterStringConcat(b))
                    break;

                if (TryEmitPrimitiveNumberStringConcat(b))
                    break;

                // If both operands are statically string, emit a direct
                // String.Concat(string, string) — skipping the dynamic
                // $Runtime.Add type-dispatch + ToNumber/ToString probing every
                // call. This is the 2-operand string concat the 3+-part chain
                // optimizer (TryEmitStringConcatChain, MinPartsForOptimization=3)
                // does not cover, e.g. `s = s + "ab"`. Both-string only: a
                // non-string operand would need StringifyCoerce, whose
                // string-hint ToPrimitive can diverge from `+`'s default-hint
                // ToPrimitive for objects with differing valueOf/toString —
                // those stay on the sound $Runtime.Add path.
                if (IsStringPlusOperation(b))
                {
                    EmitExpression(b.Left);
                    EnsureString();
                    EmitExpression(b.Right);
                    EnsureString();
                    IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(_ctx.Types.String, "Concat", _ctx.Types.String, _ctx.Types.String));
                    SetStackType(StackType.String);
                    break;
                }

                // Fallback: Use runtime Add() which handles string concat and mixed types
                EmitExpression(b.Left);
                EmitBoxIfNeeded(b.Left);
                EmitExpression(b.Right);
                EmitBoxIfNeeded(b.Right);
                EmitCallUnknown(_ctx.Runtime!.Operators.Add);
                break;

            case Arithmetic arith:
                // Integer-counter products/additions used to initialize and advance
                // nested loops can remain native Int64 until an ordinary numeric
                // consumer needs the JavaScript Number value.
                if (!_preserveCounterNumberSign && (arith.Opcode == OpCodes.Add
                        || arith.Opcode == OpCodes.Sub
                        || arith.Opcode == OpCodes.Mul)
                    && IsIntegerCounterValueI8(b))
                {
                    _ = TryEmitIntegerCounterValueI8(b);
                    IL.Emit(OpCodes.Conv_R8);
                    SetStackType(StackType.Double);
                    break;
                }

                // #928: `counter % intLiteral` → native int64 rem instead of FP fmod (the dominant
                // per-iteration write-kernel cost). Sound within the int-counter gate (truncated
                // remainder matches JS for |i| ≤ 2^53). Falls through to the double path otherwise.
                if (!_preserveCounterNumberSign && arith.Opcode == OpCodes.Rem && TryEmitIntegerCounterModulo(b))
                {
                    SetStackType(StackType.Double);
                    break;
                }
                // The spec evaluates/GetValue's both operands before either
                // ToNumeric conversion.  Keep the direct path only when both
                // sides are statically Numbers (the conversion is then
                // unobservable); dynamic operands must be spilled first.
                if (IsNumericComparison(b))
                {
                    if (arith.Opcode == OpCodes.Rem && TryEmitConstantDivisorRemainder(b))
                        break;
                    EmitExpressionAsDouble(b.Left);
                    EmitExpressionAsDouble(b.Right);
                }
                else
                {
                    EmitDynamicNumericBinary(b);
                    return;
                }
                IL.Emit(arith.Opcode);
                SetStackType(StackType.Double);
                break;

            case Power:
                EmitPowerBinary(b);
                break;

            case Comparison cmp:
                // JS AbstractRelationalComparison: when both operands are
                // statically known strings, use lexicographic comparison via
                // string.CompareOrdinal (fast path). When both are statically
                // numeric, direct double IL (fast path). Otherwise route
                // through $Runtime.JsLessThan which handles the both-strings
                // case at runtime (was a FormatException with Convert.ToDouble
                // for sort callbacks like (x, y) => String(x) < String(y)).
                if (IsStringComparison(b))
                {
                    EmitExpression(b.Left);
                    EnsureString();
                    EmitExpression(b.Right);
                    EnsureString();
                    IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(_ctx.Types.String, "CompareOrdinal", _ctx.Types.String, _ctx.Types.String));
                    IL.Emit(OpCodes.Ldc_I4_0);
                    IL.Emit(cmp.Opcode);
                    if (cmp.Negated)
                    {
                        IL.Emit(OpCodes.Ldc_I4_0);
                        IL.Emit(OpCodes.Ceq);
                    }
                }
                else if (IsNumericComparison(b))
                {
                    EmitExpressionAsDouble(b.Left);
                    EmitExpressionAsDouble(b.Right);
                    // <=/>= are specified as negated relational results, but
                    // an unordered (NaN) comparison is `undefined` and the
                    // language result must be false.  The unsigned IL compare
                    // treats unordered as true before the final negation.
                    IL.Emit(cmp.Negated
                        ? cmp.Opcode == OpCodes.Clt ? OpCodes.Clt_Un : OpCodes.Cgt_Un
                        : cmp.Opcode);
                    if (cmp.Negated)
                    {
                        IL.Emit(OpCodes.Ldc_I4_0);
                        IL.Emit(OpCodes.Ceq);
                    }
                }
                else
                {
                    // Generic path: route through JsLessThan with operand
                    // ordering chosen per the operator. Decoder:
                    //   <  : Clt, !negated → JsLessThan(a, b)
                    //   >  : Cgt, !negated → JsLessThan(b, a)
                    //   <= : Cgt,  negated → !JsLessThan(b, a)
                    //   >= : Clt,  negated → !JsLessThan(a, b)
                    bool useNegatedBigIntComparison =
                        cmp.Negated && IsBigIntOperation(b);
                    bool swapArgs = cmp.Opcode == OpCodes.Cgt;
                    // The original JsLessThan lowering swaps <=/>= operands
                    // before negating. JsLessOrEqual already represents the
                    // negation, so its ordinary Number/Object path needs the
                    // opposite ordering: a <= b, and b <= a for a >= b.
                    if (cmp.Negated && !useNegatedBigIntComparison)
                        swapArgs = !swapArgs;
                    var left = SpillBoxed(b.Left);
                    var right = SpillBoxed(b.Right);

                    // IsLessThan's LeftFirst flag preserves source-order
                    // ToPrimitive even when the mathematical operands are
                    // swapped for >/>=.  Materialize both primitives in source
                    // order before calling the two-argument runtime helpers.
                    IL.Emit(OpCodes.Ldloc, left);
                    IL.Emit(OpCodes.Call, _ctx.Runtime!.BoxedPrimitives.UnwrapIfBoxed);
                    IL.Emit(OpCodes.Stloc, left);
                    IL.Emit(OpCodes.Ldloc, right);
                    IL.Emit(OpCodes.Call, _ctx.Runtime.BoxedPrimitives.UnwrapIfBoxed);
                    IL.Emit(OpCodes.Stloc, right);
                    if (swapArgs)
                    {
                        IL.Emit(OpCodes.Ldloc, right);
                        IL.Emit(OpCodes.Ldloc, left);
                    }
                    else
                    {
                        IL.Emit(OpCodes.Ldloc, left);
                        IL.Emit(OpCodes.Ldloc, right);
                    }

                    if (useNegatedBigIntComparison)
                    {
                        // The general <= helper converts through ToNumber and
                        // therefore cannot consume BigInt.  JsLessThan has the
                        // mixed Number/BigInt algorithm; only its `undefined`
                        // (NaN) result needs to be preserved before negation.
                        var first = swapArgs ? right : left;
                        var second = swapArgs ? left : right;
                        var resultFalse = IL.DefineLabel();
                        var resultEnd = IL.DefineLabel();
                        EmitBranchIfBoxedNaN(first, resultFalse);
                        EmitBranchIfBoxedNaN(second, resultFalse);
                        IL.Emit(OpCodes.Call, _ctx.Runtime.Operators.LessThan);
                        IL.Emit(OpCodes.Ldc_I4_0);
                        IL.Emit(OpCodes.Ceq);
                        IL.Emit(OpCodes.Br, resultEnd);
                        IL.MarkLabel(resultFalse);
                        // Discard the two call arguments still on the stack.
                        IL.Emit(OpCodes.Pop);
                        IL.Emit(OpCodes.Pop);
                        IL.Emit(OpCodes.Ldc_I4_0);
                        IL.MarkLabel(resultEnd);
                    }
                    else
                    {
                        IL.Emit(OpCodes.Call, cmp.Negated
                            ? _ctx.Runtime.Operators.LessThanOrEqual
                            : _ctx.Runtime.Operators.LessThan);
                    }
                }
                SetStackType(StackType.Boolean);
                break;

            case Equality eq:
                EmitEqualityBinary(b, eq.IsStrict, eq.IsNegated);
                break;

            case Bitwise or BitwiseShift or UnsignedRightShift:
                EmitBitwiseBinary(b);
                break;

            case In:
                // 'in' operator checks if a property exists in an object
                EmitExpression(b.Left);
                EmitBoxIfNeeded(b.Left);
                EmitExpression(b.Right);
                EmitBoxIfNeeded(b.Right);
                EmitCallAndBoxBool(_ctx.Runtime!.Operators.HasIn);
                break;

            case InstanceOf:
                EmitExpression(b.Left);
                EmitBoxIfNeeded(b.Left);
                EmitExpression(b.Right);
                EmitBoxIfNeeded(b.Right);
                EmitCallAndBoxBool(_ctx.Runtime!.Operators.InstanceOf);
                break;
        }
    }

    private bool TryEmitExternalBinaryOperator(Expr.Binary binary)
    {
        Type? leftType = TryResolveExternalReceiverType(binary.Left, out var resolvedLeft)
            ? resolvedLeft
            : null;
        Type? rightType = TryResolveExternalReceiverType(binary.Right, out var resolvedRight)
            ? resolvedRight
            : null;
        if (leftType == null && rightType == null)
            return false;

        var methods = DotNetOperatorResolver.GetBinaryCandidates(
            binary.Operator.Type, leftType, rightType);
        if (methods.Length == 0)
            return false;

        var arguments = new List<Expr> { binary.Left, binary.Right };
        var resolver = new ExternalMethodResolver(_ctx.TypeMap, _ctx.Types);
        var candidate = resolver.ResolveMethod(methods, arguments);
        var method = (System.Reflection.MethodInfo)candidate.Method;
        var byRefOutputs = EmitExternalCallArguments(arguments, method, candidate);
        IL.Emit(OpCodes.Call, _ctx.TypeMapper.ForEmission(method));
        EmitExternalCallResult(method, byRefOutputs);

        SetStackUnknown();
        return true;
    }

    /// <summary>
    /// Emits power operator (**) using Math.Pow.
    /// </summary>
    private void EmitPowerBinary(Expr.Binary b)
    {
        if (IsNumericComparison(b))
        {
            EmitExpressionAsDouble(b.Left);
            EmitExpressionAsDouble(b.Right);
        }
        else
        {
            EmitDynamicNumericBinary(b);
            return;
        }
        IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(_ctx.Types.Math, "Pow", _ctx.Types.Double, _ctx.Types.Double));
        SetStackType(StackType.Double);
    }

    /// <summary>
    /// Emits equality operators (==, ===, !=, !==).
    /// </summary>
    private void EmitEqualityBinary(Expr.Binary b, bool isStrict, bool isNegated)
    {
        // Fast path: comparison against the `null` or `undefined` literal. In compiled
        // output JS null is CLR null and JS undefined is the $Undefined singleton, so
        // the test is a direct reference check (ceq) rather than boxing the operand and
        // dispatching Object.Equals/runtime.Equals — null guards are everywhere.
        if (TryEmitNullishEqualityFastPath(b, isStrict, isNegated))
        {
            return;
        }

        // The generic path registers persistent spills before a later await/yield.
        // Choose it before evaluating either operand; ordinary typed locals below
        // must not be consumed after a suspension.
        if (ExprContainsSuspension(b))
        {
            base.EmitBinary(b);
            return;
        }

        // An actual Number literal cannot equal a missing element (undefined).
        // The numeric guard's NaN arm preserves that result without boxing each
        // valid element. Other value comparisons keep the undefined sentinel.
        bool guardedNumberComparison = false;
        if (b.Left is Expr.GetIndex leftRead && b.Right is Expr.Literal { Value: double rightLiteral }
            && TryEmitGuardedTypedArrayRead(leftRead, numericConsumer: true))
        {
            EmitDoubleConstant(rightLiteral);
            guardedNumberComparison = true;
        }
        else if (b.Left is Expr.Literal { Value: double leftLiteral } && b.Right is Expr.GetIndex rightRead)
        {
            // The literal has no observable evaluation; emit it after the read
            // so a refused fast path leaves the evaluation stack untouched.
            if (TryEmitGuardedTypedArrayRead(rightRead, numericConsumer: true))
            {
                EmitDoubleConstant(leftLiteral);
                guardedNumberComparison = true;
            }
        }
        if (guardedNumberComparison)
        {
            IL.Emit(OpCodes.Ceq);
            if (isNegated)
            {
                IL.Emit(OpCodes.Ldc_I4_0);
                IL.Emit(OpCodes.Ceq);
            }
            SetStackType(StackType.Boolean);
            return;
        }

        // A number annotation can still have an object-backed value, such as a
        // default parameter supplied with null through an any alias. Capture the
        // actual emitted representation without converting either operand. Both
        // GetValues must run once, left to right, before loose-equality coercion.
        LocalBuilder Capture(Expr operand)
        {
            EmitExpression(operand);
            bool nativeNumber = StackType == StackType.Double;
            if (!nativeNumber) EnsureBoxed();
            var local = IL.DeclareLocal(nativeNumber ? _ctx.Types.Double : _ctx.Types.Object);
            IL.Emit(OpCodes.Stloc, local);
            return local;
        }
        var left = Capture(b.Left);
        var right = Capture(b.Right);
        bool leftNumber = left.LocalType == _ctx.Types.Double;
        bool rightNumber = right.LocalType == _ctx.Types.Double;
        bool nativeComparison = (leftNumber && rightNumber) || (isStrict && (leftNumber != rightNumber));

        if (leftNumber && rightNumber)
        {
            // Actual native Numbers need no coercion. ceq retains IEEE NaN and
            // signed-zero semantics without operand or result boxing.
            IL.Emit(OpCodes.Ldloc, left);
            IL.Emit(OpCodes.Ldloc, right);
            IL.Emit(OpCodes.Ceq);
        }
        else if (isStrict && leftNumber != rightNumber)
        {
            // `caught === i` needs only the existing boxed catch value: test its
            // type and payload rather than allocating a second Number box.
            EmitMixedNumericStrictEquality(leftNumber ? left : right, leftNumber ? right : left);
        }
        else
        {
            IL.Emit(OpCodes.Ldloc, left);
            if (leftNumber) IL.Emit(OpCodes.Box, _ctx.Types.Double);
            IL.Emit(OpCodes.Ldloc, right);
            if (rightNumber) IL.Emit(OpCodes.Box, _ctx.Types.Double);
            if (isStrict)
                EmitObjectEqualsBoxed_NoBox();
            else
                IL.Emit(OpCodes.Call, _ctx.Runtime!.Operators.LooseEquals);
        }

        if (isNegated)
        {
            // Negate the result
            IL.Emit(OpCodes.Ldc_I4_0);
            IL.Emit(OpCodes.Ceq);
        }

        if (nativeComparison)
            SetStackType(StackType.Boolean);
        else
        {
            IL.Emit(OpCodes.Box, _ctx.Types.Boolean);
            SetStackUnknown();
        }
    }

    private void EmitBitwiseBinary(Expr.Binary b)
    {
        if (IsStaticallyNumericBitwise(b))
        {
            EmitNumericBitwiseBinary(b);
            return;
        }

        EmitDynamicNumericBinary(b);
    }

    /// <summary>
    /// Emits a Number-only bitwise expression without crossing the object stack.
    /// Static numeric proof is essential: objects, Symbol, BigInt, and mixed unions
    /// must retain the observable ToNumeric pipeline in <see cref="EmitBitwiseBinary"/>.
    /// </summary>
    private void EmitNumericBitwiseBinary(Expr.Binary b)
    {
        // Spill the converted left value before evaluating the right operand to
        // preserve JavaScript's left-to-right evaluation order.
        EmitExpressionAsDouble(b.Left);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.NumericCoercion.JsNumberToInt32);
        var left = IL.DeclareLocal(_ctx.Types.Int32);
        IL.Emit(OpCodes.Stloc, left);

        EmitExpressionAsDouble(b.Right);
        IL.Emit(OpCodes.Call, _ctx.Runtime.NumericCoercion.JsNumberToInt32);
        var right = IL.DeclareLocal(_ctx.Types.Int32);
        IL.Emit(OpCodes.Stloc, right);

        IL.Emit(OpCodes.Ldloc, left);
        IL.Emit(OpCodes.Ldloc, right);

        switch (b.Operator.Type)
        {
            case TokenType.AMPERSAND:
                IL.Emit(OpCodes.And);
                break;
            case TokenType.PIPE:
                IL.Emit(OpCodes.Or);
                break;
            case TokenType.CARET:
                IL.Emit(OpCodes.Xor);
                break;
            case TokenType.LESS_LESS:
                IL.Emit(OpCodes.Ldc_I4, 0x1F);
                IL.Emit(OpCodes.And);
                IL.Emit(OpCodes.Shl);
                break;
            case TokenType.GREATER_GREATER:
                IL.Emit(OpCodes.Ldc_I4, 0x1F);
                IL.Emit(OpCodes.And);
                IL.Emit(OpCodes.Shr);
                break;
            case TokenType.GREATER_GREATER_GREATER:
                IL.Emit(OpCodes.Ldc_I4, 0x1F);
                IL.Emit(OpCodes.And);
                IL.Emit(OpCodes.Shr_Un);
                IL.Emit(OpCodes.Conv_U8);
                IL.Emit(OpCodes.Conv_R8);
                SetStackType(StackType.Double);
                return;
        }

        IL.Emit(OpCodes.Conv_R8);
        SetStackType(StackType.Double);
    }

    /// <summary>
    /// Branches when an object local contains a boxed NaN without consuming
    /// the relational-call arguments already staged on the evaluation stack.
    /// </summary>
    private void EmitBranchIfBoxedNaN(LocalBuilder value, Label target)
    {
        var notDouble = IL.DefineLabel();
        IL.Emit(OpCodes.Ldloc, value);
        IL.Emit(OpCodes.Isinst, _ctx.Types.Double);
        IL.Emit(OpCodes.Brfalse, notDouble);
        IL.Emit(OpCodes.Ldloc, value);
        IL.Emit(OpCodes.Unbox_Any, _ctx.Types.Double);
        IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(_ctx.Types.Double, "IsNaN", _ctx.Types.Double));
        IL.Emit(OpCodes.Brtrue, target);
        IL.MarkLabel(notDouble);
    }

    private bool IsComparisonExpr(Expr expr)
    {
        return expr is Expr.Binary b && IsComparisonOp(b.Operator.Type);
    }

    protected override void EmitLogical(Expr.Logical l)
    {
        // Try constant folding first
        if (ConstantFolder.TryFoldLogical(l, out var result))
        {
            EmitConstantValue(result);
            return;
        }

        var builder = _ctx.ILBuilder;
        var endLabel = builder.DefineLabel("logical_end");

        EmitExpression(l.Left);
        EmitBoxIfNeeded(l.Left);
        IL.Emit(OpCodes.Dup);
        EmitTruthyCheck();

        if (l.Operator.Type == TokenType.AND_AND)
        {
            // Short-circuit: if left is falsy, return left
            builder.Emit_Brfalse(endLabel);
        }
        else // OR
        {
            // Short-circuit: if left is truthy, return left
            builder.Emit_Brtrue(endLabel);
        }

        IL.Emit(OpCodes.Pop); // Pop the duplicate left value
        EmitExpression(l.Right);
        EmitBoxIfNeeded(l.Right);

        builder.MarkLabel(endLabel);
        SetStackUnknown(); // Logical operators return boxed object
    }

    protected override void EmitUnary(Expr.Unary u)
    {
        if (u.Operator.Type == TokenType.INTERNAL_TO_PROPERTY_KEY)
        {
            base.EmitUnary(u);
            return;
        }

        // Try constant folding first
        if (ConstantFolder.TryFoldUnary(u, out var result))
        {
            EmitConstantValue(result);
            return;
        }

        if (TryEmitExternalUnaryOperator(u))
            return;

        if (TryEmitRawNumericUnary(u)) return;

        switch (u.Operator.Type)
        {
            case TokenType.MINUS:
                if (IsBigIntExpr(u.Right))
                {
                    // BigInt negation
                    EmitExpression(u.Right);
                    EmitBoxIfNeeded(u.Right);
                    EmitCallUnknown(_ctx.Runtime!.BigInt.RequireImplementation().Negate);
                }
                else
                {
                    EmitExpression(u.Right);
                    // If it's a literal number, it's already unboxed on the stack
                    if (u.Right is Expr.Literal { Value: double })
                    {
                        // Already have unboxed double on stack
                    }
                    else
                    {
                        EmitBoxIfNeeded(u.Right);
                        EmitUnboxToDouble();
                    }
                    IL.Emit(OpCodes.Neg);
                    EmitBoxDouble();
                }
                break;

            case TokenType.PLUS:
                // Unary plus: numeric coercion (ToNumber per ECMA-262). This override was
                // previously missing a PLUS case, so the switch fell through silently and
                // `+x` emitted zero bytes — whoever was waiting on the result (e.g. a
                // subsequent `dup`/`stloc`/SetProperty) got a stack underflow and the JIT
                // rejected the method as InvalidProgram. Real impact: semver's SemVer ctor
                // does `this.major = +m[1]` which was unreachable.
                EmitExpression(u.Right);
                if (u.Right is Expr.Literal { Value: double })
                {
                    EmitBoxDouble();
                }
                else
                {
                    EmitBoxIfNeeded(u.Right);
                    // ECMA-262 21.1.1.1 ToNumber: handles hex strings ("0x..."),
                    // "Infinity", boolean coercion. Convert.ToDouble doesn't.
                    IL.Emit(OpCodes.Call, _ctx.Runtime!.NumericCoercion.ToNumber);
                    EmitBoxDouble();
                }
                break;

            case TokenType.BANG:
                EmitExpression(u.Right);
                EmitBoxIfNeeded(u.Right);
                EmitTruthyCheck();
                IL.Emit(OpCodes.Ldc_I4_0);
                IL.Emit(OpCodes.Ceq);
                EmitBoxBool();
                break;

            case TokenType.TYPEOF:
                // typeof never throws on undeclared variables - returns "undefined"
                if (TryEmitEvalVariableTypeOf(u))
                {
                    break;
                }
                else if (TryEmitMutableGlobalTypeOf(u.Right))
                {
                    break;
                }
                else if (u.Right is Expr.Variable { Name.Lexeme: "Proxy" })
                {
                    IL.Emit(OpCodes.Ldstr, "function");
                }
                else if (u.Right is Expr.Variable tv && !IsKnownVariable(tv))
                {
                    EmitUnresolvedGlobalTypeOf(tv.Name.Lexeme);
                }
                else if (IsTypeofOnBuiltInMethod(u.Right))
                {
                    // Built-in module methods and static type methods are functions
                    IL.Emit(OpCodes.Ldstr, "function");
                }
                else if (u.Right is Expr.Variable ev
                    && Runtime.BuiltIns.BuiltInNames.IsErrorTypeName(ev.Name.Lexeme))
                {
                    // Error constructors are functions
                    IL.Emit(OpCodes.Ldstr, "function");
                }
                else
                {
                    EmitExpression(u.Right);
                    EmitBoxIfNeeded(u.Right);
                    EmitCallString(_ctx.Runtime!.Operators.TypeOf);
                }
                break;

            case TokenType.TILDE:
                if (IsBigIntExpr(u.Right))
                {
                    // BigInt bitwise not
                    EmitExpression(u.Right);
                    EmitBoxIfNeeded(u.Right);
                    EmitCallUnknown(_ctx.Runtime!.BigInt.RequireImplementation().BitwiseNot);
                }
                else
                {
                    EmitExpression(u.Right);
                    EmitBoxIfNeeded(u.Right);
                    IL.Emit(OpCodes.Call, _ctx.Runtime!.NumericCoercion.JsToInt32);
                    IL.Emit(OpCodes.Not);
                    EmitConvR8AndBox();
                }
                break;

            case TokenType.VOID:
                // void operator: evaluate expression for side effects, return undefined
                EmitExpression(u.Right);
                EmitBoxIfNeeded(u.Right);
                IL.Emit(OpCodes.Pop); // Discard the result
                IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.Sentinels.UndefinedInstance); // Load undefined
                SetStackUnknown();
                break;
        }
    }

    private bool TryEmitExternalUnaryOperator(Expr.Unary unary)
    {
        if (!TryResolveExternalReceiverType(unary.Right, out var operandType))
            return false;
        var methods = DotNetOperatorResolver.GetUnaryCandidates(
            unary.Operator.Type, operandType);
        if (methods.Length == 0)
            return false;

        var arguments = new List<Expr> { unary.Right };
        var resolver = new ExternalMethodResolver(_ctx.TypeMap, _ctx.Types);
        var candidate = resolver.ResolveMethod(methods, arguments);
        var method = (System.Reflection.MethodInfo)candidate.Method;
        var byRefOutputs = EmitExternalCallArguments(arguments, method, candidate);
        IL.Emit(OpCodes.Call, _ctx.TypeMapper.ForEmission(method));
        EmitExternalCallResult(method, byRefOutputs);
        SetStackUnknown();
        return true;
    }

    protected override void EmitCompoundAssign(Expr.CompoundAssign ca)
    {
        if (TryEmitEvalVariableCompound(ca)) return;
        if (_ctx.HasLoopBodyBindingAccess(ca.Name.Lexeme)) { base.EmitCompoundAssign(ca); return; }
        if (TryGetClassDefinitionCaptureSlot(ca.Name.Lexeme, out _)) { base.EmitCompoundAssign(ca); return; }
        if (TryEmitExternalCompoundAssign(ca))
            return;
        if (!IsKnownVariable(ca.Name.Lexeme))
        {
            EmitGlobalCompoundAssignment(ca);
            return;
        }

        // Promoted string-accumulator append (#857): `s += E` where `s` is a StringBuilder slot →
        // `sb.Append(E)`. Promotion guarantees statement position, so the Append-returned builder on the
        // stack is the value Stmt.Expression pops. See EmitAssign and StringAccumulatorPromotionAnalyzer.
        if (ca.Operator.Type == TokenType.PLUS_EQUAL
            && _ctx.TryGetPromotedStringAccumulator(ca.Name.Lexeme) is { } accSb)
        {
            IL.Emit(OpCodes.Ldloc, accSb);
            EmitExpression(ca.Value);
            EnsureString();
            IL.Emit(OpCodes.Callvirt, _ctx.Types.StringBuilderAppendString);
            SetStackUnknown();
            return;
        }

        var local = _ctx.Locals.GetLocal(ca.Name.Lexeme);
        FieldBuilder? topLevelField = null;
        _ctx.TopLevelStaticVars?.TryGetValue(ca.Name.Lexeme, out topLevelField);
        if (HasOwnedReceiverParameterCapture(ca.Name.Lexeme))
        {
            local = null;
            topLevelField = null;
        }

        // Special case: string concatenation with +=
        if (ca.Operator.Type == TokenType.PLUS_EQUAL && IsStringExpression(ca.Value))
        {
            // Load current value, StringifyCoerce'd: JS-compatible conversion
            // (null → "null", undefined → "undefined") that throws TypeError
            // for Symbol operands (§7.1.17) — String.Concat(object, object)
            // did neither.
            EmitVariable(new Expr.Variable(ca.Name));
            EmitBoxIfNeeded(new Expr.Variable(ca.Name));
            IL.Emit(OpCodes.Call, _ctx.Runtime!.StringCoercion.StringifyCoerce);

            // Load right side, StringifyCoerce'd
            EmitExpression(ca.Value);
            EmitBoxIfNeeded(ca.Value);
            IL.Emit(OpCodes.Call, _ctx.Runtime!.StringCoercion.StringifyCoerce);

            // String concatenation
            IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(_ctx.Types.String, "Concat", _ctx.Types.String, _ctx.Types.String));
            IL.Emit(OpCodes.Dup);

            // Store result
            if (local != null)
            {
                IL.Emit(OpCodes.Stloc, local);
            }
            else if (topLevelField != null)
            {
                IL.Emit(OpCodes.Stsfld, topLevelField);
            }
            else
            {
                if (!_resolver.TryStoreVariable(ca.Name.Lexeme))
                    IL.Emit(OpCodes.Pop);
            }
            SetStackType(StackType.String);
            return;
        }

        // Check if target is a typed double local (for boxing elimination)
        var localType = local != null ? _ctx.Locals.GetLocalType(ca.Name.Lexeme) : null;
        bool isTypedDouble = localType != null && _ctx.Types.IsDouble(localType);

        // A proven number local with a proven number RHS can remain in native
        // double space for arithmetic compound assignment. The old path boxed
        // both operands, dispatched through the generic compound helper, then
        // converted the boxed result back to double on every iteration. Keep
        // dynamic += (which may concatenate strings), captured/object slots,
        // and undefined-capable values on that coercion-preserving path.
        if (isTypedDouble
            && local != null
            && IsArithmeticCompound(ca.Operator.Type)
            && IsNumericTypeInfo(_ctx.TypeMap?.Get(ca.Value)))
        {
            IL.Emit(OpCodes.Ldloc, local);
            EmitCompoundArithmeticDoubleOnStack(ca.Operator.Type, ca.Value);
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Stloc, local);
            SetStackType(StackType.Double);
            return;
        }

        // For += with unknown right-hand side types, use runtime Add (handles both string concat and numeric add)
        // When the target is a typed double local, we know it's numeric — skip runtime Add.
        if (!isTypedDouble && ca.Operator.Type == TokenType.PLUS_EQUAL)
        {
            // Load current value as object
            EmitVariable(new Expr.Variable(ca.Name));
            EmitBoxIfNeeded(new Expr.Variable(ca.Name));

            // Load right side as object
            EmitExpression(ca.Value);
            EmitBoxIfNeeded(ca.Value);

            // Use runtime Add which handles both string concatenation and numeric addition
            IL.Emit(OpCodes.Call, _ctx.Runtime!.Operators.Add);
            IL.Emit(OpCodes.Dup);

            // Store result
            if (local != null)
            {
                IL.Emit(OpCodes.Stloc, local);
            }
            else if (topLevelField != null)
            {
                IL.Emit(OpCodes.Stsfld, topLevelField);
            }
            else
            {
                if (!_resolver.TryStoreVariable(ca.Name.Lexeme))
                    IL.Emit(OpCodes.Pop);
            }
            SetStackUnknown();
            return;
        }

        // All remaining compound operators share the same boxed reference/coercion
        // pipeline as async and generator bodies. This prevents stack-type hints
        // from changing ToNumeric semantics or producing invalid IL for boxed
        // primitive objects.
        EmitVariable(new Expr.Variable(ca.Name));
        EmitBoxIfNeeded(new Expr.Variable(ca.Name));
        EmitExpression(ca.Value);
        EmitBoxIfNeeded(ca.Value);
        _helpers.EmitCompoundOperation(ca.Operator.Type, _ctx.Runtime!.Operators.Add);

        if (isTypedDouble && local != null)
        {
            IL.Emit(OpCodes.Call, _ctx.Runtime!.NumericCoercion.ConvertToNumber);
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Stloc, local);
            SetStackType(StackType.Double);
        }
        else
        {
            IL.Emit(OpCodes.Dup);

            if (local != null)
            {
                IL.Emit(OpCodes.Stloc, local);
            }
            else if (topLevelField != null)
            {
                IL.Emit(OpCodes.Stsfld, topLevelField);
            }
            else
            {
                if (!_resolver.TryStoreVariable(ca.Name.Lexeme))
                    IL.Emit(OpCodes.Pop);
            }
            SetStackUnknown();
        }
    }

    private bool TryEmitExternalCompoundAssign(Expr.CompoundAssign compound)
    {
        if (!TryResolveExternalTypeInfo(
                _ctx.TypeMap?.Get(compound), out var leftType) ||
            DotNetOperatorResolver.GetBinaryTokenForCompound(
                compound.Operator.Type) is not { } binaryToken)
        {
            return false;
        }

        Type? rightType = TryResolveExternalReceiverType(
            compound.Value, out var resolvedRight)
            ? resolvedRight
            : null;
        var methods = DotNetOperatorResolver.GetBinaryCandidates(
            binaryToken, leftType, rightType);
        if (methods.Length == 0)
            return false;

        var variable = new Expr.Variable(compound.Name);
        var arguments = new List<Expr> { variable, compound.Value };
        var resolver = new ExternalMethodResolver(_ctx.TypeMap, _ctx.Types);
        var candidate = resolver.ResolveMethod(methods, arguments);
        var method = (System.Reflection.MethodInfo)candidate.Method;
        var byRefOutputs = EmitExternalCallArguments(arguments, method, candidate);
        IL.Emit(OpCodes.Call, _ctx.TypeMapper.ForEmission(method));
        EmitExternalCallResult(method, byRefOutputs);

        var result = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, result);
        StoreExternalOperatorVariable(compound.Name.Lexeme, result);
        IL.Emit(OpCodes.Ldloc, result);
        SetStackUnknown();
        return true;
    }

    private void StoreExternalOperatorVariable(string name, LocalBuilder boxedValue)
    {
        var local = _ctx.Locals.GetLocal(name);
        FieldBuilder? topLevelField = null;
        _ctx.TopLevelStaticVars?.TryGetValue(name, out topLevelField);

        IL.Emit(OpCodes.Ldloc, boxedValue);
        if (local != null)
        {
            ConvertExternalOperatorStorage(local.LocalType);
            IL.Emit(OpCodes.Stloc, local);
        }
        else if (topLevelField != null)
        {
            ConvertExternalOperatorStorage(topLevelField.FieldType);
            IL.Emit(OpCodes.Stsfld, topLevelField);
        }
        else
        {
            _resolver.TryStoreVariable(name);
        }
    }

    private void ConvertExternalOperatorStorage(Type storageType)
    {
        if (_ctx.Types.IsObject(storageType))
            return;
        IL.Emit(storageType.IsValueType
            ? OpCodes.Unbox_Any
            : OpCodes.Castclass, storageType);
    }

    protected override void EmitLogicalAssign(Expr.LogicalAssign la)
    {
        if (TryEmitEvalVariableLogical(la)) return;
        if (_ctx.HasLoopBodyBindingAccess(la.Name.Lexeme)) { base.EmitLogicalAssign(la); return; }
        if (TryGetClassDefinitionCaptureSlot(la.Name.Lexeme, out _)) { base.EmitLogicalAssign(la); return; }
        if (!IsKnownVariable(la.Name.Lexeme))
        {
            EmitGlobalLogicalAssignment(la);
            return;
        }

        var builder = _ctx.ILBuilder;
        var endLabel = builder.DefineLabel("logical_assign_end");
        var local = _ctx.Locals.GetLocal(la.Name.Lexeme);
        FieldBuilder? topLevelField = null;
        _ctx.TopLevelStaticVars?.TryGetValue(la.Name.Lexeme, out topLevelField);
        if (HasOwnedReceiverParameterCapture(la.Name.Lexeme))
        {
            local = null;
            topLevelField = null;
        }

        // Load current value
        EmitVariable(new Expr.Variable(la.Name));
        EmitBoxIfNeeded(new Expr.Variable(la.Name));
        IL.Emit(OpCodes.Dup);

        switch (la.Operator.Type)
        {
            case TokenType.AND_AND_EQUAL:
                // x &&= y: Only assign if x is truthy
                EmitTruthyCheck();
                builder.Emit_Brfalse(endLabel); // If falsy, keep current value
                break;
            case TokenType.OR_OR_EQUAL:
                // x ||= y: Only assign if x is falsy
                EmitTruthyCheck();
                builder.Emit_Brtrue(endLabel); // If truthy, keep current value
                break;
            case TokenType.QUESTION_QUESTION_EQUAL:
                // x ??= y: Only assign if x is nullish
                var assignLabel = builder.DefineLabel("nullish_assign");
                // Check for null
                IL.Emit(OpCodes.Dup);
                builder.Emit_Brfalse(assignLabel);
                // Check for undefined
                IL.Emit(OpCodes.Dup);
                IL.Emit(OpCodes.Isinst, _ctx.Runtime!.Sentinels.UndefinedType);
                builder.Emit_Brtrue(assignLabel);
                // Not nullish - pop extra value and keep current value
                IL.Emit(OpCodes.Pop);
                builder.Emit_Br(endLabel);
                builder.MarkLabel(assignLabel);
                // At assignLabel we have [value, value], pop one to match other cases
                IL.Emit(OpCodes.Pop);
                break;
        }

        // Pop the duplicate current value
        IL.Emit(OpCodes.Pop);

        // Evaluate and assign the right side
        EmitExpression(la.Value);
        EmitBoxIfNeeded(la.Value);
        IL.Emit(OpCodes.Dup);
        if (local != null)
        {
            IL.Emit(OpCodes.Stloc, local);
        }
        else if (topLevelField != null)
        {
            IL.Emit(OpCodes.Stsfld, topLevelField);
        }
        else
        {
            _resolver.TryStoreVariable(la.Name.Lexeme);
        }

        builder.MarkLabel(endLabel);
        SetStackUnknown();
    }

    private bool HasOwnedReceiverParameterCapture(string name)
    {
        string storage = _ctx.ResolveFunctionDCFieldName(name);
        // Receiver initializers keep argument locals while binding defaults, then
        // seed captured parameters. Body writes must use the same field as arrows.
        return _ctx.IsRuntimeReceiverInitializer && _ctx.UseOwnedCapturedParameterStorage &&
            (_ctx.InitializedParameterNames?.Contains(name) == true ||
             _ctx.PublishedCapturedParameterNames?.Contains(name) == true) &&
            _ctx.Locals.GetNestedScopeLocal(name) is null &&
            _ctx.FunctionDisplayClassLocal is not null &&
            _ctx.CapturedFunctionLocals?.Contains(storage) == true &&
            _ctx.FunctionDisplayClassFields?.ContainsKey(storage) == true;
    }

    protected override void EmitLogicalSet(Expr.LogicalSet ls)
    {
        var builder = _ctx.ILBuilder;
        var skipAssignLabel = builder.DefineLabel("logical_set_skip");
        var endLabel = builder.DefineLabel("logical_set_end");

        // Store object in a local for later use
        EmitExpression(ls.Object);
        EmitBoxIfNeeded(ls.Object);
        var objLocal = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, objLocal);

        // Logical assignment reads first → a nullish base throws the *read*-worded
        // guest TypeError before the short-circuit check (#733).
        if (!IsNullPlaceholderGlobal(ls.Object))
            EmitThrowIfReceiverUndefined(objLocal, ls.Name.Lexeme, isWrite: false);

        // Get current property value
        IL.Emit(OpCodes.Ldloc, objLocal);
        IL.Emit(OpCodes.Ldstr, ls.Name.Lexeme);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectRead.Property);
        IL.Emit(OpCodes.Dup);

        switch (ls.Operator.Type)
        {
            case TokenType.AND_AND_EQUAL:
                EmitTruthyCheck();
                builder.Emit_Brfalse(skipAssignLabel);
                break;
            case TokenType.OR_OR_EQUAL:
                EmitTruthyCheck();
                builder.Emit_Brtrue(skipAssignLabel);
                break;
            case TokenType.QUESTION_QUESTION_EQUAL:
                var assignLabel = builder.DefineLabel("nullish_set_assign");
                IL.Emit(OpCodes.Dup);
                builder.Emit_Brfalse(assignLabel);
                IL.Emit(OpCodes.Dup);
                IL.Emit(OpCodes.Isinst, _ctx.Runtime!.Sentinels.UndefinedType);
                builder.Emit_Brtrue(assignLabel);
                // Not nullish - pop extra value and skip assignment
                IL.Emit(OpCodes.Pop);
                builder.Emit_Br(skipAssignLabel);
                builder.MarkLabel(assignLabel);
                // At assignLabel we have [value, value], pop one to match other cases
                IL.Emit(OpCodes.Pop);
                break;
        }

        // Pop current value and assign new value
        IL.Emit(OpCodes.Pop);
        IL.Emit(OpCodes.Ldloc, objLocal);
        IL.Emit(OpCodes.Ldstr, ls.Name.Lexeme);
        EmitExpression(ls.Value);
        EmitBoxIfNeeded(ls.Value);
        var resultLocal = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Stloc, resultLocal);
        EmitPropertyWrite(indexed: false);
        IL.Emit(OpCodes.Ldloc, resultLocal);
        builder.Emit_Br(endLabel);

        builder.MarkLabel(skipAssignLabel);
        // Current value is on stack, just use it

        builder.MarkLabel(endLabel);
        SetStackUnknown();
    }

    protected override void EmitLogicalSetIndex(Expr.LogicalSetIndex lsi)
    {
        var builder = _ctx.ILBuilder;
        var skipAssignLabel = builder.DefineLabel("logical_setindex_skip");
        var endLabel = builder.DefineLabel("logical_setindex_end");

        // Store object and index in locals
        EmitExpression(lsi.Object);
        EmitBoxIfNeeded(lsi.Object);
        var objLocal = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, objLocal);

        EmitExpression(lsi.Index);
        EmitBoxIfNeeded(lsi.Index);
        var indexLocal = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, indexLocal);

        // Logical assignment reads first → a nullish base throws the *read*-worded
        // guest TypeError before the short-circuit check (#733).
        if (!IsNullPlaceholderGlobal(lsi.Object))
            EmitThrowIfUndefinedIndexReceiver(objLocal, indexLocal, isWrite: false);

        // Get current value at index
        IL.Emit(OpCodes.Ldloc, objLocal);
        IL.Emit(OpCodes.Ldloc, indexLocal);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectRead.Index);
        IL.Emit(OpCodes.Dup);

        switch (lsi.Operator.Type)
        {
            case TokenType.AND_AND_EQUAL:
                EmitTruthyCheck();
                builder.Emit_Brfalse(skipAssignLabel);
                break;
            case TokenType.OR_OR_EQUAL:
                EmitTruthyCheck();
                builder.Emit_Brtrue(skipAssignLabel);
                break;
            case TokenType.QUESTION_QUESTION_EQUAL:
                var assignLabel = builder.DefineLabel("nullish_setindex_assign");
                IL.Emit(OpCodes.Dup);
                builder.Emit_Brfalse(assignLabel);
                IL.Emit(OpCodes.Dup);
                IL.Emit(OpCodes.Isinst, _ctx.Runtime!.Sentinels.UndefinedType);
                builder.Emit_Brtrue(assignLabel);
                // Not nullish - pop extra value and skip assignment
                IL.Emit(OpCodes.Pop);
                builder.Emit_Br(skipAssignLabel);
                builder.MarkLabel(assignLabel);
                // At assignLabel we have [value, value], pop one to match other cases
                IL.Emit(OpCodes.Pop);
                break;
        }

        // Pop current value and assign new value
        IL.Emit(OpCodes.Pop);
        IL.Emit(OpCodes.Ldloc, objLocal);
        IL.Emit(OpCodes.Ldloc, indexLocal);
        EmitExpression(lsi.Value);
        EmitBoxIfNeeded(lsi.Value);
        var resultLocal = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Stloc, resultLocal);
        EmitPropertyWrite(indexed: true);
        IL.Emit(OpCodes.Ldloc, resultLocal);
        builder.Emit_Br(endLabel);

        builder.MarkLabel(skipAssignLabel);
        // Current value is on stack, just use it

        builder.MarkLabel(endLabel);
        SetStackUnknown();
    }

    // ===== Integer loop-counter prototype (#928) — gated by SHARPTS_INT_LOOP_COUNTER =====

    /// <summary>True iff <paramref name="name"/> is a loop counter currently backed by a native Int64 slot.</summary>
    private bool IsIntegerCounterLocal(string name)
        => _ctx.IntegerCounterLocals.Contains(name)
           && _ctx.Locals.GetLocalType(name) == _ctx.Types.Int64;

    /// <summary>
    /// Pushes a typed-array/array index as a native int32. When the index is an integer-counter
    /// expression (the counter, or counter ± integer literal), emits it in native int — skipping the
    /// <c>EmitExpressionAsDouble + Conv_I4</c> round trip and the double induction-variable tax that
    /// dominates typed-array kernels (#928). Produces the identical int32 for the in-range values a
    /// ±1 loop counter takes, so this is a pure representation choice. Falls back otherwise.
    /// </summary>
    private void EmitIndexAsInt32(Expr index)
    {
        if (TryEmitIntegerCounterIndexI4(index)) return;
        EmitExpressionAsDouble(index);
        IL.Emit(OpCodes.Conv_I4);
    }

    /// <summary>
    /// Emits a typed-array receiver onto the stack as its concrete <c>$XArray</c> type: the hoisted
    /// loop-invariant local when one is available (#928 — cast once per loop), otherwise the
    /// per-access <c>ldloc; EnsureBoxed; castclass</c>. Eliminating the per-access cast is what,
    /// together with the native-int counter, closes the typed-array read-stencil gap.
    /// </summary>
    private void EmitTypedArrayReceiver(Expr receiver, Type xArrayType)
    {
        if (receiver is Expr.Variable rv && _ctx.TryGetHoistedTypedArray(rv.Name.Lexeme) is { } h)
        {
            IL.Emit(OpCodes.Ldloc, h.TypedLocal);
            return;
        }
        EmitExpression(receiver);
        EnsureBoxed();
        IL.Emit(OpCodes.Castclass, xArrayType);
    }

    private bool TryGetDirectTypedArrayBacking(
        Expr receiver,
        string elementType,
        out HoistedTypedArrayBacking backing)
    {
        if (receiver is Expr.Variable variable
            && _ctx.TryGetHoistedTypedArray(variable.Name.Lexeme) is
                { ElementType: var hoistedElement, Backing: { } direct }
            && hoistedElement == elementType)
        {
            backing = direct;
            return true;
        }

        backing = default;
        return false;
    }

    /// <summary>
    /// An Int32 or Float64 three-point stencil over an exact non-escaping backing
    /// can check all three pure reads together. An invalid neighbor makes the
    /// numeric result NaN. Float64 retains the source order of Number operations.
    /// </summary>
    private bool TryEmitDirectTypedArrayStencil(Expr.Binary expression)
    {
        if (!TryMatchExactStencilShape(
                expression, requiredCounterName: null, out var counterName, out var receiver)
            || !IsIntegerCounterLocal(counterName)
            || _ctx.TypeMap?.Get(receiver) is not TypeInfo.TypedArray { ElementType: var kind }
            || !TryGetDirectTypedArrayBacking(receiver, kind, out var backing))
        {
            return false;
        }

        var invalidIndex = IL.DefineLabel();
        var done = IL.DefineLabel();
        // The native counter may exceed Int32. Reject a lossy round-trip
        // before its narrowed value can pass the neighboring-element guard.
        IL.Emit(OpCodes.Ldloc, _ctx.Locals.GetLocal(counterName)!);
        IL.Emit(OpCodes.Ldloc, _ctx.Locals.GetLocal(counterName)!);
        IL.Emit(OpCodes.Conv_I4);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Bne_Un, invalidIndex);
        IL.Emit(OpCodes.Ldloc, _ctx.Locals.GetLocal(counterName)!);
        IL.Emit(OpCodes.Conv_I4);
        var centerIndex = IL.DeclareLocal(_ctx.Types.Int32);
        IL.Emit(OpCodes.Stloc, centerIndex);

        var inRange = EmitStencilRangeTest(backing, centerIndex);
        IL.MarkLabel(invalidIndex);
        // An invalid neighbor reads undefined; the pure numeric stencil is NaN.
        IL.Emit(OpCodes.Ldc_R8, double.NaN);
        IL.Emit(OpCodes.Br, done);
        IL.MarkLabel(inRange);

        var centerReference = IL.DeclareLocal(_ctx.Types.Byte.MakeByRefType());
        IL.Emit(OpCodes.Ldloc, backing.BufferLocal);
        IL.Emit(OpCodes.Call, RuntimeEmitter.GetByteArrayDataReference());
        IL.Emit(OpCodes.Ldloc, centerIndex);
        IL.Emit(OpCodes.Ldc_I4, backing.Layout.BytesPerElement);
        IL.Emit(OpCodes.Mul);
        IL.Emit(OpCodes.Call, RuntimeEmitter.UnsafeAddByteOffset());
        IL.Emit(OpCodes.Stloc, centerReference);

        EmitStencilValue(centerReference, backing.Layout);
        if (!backing.Layout.IsFloat) IL.Emit(OpCodes.Conv_R8);
        IL.MarkLabel(done);
        SetStackType(StackType.Double);
        return true;
    }

    /// <summary>
    /// Branches to the returned label when <paramref name="centerIndex"/> and both neighbors are
    /// valid element indexes. Lengths below the three-element stencil width are rejected before
    /// the unsigned comparison, whose <c>length - 2</c> operand would otherwise underflow.
    /// </summary>
    /// <param name="backing">The typed-array backing storage whose length is checked.</param>
    /// <param name="centerIndex">The index of the stencil's center element.</param>
    /// <returns>A label reached when the center index and both neighbors are in range.</returns>
    private Label EmitStencilRangeTest(
        HoistedTypedArrayBacking backing,
        LocalBuilder centerIndex)
    {
        var inRange = IL.DefineLabel();
        var outOfRange = IL.DefineLabel();
        IL.Emit(OpCodes.Ldloc, backing.LengthLocal);
        IL.Emit(OpCodes.Ldc_I4_3);
        IL.Emit(OpCodes.Blt, outOfRange);

        // (uint)(center - 1) < (uint)(length - 2) proves both neighboring indexes.
        IL.Emit(OpCodes.Ldloc, centerIndex);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Sub);
        IL.Emit(OpCodes.Ldloc, backing.LengthLocal);
        IL.Emit(OpCodes.Ldc_I4_2);
        IL.Emit(OpCodes.Sub);
        IL.Emit(OpCodes.Blt_Un, inRange);
        IL.MarkLabel(outOfRange);
        return inRange;
    }

    /// <summary>
    /// Recognizes the exact three-point stencil without emitting IL. The whole-loop
    /// reduction fast path and the ordinary expression fast path share this proof so their
    /// accepted syntax and typed-array identity cannot drift apart.
    /// </summary>
    private bool TryMatchExactStencilShape(
        Expr expression,
        string? requiredCounterName,
        out string counterName,
        out Expr.Variable receiver)
    {
        while (expression is Expr.Grouping grouping)
            expression = grouping.Expression;

        if (expression is Expr.Binary
            {
                Operator.Type: TokenType.PLUS,
                Left: Expr.Binary
                {
                    Operator.Type: TokenType.MINUS,
                    Left: Expr.GetIndex left,
                    Right: Expr.Binary { Operator.Type: TokenType.STAR } scaledCenter
                },
                Right: Expr.GetIndex right
            }
            && TryMatchTimesTwoGetIndex(scaledCenter, out var center)
            && center.Index is Expr.Variable counter
            && (requiredCounterName == null || counter.Name.Lexeme == requiredCounterName)
            && MatchesCounterOffset(left.Index, counter.Name.Lexeme, -1)
            && MatchesCounterOffset(right.Index, counter.Name.Lexeme, 1)
            && TryMatchStencilReceiver(left, out var receiverName)
            && TryMatchStencilReceiver(center, out var centerReceiver)
            && TryMatchStencilReceiver(right, out var rightReceiver)
            && centerReceiver == receiverName
            && rightReceiver == receiverName
            && left.Object is Expr.Variable receiverVariable)
        {
            counterName = counter.Name.Lexeme;
            receiver = receiverVariable;
            return true;
        }

        counterName = "";
        receiver = null!;
        return false;
    }

    private bool TryMatchStencilReceiver(Expr.GetIndex access, out string receiverName)
    {
        if (!access.Optional
            && access.Object is Expr.Variable receiver
            && _ctx.TypeMap?.Get(access.Object) is TypeInfo.TypedArray { ElementType: "Int32" or "Float64" })
        {
            receiverName = receiver.Name.Lexeme;
            return true;
        }

        receiverName = "";
        return false;
    }

    private static bool TryMatchTimesTwoGetIndex(
        Expr.Binary multiplication,
        out Expr.GetIndex access)
    {
        if (TryGetIntLiteralValue(multiplication.Left, out long left) && left == 2
            && multiplication.Right is Expr.GetIndex right)
        {
            access = right;
            return true;
        }
        if (TryGetIntLiteralValue(multiplication.Right, out long rightValue) && rightValue == 2
            && multiplication.Left is Expr.GetIndex leftAccess)
        {
            access = leftAccess;
            return true;
        }

        access = null!;
        return false;
    }

    private static bool MatchesCounterOffset(Expr index, string counterName, long offset) =>
        index is Expr.Binary
        {
            Operator.Type: TokenType.PLUS or TokenType.MINUS,
            Left: Expr.Variable variable,
            Right: var literal
        }
        && variable.Name.Lexeme == counterName
        && TryGetIntLiteralValue(literal, out long value)
        && (index is Expr.Binary { Operator.Type: TokenType.PLUS }
            ? value
            : -value) == offset;

    private void EmitStencilValue(LocalBuilder centerReference, TypedArrayElementLayout layout)
    {
        void Read(int byteOffset)
        {
            IL.Emit(OpCodes.Ldloc, centerReference);
            if (byteOffset != 0)
            {
                IL.Emit(OpCodes.Ldc_I4, byteOffset);
                IL.Emit(OpCodes.Call, RuntimeEmitter.UnsafeAddByteOffset());
            }
            if (layout.IsFloat) RuntimeEmitter.EmitReadElementAsDouble(IL, layout.BytesPerElement, layout.Signed, true);
            else RuntimeEmitter.EmitReadInt32AsInt64(IL);
        }
        Read(-layout.BytesPerElement);
        Read(0);
        if (layout.IsFloat) IL.Emit(OpCodes.Ldc_R8, 2d);
        else IL.Emit(OpCodes.Ldc_I8, 2L);
        IL.Emit(OpCodes.Mul);
        IL.Emit(OpCodes.Sub);
        Read(layout.BytesPerElement);
        IL.Emit(OpCodes.Add);
    }

    /// <summary>
    /// Keeps a pure, statically range-safe integer-counter expression native through an exact
    /// Int32Array write. An invalid index evaluates the original RHS without storing it.
    /// For an in-range array index, the range proof guarantees every arithmetic
    /// intermediate and the assignment result are exactly representable as both Int32 and double.
    /// </summary>
    private void EmitDirectInt32CounterWrite(
        string counter,
        Expr value,
        HoistedTypedArrayBacking backing,
        LocalBuilder indexLocal)
    {
        var slow = IL.DefineLabel();
        var end = IL.DefineLabel();

        // A native Int64 counter can exceed Int32 even though its typed-array index is Conv_I4.
        // Take the specialized path only while that conversion is lossless.
        IL.Emit(OpCodes.Ldloc, _ctx.Locals.GetLocal(counter)!);
        IL.Emit(OpCodes.Ldloc, indexLocal);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Bne_Un, slow);
        IL.Emit(OpCodes.Ldloc, indexLocal);
        IL.Emit(OpCodes.Ldloc, backing.LengthLocal);
        IL.Emit(OpCodes.Bge_Un, slow);

        EmitInt32CounterExpression(value, counter, indexLocal);
        var nativeValue = IL.DeclareLocal(_ctx.Types.Int32);
        IL.Emit(OpCodes.Stloc, nativeValue);

        EmitDirectTypedArrayElementReference(backing, indexLocal);
        IL.Emit(OpCodes.Ldloc, nativeValue);
        IL.Emit(OpCodes.Unaligned, (byte)1);
        IL.Emit(OpCodes.Stind_I4);
        IL.Emit(OpCodes.Ldloc, nativeValue);
        IL.Emit(OpCodes.Conv_R8);
        IL.Emit(OpCodes.Br, end);

        IL.MarkLabel(slow);
        // An invalid integer-indexed write still evaluates and returns its RHS.
        EmitArrayAssignmentNumber(value);

        IL.MarkLabel(end);
        SetStackType(StackType.Double);
    }

    private readonly record struct Int32ExpressionRange(long Minimum, long Maximum)
    {
        public bool ContainsZero => Minimum <= 0 && Maximum >= 0;
    }

    private static bool TryAnalyzeInt32CounterExpression(
        Expr expression,
        string counterName,
        out Int32ExpressionRange range)
    {
        // A byte[]-backed Int32Array cannot contain more than this many valid indexes.
        const long maximumCounter = int.MaxValue / 4L - 1;

        switch (expression)
        {
            case Expr.Grouping grouping:
                return TryAnalyzeInt32CounterExpression(
                    grouping.Expression, counterName, out range);

            case Expr.Variable variable when variable.Name.Lexeme == counterName:
                range = new(0, maximumCounter);
                return true;

            case var literal when !IsNegativeZeroLiteral(literal)
                && TryGetIntLiteralValue(literal, out long value)
                && value is >= int.MinValue and <= int.MaxValue:
                range = new(value, value);
                return true;

            case Expr.Binary binary
                when binary.Operator.Type is TokenType.PLUS or TokenType.MINUS or
                    TokenType.STAR or TokenType.PERCENT
                    && TryAnalyzeInt32CounterExpression(binary.Left, counterName, out var left)
                    && TryAnalyzeInt32CounterExpression(binary.Right, counterName, out var right)
                    && TryCombineInt32Ranges(binary.Operator.Type, left, right, out range):
                return true;
        }

        range = default;
        return false;
    }

    private static bool TryCombineInt32Ranges(
        TokenType operation,
        Int32ExpressionRange left,
        Int32ExpressionRange right,
        out Int32ExpressionRange range)
    {
        long minimum;
        long maximum;
        try
        {
            switch (operation)
            {
                case TokenType.PLUS:
                    minimum = checked(left.Minimum + right.Minimum);
                    maximum = checked(left.Maximum + right.Maximum);
                    break;
                case TokenType.MINUS:
                    minimum = checked(left.Minimum - right.Maximum);
                    maximum = checked(left.Maximum - right.Minimum);
                    break;
                // A negative factor and zero can produce -0. The element stores
                // 0, but the assignment must return the original Number.
                case TokenType.STAR when !(left.Minimum < 0 && right.ContainsZero || right.Minimum < 0 && left.ContainsZero):
                    long a = checked(left.Minimum * right.Minimum);
                    long b = checked(left.Minimum * right.Maximum);
                    long c = checked(left.Maximum * right.Minimum);
                    long d = checked(left.Maximum * right.Maximum);
                    minimum = Math.Min(Math.Min(a, b), Math.Min(c, d));
                    maximum = Math.Max(Math.Max(a, b), Math.Max(c, d));
                    break;
                case TokenType.PERCENT
                    when left.Minimum >= 0
                        && right.Minimum == right.Maximum
                        && right.Minimum > 0:
                    minimum = 0;
                    maximum = Math.Min(left.Maximum, right.Maximum - 1);
                    break;
                default:
                    range = default;
                    return false;
            }
        }
        catch (OverflowException)
        {
            range = default;
            return false;
        }

        if (minimum < int.MinValue || maximum > int.MaxValue)
        {
            range = default;
            return false;
        }

        range = new(minimum, maximum);
        return true;
    }

    private static bool IsNegativeZeroLiteral(Expr expression) => expression switch
    {
        Expr.Literal { Value: double value } =>
            value == 0d && BitConverter.DoubleToInt64Bits(value) < 0,
        Expr.Unary
        {
            Operator.Type: TokenType.MINUS,
            Right: Expr.Literal { Value: double value }
        } => value == 0d,
        _ => false
    };

    private void EmitInt32CounterExpression(
        Expr expression,
        string counterName,
        LocalBuilder indexLocal)
    {
        switch (expression)
        {
            case Expr.Grouping grouping:
                EmitInt32CounterExpression(grouping.Expression, counterName, indexLocal);
                return;

            case Expr.Variable variable when variable.Name.Lexeme == counterName:
                IL.Emit(OpCodes.Ldloc, indexLocal);
                return;

            case var literal when TryGetIntLiteralValue(literal, out long value):
                IL.Emit(OpCodes.Ldc_I4, checked((int)value));
                return;

            case Expr.Binary binary:
                EmitInt32CounterExpression(binary.Left, counterName, indexLocal);
                EmitInt32CounterExpression(binary.Right, counterName, indexLocal);
                IL.Emit(binary.Operator.Type switch
                {
                    TokenType.PLUS => OpCodes.Add,
                    TokenType.MINUS => OpCodes.Sub,
                    TokenType.STAR => OpCodes.Mul,
                    TokenType.PERCENT => OpCodes.Rem,
                    _ => throw new InvalidOperationException(
                        $"Unsupported native Int32 expression operator {binary.Operator.Type}.")
                });
                return;

            default:
                throw new InvalidOperationException(
                    "Native Int32 expression emission did not match its range proof.");
        }
    }

    private void EmitDirectTypedArrayRead(
        HoistedTypedArrayBacking backing,
        LocalBuilder indexLocal)
    {
        if (backing.Layout.BytesPerElement == 1)
        {
            EmitDirectTypedArrayArrayAndIndex(backing, indexLocal);
            IL.Emit(backing.Layout.Signed ? OpCodes.Ldelem_I1 : OpCodes.Ldelem_U1);
            IL.Emit(OpCodes.Conv_R8);
            return;
        }

        EmitDirectTypedArrayElementReference(backing, indexLocal);
        RuntimeEmitter.EmitReadElementAsDouble(
            IL,
            backing.Layout.BytesPerElement,
            backing.Layout.Signed,
            backing.Layout.IsFloat);
    }

    private void EmitDirectTypedArrayWrite(
        HoistedTypedArrayBacking backing,
        LocalBuilder indexLocal,
        LocalBuilder valueLocal)
    {
        if (backing.Layout.BytesPerElement == 1)
        {
            EmitDirectTypedArrayArrayAndIndex(backing, indexLocal);
            IL.Emit(OpCodes.Ldloc, valueLocal);
            IL.Emit(OpCodes.Conv_I4);
            IL.Emit(backing.Layout.Signed ? OpCodes.Conv_I1 : OpCodes.Conv_U1);
            IL.Emit(OpCodes.Stelem_I1);
            return;
        }

        EmitDirectTypedArrayElementReference(backing, indexLocal);
        IL.Emit(OpCodes.Ldloc, valueLocal);
        RuntimeEmitter.EmitNarrowDoubleAndWrite(
            IL,
            backing.Layout.BytesPerElement,
            backing.Layout.Signed,
            backing.Layout.IsFloat);
    }

    private void EmitDirectTypedArrayArrayAndIndex(
        HoistedTypedArrayBacking backing,
        LocalBuilder indexLocal)
    {
        IL.Emit(OpCodes.Ldloc, backing.BufferLocal);
        EmitDirectTypedArrayByteIndex(backing, indexLocal);
    }

    private void EmitDirectTypedArrayElementReference(
        HoistedTypedArrayBacking backing,
        LocalBuilder indexLocal)
    {
        EmitDirectTypedArrayArrayAndIndex(backing, indexLocal);
        IL.Emit(OpCodes.Ldelema, typeof(byte));
    }

    private void EmitDirectTypedArrayByteIndex(
        HoistedTypedArrayBacking backing,
        LocalBuilder indexLocal)
    {
        // Stable-backing candidates are created only by the exact length constructor, whose
        // backing always starts at byte zero. Keep the captured offset in the preheader as part
        // of the guarded storage facts, but do not reload and add that known zero at every access.
        IL.Emit(OpCodes.Ldloc, indexLocal);
        if (backing.Layout.BytesPerElement != 1)
        {
            IL.Emit(OpCodes.Ldc_I4, backing.Layout.BytesPerElement);
            IL.Emit(OpCodes.Mul);
        }
    }

    private bool TryEmitIntegerCounterIndexI4(Expr index)
    {
        switch (index)
        {
            // a[i]
            case Expr.Variable v when IsIntegerCounterLocal(v.Name.Lexeme):
                IL.Emit(OpCodes.Ldloc, _ctx.Locals.GetLocal(v.Name.Lexeme)!);
                IL.Emit(OpCodes.Conv_I4);
                return true;

            // a[i + k] / a[i - k]  (counter left, integer literal right)
            case Expr.Binary { Operator.Type: TokenType.PLUS or TokenType.MINUS } b
                when b.Left is Expr.Variable lv && IsIntegerCounterLocal(lv.Name.Lexeme)
                     && TryGetIntLiteralValue(b.Right, out long k):
                IL.Emit(OpCodes.Ldloc, _ctx.Locals.GetLocal(lv.Name.Lexeme)!);
                IL.Emit(OpCodes.Ldc_I8, k);
                IL.Emit(b.Operator.Type == TokenType.PLUS ? OpCodes.Add : OpCodes.Sub);
                IL.Emit(OpCodes.Conv_I4);
                return true;

            // a[k + i]  (commutative addition, counter right)
            case Expr.Binary { Operator.Type: TokenType.PLUS } b2
                when b2.Right is Expr.Variable rv && IsIntegerCounterLocal(rv.Name.Lexeme)
                     && TryGetIntLiteralValue(b2.Left, out long k2):
                IL.Emit(OpCodes.Ldloc, _ctx.Locals.GetLocal(rv.Name.Lexeme)!);
                IL.Emit(OpCodes.Ldc_I8, k2);
                IL.Emit(OpCodes.Add);
                IL.Emit(OpCodes.Conv_I4);
                return true;
        }
        return false;
    }

    private static bool TryGetIntLiteralValue(Expr e, out long value)
    {
        value = 0;
        double d;
        if (e is Expr.Literal { Value: double lit }) d = lit;
        else if (e is Expr.Unary { Operator.Type: TokenType.MINUS, Right: Expr.Literal { Value: double neg } }) d = -neg;
        else return false;
        if (double.IsNaN(d) || double.IsInfinity(d) || d != Math.Truncate(d)) return false;
        value = (long)d;
        return true;
    }

    /// <summary>
    /// Avoid the floating remainder runtime helper in numeric loops. Estimate the quotient
    /// by multiplying by a constant reciprocal, then accept the result only if it is the
    /// exact remainder of the magnitude in [0, divisor), then restore the dividend sign.
    /// </summary>
    private bool TryEmitConstantDivisorRemainder(Expr.Binary remainder)
    {
        if (_ctx.CurrentLoop == null) return false;
        Expr? constant = remainder.Right is Expr.Variable variable
            ? _ctx.TypeMap?.GetConstInitializer(variable.Name) : remainder.Right;
        const double maxModulus = 4_503_599_627_370_496d; // 2^52
        if (constant is not Expr.Literal { Value: double modulus } ||
            modulus < 1 || modulus > maxModulus || modulus != Math.Truncate(modulus))
            return false;

        var dividend = IL.DeclareLocal(_ctx.Types.Double);
        var residual = IL.DeclareLocal(_ctx.Types.Double);
        var slow = IL.DefineLabel();
        var end = IL.DefineLabel();
        EmitExpressionAsDouble(remainder.Left);
        IL.Emit(OpCodes.Stloc, dividend);
        LocalBuilder? actualDivisor = null;
        if (remainder.Right is Expr.Variable)
        {
            // Perform the original read (including its TDZ check) after the dividend.
            actualDivisor = IL.DeclareLocal(_ctx.Types.Double);
            EmitExpressionAsDouble(remainder.Right);
            IL.Emit(OpCodes.Stloc, actualDivisor);
            IL.Emit(OpCodes.Ldloc, actualDivisor);
            IL.Emit(OpCodes.Ldc_R8, modulus);
            IL.Emit(OpCodes.Bne_Un, slow);
        }
        // Only enter this path when the execution host can fuse multiply-add in hardware.
        // The guest JIT folds both instruction-set tests for its own machine.
        var fused = IL.DefineLabel();
        IL.Emit(OpCodes.Call, _ctx.Types.GetProperty(typeof(Fma), nameof(Fma.IsSupported)).GetGetMethod()!);
        IL.Emit(OpCodes.Brtrue, fused);
        IL.Emit(OpCodes.Call, _ctx.Types.GetProperty(
            typeof(AdvSimd.Arm64), nameof(AdvSimd.Arm64.IsSupported)).GetGetMethod()!);
        IL.Emit(OpCodes.Brfalse, slow);
        IL.MarkLabel(fused);
        var magnitude = IL.DeclareLocal(_ctx.Types.Double);
        IL.Emit(OpCodes.Ldloc, dividend);
        IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(typeof(Math), nameof(Math.Abs), _ctx.Types.Double));
        IL.Emit(OpCodes.Stloc, magnitude);
        IL.Emit(OpCodes.Ldloc, magnitude);
        IL.Emit(OpCodes.Ldc_R8, 1d / modulus);
        IL.Emit(OpCodes.Mul);
        IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(typeof(Math), nameof(Math.Truncate), _ctx.Types.Double));
        IL.Emit(OpCodes.Neg);
        IL.Emit(OpCodes.Ldc_R8, modulus);
        IL.Emit(OpCodes.Ldloc, magnitude);
        IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(typeof(Math), nameof(Math.FusedMultiplyAdd),
            _ctx.Types.Double, _ctx.Types.Double, _ctx.Types.Double));
        IL.Emit(OpCodes.Stloc, residual);

        // The FMA rounds (magnitude - q * modulus) only once. At magnitudes
        // >= 2^52 all three operands are integers; any residual in [0, modulus)
        // is exactly representable. An out-of-range integer cannot round into that interval.
        // Below 2^52, q * modulus <= 2 * magnitude, so the absolute residual
        // is at most magnitude and is an exact multiple of its ULP (q=0 below 1).
        // A residual outside the interval means the estimated quotient was wrong.
        IL.Emit(OpCodes.Ldloc, residual);
        IL.Emit(OpCodes.Ldc_R8, 0d);
        IL.Emit(OpCodes.Blt_Un, slow);
        IL.Emit(OpCodes.Ldloc, residual);
        IL.Emit(OpCodes.Ldc_R8, modulus);
        IL.Emit(OpCodes.Bge, slow);
        IL.Emit(OpCodes.Ldloc, residual);
        IL.Emit(OpCodes.Ldloc, dividend);
        IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(typeof(Math), nameof(Math.CopySign),
            _ctx.Types.Double, _ctx.Types.Double));
        IL.Emit(OpCodes.Br, end);

        IL.MarkLabel(slow);
        IL.Emit(OpCodes.Ldloc, dividend);
        if (actualDivisor == null) IL.Emit(OpCodes.Ldc_R8, modulus);
        else IL.Emit(OpCodes.Ldloc, actualDivisor);
        IL.Emit(OpCodes.Rem);
        IL.MarkLabel(end);
        SetStackType(StackType.Double);
        return true;
    }

    /// <summary>
    /// #928: emits <c>counter % integerLiteral</c> as a native int64 <c>rem</c> followed by
    /// <c>conv.r8</c>, replacing the per-iteration FP <c>fmod</c> (the dominant write-kernel cost).
    /// The left operand must be an integer-counter expression (the counter, or counter ± int literal)
    /// and the right a non-zero integer literal. C# <c>long %</c> and JS <c>%</c> are both truncated
    /// (result takes the dividend's sign), so this is bit-identical to the double computation for every
    /// <c>|dividend| ≤ 2^53</c> — the same range the int-counter representation already accepts. Divisor
    /// 0 is left to the double path (<c>fmod(x,0)=NaN</c>), so no <c>DivideByZeroException</c> is risked.
    /// Returns false (emitting nothing) when the shape does not qualify.
    /// </summary>
    private bool TryEmitIntegerCounterModulo(Expr.Binary b)
    {
        if (!ForLoopAnalyzer.IntegerModuloEnabled) return false;
        if (!TryGetIntLiteralValue(b.Right, out long divisor) || divisor == 0) return false;
        if (!TryEmitIntegerCounterValueI8(b.Left)) return false;
        IL.Emit(OpCodes.Ldc_I8, divisor);
        IL.Emit(OpCodes.Rem);
        IL.Emit(OpCodes.Conv_R8);
        return true;
    }

    /// <summary>
    /// Emits an integer-counter expression as a native <c>Int64</c> (no <c>conv.r8</c>): the counter
    /// <c>i</c>, or <c>i ± intLiteral</c> / <c>intLiteral + i</c>. Companion to
    /// <see cref="TryEmitIntegerCounterIndexI4"/> but leaves the value as Int64 on the stack. Returns
    /// false (emitting nothing) when the shape is not a recognized integer-counter expression.
    /// </summary>
    private bool TryEmitIntegerCounterValueI8(Expr e)
    {
        switch (e)
        {
            case Expr.Grouping grouping:
                return TryEmitIntegerCounterValueI8(grouping.Expression);

            case Expr.Variable v when IsIntegerCounterLocal(v.Name.Lexeme):
                IL.Emit(OpCodes.Ldloc, _ctx.Locals.GetLocal(v.Name.Lexeme)!);
                return true;

            case Expr.Binary { Operator.Type: TokenType.PLUS or TokenType.MINUS } bb
                when bb.Left is Expr.Variable lv && IsIntegerCounterLocal(lv.Name.Lexeme)
                     && TryGetIntLiteralValue(bb.Right, out long k):
                IL.Emit(OpCodes.Ldloc, _ctx.Locals.GetLocal(lv.Name.Lexeme)!);
                IL.Emit(OpCodes.Ldc_I8, k);
                IL.Emit(bb.Operator.Type == TokenType.PLUS ? OpCodes.Add : OpCodes.Sub);
                return true;

            case Expr.Binary { Operator.Type: TokenType.PLUS } b2
                when b2.Right is Expr.Variable rv && IsIntegerCounterLocal(rv.Name.Lexeme)
                     && TryGetIntLiteralValue(b2.Left, out long k2):
                IL.Emit(OpCodes.Ldc_I8, k2);
                IL.Emit(OpCodes.Ldloc, _ctx.Locals.GetLocal(rv.Name.Lexeme)!);
                IL.Emit(OpCodes.Add);
                return true;

            case Expr.Binary { Operator.Type: TokenType.PLUS or TokenType.MINUS or TokenType.STAR } b3
                when IsIntegerCounterValueI8(b3.Left)
                     && IsIntegerCounterValueI8(b3.Right):
                _ = TryEmitIntegerCounterValueI8(b3.Left);
                _ = TryEmitIntegerCounterValueI8(b3.Right);
                IL.Emit(b3.Operator.Type switch
                {
                    TokenType.PLUS => OpCodes.Add,
                    TokenType.MINUS => OpCodes.Sub,
                    _ => OpCodes.Mul
                });
                return true;

            case Expr.Binary { Operator.Type: TokenType.PERCENT } modulo
                when ForLoopAnalyzer.IntegerModuloEnabled
                     && TryGetIntLiteralValue(modulo.Right, out long divisor)
                     && divisor != 0
                     && IsIntegerCounterValueI8(modulo.Left):
                _ = TryEmitIntegerCounterValueI8(modulo.Left);
                IL.Emit(OpCodes.Ldc_I8, divisor);
                IL.Emit(OpCodes.Rem);
                return true;
        }
        return false;
    }

    /// <summary>
    /// Reports whether <paramref name="e"/> is one of the pure expressions that
    /// <see cref="TryEmitIntegerCounterValueI8"/> can load from native Int64 storage.
    /// This non-emitting probe keeps callers from partially emitting a fallback.
    /// </summary>
    private bool IsIntegerCounterValueI8(Expr e) => e switch
    {
        Expr.Grouping grouping => IsIntegerCounterValueI8(grouping.Expression),
        Expr.Variable v => IsIntegerCounterLocal(v.Name.Lexeme),
        Expr.Binary { Operator.Type: TokenType.PLUS or TokenType.MINUS } b
            when b.Left is Expr.Variable lv
                 && IsIntegerCounterLocal(lv.Name.Lexeme)
                 && TryGetIntLiteralValue(b.Right, out _) => true,
        Expr.Binary { Operator.Type: TokenType.PLUS } b
            when b.Right is Expr.Variable rv
                 && IsIntegerCounterLocal(rv.Name.Lexeme)
                 && TryGetIntLiteralValue(b.Left, out _) => true,
        Expr.Binary { Operator.Type: TokenType.PLUS or TokenType.MINUS or TokenType.STAR } b
            when IsIntegerCounterValueI8(b.Left)
                 && IsIntegerCounterValueI8(b.Right) => true,
        Expr.Binary { Operator.Type: TokenType.PERCENT } b
            when ForLoopAnalyzer.IntegerModuloEnabled
                 && TryGetIntLiteralValue(b.Right, out long divisor)
                 && divisor != 0
                 && IsIntegerCounterValueI8(b.Left) => true,
        _ => false
    };

    private bool TryEmitIntegerCounterAssignment(Expr.Assign assignment)
    {
        if (!IsIntegerCounterLocal(assignment.Name.Lexeme)
            || !IsIntegerCounterValueI8(assignment.Value))
        {
            return false;
        }

        _ = TryEmitIntegerCounterValueI8(assignment.Value);
        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Stloc, _ctx.Locals.GetLocal(assignment.Name.Lexeme)!);
        IL.Emit(OpCodes.Conv_R8);
        SetStackType(StackType.Double);
        return true;
    }

    /// <summary>
    /// Native int64 increment for an integer-counter local: <c>i++</c>/<c>i--</c> (postfix) or
    /// <c>++i</c>/<c>--i</c> (prefix). Mutates the slot in place and leaves the postfix-old /
    /// prefix-new value as a double (the numeric expression result). The counter is provably
    /// non-captured (analyzer), so the cell / display-class write-backs of the general path are
    /// unnecessary here.
    /// </summary>
    private void EmitIntegerCounterIncrement(string name, bool isPlus, bool postfix)
    {
        var local = _ctx.Locals.GetLocal(name)!;
        IL.Emit(OpCodes.Ldloc, local);
        if (postfix)
        {
            IL.Emit(OpCodes.Dup);                            // old, old
            IL.Emit(OpCodes.Ldc_I8, 1L);
            IL.Emit(isPlus ? OpCodes.Add : OpCodes.Sub);     // old, new
            IL.Emit(OpCodes.Stloc, local);                   // old
        }
        else
        {
            IL.Emit(OpCodes.Ldc_I8, 1L);
            IL.Emit(isPlus ? OpCodes.Add : OpCodes.Sub);     // new
            IL.Emit(OpCodes.Dup);                            // new, new
            IL.Emit(OpCodes.Stloc, local);                   // new
        }
        IL.Emit(OpCodes.Conv_R8);
        SetStackType(StackType.Double);
    }

    /// <summary>
    /// Stores an incremented numeric value into the named local/parameter, walking the storage ladder
    /// (per-iteration binding cell #650 → function display class #674/#321 → own/ancestor scope display class →
    /// entry-point display class → IL local / captured display-class field / top-level static). Shared by
    /// <see cref="EmitPrefixIncrement"/> and <see cref="EmitPostfixIncrement"/>, which walked byte-identical
    /// copies of this ~8-rung ladder that repeatedly had to be kept in sync (#1127).
    /// </summary>
    /// <remarks>
    /// Precondition — the evaluation stack holds <c>[result, valueToStore]</c> (result underneath):
    /// <paramref name="isTypedDouble"/> is true when the target is a double-typed IL local, so
    /// <c>valueToStore</c> arrives as an unboxed double (stored unboxed to the local, boxed for the
    /// object-typed field/static rungs) — otherwise it arrives already boxed;
    /// <paramref name="resultIsUnboxedDouble"/> is true when <c>result</c> is still an unboxed double
    /// (the prefix new value for a typed-double local, or the postfix original value, which is dup'd
    /// before boxing). The early-exit storage rungs box that result and report <c>Unknown</c>; the
    /// fall-through IL-local / static rungs leave it unboxed for lazy boxing and report
    /// <see cref="StackType.Double"/>.
    /// </remarks>
    private void EmitStoreIncrementedVariable(string name, bool isTypedDouble, bool resultIsUnboxedDouble)
    {
        if (_ctx.HasLoopBodyBindingAccess(name))
        {
            if (isTypedDouble) IL.Emit(OpCodes.Box, _ctx.Types.Double);
            _resolver.TryStoreVariable(name);
            if (resultIsUnboxedDouble) IL.Emit(OpCodes.Box, _ctx.Types.Double);
            SetStackUnknown();
            return;
        }
        if (TryGetClassDefinitionCaptureSlot(name, out _))
        {
            if (isTypedDouble) IL.Emit(OpCodes.Box, _ctx.Types.Double);
            TryEmitStoreClassDefinitionCapture(name);
            if (resultIsUnboxedDouble) IL.Emit(OpCodes.Box, _ctx.Types.Double);
            SetStackUnknown();
            return;
        }
        // Per-iteration loop-binding cell (#650): write the new value through the StrongBox so closures
        // that captured this iteration's cell observe it.
        if (_ctx.CellBindingLocals.TryGetValue(name, out var cell))
        {
            if (isTypedDouble) IL.Emit(OpCodes.Box, _ctx.Types.Double);
            var cellTemp = IL.DeclareLocal(_ctx.Types.Object);
            IL.Emit(OpCodes.Stloc, cellTemp);
            IL.Emit(OpCodes.Ldloc, cell);
            IL.Emit(OpCodes.Ldloc, cellTemp);
            IL.Emit(OpCodes.Stfld, _ctx.Types.StrongBoxOfObjectValueField);
            if (resultIsUnboxedDouble) IL.Emit(OpCodes.Box, _ctx.Types.Double);
            SetStackUnknown();
            return;
        }

        // Check function display class first (before regular locals).
        // #838: remap a write-captured block-scope shadow to its renamed DC storage key in an arrow body.
        var incDCName = _ctx.ResolveFunctionDCFieldName(name);
        if (_ctx.CapturedFunctionLocals?.Contains(incDCName) == true &&
            _ctx.FunctionDisplayClassFields?.TryGetValue(incDCName, out var funcDCField) == true)
        {
            bool numericField = funcDCField.FieldType == _ctx.Types.Double;
            if (isTypedDouble && !numericField) IL.Emit(OpCodes.Box, _ctx.Types.Double);
            var temp = IL.DeclareLocal(funcDCField.FieldType);
            IL.Emit(OpCodes.Stloc, temp);
            if (_ctx.FunctionDisplayClassLocal != null)
            {
                IL.Emit(OpCodes.Ldloc, _ctx.FunctionDisplayClassLocal);
            }
            else if (_ctx.CurrentArrowFunctionDCField != null)
            {
                IL.Emit(OpCodes.Ldarg_0);
                IL.Emit(OpCodes.Ldfld, _ctx.CurrentArrowFunctionDCField);
            }
            IL.Emit(OpCodes.Ldloc, temp);
            IL.Emit(OpCodes.Stfld, funcDCField);
            // Captured PARAMETER of this function: also sync the arg slot — reads resolve parameters
            // before the DC, so a DC-only store leaves later same-body reads seeing the stale arg (#321).
            if (_ctx.FunctionDisplayClassLocal != null &&
                _ctx.TryGetParameter(name, out var funcParamSync))
            {
                IL.Emit(OpCodes.Ldloc, temp);
                _ctx.EmitConvertForParamSlot(IL, name);
                IL.Emit(OpCodes.Starg, funcParamSync);
            }
            if (resultIsUnboxedDouble && !numericField) IL.Emit(OpCodes.Box, _ctx.Types.Double);
            if (numericField)
                SetStackType(StackType.Double);
            else
                SetStackUnknown();
            return;
        }

        // Check arrow scope display class (captured arrow-local vars).
        if (_ctx.CapturedArrowLocals?.Contains(name) == true &&
            _ctx.ArrowScopeDisplayClassFields?.TryGetValue(name, out var arrowDCField) == true)
        {
            if (isTypedDouble) IL.Emit(OpCodes.Box, _ctx.Types.Double);
            var temp = IL.DeclareLocal(_ctx.Types.Object);
            IL.Emit(OpCodes.Stloc, temp);
            if (_ctx.ArrowScopeDisplayClassLocal != null)
            {
                IL.Emit(OpCodes.Ldloc, _ctx.ArrowScopeDisplayClassLocal);
            }
            else if (_ctx.CurrentArrowScopeDCField != null)
            {
                IL.Emit(OpCodes.Ldarg_0);
                IL.Emit(OpCodes.Ldfld, _ctx.CurrentArrowScopeDCField);
            }
            IL.Emit(OpCodes.Ldloc, temp);
            IL.Emit(OpCodes.Stfld, arrowDCField);
            // Captured PARAMETER of this arrow: also sync the arg slot (#321).
            if (_ctx.ArrowScopeDisplayClassLocal != null &&
                _ctx.TryGetParameter(name, out var arrowParamSync))
            {
                IL.Emit(OpCodes.Ldloc, temp);
                _ctx.EmitConvertForParamSlot(IL, name);
                IL.Emit(OpCodes.Starg, arrowParamSync);
            }
            if (resultIsUnboxedDouble) IL.Emit(OpCodes.Box, _ctx.Types.Double);
            SetStackUnknown();
            return;
        }

        // Ancestor scope captures use the same live storage and lexical guards as
        // ordinary assignment, including captures from multiple ancestor scopes.
        // Nested locals and parameters take precedence on the matching read path.
        if (_ctx.Locals.GetNestedScopeLocal(name) == null &&
            !_ctx.TryGetParameter(name, out _) &&
            ((_ctx.ParentArrowCapturedLocals?.Contains(name) == true &&
             _ctx.ParentArrowScopeDisplayClassFields?.ContainsKey(name) == true &&
             _ctx.CurrentArrowScopeDCField != null) ||
             _ctx.ExtraArrowScopeBindings?.ContainsKey(name) == true))
        {
            if (isTypedDouble) IL.Emit(OpCodes.Box, _ctx.Types.Double);
            _resolver.TryStoreVariable(name);
            if (resultIsUnboxedDouble) IL.Emit(OpCodes.Box, _ctx.Types.Double);
            SetStackUnknown();
            return;
        }

        // Check entry-point display class (captured top-level vars). #1222: an in-scope
        // local declared in a NESTED scope is a block-scoped shadow of the module-level
        // binding (module bindings never declare locals) — let it fall through to the
        // local store below instead of clobbering the outer binding's DC field.
        if (_ctx.CapturedTopLevelVars?.Contains(name) == true &&
            _ctx.EntryPointDisplayClassFields?.TryGetValue(name, out var entryPointField) == true &&
            !_ctx.TryGetParameter(name, out _) &&
            _ctx.Locals.GetNestedScopeLocal(name) == null)
        {
            if (isTypedDouble) IL.Emit(OpCodes.Box, _ctx.Types.Double);
            var temp = IL.DeclareLocal(_ctx.Types.Object);
            IL.Emit(OpCodes.Stloc, temp);
            if (_ctx.EntryPointDisplayClassLocal != null)
            {
                IL.Emit(OpCodes.Ldloc, _ctx.EntryPointDisplayClassLocal);
            }
            else if (_ctx.CurrentArrowEntryPointDCField != null)
            {
                IL.Emit(OpCodes.Ldarg_0);
                IL.Emit(OpCodes.Ldfld, _ctx.CurrentArrowEntryPointDCField);
            }
            else if (_ctx.EntryPointDisplayClassStaticField != null)
            {
                IL.Emit(OpCodes.Ldsfld, _ctx.EntryPointDisplayClassStaticField);
            }
            IL.Emit(OpCodes.Ldloc, temp);
            IL.Emit(OpCodes.Stfld, entryPointField);
            if (resultIsUnboxedDouble) IL.Emit(OpCodes.Box, _ctx.Types.Double);
            SetStackUnknown();
            return;
        }

        // Fall-through storage: an IL local (typed double stored unboxed), a captured display-class
        // field, or a top-level static. The result is left on the stack unboxed for lazy boxing.
        var nestedLocal = _ctx.Locals.GetNestedScopeLocal(name);
        if (nestedLocal != null)
        {
            IL.Emit(OpCodes.Stloc, nestedLocal);
        }
        else if (_ctx.TryGetParameter(name, out var parameterIndex))
        {
            // Update expressions on parameters must consume the duplicated
            // value-to-store and write it back to the argument slot. Omitting
            // this rung left an extra value on the evaluation stack (invalid
            // IL at return sites) and made ++arg observe the original value.
            _ctx.EmitConvertForParamSlot(IL, name);
            IL.Emit(OpCodes.Starg, parameterIndex);
        }
        else if (_ctx.Locals.GetLocal(name) is { } local)
        {
            IL.Emit(OpCodes.Stloc, local);
        }
        else if (_ctx.CapturedFields?.TryGetValue(name, out var capturedField) == true)
        {
            // Store to captured field (always boxed): need to use temp pattern.
            if (isTypedDouble) IL.Emit(OpCodes.Box, _ctx.Types.Double);
            var temp = IL.DeclareLocal(_ctx.Types.Object);
            IL.Emit(OpCodes.Stloc, temp);
            // Per-iteration cell capture (#650): write through the shared StrongBox.
            if (_ctx.CellCapturedFieldNames?.Contains(name) == true)
            {
                IL.Emit(OpCodes.Ldarg_0);
                IL.Emit(OpCodes.Ldfld, capturedField);
                IL.Emit(OpCodes.Castclass, _ctx.Types.StrongBoxOfObject);
                IL.Emit(OpCodes.Ldloc, temp);
                IL.Emit(OpCodes.Stfld, _ctx.Types.StrongBoxOfObjectValueField);
            }
            else
            {
                IL.Emit(OpCodes.Ldarg_0); // display class instance
                IL.Emit(OpCodes.Ldloc, temp);
                IL.Emit(OpCodes.Stfld, capturedField);
            }
        }
        else if (_ctx.TopLevelStaticVars?.TryGetValue(name, out var topLevelField) == true)
        {
            // Top-level static fields are always boxed.
            if (isTypedDouble) IL.Emit(OpCodes.Box, _ctx.Types.Double);
            IL.Emit(OpCodes.Stsfld, topLevelField);
        }
        else
        {
            // The preceding read resolved this identifier through the global
            // object (and already rejected an absent binding). Consume only the
            // pending store value, retaining the prefix/postfix result beneath it.
            if (isTypedDouble) IL.Emit(OpCodes.Box, _ctx.Types.Double);
            var value = IL.DeclareLocal(_ctx.Types.Object);
            IL.Emit(OpCodes.Stloc, value);
            IL.Emit(OpCodes.Ldstr, name);
            IL.Emit(OpCodes.Ldloc, value);
            EmitGlobalPropertyStore();
        }

        // Result is on the stack; keep an unboxed double as-is for lazy boxing by consumers.
        if (resultIsUnboxedDouble)
            SetStackType(StackType.Double);
        else
            SetStackUnknown();
    }

    protected override void EmitPrefixIncrement(Expr.PrefixIncrement pi)
    {
        if (TryEmitEvalVariableUpdate(pi.Operand, pi.Operator.Type, prefix: true)) return;
        if (pi.Operand is Expr.GetPrivate privateField)
        {
            EmitPrivateIncrement(privateField, pi.Operator.Type, isPrefix: true);
            return;
        }

        if (TryEmitExternalIncrement(
                pi.Operand, pi.Operator.Type, isPrefix: true))
            return;

        if (pi.Operand is Expr.Variable v)
        {
            // Integer loop-counter prototype (#928): native int64 increment, no double/box round trip.
            if (IsIntegerCounterLocal(v.Name.Lexeme))
            {
                EmitIntegerCounterIncrement(v.Name.Lexeme, isPlus: pi.Operator.Type == TokenType.PLUS_PLUS, postfix: false);
                return;
            }

            // Update expressions use ToNumeric, so a BigInt operand remains
            // BigInt and adds/subtracts 1n. The ordinary path below unboxes to
            // double and therefore cannot consume boxed BigInteger values.
            if (IsBigIntExpr(pi.Operand))
            {
                EmitVariable(v);
                IL.Emit(OpCodes.Call, _ctx.Types.GetProperty(_ctx.Types.BigInteger, "One")!.GetGetMethod()!);
                IL.Emit(OpCodes.Box, _ctx.Types.BigInteger);
                IL.Emit(OpCodes.Call, pi.Operator.Type == TokenType.PLUS_PLUS
                    ? _ctx.Runtime!.BigInt.RequireImplementation().Add
                    : _ctx.Runtime!.BigInt.RequireImplementation().Subtract);
                IL.Emit(OpCodes.Dup);
                EmitStoreIncrementedVariable(v.Name.Lexeme, isTypedDouble: false,
                    resultIsUnboxedDouble: false);
                return;
            }

            // Check if this is a typed double local
            var localType = _ctx.Locals.GetLocalType(v.Name.Lexeme);
            bool isTypedDouble = localType != null && _ctx.Types.IsDouble(localType);
            string prefixDCName = _ctx.ResolveFunctionDCFieldName(v.Name.Lexeme);
            if (!isTypedDouble && !_ctx.HasLoopBodyBindingAccess(v.Name.Lexeme) &&
                _ctx.FunctionDisplayClassFields?.TryGetValue(prefixDCName, out var prefixDCField) == true)
                isTypedDouble = prefixDCField.FieldType == _ctx.Types.Double;

            if (!isTypedDouble)
            {
                EmitVariable(v);
                EmitBoxIfNeeded(v);
                IL.Emit(pi.Operator.Type == TokenType.PLUS_PLUS
                    ? OpCodes.Ldc_I4_1
                    : OpCodes.Ldc_I4_0);
                IL.Emit(OpCodes.Call, _ctx.Runtime!.Operators.UpdateNumeric);
                IL.Emit(OpCodes.Dup);
                EmitStoreIncrementedVariable(v.Name.Lexeme, isTypedDouble: false,
                    resultIsUnboxedDouble: false);
                return;
            }

            EmitVariable(v);

            // Only unbox if not already an unboxed double
            if (_stackType != StackType.Double)
            {
                EmitUnboxToDouble();
            }

            if (pi.Operator.Type == TokenType.PLUS_PLUS)
            {
                IL.Emit(OpCodes.Ldc_R8, 1.0);
                IL.Emit(OpCodes.Add);
            }
            else
            {
                IL.Emit(OpCodes.Ldc_R8, 1.0);
                IL.Emit(OpCodes.Sub);
            }

            // Duplicate for expression result, then store
            // For typed double locals, duplicate unboxed, store unboxed, then box the duplicate for result
            if (isTypedDouble)
            {
                IL.Emit(OpCodes.Dup); // Duplicate unboxed value
            }
            else
            {
                IL.Emit(OpCodes.Box, _ctx.Types.Double);
                IL.Emit(OpCodes.Dup);
            }

            EmitStoreIncrementedVariable(v.Name.Lexeme, isTypedDouble, resultIsUnboxedDouble: isTypedDouble);
            return;
        }

        if (pi.Operand is Expr.Get get)
        {
            // Static field fast path: ++this.staticField inside a static method/block
            if (TryResolveStaticThisField(get, out _, out var staticFieldPre))
            {
                IL.Emit(OpCodes.Ldsfld, staticFieldPre);
                var rawValue = IL.DeclareLocal(_ctx.Types.Object);
                IL.Emit(OpCodes.Stloc, rawValue);
                EmitNumericUpdate(rawValue, pi.Operator.Type == TokenType.PLUS_PLUS,
                    out _, out var newValue);
                IL.Emit(OpCodes.Ldloc, newValue);
                IL.Emit(OpCodes.Stsfld, staticFieldPre);
                IL.Emit(OpCodes.Ldloc, newValue);
                SetStackUnknown();
                return;
            }

            // Static data field via `Class.field` (own or inherited) — bind to the field / PDS shadow
            // so the increment lands on the same storage the static-typed read consults (#339).
            if (TryEmitStaticFieldIncrement(get, pi.Operator.Type == TokenType.PLUS_PLUS, isPrefix: true))
                return;

            // Prefix increment on property: ++obj.prop
            EmitIncrementProperty(get, pi.Operator.Type == TokenType.PLUS_PLUS, isPrefix: true);
            return;
        }

        if (pi.Operand is Expr.GetIndex gi)
        {
            // Prefix increment on array index: ++arr[i]
            EmitIncrementIndex(gi, pi.Operator.Type == TokenType.PLUS_PLUS, isPrefix: true);
            return;
        }
    }

    /// <summary>
    /// Shared read→±1→write lowering for <c>++</c>/<c>--</c> on a property (<c>obj.prop</c>).
    /// <paramref name="isPrefix"/> selects the expression result — the new value (prefix) or a
    /// saved copy of the old value (postfix). Local declaration order (postfix: old before new)
    /// and box points match the previous per-arm copies exactly.
    /// </summary>
    private void EmitIncrementProperty(Expr.Get get, bool isIncrement, bool isPrefix)
    {
        var receiver = SpillBoxed(get.Object);
        IL.Emit(OpCodes.Ldloc, receiver);
        IL.Emit(OpCodes.Ldstr, get.Name.Lexeme);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectRead.Property);
        var rawValue = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, rawValue);
        EmitNumericUpdate(rawValue, isIncrement, out var oldValue, out var newValue);

        // SetProperty(obj, name, newValue)
        IL.Emit(OpCodes.Ldloc, receiver);
        IL.Emit(OpCodes.Ldstr, get.Name.Lexeme);
        IL.Emit(OpCodes.Ldloc, newValue);
        EmitPropertyWrite(indexed: false);
        IL.Emit(OpCodes.Ldloc, isPrefix ? newValue : oldValue);
        SetStackUnknown();
    }

    /// <summary>
    /// Shared read→±1→write lowering for <c>++</c>/<c>--</c> on an index (<c>arr[i]</c>).
    /// Same result seam as <see cref="EmitIncrementProperty"/>.
    /// </summary>
    private void EmitIncrementIndex(Expr.GetIndex gi, bool isIncrement, bool isPrefix)
    {
        var receiver = SpillBoxed(gi.Object);
        var index = SpillBoxed(gi.Index);
        IL.Emit(OpCodes.Ldloc, receiver);
        IL.Emit(OpCodes.Ldloc, index);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectRead.Index);
        var rawValue = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, rawValue);
        EmitNumericUpdate(rawValue, isIncrement, out var oldValue, out var newValue);

        // SetIndex(obj, index, newValue)
        IL.Emit(OpCodes.Ldloc, receiver);
        IL.Emit(OpCodes.Ldloc, index);
        IL.Emit(OpCodes.Ldloc, newValue);
        EmitPropertyWrite(indexed: true);
        IL.Emit(OpCodes.Ldloc, isPrefix ? newValue : oldValue);
        SetStackUnknown();
    }

    protected override void EmitPostfixIncrement(Expr.PostfixIncrement pi)
    {
        if (TryEmitEvalVariableUpdate(pi.Operand, pi.Operator.Type, prefix: false)) return;
        if (pi.Operand is Expr.GetPrivate privateField)
        {
            EmitPrivateIncrement(privateField, pi.Operator.Type, isPrefix: false);
            return;
        }

        if (TryEmitExternalIncrement(
                pi.Operand, pi.Operator.Type, isPrefix: false))
            return;

        if (pi.Operand is Expr.Variable v)
        {
            // Integer loop-counter prototype (#928): native int64 increment, no double/box round trip.
            if (IsIntegerCounterLocal(v.Name.Lexeme))
            {
                EmitIntegerCounterIncrement(v.Name.Lexeme, isPlus: pi.Operator.Type == TokenType.PLUS_PLUS, postfix: true);
                return;
            }

            if (IsBigIntExpr(pi.Operand))
            {
                EmitVariable(v);
                IL.Emit(OpCodes.Dup); // postfix expression keeps the old BigInt
                IL.Emit(OpCodes.Call, _ctx.Types.GetProperty(_ctx.Types.BigInteger, "One")!.GetGetMethod()!);
                IL.Emit(OpCodes.Box, _ctx.Types.BigInteger);
                IL.Emit(OpCodes.Call, pi.Operator.Type == TokenType.PLUS_PLUS
                    ? _ctx.Runtime!.BigInt.RequireImplementation().Add
                    : _ctx.Runtime!.BigInt.RequireImplementation().Subtract);
                EmitStoreIncrementedVariable(v.Name.Lexeme, isTypedDouble: false,
                    resultIsUnboxedDouble: false);
                return;
            }

            // Check if this is a typed double local
            var localType = _ctx.Locals.GetLocalType(v.Name.Lexeme);
            bool isTypedDouble = localType != null && _ctx.Types.IsDouble(localType);
            string postfixDCName = _ctx.ResolveFunctionDCFieldName(v.Name.Lexeme);
            if (!isTypedDouble && !_ctx.HasLoopBodyBindingAccess(v.Name.Lexeme) &&
                _ctx.FunctionDisplayClassFields?.TryGetValue(postfixDCName, out var postfixDCField) == true)
                isTypedDouble = postfixDCField.FieldType == _ctx.Types.Double;

            if (!isTypedDouble)
            {
                EmitVariable(v);
                EmitBoxIfNeeded(v);
                var rawValue = IL.DeclareLocal(_ctx.Types.Object);
                IL.Emit(OpCodes.Stloc, rawValue);
                EmitNumericUpdate(rawValue,
                    pi.Operator.Type == TokenType.PLUS_PLUS,
                    out var oldNumeric, out var newNumeric);
                IL.Emit(OpCodes.Ldloc, oldNumeric);
                IL.Emit(OpCodes.Ldloc, newNumeric);
                EmitStoreIncrementedVariable(v.Name.Lexeme, isTypedDouble: false,
                    resultIsUnboxedDouble: false);
                return;
            }

            EmitVariable(v);

            // Only unbox if not already an unboxed double
            if (_stackType != StackType.Double)
            {
                EmitUnboxToDouble();
            }
            IL.Emit(OpCodes.Dup); // Keep original value

            if (pi.Operator.Type == TokenType.PLUS_PLUS)
            {
                IL.Emit(OpCodes.Ldc_R8, 1.0);
                IL.Emit(OpCodes.Add);
            }
            else
            {
                IL.Emit(OpCodes.Ldc_R8, 1.0);
                IL.Emit(OpCodes.Sub);
            }

            // Box only if storing to a non-typed location
            if (!isTypedDouble)
            {
                IL.Emit(OpCodes.Box, _ctx.Types.Double);
            }

            EmitStoreIncrementedVariable(v.Name.Lexeme, isTypedDouble, resultIsUnboxedDouble: true);
            return;
        }

        if (pi.Operand is Expr.Get get)
        {
            // Static field fast path: this.staticField++ inside a static method/block
            if (TryResolveStaticThisField(get, out _, out var staticFieldPost))
            {
                IL.Emit(OpCodes.Ldsfld, staticFieldPost);
                var rawValue = IL.DeclareLocal(_ctx.Types.Object);
                IL.Emit(OpCodes.Stloc, rawValue);
                EmitNumericUpdate(rawValue, pi.Operator.Type == TokenType.PLUS_PLUS,
                    out var oldValueStatic, out var newValueStatic);
                IL.Emit(OpCodes.Ldloc, newValueStatic);
                IL.Emit(OpCodes.Stsfld, staticFieldPost);

                IL.Emit(OpCodes.Ldloc, oldValueStatic);
                SetStackUnknown();
                return;
            }

            // Static data field via `Class.field` (own or inherited) — bind to the field / PDS shadow
            // so the increment lands on the same storage the static-typed read consults (#339).
            if (TryEmitStaticFieldIncrement(get, pi.Operator.Type == TokenType.PLUS_PLUS, isPrefix: false))
                return;

            // Postfix increment on property: obj.prop++
            EmitIncrementProperty(get, pi.Operator.Type == TokenType.PLUS_PLUS, isPrefix: false);
            return;
        }

        if (pi.Operand is Expr.GetIndex gi)
        {
            // Postfix increment on array index: arr[i]++
            EmitIncrementIndex(gi, pi.Operator.Type == TokenType.PLUS_PLUS, isPrefix: false);
            return;
        }
    }

    private bool TryEmitExternalIncrement(
        Expr operand,
        TokenType token,
        bool isPrefix)
    {
        if (!TryResolveExternalReceiverType(operand, out var operandType))
        {
            return false;
        }

        var methods = DotNetOperatorResolver.GetIncrementCandidates(token, operandType);
        if (methods.Length == 0)
            return false;
        var arguments = new List<Expr> { operand };
        var resolver = new ExternalMethodResolver(_ctx.TypeMap, _ctx.Types);
        var candidate = resolver.ResolveMethod(methods, arguments);
        var method = (System.Reflection.MethodInfo)candidate.Method;

        if (operand is Expr.Get get)
            return TryEmitExternalPropertyIncrement(
                get, operandType, method, isPrefix);
        if (operand is Expr.GetIndex getIndex)
            return TryEmitExternalIndexerIncrement(
                getIndex, operandType, method, isPrefix);
        if (operand is not Expr.Variable variable)
            return false;

        // Preserve the original boxed value for postfix semantics, then invoke the CLR
        // op_Increment/op_Decrement once and write the returned value back to the l-value.
        EmitExpression(operand); RecordExternalInput(operand, method.GetParameters()[0].ParameterType);
        EnsureBoxed();
        var oldValue = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, oldValue);

        IL.Emit(OpCodes.Ldloc, oldValue);
        EmitExternalTypeConversion(method.GetParameters()[0].ParameterType);
        RecordExternalSelection(method, method.ReturnType);
        IL.Emit(OpCodes.Call, _ctx.TypeMapper.ForEmission(method));
        BoxResultIfValueType(method.ReturnType);
        var newValue = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, newValue);

        StoreExternalOperatorVariable(variable.Name.Lexeme, newValue);
        IL.Emit(OpCodes.Ldloc, isPrefix ? newValue : oldValue);
        SetStackUnknown();
        return true;
    }

    private bool TryEmitExternalPropertyCompound(Expr.CompoundSet compound)
    {
        if (!TryResolveExternalReceiverType(compound.Object, out var ownerType) ||
            ownerType.IsValueType ||
            !TryResolveExternalWritableMember(
                ownerType, compound.Name.Lexeme, out var member, out var valueType) ||
            DotNetOperatorResolver.GetBinaryTokenForCompound(
                compound.Operator.Type) is not { } binaryToken ||
            !TryResolveExternalBinaryOperator(
                new Expr.Get(compound.Object, compound.Name),
                valueType,
                compound.Value,
                binaryToken,
                out var method))
        {
            return false;
        }

        var receiver = SpillExternalReceiver(compound.Object);
        var oldValue = EmitExternalMemberRead(receiver, ownerType, member, valueType);
        var newValue = EmitExternalOperatorCall(oldValue, compound.Value, method);
        EmitExternalMemberWrite(receiver, ownerType, member, valueType, newValue);
        IL.Emit(OpCodes.Ldloc, newValue);
        SetStackUnknown();
        return true;
    }

    private bool TryEmitExternalIndexerCompound(Expr.CompoundSetIndex compound)
    {
        if (!TryResolveExternalReceiverType(compound.Object, out var ownerType) ||
            ownerType.IsValueType ||
            DotNetOperatorResolver.GetBinaryTokenForCompound(
                compound.Operator.Type) is not { } binaryToken ||
            !TryResolveExternalWritableIndexer(
                ownerType, compound.Index, out var property, out var getter, out var getterCandidate) ||
            !TryResolveExternalBinaryOperator(
                new Expr.GetIndex(compound.Object, compound.Index),
                property.PropertyType,
                compound.Value,
                binaryToken,
                out var method))
        {
            return false;
        }

        var receiver = SpillExternalReceiver(compound.Object);
        var index = SpillExternalValue(compound.Index);
        var oldValue = EmitExternalIndexerRead(
            receiver, index, ownerType, getter, getterCandidate);
        var newValue = EmitExternalOperatorCall(oldValue, compound.Value, method);
        EmitExternalIndexerWrite(receiver, index, ownerType, property, newValue);
        IL.Emit(OpCodes.Ldloc, newValue);
        SetStackUnknown();
        return true;
    }

    private bool TryEmitExternalPropertyIncrement(
        Expr.Get get,
        Type operandType,
        MethodInfo method,
        bool isPrefix)
    {
        if (!TryResolveExternalReceiverType(get.Object, out var ownerType) ||
            ownerType.IsValueType ||
            !TryResolveExternalWritableMember(
                ownerType, get.Name.Lexeme, out var member, out var valueType) ||
            valueType != operandType ||
            !valueType.IsAssignableFrom(method.ReturnType))
        {
            return false;
        }

        var receiver = SpillExternalReceiver(get.Object);
        var oldValue = EmitExternalMemberRead(receiver, ownerType, member, valueType);
        var newValue = EmitExternalUnaryOperatorCall(oldValue, method);
        EmitExternalMemberWrite(receiver, ownerType, member, valueType, newValue);
        IL.Emit(OpCodes.Ldloc, isPrefix ? newValue : oldValue);
        SetStackUnknown();
        return true;
    }

    private bool TryEmitExternalIndexerIncrement(
        Expr.GetIndex getIndex,
        Type operandType,
        MethodInfo method,
        bool isPrefix)
    {
        if (!TryResolveExternalReceiverType(getIndex.Object, out var ownerType) ||
            ownerType.IsValueType ||
            !TryResolveExternalWritableIndexer(
                ownerType, getIndex.Index, out var property, out var getter, out var getterCandidate) ||
            property.PropertyType != operandType ||
            !property.PropertyType.IsAssignableFrom(method.ReturnType))
        {
            return false;
        }

        var receiver = SpillExternalReceiver(getIndex.Object);
        var index = SpillExternalValue(getIndex.Index);
        var oldValue = EmitExternalIndexerRead(
            receiver, index, ownerType, getter, getterCandidate);
        var newValue = EmitExternalUnaryOperatorCall(oldValue, method);
        EmitExternalIndexerWrite(receiver, index, ownerType, property, newValue);
        IL.Emit(OpCodes.Ldloc, isPrefix ? newValue : oldValue);
        SetStackUnknown();
        return true;
    }

    private bool TryResolveExternalBinaryOperator(
        Expr leftExpression,
        Type leftType,
        Expr rightExpression,
        TokenType token,
        out MethodInfo method)
    {
        Type? rightType = TryResolveExternalReceiverType(
            rightExpression, out var resolvedRight)
            ? resolvedRight
            : null;
        var methods = DotNetOperatorResolver.GetBinaryCandidates(
                token, leftType, rightType)
            .Where(candidate =>
            {
                var parameters = candidate.GetParameters();
                return parameters[0].ParameterType.IsAssignableFrom(leftType) &&
                       leftType.IsAssignableFrom(candidate.ReturnType);
            })
            .ToArray();
        var exactLeft = methods
            .Where(candidate =>
                candidate.GetParameters()[0].ParameterType == leftType)
            .ToArray();
        if (exactLeft.Length > 0)
            methods = exactLeft;
        if (methods.Length == 0)
        {
            method = null!;
            return false;
        }

        var resolver = new ExternalMethodResolver(_ctx.TypeMap, _ctx.Types);
        var candidate = resolver.ResolveMethod(
            methods, [leftExpression, rightExpression]);
        method = (MethodInfo)candidate.Method;
        return true;
    }

    private bool TryResolveExternalWritableMember(
        Type ownerType,
        string jsName,
        out MemberInfo member,
        out Type valueType)
    {
        string pascalName = NamingConventions.ToPascalCase(jsName);
        var property = ManagedDotNetInterop.GetProperty(
                           ownerType, pascalName,
                           BindingFlags.Public | BindingFlags.Instance)
                       ?? ManagedDotNetInterop.GetProperty(
                           ownerType, jsName,
                           BindingFlags.Public | BindingFlags.Instance);
        if (property is { CanRead: true, CanWrite: true } &&
            property.GetIndexParameters().Length == 0 &&
            property.GetGetMethod() != null &&
            property.GetSetMethod() != null &&
            DotNetInteropClassifier.UnsupportedSlotReason(property.PropertyType) == null)
        {
            member = property;
            valueType = property.PropertyType;
            return true;
        }

        var field = ManagedDotNetInterop.GetField(
                        ownerType, pascalName,
                        BindingFlags.Public | BindingFlags.Instance)
                    ?? ManagedDotNetInterop.GetField(
                        ownerType, jsName,
                        BindingFlags.Public | BindingFlags.Instance);
        if (field is { IsInitOnly: false, IsLiteral: false } &&
            DotNetInteropClassifier.UnsupportedSlotReason(field.FieldType) == null)
        {
            member = field;
            valueType = field.FieldType;
            return true;
        }

        member = null!;
        valueType = null!;
        return false;
    }

    private bool TryResolveExternalWritableIndexer(
        Type ownerType,
        Expr indexExpression,
        out PropertyInfo property,
        out MethodInfo getter,
        out MethodCandidate getterCandidate)
    {
        var properties = ManagedDotNetInterop.GetProperties(
                ownerType, BindingFlags.Public | BindingFlags.Instance)
            .Where(candidate =>
                candidate.CanRead &&
                candidate.CanWrite &&
                candidate.GetGetMethod() != null &&
                candidate.GetSetMethod() != null &&
                candidate.GetIndexParameters().Length == 1 &&
                DotNetInteropClassifier.UnsupportedSlotReason(candidate.PropertyType) == null &&
                DotNetInteropClassifier.UnsupportedSlotReason(
                    candidate.GetIndexParameters()[0].ParameterType) == null)
            .ToArray();
        if (properties.Length == 0)
        {
            property = null!;
            getter = null!;
            getterCandidate = default;
            return false;
        }

        var getters = properties.Select(candidate => candidate.GetGetMethod()!).ToArray();
        var resolver = new ExternalMethodResolver(_ctx.TypeMap, _ctx.Types);
        getterCandidate = resolver.ResolveMethod(getters, [indexExpression]);
        var resolvedGetter = (MethodInfo)getterCandidate.Method;
        getter = resolvedGetter;
        property = properties.First(candidate => candidate.GetGetMethod() == resolvedGetter);
        return true;
    }

    private LocalBuilder SpillExternalReceiver(Expr receiver)
    {
        EmitExpression(receiver);
        EnsureBoxed();
        var local = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, local);
        return local;
    }

    private LocalBuilder SpillExternalValue(Expr value)
    {
        EmitExpression(value);
        EnsureBoxed();
        var local = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, local);
        return local;
    }

    private LocalBuilder EmitExternalMemberRead(
        LocalBuilder receiver,
        Type ownerType,
        MemberInfo member,
        Type valueType)
    {
        IL.Emit(OpCodes.Ldloc, receiver);
        IL.Emit(OpCodes.Castclass, ownerType);
        switch (member)
        {
            case PropertyInfo property:
                IL.Emit(OpCodes.Callvirt, _ctx.TypeMapper.ForEmission(property.GetGetMethod()!));
                break;
            case FieldInfo field:
                IL.Emit(OpCodes.Ldfld, _ctx.TypeMapper.ForEmission(field));
                break;
        }
        BoxResultIfValueType(valueType);
        var oldValue = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, oldValue);
        return oldValue;
    }

    private void EmitExternalMemberWrite(
        LocalBuilder receiver,
        Type ownerType,
        MemberInfo member,
        Type valueType,
        LocalBuilder value)
    {
        IL.Emit(OpCodes.Ldloc, receiver);
        IL.Emit(OpCodes.Castclass, ownerType);
        IL.Emit(OpCodes.Ldloc, value);
        EmitExternalTypeConversion(valueType);
        switch (member)
        {
            case PropertyInfo property:
                IL.Emit(OpCodes.Callvirt, _ctx.TypeMapper.ForEmission(property.GetSetMethod()!));
                break;
            case FieldInfo field:
                IL.Emit(OpCodes.Stfld, _ctx.TypeMapper.ForEmission(field));
                break;
        }
    }

    private LocalBuilder EmitExternalIndexerRead(
        LocalBuilder receiver,
        LocalBuilder index,
        Type ownerType,
        MethodInfo getter,
        MethodCandidate getterCandidate)
    {
        IL.Emit(OpCodes.Ldloc, receiver);
        IL.Emit(OpCodes.Castclass, ownerType);
        IL.Emit(OpCodes.Ldloc, index);
        EmitExternalTypeConversion(getter.GetParameters()[0].ParameterType);
        IL.Emit(OpCodes.Callvirt, _ctx.TypeMapper.ForEmission(getter));
        BoxResultIfValueType(getter.ReturnType);
        var oldValue = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, oldValue);
        return oldValue;
    }

    private void EmitExternalIndexerWrite(
        LocalBuilder receiver,
        LocalBuilder index,
        Type ownerType,
        PropertyInfo property,
        LocalBuilder value)
    {
        var setter = property.GetSetMethod()!;
        var parameters = setter.GetParameters();
        IL.Emit(OpCodes.Ldloc, receiver);
        IL.Emit(OpCodes.Castclass, ownerType);
        IL.Emit(OpCodes.Ldloc, index);
        EmitExternalTypeConversion(parameters[0].ParameterType);
        IL.Emit(OpCodes.Ldloc, value);
        EmitExternalTypeConversion(parameters[1].ParameterType);
        IL.Emit(OpCodes.Callvirt, _ctx.TypeMapper.ForEmission(setter));
    }

    private LocalBuilder EmitExternalOperatorCall(
        LocalBuilder oldValue,
        Expr rightExpression,
        MethodInfo method)
    {
        _ctx.NativeClrAdmission?.RefuseUnclassifiedInput(CurrentSourceExpression);
        var parameters = method.GetParameters();
        IL.Emit(OpCodes.Ldloc, oldValue);
        EmitExternalTypeConversion(parameters[0].ParameterType);
        EmitExpression(rightExpression);
        EmitExternalTypeConversion(parameters[1].ParameterType);
        RecordExternalSelection(method, method.ReturnType);
        IL.Emit(OpCodes.Call, _ctx.TypeMapper.ForEmission(method));
        BoxResultIfValueType(method.ReturnType);
        var newValue = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, newValue);
        return newValue;
    }

    private LocalBuilder EmitExternalUnaryOperatorCall(
        LocalBuilder oldValue,
        MethodInfo method)
    {
        _ctx.NativeClrAdmission?.RefuseUnclassifiedInput(CurrentSourceExpression);
        IL.Emit(OpCodes.Ldloc, oldValue);
        EmitExternalTypeConversion(method.GetParameters()[0].ParameterType);
        RecordExternalSelection(method, method.ReturnType);
        IL.Emit(OpCodes.Call, _ctx.TypeMapper.ForEmission(method));
        BoxResultIfValueType(method.ReturnType);
        var newValue = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, newValue);
        return newValue;
    }

    /// <summary>
    /// Emits <c>++</c>/<c>--</c> on a class's static data field accessed as <c>Class.field</c>
    /// (member access). Returns false (emitting nothing) when <paramref name="get"/> is not a known
    /// class's static field, so callers fall through to the generic property path. An own field is
    /// read and written directly (mirroring plain assignment); an inherited field is read shadow-or-base
    /// and the result written as a per-subclass own shadow via SetProperty's Type arm (→ PDS), matching
    /// JS own-shadow semantics (#339). The dynamic GetProperty/SetProperty path used otherwise desyncs
    /// with the Ldsfld-based static read (write lands in PDS, read sees the field), so binding here keeps
    /// read and write on the same storage. <paramref name="isPrefix"/> selects the result (new vs old).
    /// </summary>
    private bool TryEmitStaticFieldIncrement(Expr.Get get, bool isIncrement, bool isPrefix)
    {
        if (get.Object is not Expr.Variable classVar)
            return false;
        string resolvedClassName = _ctx.ResolveClassName(classVar.Name.Lexeme);
        if (!_ctx.Classes.TryGetValue(resolvedClassName, out var classBuilder))
            return false;

        bool own = _ctx.ClassRegistry!.TryGetOwnCallableStaticField(resolvedClassName, get.Name.Lexeme, classBuilder, out var ownField);
        System.Reflection.FieldInfo? inheritedField = null;
        if (!own && !_ctx.ClassRegistry!.TryGetCallableStaticField(resolvedClassName, get.Name.Lexeme, classBuilder, out inheritedField))
            return false;

        // Convert the current value while retaining the actual static storage.
        if (own)
            IL.Emit(OpCodes.Ldsfld, ownField!);
        else
            EmitStaticFieldLoadWithShadow(resolvedClassName, classBuilder, get.Name.Lexeme, inheritedField!);
        var rawValue = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, rawValue);
        EmitNumericUpdate(rawValue, isIncrement, out var oldValue, out var newValue);

        // Write back to the same storage the matching read consults.
        if (own)
        {
            IL.Emit(OpCodes.Ldloc, newValue);
            IL.Emit(OpCodes.Stsfld, ownField!);
        }
        else
        {
            IL.Emit(OpCodes.Ldtoken, classBuilder);
            IL.Emit(OpCodes.Call, _ctx.Types.TypeGetTypeFromHandle);
            IL.Emit(OpCodes.Ldstr, get.Name.Lexeme);
            IL.Emit(OpCodes.Ldloc, newValue);
            EmitPropertyWrite(indexed: false);
        }

        IL.Emit(OpCodes.Ldloc, isPrefix ? newValue : oldValue);
        SetStackUnknown();
        return true;
    }

    protected override void EmitCompoundSet(Expr.CompoundSet cs)
    {
        if (TryEmitExternalPropertyCompound(cs))
            return;

        // Static field fast path: this.staticField op= value inside a static method/block
        if (cs.Object is Expr.This &&
            TryResolveStaticThisField(new Expr.Get(cs.Object, cs.Name), out _, out var staticFieldCS))
        {
            IL.Emit(OpCodes.Ldsfld, staticFieldCS);
            EmitCompoundOperation(cs.Operator.Type, cs.Value);
            var csResult = IL.DeclareLocal(_ctx.Types.Object);
            IL.Emit(OpCodes.Stloc, csResult);
            IL.Emit(OpCodes.Ldloc, csResult);
            IL.Emit(OpCodes.Stsfld, staticFieldCS);
            IL.Emit(OpCodes.Ldloc, csResult);
            SetStackUnknown();
            return;
        }

        // Compound assignment on a class's static data field: `Class.field op= x`. The generic
        // dynamic path below routes the write through SetProperty (→ PDS) while the static-typed
        // read uses Ldsfld, so they desync. Bind own/inherited static fields explicitly here:
        //   * own field   → read+write the field directly (mirror the plain-assignment path);
        //   * inherited    → read shadow-or-base, then write a per-subclass own shadow via
        //                    SetProperty's Type arm (→ PDS), matching JS own-shadow semantics (#339).
        if (cs.Object is Expr.Variable classVarCS &&
            _ctx.Classes.TryGetValue(_ctx.ResolveClassName(classVarCS.Name.Lexeme), out var classBuilderCS))
        {
            string resolvedClassNameCS = _ctx.ResolveClassName(classVarCS.Name.Lexeme);
            if (_ctx.ClassRegistry!.TryGetOwnCallableStaticField(resolvedClassNameCS, cs.Name.Lexeme, classBuilderCS, out var ownFieldCS))
            {
                IL.Emit(OpCodes.Ldsfld, ownFieldCS!);
                EmitCompoundOperation(cs.Operator.Type, cs.Value);
                var ownResultCS = IL.DeclareLocal(_ctx.Types.Object);
                IL.Emit(OpCodes.Stloc, ownResultCS);
                IL.Emit(OpCodes.Ldloc, ownResultCS);
                IL.Emit(OpCodes.Stsfld, ownFieldCS!);
                IL.Emit(OpCodes.Ldloc, ownResultCS);
                SetStackUnknown();
                return;
            }
            if (_ctx.ClassRegistry!.TryGetCallableStaticField(resolvedClassNameCS, cs.Name.Lexeme, classBuilderCS, out var inheritedFieldCS))
            {
                EmitStaticFieldLoadWithShadow(resolvedClassNameCS, classBuilderCS, cs.Name.Lexeme, inheritedFieldCS!);
                EmitCompoundOperation(cs.Operator.Type, cs.Value);
                var inheritedResultCS = IL.DeclareLocal(_ctx.Types.Object);
                IL.Emit(OpCodes.Stloc, inheritedResultCS);

                IL.Emit(OpCodes.Ldtoken, classBuilderCS);
                IL.Emit(OpCodes.Call, _ctx.Types.TypeGetTypeFromHandle);
                IL.Emit(OpCodes.Ldstr, cs.Name.Lexeme);
                IL.Emit(OpCodes.Ldloc, inheritedResultCS);
                EmitPropertyWrite(indexed: false);

                IL.Emit(OpCodes.Ldloc, inheritedResultCS);
                SetStackUnknown();
                return;
            }
        }

        // Resolve the property reference exactly once, then read it before
        // evaluating the RHS. Reuse the spilled receiver for PutValue.
        EmitExpression(cs.Object);
        EmitBoxIfNeeded(cs.Object);
        var objectLocal = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, objectLocal);

        // Compound assignment reads first → a nullish base throws the *read*-worded
        // guest TypeError before GetProperty (which would otherwise no-op) (#733).
        if (!IsNullPlaceholderGlobal(cs.Object))
            EmitThrowIfReceiverUndefined(objectLocal, cs.Name.Lexeme, isWrite: false);
        IL.Emit(OpCodes.Ldloc, objectLocal);
        IL.Emit(OpCodes.Ldstr, cs.Name.Lexeme);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectRead.Property);

        // Apply operation
        EmitCompoundOperation(cs.Operator.Type, cs.Value);

        // Store result: SetProperty(obj, name, value)
        var resultLocal = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, resultLocal);

        IL.Emit(OpCodes.Ldloc, objectLocal);
        IL.Emit(OpCodes.Ldstr, cs.Name.Lexeme);
        IL.Emit(OpCodes.Ldloc, resultLocal);
        EmitPropertyWrite(indexed: false);

        // Leave result on stack
        IL.Emit(OpCodes.Ldloc, resultLocal);
        SetStackUnknown();
    }

    protected override void EmitCompoundSetIndex(Expr.CompoundSetIndex csi)
    {
        if (TryEmitExternalIndexerCompound(csi))
            return;

        // Compound assignment on array element: arr[i] += x
        // 1. Get current value
        // 2. Apply operation
        // 3. Store back

        // Numeric typed-array compound-assign fast path (#3): `a[i] OP= v` where `a` is a statically-
        // typed numeric typed array and `v` is statically a number. Reads via GetUnboxed → double,
        // applies the op in native double/int space (the same helper the boxed path uses), writes via
        // SetUnboxed — no GetIndex/Add/SetIndex dispatch and no per-element boxing. Other receivers,
        // operators, RHS types (BigInt/Uint8Clamped have no accessor) fall through to the boxed path.
        if (csi.Object is Expr.Variable
            && _ctx.TypeMap?.Get(csi.Object) is TypeInfo.TypedArray cta
            && _ctx.Runtime!.TypedArrays.Implementation?.GetNumericType(cta.ElementType) is { } ctaType
            && _ctx.Runtime!.TypedArrays.RequireImplementation().GetUnboxedByElement.TryGetValue(cta.ElementType, out var ctaGet)
            && _ctx.Runtime!.TypedArrays.RequireImplementation().SetUnboxedByElement.TryGetValue(cta.ElementType, out var ctaSet)
            && IsPrimitiveNumericCompoundIndex(csi.Index)
            && _ctx.TypeMap?.Get(csi.Value) is TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER } or TypeInfo.NumberLiteral
            && !HasRawNumericValue(csi.Value)
            && IsArithmeticOrBitwiseCompound(csi.Operator.Type))
        {
            HoistedTypedArrayBacking? directBacking =
                TryGetDirectTypedArrayBacking(csi.Object, cta.ElementType, out var backing)
                    ? backing
                    : null;

            // Keep the actual reference for an ordinary receiver admitted through any.
            // The nullable concrete carrier selects the accessor arm after the index is read.
            LocalBuilder? recvLocal = null;
            LocalBuilder? originalReceiver = null;
            bool provenCarrier = csi.Object is Expr.Variable known
                && _ctx.TypeMap!.IsStableTypedArrayBackingReceiver(known);
            if (directBacking == null && provenCarrier)
            {
                EmitTypedArrayReceiver(csi.Object, ctaType);
                recvLocal = IL.DeclareLocal(ctaType);
                IL.Emit(OpCodes.Stloc, recvLocal);
            }
            else if (directBacking == null)
            {
                originalReceiver = SpillBoxed(csi.Object);
                if (csi.Object is Expr.Variable cv
                    && _ctx.TryGetHoistedTypedArray(cv.Name.Lexeme) is { } choist)
                {
                    recvLocal = choist.TypedLocal;
                }
                else
                {
                    IL.Emit(OpCodes.Ldloc, originalReceiver);
                    IL.Emit(OpCodes.Isinst, ctaType);
                    recvLocal = IL.DeclareLocal(ctaType);
                    IL.Emit(OpCodes.Stloc, recvLocal);
                }
            }

            // Preserve the original primitive Number once. Only a valid
            // physical index can reach the existing unboxed accessors.
            var idxLocal = IL.DeclareLocal(_ctx.Types.Int32);
            void LoadPhysicalLength()
            {
                if (directBacking is { } lengthBacking) IL.Emit(OpCodes.Ldloc, lengthBacking.LengthLocal);
                else
                {
                    IL.Emit(OpCodes.Ldloc, recvLocal!);
                    IL.Emit(OpCodes.Callvirt, _ctx.Runtime.TypedArrays.RequireImplementation().LengthGetter);
                }
            }
            var missingRead = IL.DefineLabel();
            var currentReady = IL.DefineLabel();
            var ordinary = IL.DefineLabel();
            var done = IL.DefineLabel();
            LocalBuilder? numericIndex = null;
            if (directBacking is not { } stable ||
                !TryEmitTypedArrayCounterIndex(csi.Index, stable, idxLocal, missingRead))
            {
                EmitExpressionAsDouble(csi.Index);
                numericIndex = IL.DeclareLocal(_ctx.Types.Double);
                IL.Emit(OpCodes.Stloc, numericIndex);
                if (originalReceiver is not null)
                {
                    IL.Emit(OpCodes.Ldloc, recvLocal!);
                    IL.Emit(OpCodes.Brfalse, ordinary);
                }
                EmitTypedArrayNumericIndexGuard(numericIndex, idxLocal, missingRead, LoadPhysicalLength);
            }

            // cur = direct backing read, or recv.GetUnboxed(idx) on the fallback path.
            if (directBacking is { } directRead)
            {
                EmitDirectTypedArrayRead(directRead, idxLocal);
            }
            else
            {
                IL.Emit(OpCodes.Ldloc, recvLocal!);
                IL.Emit(OpCodes.Ldloc, idxLocal);
                IL.Emit(OpCodes.Call, ctaGet);
            }

            IL.Emit(OpCodes.Br, currentReady);
            IL.MarkLabel(missingRead);
            if (directBacking is not null)
            {
                IL.Emit(OpCodes.Ldc_I4_M1);
                IL.Emit(OpCodes.Stloc, idxLocal);
            }
            // Numeric compound consumption converts the missing value to NaN.
            IL.Emit(OpCodes.Ldc_R8, double.NaN);
            IL.MarkLabel(currentReady);
            SetStackType(StackType.Double);

            // The RHS is still evaluated exactly once, after the element read.
            EmitCompoundArithmeticDoubleOnStack(csi.Operator.Type, csi.Value,
                bitwiseToInt32: _ctx.Runtime.NumericCoercion.JsNumberToInt32);
            var resLocal = IL.DeclareLocal(_ctx.Types.Double);
            IL.Emit(OpCodes.Stloc, resLocal);
            var skipStore = IL.DefineLabel();
            if (directBacking is { } directWrite)
            {
                // The hoisted buffer is fixed and cannot escape. The RHS cannot
                // change whether this index was in range.
                IL.Emit(OpCodes.Ldloc, idxLocal);
                IL.Emit(OpCodes.Ldc_I4_0);
                IL.Emit(OpCodes.Blt, skipStore);
                EmitDirectTypedArrayWrite(directWrite, idxLocal, resLocal);
            }
            else
            {
                EmitTypedArrayNumericIndexGuard(numericIndex!, idxLocal, skipStore, LoadPhysicalLength);
                IL.Emit(OpCodes.Ldloc, recvLocal!);
                IL.Emit(OpCodes.Ldloc, idxLocal);
                IL.Emit(OpCodes.Ldloc, resLocal);
                IL.Emit(OpCodes.Call, ctaSet);
            }

            IL.MarkLabel(skipStore);
            // Return the computed Number before element narrowing, including
            // the result of an ignored invalid-index write.
            IL.Emit(OpCodes.Ldloc, resLocal);
            if (originalReceiver is not null)
            {
                // A brand miss can produce a nonnumeric value, including string concatenation.
                IL.Emit(OpCodes.Box, _ctx.Types.Double);
                IL.Emit(OpCodes.Br, done);
                IL.MarkLabel(ordinary);
                var boxedIndex = IL.DeclareLocal(_ctx.Types.Object);
                IL.Emit(OpCodes.Ldloc, numericIndex!);
                IL.Emit(OpCodes.Box, _ctx.Types.Double);
                IL.Emit(OpCodes.Stloc, boxedIndex);
                EmitThrowIfUndefinedIndexReceiver(originalReceiver, boxedIndex, isWrite: false);
                IL.Emit(OpCodes.Ldloc, originalReceiver);
                IL.Emit(OpCodes.Ldloc, boxedIndex);
                IL.Emit(OpCodes.Call, _ctx.Runtime.ObjectRead.Index);
                SetStackUnknown();
                EmitCompoundOperation(csi.Operator.Type, csi.Value);
                var ordinaryResult = IL.DeclareLocal(_ctx.Types.Object);
                IL.Emit(OpCodes.Stloc, ordinaryResult);
                IL.Emit(OpCodes.Ldloc, originalReceiver);
                IL.Emit(OpCodes.Ldloc, boxedIndex);
                IL.Emit(OpCodes.Ldloc, ordinaryResult);
                EmitPropertyWrite(indexed: true);
                IL.Emit(OpCodes.Ldloc, ordinaryResult);
                IL.MarkLabel(done);
                SetStackUnknown();
            }
            else SetStackType(StackType.Double);
            return;
        }

        // Spill receiver and index once so the read-guard and the write reuse them
        // (also avoids re-evaluating side-effecting subexpressions twice).
        EmitExpression(csi.Object);
        EmitBoxIfNeeded(csi.Object);
        var objLocal = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, objLocal);

        EmitExpression(csi.Index);
        EmitBoxIfNeeded(csi.Index);
        var indexLocal = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, indexLocal);

        // Compound assignment reads first → a nullish base throws the *read*-worded
        // guest TypeError before GetIndex (which would otherwise no-op) (#733).
        if (!IsNullPlaceholderGlobal(csi.Object))
            EmitThrowIfUndefinedIndexReceiver(objLocal, indexLocal, isWrite: false);

        // Retain the raw referenced name. GetIndex and SetIndex each convert
        // their own key, so PutValue observes coercion after the RHS.
        IL.Emit(OpCodes.Ldloc, objLocal);
        IL.Emit(OpCodes.Ldloc, indexLocal);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectRead.Index);

        // Apply operation
        EmitCompoundOperation(csi.Operator.Type, csi.Value);

        // Store result: SetIndex(obj, index, value)
        var resultLocal = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, resultLocal);

        IL.Emit(OpCodes.Ldloc, objLocal);
        IL.Emit(OpCodes.Ldloc, indexLocal);
        IL.Emit(OpCodes.Ldloc, resultLocal);
        EmitPropertyWrite(indexed: true);

        // Leave result on stack
        IL.Emit(OpCodes.Ldloc, resultLocal);
        SetStackUnknown();
    }

    private bool IsPrimitiveNumericCompoundIndex(Expr expression)
    {
        // The unboxed path reuses one integer index. Only a primitive numeric
        // expression can do so without discarding observable Get/Put key coercion.
        // Erased assertions do not establish the representation of their operand.
        return expression switch
        {
            Expr.Literal { Value: double } => true,
            Expr.Grouping grouping => IsPrimitiveNumericCompoundIndex(grouping.Expression),
            Expr.TypeAssertion assertion => IsPrimitiveNumericCompoundIndex(assertion.Expression),
            Expr.NonNullAssertion assertion => IsPrimitiveNumericCompoundIndex(assertion.Expression),
            Expr.Satisfies satisfies => IsPrimitiveNumericCompoundIndex(satisfies.Expression),
            Expr.Variable variable => IsPrimitiveNumericStorage(variable.Name.Lexeme),
            Expr.Unary { Operator.Type: TokenType.PLUS or TokenType.MINUS or TokenType.TILDE } unary
                => IsPrimitiveNumericCompoundIndex(unary.Right),
            Expr.Binary binary when binary.Operator.Type is
                TokenType.PLUS or TokenType.MINUS or TokenType.STAR or TokenType.SLASH or
                TokenType.PERCENT or TokenType.AMPERSAND or TokenType.PIPE or TokenType.CARET or
                TokenType.LESS_LESS or TokenType.GREATER_GREATER
                => IsPrimitiveNumericCompoundIndex(binary.Left) && IsPrimitiveNumericCompoundIndex(binary.Right),
            _ => false
        };
    }

    private bool IsPrimitiveNumericStorage(string name)
    {
        // Shared binding storage takes precedence over the original numeric
        // local/argument slot and may contain a value written through any.
        if (_ctx.HasLoopBodyBindingAccess(name)
            || _ctx.CellBindingLocals.ContainsKey(name) || _ctx.ParameterCaptureCells.ContainsKey(name)
            || _ctx.CapturedFunctionLocals?.Contains(name) == true
            || _ctx.CapturedArrowLocals?.Contains(name) == true
            || _ctx.ParentArrowCapturedLocals?.Contains(name) == true
            || _ctx.CapturedTopLevelVars?.Contains(name) == true
            || _ctx.ExtraArrowScopeBindings?.ContainsKey(name) == true
            || _ctx.CurrentArrowFunctionDCFieldRenames?.ContainsKey(name) == true)
            return false;
        var storage = _ctx.Locals.GetLocal(name)?.LocalType;
        if (storage == null && _ctx.TryGetParameterType(name, out var parameter))
            storage = parameter;
        return storage == _ctx.Types.Double || storage == _ctx.Types.Int64;
    }

    private void EmitCompoundOperation(TokenType opType, Expr value)
    {
        // Stack has the boxed current value. Spill both operands so variable,
        // property, and index references all share the same coercion pipeline.
        var left = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, left);
        EmitExpression(value);
        EmitBoxIfNeeded(value);
        var right = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, right);
        IL.Emit(OpCodes.Ldloc, left);
        IL.Emit(OpCodes.Ldloc, right);
        _helpers.EmitCompoundOperation(opType, _ctx.Runtime!.Operators.Add);
    }

    // The compound operators handled by the numeric path (arithmetic + bitwise) — i.e. those that
    // the typed-array compound fast path can compute in native double/int space.
    private static bool IsArithmeticOrBitwiseCompound(TokenType op) => op is
        TokenType.PLUS_EQUAL or TokenType.MINUS_EQUAL or TokenType.STAR_EQUAL or
        TokenType.SLASH_EQUAL or TokenType.PERCENT_EQUAL or TokenType.AMPERSAND_EQUAL or
        TokenType.PIPE_EQUAL or TokenType.CARET_EQUAL or TokenType.LESS_LESS_EQUAL or
        TokenType.GREATER_GREATER_EQUAL;

    private static bool IsArithmeticCompound(TokenType op) => op is
        TokenType.PLUS_EQUAL or TokenType.MINUS_EQUAL or TokenType.STAR_EQUAL or
        TokenType.SLASH_EQUAL or TokenType.PERCENT_EQUAL;

    // Stack in: [cur (double)]. Applies `cur OP value` in native double space (JS bitwise ops route
    // through int32) and leaves the numeric result as a double. Shared by the boxed compound path
    // and the typed-array compound fast path so the two always agree on semantics.
    private void EmitCompoundArithmeticDoubleOnStack(TokenType opType, Expr value, MethodInfo? bitwiseToInt32 = null)
    {
        bool isBitwise = opType is TokenType.AMPERSAND_EQUAL or TokenType.PIPE_EQUAL
            or TokenType.CARET_EQUAL or TokenType.LESS_LESS_EQUAL or TokenType.GREATER_GREATER_EQUAL;

        if (isBitwise)
        {
            // Typed-array missing reads introduce NaN; use the existing JS
            // modulo conversion there. Other callers retain their prior path.
            if (bitwiseToInt32 is not null) IL.Emit(OpCodes.Call, bitwiseToInt32);
            else IL.Emit(OpCodes.Conv_I4);
            EmitExpressionAsDouble(value);
            if (bitwiseToInt32 is not null) IL.Emit(OpCodes.Call, bitwiseToInt32);
            else IL.Emit(OpCodes.Conv_I4);
        }
        else
        {
            EmitExpressionAsDouble(value);
        }

        switch (opType)
        {
            case TokenType.PLUS_EQUAL: IL.Emit(OpCodes.Add); break;
            case TokenType.MINUS_EQUAL: IL.Emit(OpCodes.Sub); break;
            case TokenType.STAR_EQUAL: IL.Emit(OpCodes.Mul); break;
            case TokenType.SLASH_EQUAL: IL.Emit(OpCodes.Div); break;
            case TokenType.PERCENT_EQUAL: IL.Emit(OpCodes.Rem); break;
            case TokenType.AMPERSAND_EQUAL: IL.Emit(OpCodes.And); break;
            case TokenType.PIPE_EQUAL: IL.Emit(OpCodes.Or); break;
            case TokenType.CARET_EQUAL: IL.Emit(OpCodes.Xor); break;
            case TokenType.LESS_LESS_EQUAL: IL.Emit(OpCodes.Shl); break;
            case TokenType.GREATER_GREATER_EQUAL: IL.Emit(OpCodes.Shr); break;
        }

        if (isBitwise)
        {
            IL.Emit(OpCodes.Conv_R8);
        }
    }

    private bool IsNumericPlusOperation(Expr.Binary b)
    {
        // Check if both operands are known numeric — safe to emit direct IL add
        if (_ctx.TypeMap == null) return false;

        var leftType = _ctx.TypeMap.Get(b.Left);
        var rightType = _ctx.TypeMap.Get(b.Right);

        return IsNumericOperand(b.Left, leftType) && IsNumericOperand(b.Right, rightType);
    }

    private bool IsNumericOperand(Expr expression, TypeSystem.TypeInfo? type)
    {
        if (IsNumericType(type))
            return true;
        while (expression is Expr.Grouping grouping)
            expression = grouping.Expression;
        return expression is Expr.Variable variable &&
            _ctx.Locals.GetLocal(variable.Name.Lexeme)?.LocalType == _ctx.Types.Double;
    }

    private bool IsStringPlusOperation(Expr.Binary b)
    {
        // Both operands statically string — `+` is pure concatenation with no
        // ToPrimitive ambiguity, so it can lower to String.Concat(string,string).
        if (_ctx.TypeMap == null) return false;

        var leftType = _ctx.TypeMap.Get(b.Left);
        var rightType = _ctx.TypeMap.Get(b.Right);

        return IsStringTypeInfo(leftType) && IsStringTypeInfo(rightType);
    }

    private bool TryEmitPrimitiveNumberStringConcat(Expr.Binary expression)
    {
        bool stringFirst = IsStringTypeInfo(_ctx.TypeMap?.Get(expression.Left)) &&
            IsNumericType(_ctx.TypeMap?.Get(expression.Right));
        bool numberFirst = IsNumericType(_ctx.TypeMap?.Get(expression.Left)) &&
            IsStringTypeInfo(_ctx.TypeMap?.Get(expression.Right));
        if (!stringFirst && !numberFirst) return false;

        // Storage, not just the annotation, proves that the operand is primitive.
        // Evaluate both sides before formatting to preserve side-effect order.
        LocalBuilder Capture(Expr value)
        {
            EmitExpression(value);
            var type = StackType == StackType.Double ? _ctx.Types.Double :
                StackType == StackType.String ? _ctx.Types.String : _ctx.Types.Object;
            if (type == _ctx.Types.Object) EmitBoxIfNeeded(value);
            var local = IL.DeclareLocal(type);
            IL.Emit(OpCodes.Stloc, local);
            return local;
        }
        var left = Capture(expression.Left);
        var right = Capture(expression.Right);
        var number = stringFirst ? right : left;
        var text = stringFirst ? left : right;
        var fallback = IL.DefineLabel();
        var end = IL.DefineLabel();
        if (number.LocalType == _ctx.Types.Double && text.LocalType == _ctx.Types.String)
        {
            IL.Emit(OpCodes.Ldloc, text);
            IL.Emit(OpCodes.Brfalse, fallback);
            void EmitConcat()
            {
                if (stringFirst) IL.Emit(OpCodes.Ldloc, text);
                IL.Emit(OpCodes.Ldloc, number);
                IL.Emit(OpCodes.Call, _ctx.Runtime!.Numbers.Format);
                if (numberFirst) IL.Emit(OpCodes.Ldloc, text);
                IL.Emit(OpCodes.Call, _ctx.Types.StringConcat2);
            }
            int capacity = GetRemainderConcatCapacity(expression, stringFirst);
            if (capacity > 0)
                EmitBoundedRemainderConcat(number, capacity, EmitConcat, end);
            EmitConcat();
            IL.Emit(OpCodes.Br, end);
        }
        IL.MarkLabel(fallback);
        IL.Emit(OpCodes.Ldloc, left);
        if (left.LocalType == _ctx.Types.Double) IL.Emit(OpCodes.Box, _ctx.Types.Double);
        IL.Emit(OpCodes.Ldloc, right);
        if (right.LocalType == _ctx.Types.Double) IL.Emit(OpCodes.Box, _ctx.Types.Double);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.Operators.Add);
        IL.MarkLabel(end);
        SetStackUnknown();
        return true;
    }

    private int GetRemainderConcatCapacity(Expr.Binary sum, bool stringFirst) =>
        CurrentLoop != null &&
        ExpressionUnwrapper.Unwrap(stringFirst ? sum.Left : sum.Right)
            is Expr.Literal { Value: string { Length: > 0 and <= 64 } } &&
        ExpressionUnwrapper.Unwrap(stringFirst ? sum.Right : sum.Left)
            is Expr.Binary { Operator.Type: TokenType.PERCENT } modulo &&
        TryGetInt32Literal(modulo.Right, out int divisor) && divisor is >= -256 and <= 256 and not 0
            ? Math.Abs(divisor) : 0;

    // Repeated integer remainders select from a small, known set of immutable strings.
    // Each site has its own table, local to this invocation. Defer its allocation until
    // at least one full period has elapsed so short loops only pay for their actual strings.
    private void EmitBoundedRemainderConcat(LocalBuilder number, int capacity, Action emitConcat, Label end)
    {
        var table = IL.DeclareLocal(_ctx.Types.StringArray);
        var index = IL.DeclareLocal(_ctx.Types.Int32);
        var visits = IL.DeclareLocal(_ctx.Types.Int32);
        var result = IL.DeclareLocal(_ctx.Types.String);
        var ready = IL.DefineLabel();
        var miss = IL.DefineLabel();
        var uncached = IL.DefineLabel();

        // A Number remainder may be fractional, negative, -0 or NaN. Converting
        // back and comparing unordered also rejects NaN; -0 intentionally aliases 0.
        IL.Emit(OpCodes.Ldloc, number);
        IL.Emit(OpCodes.Conv_I4);
        IL.Emit(OpCodes.Stloc, index);
        IL.Emit(OpCodes.Ldloc, index);
        IL.Emit(OpCodes.Ldc_I4, capacity);
        IL.Emit(OpCodes.Bge_Un, uncached);
        if (number.LocalType == _ctx.Types.Double)
        {
            IL.Emit(OpCodes.Ldloc, index);
            IL.Emit(OpCodes.Conv_R8);
            IL.Emit(OpCodes.Ldloc, number);
            IL.Emit(OpCodes.Bne_Un, uncached);
        }

        IL.Emit(OpCodes.Ldloc, table);
        IL.Emit(OpCodes.Brtrue, ready);
        IL.Emit(OpCodes.Ldloc, visits);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Stloc, visits);
        IL.Emit(OpCodes.Ldc_I4, capacity);
        IL.Emit(OpCodes.Ble, uncached);
        IL.Emit(OpCodes.Ldc_I4, capacity);
        IL.Emit(OpCodes.Newarr, _ctx.Types.String);
        IL.Emit(OpCodes.Stloc, table);

        IL.MarkLabel(ready);
        IL.Emit(OpCodes.Ldloc, table);
        IL.Emit(OpCodes.Ldloc, index);
        IL.Emit(OpCodes.Ldelem_Ref);
        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Brfalse, miss);
        IL.Emit(OpCodes.Br, end);

        IL.MarkLabel(miss);
        IL.Emit(OpCodes.Pop);
        IL.Emit(OpCodes.Ldloc, table);
        IL.Emit(OpCodes.Ldloc, index);
        emitConcat();
        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Stloc, result);
        IL.Emit(OpCodes.Stelem_Ref);
        IL.Emit(OpCodes.Ldloc, result);
        IL.Emit(OpCodes.Br, end);
        IL.MarkLabel(uncached);
    }

    private bool TryEmitIntegerCounterStringConcat(Expr.Binary b)
    {
        if (_ctx.TypeMap is null)
            return false;

        bool leftString = IsStringTypeInfo(_ctx.TypeMap.Get(b.Left));
        bool rightString = IsStringTypeInfo(_ctx.TypeMap.Get(b.Right));
        bool leftCounter = IsIntegerCounterValueI8(b.Left);
        bool rightCounter = IsIntegerCounterValueI8(b.Right);
        if (!(leftString && rightCounter) && !(leftCounter && rightString))
            return false;

        int capacity = GetRemainderConcatCapacity(b, leftString);
        if (capacity > 0)
        {
            var number = IL.DeclareLocal(_ctx.Types.Int64);
            var end = IL.DefineLabel();
            // The literal has no observable evaluation and the native counter
            // expression is evaluated once before looking up its formatted result.
            _ = TryEmitIntegerCounterValueI8(leftString ? b.Right : b.Left);
            IL.Emit(OpCodes.Stloc, number);
            void EmitConcat()
            {
                EmitExpression(leftString ? b.Left : b.Right);
                EnsureString();
                IL.Emit(OpCodes.Ldloc, number);
                IL.Emit(leftString ? OpCodes.Ldc_I4_0 : OpCodes.Ldc_I4_1);
                IL.Emit(OpCodes.Call, _ctx.Runtime!.StringCoercion.ConcatInt64);
            }
            EmitBoundedRemainderConcat(number, capacity, EmitConcat, end);
            EmitConcat();
            IL.MarkLabel(end);
            SetStackType(StackType.String);
            return true;
        }

        if (leftString)
        {
            EmitExpression(b.Left);
            EnsureString();
            _ = TryEmitIntegerCounterValueI8(b.Right);
            // Integer loop counters already live as Int64. Formatting that
            // value directly avoids a double conversion plus the general
            // ECMAScript number formatter on every iteration. The counter
            // analysis restricts values to the exact-integer Number range,
            // where invariant Int64 decimal text is byte-for-byte identical.
            IL.Emit(OpCodes.Ldc_I4_0);
        }
        else
        {
            // Preserve source evaluation order: evaluate the counter before
            // the string expression, then arrange the helper arguments.
            _ = TryEmitIntegerCounterValueI8(b.Left);
            var left = IL.DeclareLocal(_ctx.Types.Int64);
            IL.Emit(OpCodes.Stloc, left);
            EmitExpression(b.Right);
            EnsureString();
            var right = IL.DeclareLocal(_ctx.Types.String);
            IL.Emit(OpCodes.Stloc, right);
            IL.Emit(OpCodes.Ldloc, right);
            IL.Emit(OpCodes.Ldloc, left);
            IL.Emit(OpCodes.Ldc_I4_1);
        }

        IL.Emit(OpCodes.Call, _ctx.Runtime!.StringCoercion.ConcatInt64);
        SetStackType(StackType.String);
        return true;
    }

    private bool IsStaticallyNumericBitwise(Expr.Binary b)
    {
        if (_ctx.TypeMap == null) return false;
        return IsNumericTypeInfo(_ctx.TypeMap.Get(b.Left))
            && IsNumericTypeInfo(_ctx.TypeMap.Get(b.Right));
    }

    private bool IsStringComparison(Expr.Binary b)
    {
        // Check if both operands are statically string-typed — safe to emit
        // direct string.CompareOrdinal IL for lexicographic JS comparison.
        if (_ctx.TypeMap == null) return false;

        var leftType = _ctx.TypeMap.Get(b.Left);
        var rightType = _ctx.TypeMap.Get(b.Right);

        return IsStringTypeInfo(leftType) && IsStringTypeInfo(rightType);
    }

    private static bool IsStringTypeInfo(TypeSystem.TypeInfo? type) => type switch
    {
        TypeSystem.TypeInfo.String => true,
        TypeSystem.TypeInfo.StringLiteral => true,
        // Union where every branch is string (e.g. a union of string literals
        // produced by widening different literal elements of an array).
        TypeSystem.TypeInfo.Union u => u.FlattenedTypes.All(IsStringTypeInfo),
        _ => false
    };

    /// <summary>
    /// Both operands statically known numeric — safe to emit direct double
    /// comparison without going through JsLessThan.
    /// </summary>
    private bool IsNumericComparison(Expr.Binary b)
    {
        if (_ctx.TypeMap == null) return false;
        var leftType = _ctx.TypeMap.Get(b.Left);
        var rightType = _ctx.TypeMap.Get(b.Right);
        return IsNumericTypeInfo(leftType) && IsNumericTypeInfo(rightType);
    }

    private void EmitMixedNumericStrictEquality(LocalBuilder numberLocal, LocalBuilder boxedLocal)
    {
        var isNumber = IL.DefineLabel();
        var end = IL.DefineLabel();
        IL.Emit(OpCodes.Ldloc, boxedLocal);
        IL.Emit(OpCodes.Isinst, _ctx.Types.Double);
        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Brtrue, isNumber);
        IL.Emit(OpCodes.Pop);
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Br, end);

        IL.MarkLabel(isNumber);
        IL.Emit(OpCodes.Unbox_Any, _ctx.Types.Double);
        IL.Emit(OpCodes.Ldloc, numberLocal);
        IL.Emit(OpCodes.Ceq);
        IL.MarkLabel(end);
    }

    private static bool IsNumericTypeInfo(TypeSystem.TypeInfo? type) => type switch
    {
        TypeSystem.TypeInfo.Primitive { Type: Parsing.TokenType.TYPE_NUMBER } => true,
        TypeSystem.TypeInfo.NumberLiteral => true,
        TypeSystem.TypeInfo.Union u => u.FlattenedTypes.All(IsNumericTypeInfo),
        _ => false
    };

    /// <summary>
    /// Fast path for <c>x === null</c> / <c>x === undefined</c> (and the loose and
    /// negated forms) when exactly one operand is the statically-typed <c>null</c> or
    /// <c>undefined</c> literal. In compiled output JS <c>null</c> is CLR null and JS
    /// <c>undefined</c> is the <c>$Undefined</c> singleton, so the comparison is a
    /// direct reference check (<c>ceq</c>) instead of boxing the value operand and
    /// dispatching <c>Object.Equals</c>/<c>runtime.Equals</c>.
    ///
    /// <para>Strict <c>===</c> distinguishes null from undefined (reference identity);
    /// loose <c>==</c> against either is the nullish test (null OR undefined). NaN is
    /// never null/undefined, so a NaN value operand correctly compares unequal with no
    /// special handling. When both sides are nullish-typed (e.g. <c>null === undefined</c>)
    /// this returns false and the caller falls through to the existing boxed path.</para>
    /// </summary>
    private bool TryEmitNullishEqualityFastPath(Expr.Binary b, bool isStrict, bool isNegated)
    {
        if (_ctx.TypeMap == null) return false;

        var leftType = _ctx.TypeMap.Get(b.Left);
        var rightType = _ctx.TypeMap.Get(b.Right);
        bool leftNullish = leftType is TypeSystem.TypeInfo.Null or TypeSystem.TypeInfo.Undefined;
        bool rightNullish = rightType is TypeSystem.TypeInfo.Null or TypeSystem.TypeInfo.Undefined;

        // Need exactly one side to be the literal; the other is the value being tested.
        if (leftNullish == rightNullish) return false;

        Expr valueExpr = leftNullish ? b.Right : b.Left;
        var literalType = leftNullish ? leftType : rightType;

        // Emit the value operand boxed (matches the boxed path's operand handling).
        EmitExpression(valueExpr);
        EmitBoxIfNeeded(valueExpr);

        if (isStrict)
        {
            // x === null      -> reference-equal to CLR null
            // x === undefined -> reference-equal to the $Undefined singleton
            if (literalType is TypeSystem.TypeInfo.Null)
            {
                IL.Emit(OpCodes.Ldnull);
            }
            else
            {
                EmitUndefinedConstant();
            }
            IL.Emit(OpCodes.Ceq);
        }
        else
        {
            // Loose == / != against null or undefined is the nullish test: the value is
            // CLR null OR the $Undefined singleton.
            var valueLocal = IL.DeclareLocal(_ctx.Types.Object);
            IL.Emit(OpCodes.Stloc, valueLocal);
            IL.Emit(OpCodes.Ldloc, valueLocal);
            IL.Emit(OpCodes.Ldnull);
            IL.Emit(OpCodes.Ceq);
            IL.Emit(OpCodes.Ldloc, valueLocal);
            EmitUndefinedConstant();
            IL.Emit(OpCodes.Ceq);
            IL.Emit(OpCodes.Or);
        }

        if (isNegated)
        {
            IL.Emit(OpCodes.Ldc_I4_0);
            IL.Emit(OpCodes.Ceq);
        }

        SetStackType(StackType.Boolean);
        return true;
    }

    private bool IsBigIntOperation(Expr.Binary b)
    {
        return IsBigIntExpr(b.Left) || IsBigIntExpr(b.Right);
    }

    private bool IsBigIntExpr(Expr expr)
    {
        if (_ctx.TypeMap?.Get(expr) is TypeInfo.BigInt or TypeInfo.BigIntLiteral)
            return true;

        // Test262 compilation intentionally skips the TypeScript type-checker,
        // so its TypeMap may be absent or may not contain transparent grouping
        // nodes. Preserve BigInt semantics from syntax for expressions whose
        // result kind is unambiguous; otherwise unary minus falls through to
        // Convert.ToDouble(object), which cannot consume BigInteger.
        return expr switch
        {
            Expr.Literal { Value: System.Numerics.BigInteger } => true,
            Expr.Grouping grouping => IsBigIntExpr(grouping.Expression),
            Expr.Unary unary when unary.Operator.Type is TokenType.MINUS or TokenType.TILDE
                => IsBigIntExpr(unary.Right),
            Expr.Binary binary when binary.Operator.Type is
                TokenType.PLUS or TokenType.MINUS or TokenType.STAR or
                TokenType.SLASH or TokenType.PERCENT or TokenType.STAR_STAR or
                TokenType.AMPERSAND or TokenType.PIPE or TokenType.CARET or
                TokenType.LESS_LESS or TokenType.GREATER_GREATER
                => IsBigIntExpr(binary.Left) && IsBigIntExpr(binary.Right),
            _ => false,
        };
    }

    private bool IsBothBigInt(Expr.Binary b)
    {
        return IsBigIntExpr(b.Left) && IsBigIntExpr(b.Right);
    }

    /// <summary>
    /// Emits a mixed bigint/non-bigint equality op per ECMA-262 7.2.15. Strict
    /// <c>===</c>/<c>!==</c> with differing types is constant-false/true, computed by
    /// the general strict path (Object.Equals(BigInteger, Double) is false). Loose
    /// <c>==</c>/<c>!=</c> coerces via <c>$Runtime.BigIntLooseEquals</c>. Returns false
    /// for non-equality operators (e.g. mixed <c>+</c>), which fall through to the
    /// general operator path. Assumes the operands are not both bigint.
    /// </summary>
    private bool TryEmitMixedBigIntEquality(Expr.Binary b)
    {
        var op = b.Operator.Type;
        switch (op)
        {
            case TokenType.EQUAL_EQUAL_EQUAL:
            case TokenType.BANG_EQUAL_EQUAL:
                EmitEqualityBinary(b, isStrict: true, isNegated: op == TokenType.BANG_EQUAL_EQUAL);
                return true;

            case TokenType.EQUAL_EQUAL:
            case TokenType.BANG_EQUAL:
                // IsLooselyEqual converts an Object operand to primitive before
                // the BigInt/String/Number/Boolean comparison. Evaluate both
                // references first, then perform that conversion in source
                // order; primitive operands pass through unchanged.
                var left = SpillBoxed(b.Left);
                var right = SpillBoxed(b.Right);
                IL.Emit(OpCodes.Ldloc, left);
                IL.Emit(OpCodes.Call, _ctx.Runtime!.BoxedPrimitives.UnwrapIfBoxed);
                IL.Emit(OpCodes.Ldloc, right);
                IL.Emit(OpCodes.Call, _ctx.Runtime.BoxedPrimitives.UnwrapIfBoxed);
                IL.Emit(OpCodes.Call, _ctx.Runtime!.BigInt.RequireImplementation().LooseEquals);
                if (op == TokenType.BANG_EQUAL)
                {
                    IL.Emit(OpCodes.Ldc_I4_0);
                    IL.Emit(OpCodes.Ceq);
                }
                IL.Emit(OpCodes.Box, _ctx.Types.Boolean);
                SetStackUnknown();
                return true;

            default:
                return false;
        }
    }

    private void EmitBigIntBinary(Expr.Binary b)
    {
        // Emit both operands as boxed objects
        EmitExpression(b.Left);
        EmitBoxIfNeeded(b.Left);
        EmitExpression(b.Right);
        EmitBoxIfNeeded(b.Right);

        // Use centralized helper to get the runtime method and result type
        var (method, resultType) = BigIntOperatorHelper.GetRuntimeMethod(b.Operator.Type, _ctx.Runtime!.BigInt);

        if (method == null || resultType == BigIntResultType.Unsupported)
        {
            if (b.Operator.Type == TokenType.GREATER_GREATER_GREATER)
                throw new CompileException("Unsigned right shift (>>>) is not supported for bigint.");
            throw new CompileException($"Unsupported bigint operator: {b.Operator.Type}");
        }

        // Call the runtime method
        IL.Emit(OpCodes.Call, _ctx.TypeMapper.ForEmission(method));

        // Handle result based on type
        switch (resultType)
        {
            case BigIntResultType.Boolean:
                IL.Emit(OpCodes.Box, _ctx.Types.Boolean);
                break;
            case BigIntResultType.NegatedBoolean:
                IL.Emit(OpCodes.Ldc_I4_0);
                IL.Emit(OpCodes.Ceq);
                IL.Emit(OpCodes.Box, _ctx.Types.Boolean);
                break;
            // BigIntResultType.Value - no additional boxing needed
        }

        SetStackUnknown();
    }

    /// <summary>
    /// Attempts to evaluate a binary expression at compile time and emit the result as a constant.
    /// </summary>
    /// <param name="b">The binary expression to fold.</param>
    /// <returns>True if the expression was constant-folded; false otherwise.</returns>
    private bool TryEmitConstantFolded(Expr.Binary b)
    {
        if (!ConstantFolder.TryFoldBinary(b, out var result))
            return false;

        EmitConstantValue(result);
        return true;
    }

    /// <summary>
    /// Emits a constant value onto the stack.
    /// </summary>
    private void EmitConstantValue(object? value)
    {
        switch (value)
        {
            case null:
                IL.Emit(OpCodes.Ldnull);
                SetStackUnknown();
                break;

            case SharpTS.Runtime.Types.SharpTSUndefined:
                IL.Emit(OpCodes.Ldsfld, _ctx.Runtime!.Sentinels.UndefinedInstance);
                SetStackUnknown();
                break;

            case bool boolVal:
                IL.Emit(boolVal ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                IL.Emit(OpCodes.Box, _ctx.Types.Boolean);
                SetStackUnknown();
                break;

            case double doubleVal:
                IL.Emit(OpCodes.Ldc_R8, doubleVal);
                IL.Emit(OpCodes.Box, _ctx.Types.Double);
                SetStackUnknown();
                break;

            case string strVal:
                IL.Emit(OpCodes.Ldstr, strVal);
                SetStackType(StackType.String);
                break;

            default:
                // Shouldn't happen, but fall back to null
                IL.Emit(OpCodes.Ldnull);
                SetStackUnknown();
                break;
        }
    }

    /// <summary>
    /// Attempts to optimize a string concatenation chain into a single String.Concat call.
    /// </summary>
    /// <param name="b">The binary expression to optimize.</param>
    /// <returns>True if the chain was optimized; false otherwise.</returns>
    private bool TryEmitStringConcatChain(Expr.Binary b)
    {
        if (!StringConcatOptimizer.TryFlattenConcatChain(b, out var parts))
            return false;

        // Check if we can fold everything to a constant string
        if (StringConcatOptimizer.TryFoldAllToString(parts, out var constantResult))
        {
            IL.Emit(OpCodes.Ldstr, constantResult!);
            SetStackType(StackType.String);
            return true;
        }

        // Emit optimized String.Concat with array
        // For 2-4 parts, use the specific overloads; for more, use params array
        if (parts.Count <= 4)
        {
            // Use String.Concat(object, object, ...) overloads
            EmitStringConcatWithOverload(parts);
        }
        else
        {
            // Use String.Concat(params object[]) for 5+ parts
            EmitStringConcatWithArray(parts);
        }

        SetStackType(StackType.String);
        return true;
    }

    /// <summary>
    /// Emits String.Concat using specific overloads for 2-3 arguments.
    /// Falls back to array version for 4+ arguments.
    /// </summary>
    private void EmitStringConcatWithOverload(List<Expr> parts)
    {
        // Get the appropriate String.Concat overload (using string params, not object)
        var paramTypes = new Type[parts.Count];
        for (int i = 0; i < parts.Count; i++)
            paramTypes[i] = _ctx.Types.String;

        var concatMethod = _ctx.Types.GetMethod(_ctx.Types.String, "Concat", paramTypes);

        // If we can't find the specific overload (e.g., for 4 args), use array version
        if (concatMethod == null)
        {
            EmitStringConcatWithArray(parts);
            return;
        }

        // Emit each part and call Stringify for JS-compatible string conversion
        foreach (var part in parts)
        {
            // String literals can be emitted directly
            if (part is Expr.Literal { Value: string s })
            {
                IL.Emit(OpCodes.Ldstr, s);
            }
            else
            {
                EmitExpression(part);
                EmitBoxIfNeeded(part);
                // StringifyCoerce: `+` concat is an implicit ToString coercion —
                // Symbol operands throw TypeError (ECMA-262 §7.1.17).
                IL.Emit(OpCodes.Call, _ctx.Runtime!.StringCoercion.StringifyCoerce);
            }
        }

        IL.Emit(OpCodes.Call, concatMethod);
    }

    /// <summary>
    /// Emits String.Concat using the params string[] overload for 5+ arguments.
    /// </summary>
    private void EmitStringConcatWithArray(List<Expr> parts)
    {
        // Create array: new string[parts.Count]
        IL.Emit(OpCodes.Ldc_I4, parts.Count);
        IL.Emit(OpCodes.Newarr, _ctx.Types.String);

        // Fill array with parts (Stringify each for JS-compatible conversion)
        for (int i = 0; i < parts.Count; i++)
        {
            IL.Emit(OpCodes.Dup);           // Duplicate array reference
            IL.Emit(OpCodes.Ldc_I4, i);     // Index

            // String literals can be emitted directly
            if (parts[i] is Expr.Literal { Value: string s })
            {
                IL.Emit(OpCodes.Ldstr, s);
            }
            else
            {
                EmitExpression(parts[i]);       // Value
                EmitBoxIfNeeded(parts[i]);
                // StringifyCoerce: throws TypeError for Symbol operands (§7.1.17).
                IL.Emit(OpCodes.Call, _ctx.Runtime!.StringCoercion.StringifyCoerce);
            }

            IL.Emit(OpCodes.Stelem_Ref);    // Store in array
        }

        // Call String.Concat(string[])
        var concatMethod = _ctx.Types.GetMethod(_ctx.Types.String, "Concat", [_ctx.Types.StringArray]);
        IL.Emit(OpCodes.Call, concatMethod!);
    }

    /// <summary>
    /// Checks if an expression is a built-in module method or static type method access
    /// that should return "function" for typeof.
    /// </summary>
    private bool IsTypeofOnBuiltInMethod(Expr expr)
    {
        if (expr is not Expr.Get g || g.Object is not Expr.Variable v)
            return false;

        var varName = v.Name.Lexeme;

        // globalThis is a general-purpose object — typeof globalThis.X must evaluate at runtime
        // because properties can be objects, functions, or undefined depending on the name.
        if (varName == "globalThis")
            return false;

        var memberName = g.Name.Lexeme;

        // Check module namespace methods (util.format, readline.questionSync, etc.)
        // Exclude non-method exports (e.g., http.globalAgent, perf.performance)
        if (_ctx.BuiltInModuleNamespaces != null &&
            _ctx.BuiltInModuleNamespaces.TryGetValue(varName, out var moduleName) &&
            _ctx.BuiltInModuleEmitterRegistry?.GetEmitter(moduleName) is { } moduleEmitter)
        {
            var members = moduleEmitter.GetExportedMembers();
            if (members.Contains(memberName) && !moduleEmitter.IsExportedProperty(memberName))
                return true;
        }

        // Check static type methods (Math.floor, JSON.parse, etc.)
        // Exclude known static properties (Math.PI, Symbol.iterator, Number.MAX_VALUE, etc.)
        // which are not functions.
        // A local/captured value with a native type's spelling is still an ordinary receiver.
        // Keep the same strategy policy as property emission, after excluding real value bindings.
        if (varName != "process" && _ctx.TypeEmitterRegistry != null && CanUseStaticTypeStrategy(varName) &&
            !Resolver.HasVariable(varName) && !_ctx.HasVisibleValueBinding(varName))
        {
            var staticStrategy = _ctx.TypeEmitterRegistry.GetStaticStrategy(varName);
            if (staticStrategy != null && !staticStrategy.HasStaticProperty(memberName))
                return true;
        }

        return false;
    }
}
