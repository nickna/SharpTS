using SharpTS.Parsing;
using SharpTS.TypeSystem.Exceptions;

namespace SharpTS.TypeSystem;

/// <summary>
/// Operator type checking - binary, unary, logical, compound assignment.
/// </summary>
/// <remarks>
/// Contains operator handlers:
/// CheckBinary, CheckLogical, CheckNullishCoalescing, CheckTernary,
/// CheckCompoundAssign, CheckCompoundSet, CheckCompoundSetIndex,
/// CheckPrefixIncrement, CheckPostfixIncrement, CheckNonNullAssertion, CheckUnary.
/// </remarks>
public partial class TypeChecker
{
    private TypeInfo CheckBinary(Expr.Binary binary)
    {
        TypeInfo left = CheckExpr(binary.Left);
        TypeInfo right = CheckExpr(binary.Right);
        if (DotNetTypeSynthesizer.TryResolveBinaryOperator(
                left, right, binary.Operator.Type, out var clrResult))
        {
            return clrResult;
        }
        var desc = SemanticOperatorResolver.Resolve(binary.Operator.Type);
        int line = binary.Operator.Line;

        return desc switch
        {
            OperatorDescriptor.Plus => CheckPlusOperator(left, right, line),
            OperatorDescriptor.Arithmetic or OperatorDescriptor.Power => CheckArithmeticBinary(left, right, line),
            OperatorDescriptor.Comparison => CheckComparisonBinary(
                left, right, binary.Left, binary.Right, binary.Operator.Lexeme, line),
            OperatorDescriptor.Equality => CheckEqualityOperator(
                left, right, binary.Left, binary.Right, line),
            OperatorDescriptor.Bitwise or OperatorDescriptor.BitwiseShift => CheckBitwiseBinary(left, right, line),
            OperatorDescriptor.UnsignedRightShift => CheckUnsignedShiftBinary(left, right, line),
            OperatorDescriptor.In => CheckInOperator(right, line),
            OperatorDescriptor.InstanceOf => CheckInstanceOfOperator(left, right, line),
            _ => TypeInfo.Any.Shared
        };
    }

    private TypeInfo CheckEqualityOperator(
        TypeInfo left,
        TypeInfo right,
        Expr leftExpression,
        Expr rightExpression,
        int line)
    {
        // Check()/the execution harness intentionally permits JavaScript-valid comparisons that
        // tsc diagnoses. Compiler and conformance paths collect the stricter TS2367 diagnostics.
        bool collectingDiagnostics = _recoveryMode || _currentModule is not null;
        if (!collectingDiagnostics)
            return TypeInfo.Primitive.Boolean;

        if (IsFreshReferenceExpression(leftExpression) || IsFreshReferenceExpression(rightExpression))
        {
            throw new TypeCheckException(
                "This condition will always return 'false' since JavaScript compares objects by reference, not value.",
                line > 0 ? line : null,
                tsCode: "TS2839");
        }

        bool leftSymbol = ContainsSymbolType(left);
        bool rightSymbol = ContainsSymbolType(right);
        if (leftSymbol != rightSymbol)
        {
            TypeInfo other = leftSymbol ? right : left;
            TypeInfo symbolSide = leftSymbol ? left : right;
            // A nullish scalar is a valid absence check for Symbol values too,
            // whether the comparison is loose or strict and regardless of union members.
            bool nullishComparison = other is TypeInfo.Null or TypeInfo.Undefined;
            bool disjoint = other is TypeInfo.Primitive
                or TypeInfo.NumberLiteral or TypeInfo.String or TypeInfo.StringLiteral
                or TypeInfo.BooleanLiteral or TypeInfo.BigInt or TypeInfo.BigIntLiteral
                or TypeInfo.Null or TypeInfo.Undefined;
            // One Symbol constituent does not make the whole union disjoint:
            // any overlapping non-Symbol arm can still equal the scalar operand.
            if (disjoint && !nullishComparison &&
                !(symbolSide is TypeInfo.Union union && union.FlattenedTypes.Any(member =>
                    member is not (TypeInfo.Symbol or TypeInfo.UniqueSymbol or TypeInfo.Never) &&
                    (IsCompatible(member, other) || IsCompatible(other, member)))))
            {
                throw new TypeCheckException(
                    $"This comparison appears to be unintentional because the types '{left}' and '{right}' have no overlap.",
                    line > 0 ? line : null, tsCode: "TS2367");
            }
        }
        return TypeInfo.Primitive.Boolean;
    }

    private static bool IsFreshReferenceExpression(Expr expression) => expression switch
    {
        Expr.Grouping grouping => IsFreshReferenceExpression(grouping.Expression),
        Expr.ObjectLiteral or Expr.ArrayLiteral or Expr.ArrowFunction => true,
        _ => false,
    };

    private TypeInfo CheckInstanceOfOperator(TypeInfo left, TypeInfo right, int line)
    {
        // Keep this validation scoped to the symbol campaign. The checker intentionally permits
        // some other JavaScript-valid operands today (for example a string literal) even though
        // tsc rejects them, and broadening that behavior belongs to a separate conformance batch.
        bool collectingDiagnostics = _recoveryMode || _currentModule is not null;
        if (collectingDiagnostics && ContainsSymbolType(left) && !CanBeInstanceOfLeftOperand(left))
        {
            throw new TypeCheckException(
                "The left-hand side of an 'instanceof' expression must be of type 'any', an object type or a type parameter.",
                line > 0 ? line : null, tsCode: "TS2358");
        }

        if (collectingDiagnostics && ContainsSymbolType(right) && !CanBeInstanceOfRightOperand(right))
        {
            throw new TypeCheckException(
                "The right-hand side of an 'instanceof' expression must be either of type 'any', a class, function, or other type assignable to the 'Function' interface type, or an object type with a 'Symbol.hasInstance' method.",
                line > 0 ? line : null, tsCode: "TS2359");
        }
        return TypeInfo.Primitive.Boolean;
    }

    private static bool CanBeInstanceOfLeftOperand(TypeInfo type) => type switch
    {
        TypeInfo.Any or TypeInfo.Inferred or TypeInfo.Unknown or TypeInfo.TypeParameter => true,
        TypeInfo.Class or TypeInfo.GenericClass or TypeInfo.Instance or TypeInfo.Interface
            or TypeInfo.Record or TypeInfo.Array or TypeInfo.Tuple or TypeInfo.Function
            or TypeInfo.GenericFunction or TypeInfo.Object => true,
        TypeInfo.Union union => union.FlattenedTypes.All(CanBeInstanceOfLeftOperand),
        _ => false,
    };

    private static bool CanBeInstanceOfRightOperand(TypeInfo type) => type switch
    {
        TypeInfo.Any or TypeInfo.Inferred or TypeInfo.Class or TypeInfo.GenericClass
            or TypeInfo.Function or TypeInfo.GenericFunction or TypeInfo.OverloadedFunction => true,
        TypeInfo.Interface itf => itf.IsCallable || itf.Members.ContainsKey("@@hasInstance"),
        TypeInfo.Record record => record.IsCallable || record.Fields.ContainsKey("@@hasInstance"),
        TypeInfo.Union union => union.FlattenedTypes.All(CanBeInstanceOfRightOperand),
        _ => false,
    };

    /// <summary>
    /// The `in` operator: the right operand must be an object / `any` / type parameter. tsc rejects
    /// a symbol right operand (`"" in Symbol.toPrimitive`) with TS2322. Scoped to symbol so we don't
    /// newly reject other non-object right operands the checker currently tolerates.
    /// </summary>
    private TypeInfo CheckInOperator(TypeInfo right, int line)
    {
        if (right is TypeInfo.Symbol or TypeInfo.UniqueSymbol or
            TypeInfo.IndexedAccess { ObjectType: TypeInfo.TypeParameter })
            throw new TypeCheckException($"Type '{right}' is not assignable to type 'object'.", line > 0 ? line : null, tsCode: "TS2322");
        return TypeInfo.Primitive.Boolean;
    }

    /// <summary>
    /// True if this type is Any, Inferred, or a Union containing an Any/Inferred arm.
    /// A union that includes 'any' is effectively permissive (JS semantics); operators
    /// should not reject the other arms in that case.
    /// </summary>
    private static bool IsAnyPermissive(TypeInfo t) =>
        t is TypeInfo.Any or TypeInfo.Inferred
        || (t is TypeInfo.Union u && u.FlattenedTypes.Any(inner => inner is TypeInfo.Any or TypeInfo.Inferred));

    private TypeInfo CheckPlusOperator(TypeInfo left, TypeInfo right, int line = 0)
    {
        bool IsNumericOperand(TypeInfo type) => IsTypeOfKind(type, operand =>
            IsBareNumberType(operand) || operand is TypeInfo.Enum { IsScalar: true, Kind: EnumKind.Numeric });
        bool IsStringOperand(TypeInfo type) => IsTypeOfKind(type, operand =>
            operand is TypeInfo.String or TypeInfo.StringLiteral
                or TypeInfo.Enum { IsScalar: true, Kind: EnumKind.String });
        // symbol poisons '+' even against `any` (unlike every other operator category here, which
        // bypasses on `any`) — checked first, before the any-bypass below. tsc picks between two
        // diagnostics depending on the OTHER operand: a bare number opposite symbol (or symbol on
        // both sides) gets the generic "cannot be applied to types 'A' and 'B'"; anything else
        // (string, any, or a union merely containing symbol like `sym || ""`) gets the
        // symbol-specific "The '+' operator cannot be applied to type 'symbol'".
        bool leftHasSymbol = ContainsSymbolType(left);
        bool rightHasSymbol = ContainsSymbolType(right);
        if (leftHasSymbol || rightHasSymbol)
        {
            // A plain pattern match, not a helper built on the Any-permissive IsTypeOfKind (which
            // would treat `any` as satisfying "is symbol" and wrongly make `s + a` look pure-symbol).
            bool bothPureSymbol = left is TypeInfo.Symbol or TypeInfo.UniqueSymbol
                && right is TypeInfo.Symbol or TypeInfo.UniqueSymbol;
            bool otherIsBareNumber = (leftHasSymbol && IsBareNumberType(right)) || (rightHasSymbol && IsBareNumberType(left));
            if (bothPureSymbol || otherIsBareNumber)
                throw new TypeCheckException($"Operator '+' cannot be applied to types '{left}' and '{right}'.", line > 0 ? line : null, tsCode: "TS2365");
            throw new TypeCheckException("The '+' operator cannot be applied to type 'symbol'.", line > 0 ? line : null, tsCode: "TS2469");
        }
        // Never is assignable to each primitive operand domain. Choose the other
        // operand's numeric domain first, then TypeScript's string fallback. Keep
        // symbol rejection above this branch, including when the other side is never.
        if (left is TypeInfo.Never || right is TypeInfo.Never)
        {
            TypeInfo other = left is TypeInfo.Never ? right : left;
            if (other is TypeInfo.Never || !IsAnyPermissive(other) && IsNumericOperand(other))
                return TypeInfo.Primitive.Number;
            if (!IsAnyPermissive(other) && IsBigInt(other))
                return TypeInfo.BigInt.Shared;
            return TypeInfo.String.Shared;
        }
        // Any/Inferred (incl. in unions) bypasses type checking - return any
        if (IsAnyPermissive(left) || IsAnyPermissive(right)) return TypeInfo.Any.Shared;
        if (IsBigInt(left) && IsBigInt(right)) return TypeInfo.BigInt.Shared;
        if (IsNumericOperand(left) && IsNumericOperand(right)) return TypeInfo.Primitive.Number;
        if (IsStringOperand(left) || IsStringOperand(right)) return TypeInfo.String.Shared;
        if ((IsBigInt(left) && IsNumericOperand(right)) || (IsNumericOperand(left) && IsBigInt(right)))
            throw new TypeCheckException("Cannot mix bigint and number in arithmetic operations. Use explicit BigInt() or Number() conversion.", line > 0 ? line : null, tsCode: "TS2365");
        throw new TypeCheckException("Operator '+' cannot be applied to types '" + left + "' and '" + right + "'.", line > 0 ? line : null, tsCode: "TS2365");
    }

    /// <summary>Exactly a number primitive or number-literal type — deliberately NOT the
    /// Any-permissive <see cref="IsNumber"/> (which treats `any` as "is a number" for ordinary
    /// operand compatibility checks); this is used to pick between two symbol-vs-other-operand
    /// diagnostic messages where `any` must NOT be treated as "the other side was a number".</summary>
    private static bool IsBareNumberType(TypeInfo t) => t is TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER } or TypeInfo.NumberLiteral;

    private TypeInfo? NumericBinaryResult(TypeInfo left, TypeInfo right)
    {
        // Never can inhabit either numeric domain. Test number first so two
        // never operands retain TypeScript's number result rather than bigint.
        if ((left is TypeInfo.Never || IsNumber(left)) && (right is TypeInfo.Never || IsNumber(right)))
            return TypeInfo.Primitive.Number;
        if ((left is TypeInfo.Never || IsBigInt(left)) && (right is TypeInfo.Never || IsBigInt(right)))
            return TypeInfo.BigInt.Shared;
        return null;
    }

    private TypeInfo CheckArithmeticBinary(TypeInfo left, TypeInfo right, int line = 0)
    {
        // Any/Inferred (incl. in unions) bypasses type checking
        if (IsAnyPermissive(left) || IsAnyPermissive(right))
            return TypeInfo.Any.Shared;
        // Allow number+number OR bigint+bigint, NOT mixed
        if (NumericBinaryResult(left, right) is { } result)
            return result;
        if ((IsBigInt(left) && IsNumber(right)) || (IsNumber(left) && IsBigInt(right)))
            throw new TypeCheckException("Cannot mix bigint and number in arithmetic operations. Use explicit BigInt() or Number() conversion.", line > 0 ? line : null, tsCode: "TS2365");
        RecordInvalidArithmeticOperand(left, right, line);
        return TypeInfo.Any.Shared;
    }

    /// <summary>
    /// tsc reports each invalid arithmetic/bitwise operand independently — TS2362 for the left side,
    /// TS2363 for the right — so both can fire on the same expression (`s * s` where `s: symbol`
    /// gets two diagnostics, `s * 0` gets only the one for `s`). Always throws, like every other
    /// operator check in this file, so single-shot (non-recovery) callers still see an exception;
    /// when BOTH sides are invalid, the one NOT thrown is recorded directly first, so recovery
    /// mode's per-statement catch (which records whichever one propagates) still ends up with both.
    /// </summary>
    private void RecordInvalidArithmeticOperand(TypeInfo left, TypeInfo right, int line)
    {
        const string message = "An arithmetic operand must be of type 'any', 'number', 'bigint' or an enum type.";
        bool leftInvalid = left is not TypeInfo.Never && !IsNumber(left) && !IsBigInt(left);
        bool rightInvalid = right is not TypeInfo.Never && !IsNumber(right) && !IsBigInt(right);
        if (leftInvalid && rightInvalid)
            RecordTypeError(new TypeCheckException(message, line: line > 0 ? line : null, tsCode: "TS2363"));
        if (leftInvalid)
            throw new TypeCheckException(message, line > 0 ? line : null, tsCode: "TS2362");
        throw new TypeCheckException(message, line > 0 ? line : null, tsCode: "TS2363");
    }

    private TypeInfo CheckComparisonBinary(
        TypeInfo left,
        TypeInfo right,
        Expr leftExpression,
        Expr rightExpression,
        string op,
        int line = 0)
    {
        ReportPossiblyUndefinedEvolvingAny(leftExpression);
        ReportPossiblyUndefinedEvolvingAny(rightExpression);
        return CheckComparisonOperandTypes(left, right, op, line);
    }

    private TypeInfo CheckComparisonOperandTypes(TypeInfo left, TypeInfo right, string op, int line = 0)
    {
        // Any/Inferred (incl. in unions) bypasses type checking
        if (IsAnyPermissive(left) || IsAnyPermissive(right))
            return TypeInfo.Primitive.Boolean;
        // Allow number vs number, bigint vs bigint, or string vs string
        // (JS AbstractRelationalComparison: both strings → lexicographic).
        if (NumericBinaryResult(left, right) is not null
            || (IsString(left) && IsString(right)))
            return TypeInfo.Primitive.Boolean;
        if ((IsBigInt(left) && IsNumber(right)) || (IsNumber(left) && IsBigInt(right)))
            throw new TypeCheckException("Cannot compare bigint and number directly. Use explicit conversion.", line > 0 ? line : null, tsCode: "TS2365");
        // tsc has a symbol-specific message for relational comparisons (one diagnostic for the whole
        // expression, unlike the arithmetic per-side TS2362/2363 split above).
        if (ContainsSymbolType(left) || ContainsSymbolType(right))
            throw new TypeCheckException($"The '{op}' operator cannot be applied to type 'symbol'.", line > 0 ? line : null, tsCode: "TS2469");
        throw new TypeCheckException($"Comparison operands must be numbers, bigints, or strings of the same type. Got '{left}' and '{right}'.", line > 0 ? line : null, tsCode: "TS2365");
    }

    private void ReportPossiblyUndefinedEvolvingAny(Expr expression)
    {
        if (expression is Expr.Grouping grouping)
        {
            ReportPossiblyUndefinedEvolvingAny(grouping.Expression);
            return;
        }
        if (expression is not Expr.Variable variable ||
            _environment.GetValueBinding(variable.Name.Lexeme) is not { } symbol ||
            !_implicitAnyVarSymbols.TryGetValue(symbol, out var declaration) ||
            _definiteAssignmentStack.Count != declaration.FlowDepth)
        {
            return;
        }

        RecordTypeError(new TypeCheckException(
            $"'{variable.Name.Lexeme}' is possibly 'undefined'.",
            variable.Name.Line,
            tsCode: "TS18048"));
    }

    private TypeInfo CheckBitwiseBinary(TypeInfo left, TypeInfo right, int line = 0)
    {
        // Any/Inferred (incl. in unions) bypasses type checking
        if (IsAnyPermissive(left) || IsAnyPermissive(right))
            return TypeInfo.Any.Shared;
        // Allow both number and bigint (separately)
        if (NumericBinaryResult(left, right) is { } result)
            return result;
        if ((IsBigInt(left) && IsNumber(right)) || (IsNumber(left) && IsBigInt(right)))
            throw new TypeCheckException("Cannot mix bigint and number in bitwise operations.", line > 0 ? line : null, tsCode: "TS2365");
        // Same per-side TS2362/TS2363 split as arithmetic — tsc uses the identical codes for bitwise.
        RecordInvalidArithmeticOperand(left, right, line);
        return TypeInfo.Any.Shared;
    }

    private TypeInfo CheckUnsignedShiftBinary(TypeInfo left, TypeInfo right, int line = 0)
    {
        // Any/Inferred (incl. in unions) bypasses type checking
        if (IsAnyPermissive(left) || IsAnyPermissive(right))
            return TypeInfo.Any.Shared;
        // Unsigned right shift - NOT SUPPORTED for bigint in TypeScript!
        if (IsBigInt(left) || IsBigInt(right))
            throw new TypeCheckException("Unsigned right shift (>>>) is not supported for bigint.", line > 0 ? line : null, tsCode: "TS2365");
        if (NumericBinaryResult(left, right) is null)
        {
            // Bigint has already been rejected; retain the ordinary per-side
            // operand diagnostics while admitting never as a numeric operand.
            RecordInvalidArithmeticOperand(left, right, line);
        }
        return TypeInfo.Primitive.Number;
    }

    private TypeInfo CheckLogical(Expr.Logical logical)
    {
        TypeInfo leftType = CheckExpr(logical.Left);
        var incomingFlow = CaptureValueFlow();
        var tryWrites = CaptureTryValueWrites();
        var jumps = CaptureValueFlowJumps();
        ValueFlowState rightFlow;

        Expr truthinessOperand = logical.Left is Expr.Grouping grouping
            ? grouping.Expression
            : logical.Left;
        if (truthinessOperand is Expr.ObjectLiteral)
        {
            throw new TypeCheckException(
                "This kind of expression is always truthy.",
                line: TryGetExprLine(truthinessOperand), tsCode: "TS2872");
        }

        // Apply expression-level narrowing for the right operand
        // For &&: right is evaluated when left is truthy, so apply "narrowed" types
        // For ||: right is evaluated when left is falsy, so apply "excluded" types.
        //   The || case decomposes a disjunction LHS (De Morgan: !(A || B) =
        //   !A && !B), so `a == null || b == null || a.length` narrows both
        //   a and b for the last operand (#216). An && LHS contributes nothing
        //   to || — its negation is itself a disjunction.
        TypeInfo rightType;
        var loopGuards = AnalyzeLoopExitGuards(logical.Left);
        var rightLoopGuards = logical.Operator.Type == TokenType.AND_AND ? loopGuards?.Then : loopGuards?.Else;
        var skippedLoopFlow = ApplyLoopExitGuards(incomingFlow,
            logical.Operator.Type == TokenType.AND_AND ? loopGuards?.Else : loopGuards?.Then);
        var narrowings = logical.Operator.Type == TokenType.OR_OR
            ? CollectDisjunctGuards(logical.Left)
            : AnalyzeCompoundTypeGuards(logical.Left);
        var trueLeftGuards = logical.Operator.Type == TokenType.OR_OR
            ? AnalyzeCompoundTypeGuards(logical.Left) : [];
        _checkedAndGuards.Remove(logical);
        _checkedOrGuards.Remove(logical);
        using var conditionWrites = BeginConditionWriteCapture();

        if (narrowings.Count > 0)
        {
            bool isAnd = logical.Operator.Type == TokenType.AND_AND;

            // Build environment with variable narrowings
            var narrowedEnv = new TypeEnvironment(_environment);
            foreach (var (path, narrowedType, excludedType) in narrowings)
            {
                if (path is Narrowing.NarrowingPath.Variable varPath)
                {
                    narrowedEnv.Define(varPath.Name, isAnd ? narrowedType : excludedType);
                }
            }

            // Build context with property narrowings
            var narrowedContext = Narrowing.NarrowingContext.Empty;
            foreach (var (path, narrowedType, excludedType) in narrowings)
            {
                if (path is not Narrowing.NarrowingPath.Variable)
                {
                    narrowedContext = narrowedContext.WithNarrowing(path, isAnd ? narrowedType : excludedType);
                }
            }

            // Check right side with narrowings applied
            using (new EnvironmentScope(this, narrowedEnv))
            {
                if (!narrowedContext.IsEmpty)
                {
                    PushNarrowingContext(narrowedContext);
                }
                try
                {
                    ApplyCheckedConditionLoopOrigins(logical.Left, isAnd);
                    rightType = CheckValueFlowExpression(logical.Right, null, out rightFlow, rightLoopGuards);
                }
                finally
                {
                    if (!narrowedContext.IsEmpty)
                    {
                        PopNarrowingContext();
                    }
                }
            }
        }
        else
        {
            ApplyCheckedConditionLoopOrigins(logical.Left, logical.Operator.Type == TokenType.AND_AND);
            rightType = CheckValueFlowExpression(logical.Right, null, out rightFlow, rightLoopGuards);
        }

        if (logical.Operator.Type == TokenType.AND_AND)
            CompleteCheckedAndGuards(logical, conditionWrites, narrowings, rightFlow);
        else
            CompleteCheckedOrGuards(logical, conditionWrites, narrowings, trueLeftGuards, incomingFlow, rightFlow);
        bool? leftTruth = IsAlwaysFalsy(leftType) ? false : IsAlwaysTruthy(leftType) ? true : null;
        bool? runsRight = logical.Operator.Type == TokenType.AND_AND ? leftTruth : leftTruth is null ? null : !leftTruth;
        if (runsRight == false)
        {
            JoinValueFlow(incomingFlow, skippedLoopFlow);
            RestoreTryValueWrites(tryWrites);
            RestoreValueFlowJumps(jumps);
        }
        else if (runsRight == true) JoinValueFlow(incomingFlow, rightFlow);
        else JoinValueFlow(incomingFlow, skippedLoopFlow, rightFlow);

        // In JavaScript/TypeScript, || and && return one of their operands, not a boolean.
        // - `a || b` returns `a` if truthy, otherwise `b`. Type is A | B.
        // - `a && b` returns `a` if falsy, otherwise `b`. Type is A | B.

        // If one type is `any`, return `any`
        if (leftType is TypeInfo.Any || rightType is TypeInfo.Any)
        {
            return TypeInfo.Any.Shared;
        }

        // Keep callable/class alternatives in source order. Collapsing one to the broader
        // assignable signature loses the left-hand JSX signature that TypeScript uses when it
        // synthesizes props for `const C = A || B; <C />`.
        if (IsLogicalCallableCandidate(leftType) && IsLogicalCallableCandidate(rightType))
            return new TypeInfo.Union([leftType, rightType]);

        // Structural empty-object compatibility must not erase a primitive symbol arm. Keeping the
        // union is what lets `(Symbol() || {}) instanceof Object` retain its object possibility.
        if (ContainsSymbolType(leftType) != ContainsSymbolType(rightType)
            && (CanBeInstanceOfLeftOperand(leftType) || CanBeInstanceOfLeftOperand(rightType)))
        {
            return new TypeInfo.Union([leftType, rightType]);
        }

        // Only the truthy part of the left operand can be the value of `a || b`; only its falsy
        // part can be the value of `a && b`. This is especially visible after initializer flow
        // narrowing (`const value: string | null = null`): `value || "default"` is just the RHS,
        // not `null | "default"`.
        TypeInfo resultLeftType = logical.Operator.Type == TokenType.OR_OR
            ? NarrowLogicalTruthy(leftType)
            : NarrowLogicalFalsy(leftType);
        if (resultLeftType is TypeInfo.Never)
            return rightType;

        // If one is assignable to the other, return the broader type
        if (IsCompatible(resultLeftType, rightType))
        {
            return rightType;
        }
        if (IsCompatible(rightType, resultLeftType))
        {
            return resultLeftType;
        }

        // Otherwise, return the union of both types
        return new TypeInfo.Union([resultLeftType, rightType]);
    }

    private static bool IsLogicalCallableCandidate(TypeInfo type) => type switch
    {
        TypeInfo.Function or TypeInfo.GenericFunction or TypeInfo.OverloadedFunction or
            TypeInfo.GenericOverloadedFunction or TypeInfo.OverloadSet or TypeInfo.Class or
            TypeInfo.MutableClass or TypeInfo.GenericClass or TypeInfo.InstantiatedGeneric => true,
        TypeInfo.Record { CallSignatures.Count: > 0 } or
            TypeInfo.Interface { CallSignatures.Count: > 0 } => true,
        _ => false,
    };

    private TypeInfo CheckNullishCoalescing(Expr.NullishCoalescing nc)
    {
        TypeInfo leftType = CheckExpr(nc.Left);
        var incomingFlow = CaptureValueFlow();
        var skippedFlow = incomingFlow;
        Expr left = nc.Left;
        while (left is Expr.Grouping grouping) left = grouping.Expression;
        TypeInfo? skippedLeftType = null;
        if (left is Expr.Variable variable && _environment.GetValueBinding(variable.Name.Lexeme) is { } symbol &&
            incomingFlow.Bindings.TryGetValue(symbol, out var binding))
        {
            skippedLeftType = ExcludeNullUndefined(leftType);
            var bindings = new Dictionary<BindingSymbol, ValueFlowBinding>(incomingFlow.Bindings, ReferenceEqualityComparer.Instance)
            {
                [symbol] = binding with { Type = skippedLeftType }
            };
            skippedFlow = incomingFlow with { Bindings = bindings };
        }
        skippedFlow = ApplyLoopExitGuards(skippedFlow, LoopNullishGuard(nc.Left, nullish: false));
        TypeInfo rightType = CheckValueFlowExpression(nc.Right, null, out var rightFlow, LoopNullishGuard(nc.Left, nullish: true));
        if (skippedLeftType is TypeInfo.Never) JoinValueFlow(incomingFlow, rightFlow);
        else JoinValueFlow(incomingFlow, skippedFlow, rightFlow);

        // Remove null and undefined from left type since ?? handles both cases
        TypeInfo nonNullishLeft = leftType;
        if (leftType is TypeInfo.Union u && (u.ContainsNull || u.ContainsUndefined))
        {
            var nonNullishTypes = u.FlattenedTypes.Where(t => t is not TypeInfo.Null and not TypeInfo.Undefined).ToList();
            nonNullishLeft = nonNullishTypes.Count == 0 ? rightType :
                nonNullishTypes.Count == 1 ? nonNullishTypes[0] :
                new TypeInfo.Union(nonNullishTypes);
        }
        else if (leftType is TypeInfo.Null or TypeInfo.Undefined)
        {
            return rightType;  // null/undefined ?? right = right
        }

        // Return whichever of the two is the wider type (the other is assignable to it) — same
        // "pick wider of two" pattern as CheckTernary/CheckLogicalAssign; this one previously
        // returned nonNullishLeft unconditionally even when rightType was the wider of the two.
        if (IsCompatible(nonNullishLeft, rightType))
        {
            return nonNullishLeft;
        }
        if (IsCompatible(rightType, nonNullishLeft))
        {
            return rightType;
        }

        // Otherwise return union of non-nullish left and right
        return new TypeInfo.Union([nonNullishLeft, rightType]);
    }

    private TypeInfo CheckTernary(Expr.Ternary ternary, TypeInfo? contextualType = null)
    {
        CheckExpr(ternary.Condition);
        var incomingFlow = CaptureValueFlow();
        var loopGuards = AnalyzeLoopExitGuards(ternary.Condition);
        ValueFlowState? thenFlow = null, elseFlow = null;

        TypeInfo CheckBranch(bool then)
        {
            RestoreValueFlow(incomingFlow);
            ApplyCheckedConditionLoopOrigins(ternary.Condition, then);
            var tryWrites = CaptureTryValueWrites();
            var jumps = CaptureValueFlowJumps();
            TypeInfo result = CheckValueFlowExpression(then ? ternary.ThenBranch : ternary.ElseBranch,
                contextualType, out var exit, then ? loopGuards?.Then : loopGuards?.Else);
            if (then) thenFlow = exit; else elseFlow = exit;
            if (CheckedConditionTruthiness(ternary.Condition) == !then)
            {
                RestoreTryValueWrites(tryWrites);
                RestoreValueFlowJumps(jumps);
            }
            return result;
        }

        // Apply expression-level narrowing for the branches
        var narrowings = AnalyzeCompoundTypeGuards(ternary.Condition);

        TypeInfo thenType;
        TypeInfo elseType;

        if (narrowings.Count > 0)
        {
            // Build environment with variable narrowings for then branch (condition is true)
            var thenEnv = new TypeEnvironment(_environment);
            foreach (var (path, narrowedType, _) in narrowings)
            {
                if (path is Narrowing.NarrowingPath.Variable varPath)
                {
                    thenEnv.Define(varPath.Name, narrowedType);
                }
            }

            // Build context with property narrowings for then branch
            var thenContext = Narrowing.NarrowingContext.Empty;
            foreach (var (path, narrowedType, _) in narrowings)
            {
                if (path is not Narrowing.NarrowingPath.Variable)
                {
                    thenContext = thenContext.WithNarrowing(path, narrowedType);
                }
            }

            // Check then branch with narrowings applied
            using (new EnvironmentScope(this, thenEnv))
            {
                if (!thenContext.IsEmpty)
                {
                    PushNarrowingContext(thenContext);
                }
                try
                {
                    thenType = CheckBranch(then: true);
                }
                finally
                {
                    if (!thenContext.IsEmpty)
                    {
                        PopNarrowingContext();
                    }
                }
            }

            // Build environment with variable narrowings for else branch (condition is false)
            var elseEnv = new TypeEnvironment(_environment);
            foreach (var (path, _, excludedType) in narrowings)
            {
                if (path is Narrowing.NarrowingPath.Variable varPath)
                {
                    elseEnv.Define(varPath.Name, excludedType);
                }
            }

            // Build context with property narrowings for else branch
            var elseContext = Narrowing.NarrowingContext.Empty;
            foreach (var (path, _, excludedType) in narrowings)
            {
                if (path is not Narrowing.NarrowingPath.Variable)
                {
                    elseContext = elseContext.WithNarrowing(path, excludedType);
                }
            }

            // Check else branch with excluded types applied
            using (new EnvironmentScope(this, elseEnv))
            {
                if (!elseContext.IsEmpty)
                {
                    PushNarrowingContext(elseContext);
                }
                try
                {
                    elseType = CheckBranch(then: false);
                }
                finally
                {
                    if (!elseContext.IsEmpty)
                    {
                        PopNarrowingContext();
                    }
                }
            }
        }
        else
        {
            bool? constantCondition = ternary.Condition is Expr.Literal { Value: bool value }
                ? value
                : null;

            if (constantCondition == false)
                _suppressVariableUseBeforeAssignment++;
            try
            {
                thenType = CheckBranch(then: true);
            }
            finally
            {
                if (constantCondition == false)
                    _suppressVariableUseBeforeAssignment--;
            }

            if (constantCondition == true)
                _suppressVariableUseBeforeAssignment++;
            try
            {
                elseType = CheckBranch(then: false);
            }
            finally
            {
                if (constantCondition == true)
                    _suppressVariableUseBeforeAssignment--;
            }
        }

        bool? truth = CheckedConditionTruthiness(ternary.Condition);
        if (truth == true) JoinValueFlow(incomingFlow, thenFlow ?? incomingFlow);
        else if (truth == false) JoinValueFlow(incomingFlow, elseFlow ?? incomingFlow);
        else JoinValueFlow(incomingFlow, thenFlow ?? incomingFlow, elseFlow ?? incomingFlow);

        // Return whichever branch type is the wider of the two (the other is assignable to it),
        // or thenType if they're mutually compatible (e.g. identical types).
        if (IsCompatible(thenType, elseType))
        {
            return thenType;
        }
        if (IsCompatible(elseType, thenType))
        {
            return elseType;
        }

        // Return union of both branch types
        return new TypeInfo.Union([thenType, elseType]);
    }

    private TypeInfo CheckCompoundAssign(Expr.CompoundAssign compound)
    {
        TypeInfo varType = LookupVariable(compound.Name);
        TypeInfo valueType = CheckExpr(compound.Value);

        // Invalidate any narrowings affected by this assignment
        var assignedPath = new Narrowing.NarrowingPath.Variable(compound.Name.Lexeme);
        InvalidateNarrowingsFor(assignedPath);

        int line = compound.Operator.Line;

        if (DotNetTypeSynthesizer.TryResolveCompoundOperator(
                varType, valueType, compound.Operator.Type, out var clrResult))
        {
            if (!IsCompatible(varType, clrResult))
            {
                throw new TypeCheckException(
                    $"Operator result type '{clrResult}' is not assignable to '{varType}'.",
                    line: line > 0 ? line : null,
                    tsCode: "TS2322");
            }
            return clrResult;
        }

        // For += with strings, allow string concatenation
        if (compound.Operator.Type == TokenType.PLUS_EQUAL)
        {
            // Same symbol-vs-other-operand branching as binary '+' (CheckPlusOperator) — checked
            // FIRST, ahead of the string-concatenation shortcut below: symbol poisons '+=' even
            // against `any` or a string LHS (`str += sym` still errors).
            bool leftHasSymbol = ContainsSymbolType(varType);
            bool rightHasSymbol = ContainsSymbolType(valueType);
            if (leftHasSymbol || rightHasSymbol)
            {
                bool bothPureSymbol = varType is TypeInfo.Symbol or TypeInfo.UniqueSymbol
                    && valueType is TypeInfo.Symbol or TypeInfo.UniqueSymbol;
                bool otherIsBareNumber = (leftHasSymbol && IsBareNumberType(valueType)) || (rightHasSymbol && IsBareNumberType(varType));
                if (bothPureSymbol || otherIsBareNumber)
                    throw new TypeCheckException($"Operator '+=' cannot be applied to types '{varType}' and '{valueType}'.", line: line > 0 ? line : null, tsCode: "TS2365");
                throw new TypeCheckException("The '+=' operator cannot be applied to type 'symbol'.", line: line > 0 ? line : null, tsCode: "TS2469");
            }

            if (valueType is TypeInfo.Never && (IsNumber(varType) || IsBigInt(varType)))
                return varType;
            TypeInfo result = CheckPlusOperator(varType, valueType, line);
            if (!IsCompatible(WidenLiteralType(varType), result))
                throw new TypeCheckException("Compound assignment requires numeric operands.", tsCode: "TS2365");
            return varType;
        }

        // Compound numeric operations use the same number/bigint pairing rules as their
        // binary forms, retaining per-operand diagnostics for nonnumeric operands.
        if ((!IsNumber(varType) && !IsBigInt(varType)) ||
            (valueType is not TypeInfo.Never && !IsNumber(valueType) && !IsBigInt(valueType)))
        {
            RecordInvalidArithmeticOperand(varType, valueType, line);
        }
        if (compound.Operator.Type == TokenType.GREATER_GREATER_GREATER_EQUAL)
            CheckUnsignedShiftBinary(varType, valueType, line);
        else if (valueType is not TypeInfo.Never)
            CheckArithmeticBinary(varType, valueType, line);

        return varType;
    }

    private TypeInfo CheckCompoundSet(Expr.CompoundSet compound)
    {
        TypeInfo objType = CheckExpr(compound.Object);
        CheckReadonlyRecordProperty(objType, compound.Name.Lexeme, compound.Name.Line);
        EnsureWritableClassIndex(objType, new TypeInfo.StringLiteral(compound.Name.Lexeme), new Expr.Literal(compound.Name.Lexeme));
        EnsureWritableInterfaceIndex(objType, new TypeInfo.StringLiteral(compound.Name.Lexeme), new Expr.Literal(compound.Name.Lexeme));
        TypeInfo valueType = CheckExpr(compound.Value);

        // Invalidate any narrowings affected by this property assignment
        var basePath = ExtractNarrowingPath(compound.Object);
        if (basePath != null)
        {
            var assignedPath = new Narrowing.NarrowingPath.PropertyAccess(basePath, compound.Name.Lexeme);
            InvalidateNarrowingsFor(assignedPath);
        }

        if (DotNetTypeSynthesizer.TryGetClrType(objType, out _))
        {
            TypeInfo memberType = CheckGetOnType(objType, compound.Name);
            if (DotNetTypeSynthesizer.TryResolveCompoundOperator(
                    memberType, valueType, compound.Operator.Type, out var clrResult))
            {
                if (!IsCompatible(memberType, clrResult))
                {
                    throw new TypeCheckException(
                        $"Operator result type '{clrResult}' is not assignable to '{memberType}'.",
                        line: compound.Operator.Line > 0 ? compound.Operator.Line : null,
                        tsCode: "TS2322");
                }
                return clrResult;
            }
        }

        return TypeInfo.Any.Shared;
    }

    private TypeInfo CheckCompoundSetIndex(Expr.CompoundSetIndex compound)
    {
        TypeInfo objType = CheckExpr(compound.Object);
        TypeInfo indexType = CheckExpr(compound.Index);
        TypeInfo writeTarget = TryGetLiteralPropertyKeys(indexType, out var writeKeys)
            ? CompoundMemberWriteTarget(objType, writeKeys, compound.Operator.Line, enforceAccessibility: false)! : objType;
        CheckReadonlyRecordIndex(writeTarget, indexType, compound.Operator.Line);
        EnsureWritableClassIndex(objType, indexType, compound.Index);
        EnsureWritableInterfaceIndex(objType, indexType, compound.Index);
        TypeInfo valueType = CheckExpr(compound.Value);

        // Invalidate any narrowings affected by this index assignment
        var basePath = ExtractNarrowingPath(compound.Object);
        if (basePath != null)
        {
            Narrowing.NarrowingPath? assignedPath = null;

            // For numeric literal index, create ElementAccess path
            if (compound.Index is Expr.Literal { Value: double d } && d == Math.Floor(d) && d >= 0)
            {
                assignedPath = new Narrowing.NarrowingPath.ElementAccess(basePath, (int)d);
            }
            else
            {
                // For computed index, conservatively invalidate the entire object's narrowings
                assignedPath = basePath;
            }

            InvalidateNarrowingsFor(assignedPath);
        }

        if (DotNetTypeSynthesizer.TryGetClrType(objType, out _))
        {
            TokenType keyType = indexType switch
            {
                TypeInfo.String or TypeInfo.StringLiteral => TokenType.TYPE_STRING,
                TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER } or TypeInfo.NumberLiteral =>
                    TokenType.TYPE_NUMBER,
                _ => TokenType.EOF
            };
            TypeInfo? elementType = GetClassIndexType(objType, keyType);
            if (elementType != null &&
                DotNetTypeSynthesizer.TryResolveCompoundOperator(
                    elementType, valueType, compound.Operator.Type, out var clrResult))
            {
                if (!IsCompatible(elementType, clrResult))
                {
                    throw new TypeCheckException(
                        $"Operator result type '{clrResult}' is not assignable to '{elementType}'.",
                        line: compound.Operator.Line > 0 ? compound.Operator.Line : null,
                        tsCode: "TS2322");
                }
                return clrResult;
            }
        }

        if (objType is TypeInfo.TypeParameter genericObject &&
            IndexDomainReferencesTypeParameter(indexType, genericObject))
            throw new TypeCheckException(
                $"Type 'number' is not assignable to type '{genericObject}[{indexType}]'.",
                compound.Operator.Line,
                tsCode: "TS2322");

        bool arrayLength = objType is TypeInfo.Array && IsArrayLengthKey(indexType);
        bool canonicalArrayStringIndex = objType is TypeInfo.Array &&
            TryGetStringLiteralKeys(indexType, out var stringKeys) &&
            stringKeys.All(key => Runtime.Types.PropertySemantics.TryGetArrayIndex(key, out _));
        bool ordinaryPropertyKey = (IsObjectType(writeTarget) ||
            objType is TypeInfo.Any or TypeInfo.Object or TypeInfo.MutableClass or
                TypeInfo.Function or TypeInfo.GenericFunction or TypeInfo.OverloadedFunction or TypeInfo.OverloadSet) &&
            objType is not (TypeInfo.Array or TypeInfo.Tuple or TypeInfo.TypedArray) &&
            IsPropertyKeyDomain(indexType);
        if (!IsNumber(indexType) && !arrayLength && !canonicalArrayStringIndex && !ordinaryPropertyKey)
            throw new TypeCheckException("Array index must be a number.", tsCode: "TS7053");

        if (objType is TypeInfo.Tuple { IsReadonly: true })
        {
            if (indexType is TypeInfo.NumberLiteral literalIndex)
                throw new TypeCheckException(
                    $"Cannot assign to '{literalIndex.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}' because it is a read-only property.",
                    compound.Operator.Line > 0 ? compound.Operator.Line : null, tsCode: "TS2540");
            throw new TypeCheckException(
                $" Index signature in type '{objType}' only permits reading.",
                compound.Operator.Line > 0 ? compound.Operator.Line : null, tsCode: "TS2542");
        }

        if (objType is TypeInfo.Array arrayType)
        {
            // Every compound assignment writes through the same readonly index signature.
            if (arrayType.IsReadonly)
                throw new TypeCheckException(
                    $" Index signature in type '{objType}' only permits reading.",
                    compound.Operator.Line > 0 ? compound.Operator.Line : null, tsCode: "TS2542");

            TypeInfo slotType = arrayLength ? TypeInfo.Primitive.Number : arrayType.ElementType;
            if (compound.Operator.Type == TokenType.PLUS_EQUAL)
            {
                int line = compound.Operator.Line;
                // A never-valued RHS does not complete the write. Retain the
                // existing numeric compound result rather than rejecting number + never.
                if (valueType is TypeInfo.Never && IsNumber(slotType))
                    return slotType;

                TypeInfo result = CheckPlusOperator(slotType, valueType, line);
                // A known string operand fixes the concatenation result even
                // when the other operand is any. Validate Symbols above first.
                if (result is TypeInfo.Any &&
                    (IsKnownStringOperand(slotType) || IsKnownStringOperand(valueType)))
                    result = TypeInfo.String.Shared;
                // Compound arithmetic widens literal slots, but its result must
                // still fit the writable element domain (e.g. not string into number[]).
                if (!IsCompatible(WidenLiteralType(slotType), result))
                    throw new TypeCheckException(
                        $"Type '{result}' is not assignable to type '{slotType}'.",
                        line > 0 ? line : null, tsCode: "TS2322");
                return result;

                static bool IsKnownStringOperand(TypeInfo type) => type switch
                {
                    TypeInfo.String or TypeInfo.StringLiteral => true,
                    TypeInfo.Union union => union.FlattenedTypes.All(IsKnownStringOperand),
                    TypeInfo.TypeParameter { Constraint: { } constraint } => IsKnownStringOperand(constraint),
                    _ => false,
                };
            }

            if (!IsNumber(slotType) || (valueType is not TypeInfo.Never && !IsNumber(valueType)))
                throw new TypeCheckException("Compound assignment requires numeric operands.", tsCode: "TS2365");
            return slotType;
        }

        return TypeInfo.Any.Shared;
    }

    private TypeInfo CheckLogicalAssign(Expr.LogicalAssign logical)
    {
        TypeInfo varType = LookupVariable(logical.Name);
        CheckSourceImportWrite(logical.Name);

        // `&&=` only evaluates (and assigns) its RHS when the LHS is truthy — narrow the LHS to
        // its truthy constituents while checking the RHS, mirroring plain `&&`'s CheckLogical.
        // Without this, `thing &&= thing.original` spuriously flags `thing` as possibly
        // undefined/null on the very read that `&&=`'s short-circuit already guarantees is safe.
        TypeInfo valueType;
        try
        {
            if (logical.Operator.Type == TokenType.AND_AND_EQUAL)
            {
                var narrowedEnv = new TypeEnvironment(_environment);
                narrowedEnv.Define(logical.Name.Lexeme, NarrowLogicalTruthy(varType));
                using (new EnvironmentScope(this, narrowedEnv))
                {
                    valueType = CheckExpr(logical.Value);
                }
            }
            else
            {
                valueType = CheckExpr(logical.Value);
            }

            // An uncontextualized empty-array operand has `never[]` as the value
            // of the assignment expression. The target slot may still widen it
            // (for example `number[] | undefined ||= []`), but nested `&&=` must
            // preserve the bottom element type for a following call such as
            // `(a &&= b &&= []).push(value)`.
            if (logical.Value is Expr.ArrayLiteral { Elements.Count: 0 })
                valueType = new TypeInfo.Array(TypeInfo.Never.Shared);
        }
        catch (TypeCheckException) when (
            _recoveryMode && logical.Operator.Type is
                TokenType.OR_OR_EQUAL or TokenType.QUESTION_QUESTION_EQUAL)
        {
            // Even when the RHS contains an error, reaching the next statement means this logical
            // assignment completed. Both ||= and ??= therefore leave the target non-falsy/non-nullish
            // respectively. Preserve that flow fact before statement recovery continues so a valid
            // following call does not produce a cascading TS2722.
            var assignedPathOnError = new Narrowing.NarrowingPath.Variable(logical.Name.Lexeme);
            InvalidateNarrowingsFor(assignedPathOnError);
            if (IsDeclaredTypeTracked(logical.Name.Lexeme))
            {
                var declaredType = GetDeclaredType(logical.Name.Lexeme) ?? varType;
                var recoveredType = logical.Operator.Type == TokenType.OR_OR_EQUAL
                    ? NarrowLogicalTruthy(varType)
                    : ExpandNonNullable(varType);
                if (NarrowToDeclaredSlot(declaredType, recoveredType) is { } narrowedSlot)
                    _environment.Define(logical.Name.Lexeme, narrowedSlot);
            }
            throw;
        }

        // Invalidate any narrowings affected by this assignment
        var assignedPath = new Narrowing.NarrowingPath.Variable(logical.Name.Lexeme);
        InvalidateNarrowingsFor(assignedPath);

        // The value of `a OP= b` is the value of the binary `a OP b`:
        //   a ||= b  ->  Truthy(a) | b       (a used when falsy -> replaced by b)
        //   a ??= b  ->  NonNullish(a) | b    (a used when null/undefined -> b)
        //   a &&= b  ->  Falsy(a) | b         (a kept when falsy, else b)
        // Narrowing the left operand here is what makes `(results ||= []).push()`
        // type-check (undefined dropped) while keeping `(results &&= []).push()`
        // flagged (undefined kept). Without it every form kept the full declared
        // type and `||=`/`??=` produced spurious possibly-undefined errors.
        TypeInfo narrowedVar = logical.Operator.Type switch
        {
            TokenType.OR_OR_EQUAL => NarrowLogicalTruthy(varType),
            TokenType.QUESTION_QUESTION_EQUAL => ExpandNonNullable(varType),
            TokenType.AND_AND_EQUAL => NarrowLogicalFalsy(varType),
            _ => varType,
        };

        // Picks the WIDER of the two candidate types when one subsumes the other (so a value that
        // could only ever be the narrower candidate doesn't lose the other candidate's possibilities);
        // IsCompatible(expected, actual) is true when actual fits inside expected, so the branch that
        // fires names the wider (subsuming) type directly — not its own first argument's counterpart.
        TypeInfo resultType;
        if (narrowedVar is TypeInfo.Never) resultType = valueType;
        else if (narrowedVar is TypeInfo.Any || valueType is TypeInfo.Any) resultType = TypeInfo.Any.Shared;
        else if (IsCompatible(narrowedVar, valueType)) resultType = narrowedVar;
        else if (IsCompatible(valueType, narrowedVar)) resultType = valueType;
        else resultType = new TypeInfo.Union([narrowedVar, valueType]);

        // Post-assignment narrowing: the variable's new value is exactly `resultType`, so
        // subsequent reads in the same scope see it narrowed — mirrors CheckAssign's
        // environment update for a plain `x = v` (fixes `results ||= []; results.push(...)`,
        // which needs the narrowing to persist past the statement, not just within the
        // expression itself).
        if (IsDeclaredTypeTracked(logical.Name.Lexeme))
        {
            var declaredType = GetDeclaredType(logical.Name.Lexeme) ?? varType;
            if (NarrowToDeclaredSlot(declaredType, resultType) is { } narrowedSlot)
            {
                _environment.Define(logical.Name.Lexeme, narrowedSlot);
            }
        }

        return resultType;
    }

    /// <summary>Truthy narrowing of a type: drops the definitely-falsy constituents
    /// (null, undefined, and the literals <c>false</c>/<c>0</c>/<c>""</c>). Applied to
    /// the left operand of <c>||</c> / <c>||=</c>.</summary>
    private static TypeInfo NarrowLogicalTruthy(TypeInfo type)
        => FilterUnionConstituents(type, t => !IsDefinitelyFalsy(t));

    /// <summary>Falsy narrowing of a type: keeps only the possibly-falsy constituents.
    /// A type with none (e.g. a bare array or function) narrows to <c>never</c>.
    /// Applied to the left operand of <c>&amp;&amp;</c> / <c>&amp;&amp;=</c>.</summary>
    private static TypeInfo NarrowLogicalFalsy(TypeInfo type)
        => FilterUnionConstituents(type, t => !IsDefinitelyTruthy(t));

    private static TypeInfo FilterUnionConstituents(TypeInfo type, Func<TypeInfo, bool> keep)
    {
        if (type is TypeInfo.Union u)
        {
            var kept = u.FlattenedTypes.Where(keep).ToList();
            return kept.Count switch
            {
                0 => TypeInfo.Never.Shared,
                1 => kept[0],
                _ => new TypeInfo.Union(kept),
            };
        }
        return keep(type) ? type : TypeInfo.Never.Shared;
    }

    /// <summary>A constituent that is always falsy: null, undefined, or a falsy literal.</summary>
    private static bool IsDefinitelyFalsy(TypeInfo t) => t switch
    {
        TypeInfo.Null or TypeInfo.Undefined => true,
        TypeInfo.BooleanLiteral bl => !bl.Value,
        TypeInfo.NumberLiteral nl => nl.Value == 0,
        TypeInfo.StringLiteral sl => sl.Value.Length == 0,
        _ => false,
    };

    /// <summary>A constituent that is always truthy: object-like types (array, tuple,
    /// class instance, record, interface, function, class, the non-primitive
    /// <c>object</c>). Primitives and literals may be falsy and so are excluded.</summary>
    private static bool IsDefinitelyTruthy(TypeInfo t) => t is
        TypeInfo.Array or TypeInfo.Tuple or TypeInfo.Instance or TypeInfo.Record
        or TypeInfo.Interface or TypeInfo.Function or TypeInfo.Class or TypeInfo.Object;

    private TypeInfo CheckLogicalSet(Expr.LogicalSet logical)
    {
        TypeInfo objType = CheckExpr(logical.Object);
        CheckReadonlyRecordProperty(objType, logical.Name.Lexeme, logical.Name.Line);
        EnsureWritableClassIndex(objType, new TypeInfo.StringLiteral(logical.Name.Lexeme), new Expr.Literal(logical.Name.Lexeme));
        EnsureWritableInterfaceIndex(objType, new TypeInfo.StringLiteral(logical.Name.Lexeme), new Expr.Literal(logical.Name.Lexeme));
        TypeInfo readType = CheckGetOnType(objType, logical.Name);
        if (ShouldCaptureEditorFacts)
            EditorFacts.RecordMemberReadType(CurrentSourceDocument, logical, readType);
        TypeInfo valueType = CheckExpr(logical.Value);

        // Invalidate any narrowings affected by this property assignment
        var basePath = ExtractNarrowingPath(logical.Object);
        if (basePath != null)
        {
            var assignedPath = new Narrowing.NarrowingPath.PropertyAccess(basePath, logical.Name.Lexeme);
            InvalidateNarrowingsFor(assignedPath);
        }

        return LogicalPropertyAssignmentResult(readType, valueType, logical.Operator.Type);
    }

    private TypeInfo LogicalPropertyAssignmentResult(TypeInfo left, TypeInfo right, TokenType operation)
    {
        TypeInfo retained = operation switch
        {
            TokenType.OR_OR_EQUAL => NarrowLogicalTruthy(left),
            TokenType.AND_AND_EQUAL => Falsy(left),
            _ => ExpandNonNullable(left),
        };
        if (retained is TypeInfo.Never) return right;
        if (retained is TypeInfo.Any || right is TypeInfo.Any) return TypeInfo.Any.Shared;
        if (IsCompatible(retained, right)) return retained;
        if (IsCompatible(right, retained)) return right;
        return CreateUnion(retained, right);

        static TypeInfo Falsy(TypeInfo type) => type switch
        {
            TypeInfo.Primitive { Type: TokenType.TYPE_BOOLEAN } => new TypeInfo.BooleanLiteral(false),
            TypeInfo.BooleanLiteral { Value: true } => TypeInfo.Never.Shared,
            TypeInfo.NumberLiteral { Value: not 0 } => TypeInfo.Never.Shared,
            TypeInfo.StringLiteral literal when literal.Value.Length != 0 => TypeInfo.Never.Shared,
            TypeInfo.Union union => union.FlattenedTypes.Select(Falsy).Aggregate((TypeInfo)TypeInfo.Never.Shared, CreateUnion),
            _ => NarrowLogicalFalsy(type),
        };
    }

    private TypeInfo CheckLogicalSetIndex(Expr.LogicalSetIndex logical)
    {
        TypeInfo objType = CheckExpr(logical.Object);
        TypeInfo indexType = CheckExpr(logical.Index);
        CheckReadonlyRecordIndex(objType, indexType, logical.Operator.Line);
        EnsureWritableClassIndex(objType, indexType, logical.Index);
        EnsureWritableInterfaceIndex(objType, indexType, logical.Index);
        TypeInfo valueType = CheckExpr(logical.Value);

        // Invalidate any narrowings affected by this index assignment
        var basePath = ExtractNarrowingPath(logical.Object);
        if (basePath != null)
        {
            Narrowing.NarrowingPath? assignedPath = null;

            // For numeric literal index, create ElementAccess path
            if (logical.Index is Expr.Literal { Value: double d } && d == Math.Floor(d) && d >= 0)
            {
                assignedPath = new Narrowing.NarrowingPath.ElementAccess(basePath, (int)d);
            }
            else
            {
                // For computed index, conservatively invalidate the entire object's narrowings
                assignedPath = basePath;
            }

            InvalidateNarrowingsFor(assignedPath);
        }

        if (objType is TypeInfo.Array arrayType)
        {
            if (CheckArrayLengthIndexWrite(arrayType, indexType, valueType) is { } readType)
                return LogicalPropertyAssignmentResult(readType, valueType, logical.Operator.Type);
            return arrayType.ElementType;
        }

        return TypeInfo.Any.Shared;
    }

    private void EnsureWritableClassIndexUpdate(Expr expression)
    {
        switch (AssignmentReference(expression))
        {
            case Expr.GetIndex index when _typeMap.Get(index.Object) is { } receiver && _typeMap.Get(index.Index) is { } key:
                EnsureWritableClassIndex(receiver, key, index.Index);
                EnsureWritableInterfaceIndex(receiver, key, index.Index);
                break;
            case Expr.Get member when _typeMap.Get(member.Object) is { } receiver:
                EnsureWritableClassIndex(receiver, new TypeInfo.StringLiteral(member.Name.Lexeme), new Expr.Literal(member.Name.Lexeme));
                EnsureWritableInterfaceIndex(receiver, new TypeInfo.StringLiteral(member.Name.Lexeme), new Expr.Literal(member.Name.Lexeme));
                break;
        }
    }

    private TypeInfo CheckPrefixIncrement(Expr.PrefixIncrement prefix)
    {
        if (prefix.Operand is Expr.GetPrivate privateField)
            return CheckPrivateIncrement(prefix, privateField, prefix.Operator);
        TypeInfo operandType = CheckExpr(prefix.Operand);
        CheckReadonlyRecordUpdate(prefix.Operand, prefix.Operator.Line);
        EnsureWritableClassIndexUpdate(prefix.Operand);
        if (DotNetTypeSynthesizer.TryResolveIncrementOperator(
                operandType, prefix.Operator.Type, out var clrResult))
            return clrResult;
        if (!IsNumber(operandType) && !IsBigInt(operandType))
        {
            throw new TypeCheckException("An arithmetic operand must be of type 'any', 'number', 'bigint' or an enum type.", line: prefix.Operator.Line, tsCode: "TS2356");
        }
        return TypeInfo.Primitive.Number;
    }

    private TypeInfo CheckPostfixIncrement(Expr.PostfixIncrement postfix)
    {
        if (postfix.Operand is Expr.GetPrivate privateField)
            return CheckPrivateIncrement(postfix, privateField, postfix.Operator);
        TypeInfo operandType = CheckExpr(postfix.Operand);
        CheckReadonlyRecordUpdate(postfix.Operand, postfix.Operator.Line);
        EnsureWritableClassIndexUpdate(postfix.Operand);
        if (DotNetTypeSynthesizer.TryResolveIncrementOperator(
                operandType, postfix.Operator.Type, out _))
            return operandType;
        if (!IsNumber(operandType) && !IsBigInt(operandType))
        {
            throw new TypeCheckException("An arithmetic operand must be of type 'any', 'number', 'bigint' or an enum type.", line: postfix.Operator.Line, tsCode: "TS2356");
        }
        return TypeInfo.Primitive.Number;
    }

    private TypeInfo? CompoundMemberWriteTarget(TypeInfo? receiver, IEnumerable<string> names, int line, bool enforceAccessibility)
    {
        HashSet<TypeInfo> active = new(ReferenceEqualityComparer.Instance);
        while (receiver is not null && active.Add(receiver))
        {
            TypeInfo resolved = receiver switch
            {
                TypeInfo.TypeParameter { Constraint: { } constraint } => constraint,
                TypeInfo.RecursiveTypeAlias alias => ExpandRecursiveTypeAlias(alias),
                TypeInfo.MappedType => ResolveMappedTypeForAccess(receiver),
                _ => receiver
            };
            if (ReferenceEquals(resolved, receiver)) break;
            receiver = resolved;
        }
        return receiver is TypeInfo.Intersection intersection
            ? IntersectionWriteTarget(intersection, names, line, enforceAccessibility,
                missingCode: enforceAccessibility ? "TS2339" : "TS7053") : receiver;
    }

    private void CheckReadonlyRecordProperty(TypeInfo? receiver, string name, int line, bool enforceAccessibility = true)
    {
        receiver = CompoundMemberWriteTarget(receiver, [name], line, enforceAccessibility);
        if (receiver is TypeInfo.Record record && record.IsFieldReadonly(name))
            throw new TypeCheckException($"Cannot assign to '{name}' because it is a read-only property.", line, tsCode: "TS2540");
        if (receiver is TypeInfo.Interface iface && iface.IsMemberReadonly(name))
            throw new TypeCheckException($"Cannot assign to '{name}' because it is a read-only property.", line, tsCode: "TS2540");
    }

    private void CheckReadonlyRecordIndex(TypeInfo? receiver, TypeInfo? index, int line)
    {
        if (index is TypeInfo.NumberLiteral number)
        {
            CheckReadonlyRecordProperty(receiver,
                number.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), line, enforceAccessibility: false);
            return;
        }
        if (index is TypeInfo.Union union)
        {
            foreach (var member in union.FlattenedTypes) CheckReadonlyRecordIndex(receiver, member, line);
            return;
        }
        if (index is not null && TryGetStringLiteralKeys(index, out var keys))
            foreach (string key in keys) CheckReadonlyRecordProperty(receiver, key, line, enforceAccessibility: false);
    }

    private void CheckReadonlyRecordUpdate(Expr operand, int line)
    {
        switch (operand)
        {
            case Expr.Get get:
                CheckReadonlyRecordProperty(_typeMap.Get(get.Object), get.Name.Lexeme, line);
                break;
            case Expr.GetIndex index:
                CheckReadonlyRecordIndex(_typeMap.Get(index.Object), _typeMap.Get(index.Index), line);
                break;
            case Expr.Grouping grouping:
                CheckReadonlyRecordUpdate(grouping.Expression, line);
                break;
            case Expr.NonNullAssertion assertion:
                CheckReadonlyRecordUpdate(assertion.Expression, line);
                break;
        }
    }

    private TypeInfo CheckNonNullAssertion(Expr.NonNullAssertion nna)
    {
        TypeInfo exprType = CheckExpr(nna.Expression);

        // Remove null and undefined from the type
        if (exprType is TypeInfo.Union u && (u.ContainsNull || u.ContainsUndefined))
        {
            var nonNullishTypes = u.FlattenedTypes.Where(t => t is not TypeInfo.Null and not TypeInfo.Undefined).ToList();
            return nonNullishTypes.Count == 0 ? TypeInfo.Never.Shared :
                nonNullishTypes.Count == 1 ? nonNullishTypes[0] :
                new TypeInfo.Union(nonNullishTypes);
        }

        // If the type is just null or undefined, return never (asserting nullish is not nullish is a type error)
        if (exprType is TypeInfo.Null or TypeInfo.Undefined)
        {
            return TypeInfo.Never.Shared;
        }

        // Otherwise, return the type unchanged (it's already non-nullable)
        return exprType;
    }

    private TypeInfo CheckDelete(Expr.Delete delete)
    {
        // `delete x.p` where p is a read-only property is TS2704. Detect it on the receiver's
        // type before the generic operand check (e.g. `delete Symbol.iterator` — the well-known
        // symbol members of SymbolConstructor are readonly).
        if (delete.Operand is Expr.Get get)
        {
            if (get.Object is Expr.Variable { Name.Lexeme: "Symbol" }
                && WellKnownSymbolTypes.TryGet(get.Name.Lexeme) is not null)
            {
                throw new TypeCheckException("The operand of a 'delete' operator cannot be a read-only property.", line: get.Name.Line, tsCode: "TS2704");
            }
            TypeInfo recvType = CheckExpr(get.Object);
            if (recvType is TypeInfo.Interface itf && itf.IsMemberReadonly(get.Name.Lexeme))
                throw new TypeCheckException("The operand of a 'delete' operator cannot be a read-only property.", line: get.Name.Line, tsCode: "TS2704");
        }
        // Type check the operand (for any side effects or errors)
        CheckExpr(delete.Operand);
        // delete always returns boolean
        return TypeInfo.Primitive.Boolean;
    }

    private static TypeInfo ComputedBindingKeyType(TypeInfo type) => type switch
    {
        TypeInfo.String or TypeInfo.StringLiteral or TypeInfo.TemplateLiteralType
            or TypeInfo.Symbol or TypeInfo.UniqueSymbol or TypeInfo.Any or TypeInfo.Never => type,
        TypeInfo.NumberLiteral number => new TypeInfo.StringLiteral(
            Runtime.PropertyKeyConverter.ToPropertyKeyString(number.Value)),
        TypeInfo.Union union => new TypeInfo.Union(union.Types.Select(ComputedBindingKeyType).ToList()),
        _ => new TypeInfo.Union([TypeInfo.String.Shared, TypeInfo.Symbol.Shared])
    };

    private TypeInfo CheckUnary(Expr.Unary unary)
    {
        // typeof never throws on undeclared variables - it returns "undefined"
        if (unary.Operator.Type == TokenType.TYPEOF)
        {
            // Still type-check the operand if possible, but don't fail on undeclared
            // variables. Only the undeclared-name failure (TS2304) is legal to
            // swallow here — any other type error in the operand must surface.
            if (unary.Right is Expr.Variable)
            {
                try { CheckExpr(unary.Right); }
                catch (TypeCheckException ex) when (ex.Diagnostic.TsCode == "TS2304") { }
            }
            else
            {
                CheckExpr(unary.Right);
            }
            return TypeInfo.String.Shared;
        }
        TypeInfo right = CheckExpr(unary.Right);
        return CheckUnaryOperandType(right, unary.Operator.Type);
    }

    // Loop-domain transfer also validates already-checked input types here. No
    // source expression or diagnostic/editor collection is visited by this helper.
    private TypeInfo CheckUnaryOperandType(TypeInfo right, TokenType operatorType)
    {
        if (operatorType == TokenType.INTERNAL_TO_PROPERTY_KEY)
            return ComputedBindingKeyType(right);
        if (DotNetTypeSynthesizer.TryResolveUnaryOperator(
                right, operatorType, out var clrResult))
        {
            return clrResult;
        }
        if (operatorType == TokenType.VOID)
            return TypeInfo.Undefined.Shared;
        if (operatorType == TokenType.MINUS)
        {
            // tsc types -x as number when x is any; IsBigInt(any) is true via
            // IsTypeOfKind, which would mis-type -x as bigint and make any
            // enclosing binary expression take the bigint emit path (#190).
            if (right is TypeInfo.Any) return TypeInfo.Primitive.Number;
            if (IsBigInt(right)) return TypeInfo.BigInt.Shared;
            if (IsNumber(right)) return TypeInfo.Primitive.Number;
            // tsc has a symbol-specific message for unary '-'/'~'/'+', distinct from the generic one.
            if (ContainsSymbolType(right))
                throw new TypeCheckException("The '-' operator cannot be applied to type 'symbol'.", tsCode: "TS2469");
            throw new TypeCheckException("Unary '-' expects a number or bigint.", tsCode: "TS2362");
        }
        if (operatorType == TokenType.BANG)
             return TypeInfo.Primitive.Boolean;
        if (operatorType == TokenType.TILDE)
        {
            // Same any→number rule as unary minus above.
            if (right is TypeInfo.Any) return TypeInfo.Primitive.Number;
            if (IsBigInt(right)) return TypeInfo.BigInt.Shared;
            if (IsNumber(right)) return TypeInfo.Primitive.Number;
            if (ContainsSymbolType(right))
                throw new TypeCheckException("The '~' operator cannot be applied to type 'symbol'.", tsCode: "TS2469");
            throw new TypeCheckException("Bitwise NOT requires a numeric operand.", tsCode: "TS2362");
        }
        if (operatorType == TokenType.PLUS)
        {
            // IsBigInt(any) is permissively true, but unary plus on `any` is valid and yields number.
            if (right is TypeInfo.Any) return TypeInfo.Primitive.Number;
            if (ContainsSymbolType(right))
                throw new TypeCheckException("The '+' operator cannot be applied to type 'symbol'.", tsCode: "TS2469");
            if (IsBigInt(right))
                throw new TypeCheckException("Operator '+' cannot be applied to type 'bigint'.", tsCode: "TS2736");
            // JavaScript's unary plus is numeric coercion, including for strings, booleans,
            // null, undefined, and any. Its static result is therefore number.
            return TypeInfo.Primitive.Number;
        }

        return right;
    }
}
