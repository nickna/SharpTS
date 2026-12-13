using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Compilation.Emitters;
using SharpTS.Diagnostics.Exceptions;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

/// <summary>
/// Abstract base class for expression emission across different emitter types.
/// Provides unified dispatch logic and shared helper delegations.
/// </summary>
/// <remarks>
/// This base class centralizes the expression dispatch switch statement that was
/// duplicated across ILEmitter, AsyncMoveNextEmitter, GeneratorMoveNextEmitter,
/// AsyncArrowMoveNextEmitter, and AsyncGeneratorMoveNextEmitter.
///
/// All expression methods are abstract - subclasses must implement them.
/// EmitAwait and EmitYield are virtual and throw by default; async/generator
/// emitters override them with their implementations.
/// </remarks>
public abstract partial class ExpressionEmitterBase : IEmitterContext
{
    #region IEmitterContext Implementation

    CompilationContext IEmitterContext.Context => Ctx;
    ILGenerator IEmitterContext.IL => IL;
    void IEmitterContext.EmitExpression(Expr expr) => EmitExpression(expr);
    void IEmitterContext.EmitBoxIfNeeded(Expr expr) => EnsureBoxed();
    void IEmitterContext.EnsureBoxed() => EnsureBoxed();
    void IEmitterContext.EmitExpressionAsDouble(Expr expr) => EmitExpressionAsDouble(expr);
    void IEmitterContext.SetStackUnknown() => SetStackUnknown();
    void IEmitterContext.SetStackType(StackType type) => SetStackType(type);

    bool IEmitterContext.TryEmitConsoleMethod(Expr.Call call)
    {
        return _helpers.TryEmitConsoleMethod(
            call,
            arg => { EmitExpression(arg); EnsureBoxed(); },
            EmitArgsArrayWithSpread,
            Ctx.Runtime!.Console);
    }

    void IEmitterContext.EmitFetchCall(List<Expr> arguments) => EmitFetchCall(arguments);

    void IEmitterContext.EmitConversionForParameter(Expr expr, Type targetType) => EmitConversionForParameter(expr, targetType);

    void IEmitterContext.EmitDefaultForType(Type type) => EmitDefaultForType(type);
    bool IEmitterContext.TryEmitArrowAsDelegate(Expr.ArrowFunction af, Type delegateType)
        => TryEmitArrowAsDelegate(af, delegateType);

    /// <summary>
    /// Emits a synchronous unnamed arrow as a typed delegate. State-machine
    /// emitters populate capturing display classes through their variable-
    /// storage hooks; <see cref="ILEmitter"/> overrides this with its richer
    /// direct-local/display-chain implementation.
    /// </summary>
    protected virtual bool TryEmitArrowAsDelegate(Expr.ArrowFunction af, Type delegateType)
    {
        if (af.IsAsync || af.IsGenerator || af.Name != null
            || Ctx.ArrowMethods == null
            || !Ctx.ArrowMethods.TryGetValue(af, out var method))
        {
            return false;
        }

        var delegateCtor = Types.TryGetConstructor(
            delegateType, typeof(object), typeof(IntPtr));
        if (delegateCtor == null)
            return false;

        if (Ctx.DisplayClassConstructors?.TryGetValue(af, out var displayCtor) == true)
        {
            EmitCapturingArrowDisplayViaHooks(af, displayCtor);
        }
        else
        {
            IL.Emit(OpCodes.Ldnull);
        }

        IL.Emit(OpCodes.Ldftn, method);
        IL.Emit(OpCodes.Newobj, delegateCtor);
        SetStackUnknown();
        return true;
    }

    bool IEmitterContext.TryEmitCapturingArrowDisplayInstance(Expr.ArrowFunction af)
        => TryEmitCapturingArrowDisplayInstance(af);

    /// <summary>
    /// Default: only <see cref="ILEmitter"/> can build a capturing arrow's display
    /// instance (the display machinery lives there). Other contexts decline (#861 L3).
    /// </summary>
    protected virtual bool TryEmitCapturingArrowDisplayInstance(Expr.ArrowFunction af) => false;

    #endregion

    protected readonly StateMachineEmitHelpers _helpers;

    protected abstract ILGenerator IL { get; }
    protected abstract CompilationContext Ctx { get; }
    protected abstract TypeProvider Types { get; }

    private protected void EmitConstructorTypeValue(Type owner, NativeConstructorValueProducerKind kind) =>
        NativeConstructorActivationLookup.EmitValue(Ctx.Runtime?.NativeConstructorActivation, Types, IL,
            owner, kind, Ctx.CurrentMethod, Ctx.CurrentClassBuilder);
    protected abstract IVariableResolver Resolver { get; }

    bool IEmitterContext.HasVariable(string name) => Resolver.HasVariable(name);

    /// <summary>
    /// Gets the hoisted field for a variable name, or null if not hoisted.
    /// Override in state machine emitters to check the builder's variable fields.
    /// </summary>
    protected virtual FieldBuilder? GetHoistedVariableField(string name) => null;

    /// <summary>
    /// Gets the state machine's function display class field (<c>&lt;&gt;__functionDC</c>), or
    /// null if this emitter has no function-level display class. Override in a state-machine
    /// emitter whose generator/async function lifts captured-and-mutated locals into a shared
    /// display class, so <see cref="EmitCapturingArrowViaHooks"/> can thread that reference into
    /// an arrow's <c>$functionDC</c> field and the arrow's writes reach shared storage (#674).
    /// </summary>
    protected virtual FieldBuilder? GetFunctionDCField() => null;

    protected ExpressionEmitterBase(StateMachineEmitHelpers helpers)
    {
        _helpers = helpers;
    }

    #region Stack Type Delegation
    protected StackType StackType
    {
        get => _helpers.StackType;
        set => _helpers.StackType = value;
    }

    protected void SetStackUnknown() => _helpers.SetStackUnknown();
    protected void SetStackType(StackType type) => _helpers.SetStackType(type);
    #endregion

    #region Boxing and Type Conversion Delegations
    protected void EnsureBoxed() => _helpers.EnsureBoxed();

    /// <summary>
    /// Boxes an already-evaluated call argument left on the stack. The base
    /// boxes from tracked stack state alone (state-machine emitters alias
    /// EmitBoxIfNeeded to EnsureBoxed); ILEmitter overrides with its richer
    /// EmitBoxIfNeeded, which adds a TypeMap reference-type skip and a
    /// literal fallback for when stack-type tracking misses. This seam is the
    /// single deliberate divergence inside the shared static-dispatch helpers
    /// — keep it explicit rather than folding either behavior into the other.
    /// </summary>
    protected virtual void EnsureBoxedArg(Expr arg) => EnsureBoxed();
    protected void EnsureDouble() => _helpers.EnsureDouble();
    protected void EnsureBoolean() => _helpers.EnsureBoolean();
    protected void EnsureString() => _helpers.EnsureString();
    #endregion

    #region Constant Emission Delegations
    protected void EmitNullConstant() => _helpers.EmitNullConstant();
    protected void EmitUndefinedConstant() => _helpers.EmitUndefinedConstant();
    protected void EmitDoubleConstant(double value) => _helpers.EmitDoubleConstant(value);
    protected void EmitBoolConstant(bool value) => _helpers.EmitBoolConstant(value);
    protected void EmitStringConstant(string value) => _helpers.EmitStringConstant(value);
    #endregion

    #region Common Helper Wrappers - Delegated to StateMachineEmitHelpers

    // Boxing
    protected void EmitBoxedDoubleConstant(double value) => _helpers.EmitBoxedDoubleConstant(value);
    protected void EmitBoxedBoolConstant(bool value) => _helpers.EmitBoxedBoolConstant(value);
    protected void EmitBoxDouble() => _helpers.EmitBoxDouble();
    protected void EmitBoxBool() => _helpers.EmitBoxBool();

    // Arithmetic
    protected void EmitAdd_Double() => _helpers.EmitAdd_Double();
    protected void EmitSub_Double() => _helpers.EmitSub_Double();
    protected void EmitMul_Double() => _helpers.EmitMul_Double();
    protected void EmitDiv_Double() => _helpers.EmitDiv_Double();
    protected void EmitRem_Double() => _helpers.EmitRem_Double();
    protected void EmitNeg_Double() => _helpers.EmitNeg_Double();

    // Comparison
    protected void EmitClt_Boolean() => _helpers.EmitClt_Boolean();
    protected void EmitCgt_Boolean() => _helpers.EmitCgt_Boolean();
    protected void EmitCeq_Boolean() => _helpers.EmitCeq_Boolean();
    protected void EmitLessOrEqual_Boolean() => _helpers.EmitLessOrEqual_Boolean();
    protected void EmitGreaterOrEqual_Boolean() => _helpers.EmitGreaterOrEqual_Boolean();

    // Method calls
    protected void EmitCallUnknown(MethodInfo method) => _helpers.EmitCallUnknown(method);
    protected void EmitCallvirtUnknown(MethodInfo method) => _helpers.EmitCallvirtUnknown(method);
    protected void EmitCallString(MethodInfo method) => _helpers.EmitCallString(method);
    protected void EmitCallBoolean(MethodInfo method) => _helpers.EmitCallBoolean(method);
    protected void EmitCallDouble(MethodInfo method) => _helpers.EmitCallDouble(method);
    protected void EmitCallAndBoxDouble(MethodInfo method) => _helpers.EmitCallAndBoxDouble(method);
    protected void EmitCallAndBoxBool(MethodInfo method) => _helpers.EmitCallAndBoxBool(method);

    // Variable loads
    protected void EmitLdlocUnknown(LocalBuilder local) => _helpers.EmitLdlocUnknown(local);
    protected void EmitLdargUnknown(int argIndex) => _helpers.EmitLdargUnknown(argIndex);
    protected void EmitLdfldUnknown(FieldInfo field) => _helpers.EmitLdfldUnknown(field);

    // Specialized
    protected void EmitNewobjUnknown(ConstructorInfo ctor) => _helpers.EmitNewobjUnknown(ctor);
    protected void EmitConvertToDouble() => _helpers.EmitConvertToDouble();
    protected void EmitConvR8AndBox() => _helpers.EmitConvR8AndBox();
    protected void EmitObjectEqualsBoxed() => _helpers.EmitObjectEqualsBoxed();
    protected void EmitObjectNotEqualsBoxed() => _helpers.EmitObjectNotEqualsBoxed();

    #endregion

    #region Core Expression Dispatch
    protected Expr? CurrentSourceExpression { get; private set; }

    /// <summary>
    /// Dispatches expression emission to the appropriate handler method.
    /// </summary>
    public virtual void EmitExpression(Expr expr)
    {
        using var familyInvocation = Ctx.NativeClosedFamilies?.Enter(expr, IL, Ctx.CurrentMethod);
        if (Ctx.NativeClrAdmission is null) { EmitExpressionCore(expr); return; }
        var previousExpression = CurrentSourceExpression;
        CurrentSourceExpression = expr;
        try { EmitExpressionCore(expr); }
        finally { CurrentSourceExpression = previousExpression; }
    }

    private void EmitExpressionCore(Expr expr)
    {
        switch (expr)
        {
            case Expr.Comma c:
                EmitComma(c);
                break;
            case Expr.DestructuringAssign da:
                EmitDestructuringAssign(da);
                break;
            case Expr.Literal lit:
                EmitLiteral(lit);
                break;
            case Expr.Variable v:
                if (Ctx.ClosureAnalyzer?.GetSuspendedEvalRead(v) is { } candidates)
                    EmitSuspendedEvalRead(v, candidates);
                else EmitVariable(v);
                break;
            case Expr.Assign a:
                EmitAssign(a);
                break;
            case Expr.Binary b:
                EmitBinary(b);
                break;
            case Expr.Logical l:
                EmitLogical(l);
                break;
            case Expr.Unary u:
                EmitUnary(u);
                break;
            case Expr.Delete del:
                EmitDelete(del);
                break;
            case Expr.Call c:
                if (c.Optional)
                    EmitOptionalCall(c);
                else
                    EmitCall(c);
                break;
            case Expr.Get g:
                EmitGet(g);
                break;
            case Expr.Set s:
                EmitSet(s);
                break;
            case Expr.GetPrivate gp:
                EmitGetPrivate(gp);
                break;
            case Expr.PrivateIn presence:
                EmitPrivateIn(presence);
                break;
            case Expr.SetPrivate sp:
                EmitSetPrivate(sp);
                break;
            case Expr.CallPrivate cp:
                EmitCallPrivate(cp);
                break;
            case Expr.GetIndex gi:
                EmitGetIndex(gi);
                break;
            case Expr.SetIndex si:
                EmitSetIndex(si);
                break;
            case Expr.Ternary t:
                EmitTernary(t);
                break;
            case Expr.NullishCoalescing nc:
                EmitNullishCoalescing(nc);
                break;
            case Expr.TemplateLiteral tl:
                EmitTemplateLiteral(tl);
                break;
            case Expr.TaggedTemplateLiteral ttl:
                EmitTaggedTemplateLiteral(ttl);
                break;
            case Expr.ArrayLiteral al:
                EmitArrayLiteral(al);
                break;
            case Expr.ObjectLiteral ol:
                EmitObjectLiteral(ol);
                break;
            case Expr.New n:
                EmitNew(n);
                break;
            case Expr.This:
                EmitThis();
                break;
            case Expr.NewTarget:
                EmitNewTargetValue();
                break;
            case Expr.Super s:
                EmitSuper(s);
                break;
            case Expr.SetSuper s:
                EmitSetSuper(s);
                break;
            case Expr.CompoundAssign ca:
                EmitCompoundAssign(ca);
                break;
            case Expr.CompoundSet cs:
                EmitCompoundSet(cs);
                break;
            case Expr.CompoundSetPrivate privateCompound:
                EmitCompoundSetPrivate(privateCompound);
                break;
            case Expr.CompoundSetIndex csi:
                EmitCompoundSetIndex(csi);
                break;
            case Expr.LogicalAssign la:
                EmitLogicalAssign(la);
                break;
            case Expr.LogicalSet ls:
                EmitLogicalSet(ls);
                break;
            case Expr.LogicalSetPrivate ls:
                EmitLogicalSetPrivate(ls);
                break;
            case Expr.LogicalSetIndex lsi:
                EmitLogicalSetIndex(lsi);
                break;
            case Expr.PrefixIncrement pi:
                EmitPrefixIncrement(pi);
                break;
            case Expr.PostfixIncrement poi:
                EmitPostfixIncrement(poi);
                break;
            case Expr.ArrowFunction af:
                if (af.IsGenerator) EmitGeneratorExpression(af);
                else
                {
                    EmitArrowFunction(af);
                    if (Ctx.Runtime != null)
                    {
                        // Every evaluation creates a function with its own properties,
                        // even when its code reuses one emitted method.
                        var function = IL.DeclareLocal(Ctx.Runtime!.FunctionValues.Type);
                        IL.Emit(OpCodes.Castclass, Ctx.Runtime.FunctionValues.Type);
                        IL.Emit(OpCodes.Stloc, function);
                        IL.Emit(OpCodes.Ldloc, function);
                        IL.Emit(OpCodes.Ldloc, function);
                        IL.Emit(OpCodes.Stfld, Ctx.Runtime.FunctionValues.PropertyIdentityField);
                        IL.Emit(OpCodes.Ldloc, function);
                        SetStackUnknown();
                    }
                }
                break;
            case Expr.RegexLiteral re:
                EmitRegexLiteral(re);
                break;
            case Expr.DynamicImport di:
                EmitDynamicImport(di);
                break;
            case Expr.ImportMeta im:
                EmitImportMeta(im);
                break;
            case Expr.Grouping g:
                EmitGrouping(g);
                break;
            case Expr.Instantiation instantiation:
                EmitExpression(instantiation.Expression);
                break;
            case Expr.TypeAssertion ta:
                EmitTypeAssertion(ta);
                break;
            case Expr.AssertedAssignment assignment:
                EmitAssertedAssignment(assignment);
                break;
            case Expr.Satisfies sat:
                EmitSatisfies(sat);
                break;
            case Expr.NonNullAssertion nna:
                EmitNonNullAssertion(nna);
                break;
            case Expr.Spread sp:
                EmitSpread(sp);
                break;
            case Expr.Await aw:
                EmitAwait(aw);
                break;
            case Expr.Yield y:
                EmitYield(y);
                break;
            case Expr.ClassExpr ce:
                EmitClassExpression(ce);
                break;
            default:
                throw new CompileException($"Unhandled expression type in ILEmitter: {expr.GetType().Name}");
        }
    }
    #endregion

    #region Virtual Expression Methods with Default Implementations
    // These methods provide default implementations suitable for state machine emitters.
    // ILEmitter overrides most with stack-type-tracked and optimized versions.
    // AsyncArrowMoveNextEmitter overrides where capture indirection differs.

    /// <summary>
    /// Emits a literal value. Default uses helper methods (EmitNullConstant, EmitDoubleConstant, etc.).
    /// BigInteger literals are boxed consistently in synchronous and state-machine bodies.
    /// </summary>
    protected virtual void EmitLiteral(Expr.Literal lit)
    {
        switch (lit.Value)
        {
            case null: EmitNullConstant(); break;
            case double d: EmitDoubleConstant(d); break;
            case bool b: EmitBoolConstant(b); break;
            case string s: EmitStringConstant(s); break;
            case System.Numerics.BigInteger integer: EmitBigIntConstant(integer); break;
            // The `undefined` keyword parses to a Literal holding the $Undefined sentinel
            // (Parser.Expressions.cs), as do array holes. State-machine emitters use this base
            // method, so without an explicit arm `undefined` would fall to `default` and emit
            // CLR null — making `=== undefined` collapse into `=== null` and any undefined operand
            // stringify as "null" inside async/generators (#600, #629). ILEmitter has the same arm.
            // (Requires the helper's runtime to be wired via SetRuntime; see the emitters' EmitMoveNext.)
            case Runtime.Types.SharpTSUndefined: EmitUndefinedConstant(); break;
            default: IL.Emit(OpCodes.Ldnull); SetStackUnknown(); break;
        }
    }

    protected void EmitBigIntConstant(System.Numerics.BigInteger value)
    {
        if (value >= long.MinValue && value <= long.MaxValue)
        {
            IL.Emit(OpCodes.Ldc_I8, (long)value);
            IL.Emit(OpCodes.Newobj, Types.GetConstructor(Types.BigInteger, Types.Int64));
        }
        else
        {
            IL.Emit(OpCodes.Ldstr, value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            IL.Emit(OpCodes.Call, Types.GetMethod(Types.BigInteger, "Parse", Types.String));
        }
        IL.Emit(OpCodes.Box, Types.BigInteger);
        SetStackUnknown();
    }

    /// <summary>
    /// Emits an expression boxed and spills it into a fresh object local.
    /// State-machine emitters (the only users of these base implementations) can suspend
    /// inside any subexpression (await); values left on the IL evaluation stack across a
    /// suspension produce invalid IL, so multi-operand emission must evaluate each operand
    /// into a local first — the same await-safe pattern as EmitFunctionValueCall.
    /// </summary>
    protected LocalBuilder SpillBoxed(Expr e)
    {
        EmitExpression(e);
        EnsureBoxed();
        // Register the temp so a suspension (await) inside a *later* operand of the same
        // expression persists this value to a field and rehydrates it on resume (#400).
        // In non-state-machine emitters this is just a plain local.
        return _helpers.SpillStoreObject();
    }

    // IEmitterContext spill seam (#850): exposes the await-safe spilling already used by the generic
    // call path so type-emitter strategies (ArrayEmitter, etc.) can pre-spill arguments instead of
    // evaluating them while the receiver sits on the IL stack. In the synchronous ILEmitter these
    // resolve to plain locals, so non-async codegen is unchanged.
    bool IEmitterContext.ArgsContainSuspension(IReadOnlyList<Expr> args) => AnyContainsSuspension(args);
    LocalBuilder IEmitterContext.SpillBoxedArg(Expr arg) => SpillBoxed(arg);
    LocalBuilder IEmitterContext.SpillStackToObjectLocal() => _helpers.SpillStoreObject();

    /// <summary>
    /// Emits a binary operator expression. Default boxes both operands and delegates to TryEmitBinaryOperator.
    /// ILEmitter overrides with stack-type-tracked fast paths.
    /// </summary>
    protected virtual void EmitBinary(Expr.Binary b)
    {
        if (TryEmitStableNumericLocalComparison(b))
            return;

        // Spill operands so an await inside Right doesn't suspend with Left on the stack.
        var leftLocal = SpillBoxed(b.Left);
        var rightLocal = SpillBoxed(b.Right);
        EmitSpilledBinaryOperation(b, leftLocal, rightLocal);
    }

    protected void EmitSpilledBinaryOperation(Expr.Binary b, LocalBuilder leftLocal, LocalBuilder rightLocal)
    {
        IL.Emit(OpCodes.Ldloc, leftLocal);
        IL.Emit(OpCodes.Ldloc, rightLocal);

        if (IsNumericBinaryOp(b.Operator.Type))
        {
            IL.Emit(OpCodes.Ldc_I4, (int)b.Operator.Type);
            IL.Emit(OpCodes.Call, Ctx.Runtime!.Operators.NumericBinary);
            SetStackUnknown();
            return;
        }

        // `in` and `instanceof` are binary operators not covered by TryEmitBinaryOperator.
        switch (b.Operator.Type)
        {
            case TokenType.IN:
                IL.Emit(OpCodes.Call, Ctx.Runtime!.Operators.HasIn);
                IL.Emit(OpCodes.Box, typeof(bool));
                SetStackUnknown();
                return;
            case TokenType.INSTANCEOF:
                IL.Emit(OpCodes.Call, Ctx.Runtime!.Operators.InstanceOf);
                IL.Emit(OpCodes.Box, typeof(bool));
                SetStackUnknown();
                return;
        }

        if (!_helpers.TryEmitBinaryOperator(b.Operator.Type, Ctx.Runtime!.Operators.Add, Ctx.Runtime!.Operators.LooseEquals))
        {
            // Unsupported operator: pop both operands (stack must stay balanced for the verifier)
            // and push a placeholder. Leaving one operand on the stack corrupts state-machine
            // spill accounting for subsequent yields.
            IL.Emit(OpCodes.Pop);
            IL.Emit(OpCodes.Pop);
            IL.Emit(OpCodes.Ldnull);
            SetStackUnknown();
        }
    }

    private bool TryEmitStableNumericLocalComparison(Expr.Binary expression)
    {
        if (expression.Operator.Type != TokenType.LESS
            || !HasNativeNumericLocal(expression.Left)
            || !IsSimpleNumericOperand(expression.Left)
            || !IsSimpleNumericOperand(expression.Right)
            || !IsNumericType(Ctx.TypeMap?.Get(expression.Left))
            || !IsNumericType(Ctx.TypeMap?.Get(expression.Right)))
        {
            return false;
        }

        EmitExpressionAsDouble(expression.Left);
        var left = IL.DeclareLocal(Types.Double);
        IL.Emit(OpCodes.Stloc, left);
        EmitExpressionAsDouble(expression.Right);
        var right = IL.DeclareLocal(Types.Double);
        IL.Emit(OpCodes.Stloc, right);
        IL.Emit(OpCodes.Ldloc, left);
        IL.Emit(OpCodes.Ldloc, right);
        IL.Emit(OpCodes.Clt);
        SetStackType(StackType.Boolean);
        return true;
    }

    private bool HasNativeNumericLocal(Expr expression)
    {
        expression = ExpressionUnwrapper.Unwrap(expression);
        if (expression is not Expr.Variable variable)
            return false;

        string name = variable.Name.Lexeme;
        return (Ctx.Locals.TryGetLocal(name, out var local)
                && local.LocalType == Types.Double)
            || GetHoistedVariableField(name)?.FieldType == Types.Double;
    }

    private static bool IsSimpleNumericOperand(Expr expression)
    {
        expression = ExpressionUnwrapper.Unwrap(expression);
        return expression is Expr.Variable
            or Expr.Literal { Value: double }
            or Expr.Unary
        {
            Operator.Type: TokenType.MINUS or TokenType.PLUS,
            Right: Expr.Literal { Value: double }
        };
    }

    private static bool IsNumericType(TypeSystem.TypeInfo? type) => type is
        TypeSystem.TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER }
        or TypeSystem.TypeInfo.NumberLiteral;

    private static bool IsNumericBinaryOp(TokenType op) => op is
        TokenType.MINUS or TokenType.STAR or TokenType.SLASH or TokenType.PERCENT or TokenType.STAR_STAR or
        TokenType.AMPERSAND or TokenType.PIPE or TokenType.CARET or
        TokenType.LESS_LESS or TokenType.GREATER_GREATER or TokenType.GREATER_GREATER_GREATER;

    /// <summary>
    /// Evaluates both operands before ordered numeric conversion, preserving
    /// spilled values when a state-machine RHS suspends.
    /// </summary>
    protected void EmitDynamicNumericBinary(Expr.Binary b)
    {
        var leftLocal = SpillBoxed(b.Left);
        var rightLocal = SpillBoxed(b.Right);
        EmitSpilledBinaryOperation(b, leftLocal, rightLocal);
    }

    /// <summary>
    /// Emits an index get expression (obj[index]). Default boxes both and calls Runtime.GetIndex.
    /// ILEmitter overrides with IndexTarget dispatch and stack type tracking.
    /// </summary>
    protected virtual void EmitGetIndex(Expr.GetIndex gi)
    {
        if (!gi.Optional && gi.Index is Expr.Literal { Value: string enumMemberName } && TryEmitConstEnumMember(gi.Object, enumMemberName))
            return;

        if (gi.Object is Expr.Super { Method: null })
        {
            EmitComputedSuperGet(gi);
            return;
        }

        // Stable primitive Promise.all result: the analyzer proved this local
        // cannot escape and is observed only through numeric index reads and
        // length, so PromiseAllPrimitive returns an internal List<double>.
        // State-machine locals normally use object fields; cast that field
        // directly instead of routing every read through Runtime.GetIndex.
        if (!gi.Optional
            && gi.Object is Expr.Variable stableAllResult
            && Ctx.TypeMap?.IsStablePrimitivePromiseAllResultUse(stableAllResult) == true
            && Ctx.TypeMap.Get(gi.Index) is SharpTS.TypeSystem.TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER }
                or SharpTS.TypeSystem.TypeInfo.NumberLiteral)
        {
            EmitExpressionAsDouble(gi.Index);
            var numericIndexLocal = IL.DeclareLocal(Types.Double);
            IL.Emit(OpCodes.Stloc, numericIndexLocal);
            var indexLocal = IL.DeclareLocal(Types.Int32);
            var listLocal = IL.DeclareLocal(Types.ListOfDouble);
            EmitExpression(gi.Object);
            EnsureBoxed();
            IL.Emit(OpCodes.Castclass, Types.ListOfDouble);
            IL.Emit(OpCodes.Stloc, listLocal);

            var outOfBoundsLabel = IL.DefineLabel();
            var doneLabel = IL.DefineLabel();
            IL.Emit(OpCodes.Ldloc, numericIndexLocal);
            IL.Emit(OpCodes.Ldc_R8, 0.0);
            IL.Emit(OpCodes.Blt_Un, outOfBoundsLabel);
            IL.Emit(OpCodes.Ldloc, numericIndexLocal);
            IL.Emit(OpCodes.Ldc_R8, (double)int.MaxValue);
            IL.Emit(OpCodes.Bgt_Un, outOfBoundsLabel);
            IL.Emit(OpCodes.Ldloc, numericIndexLocal);
            IL.Emit(OpCodes.Ldloc, numericIndexLocal);
            IL.Emit(OpCodes.Call, Types.GetMethod(Types.Math, "Truncate", Types.Double));
            IL.Emit(OpCodes.Bne_Un, outOfBoundsLabel);
            IL.Emit(OpCodes.Ldloc, numericIndexLocal);
            IL.Emit(OpCodes.Conv_I4);
            IL.Emit(OpCodes.Stloc, indexLocal);
            IL.Emit(OpCodes.Ldloc, indexLocal);
            IL.Emit(OpCodes.Ldloc, listLocal);
            IL.Emit(OpCodes.Callvirt,
                Types.GetProperty(Types.ListOfDouble, "Count").GetGetMethod()!);
            IL.Emit(OpCodes.Bge_Un, outOfBoundsLabel);
            IL.Emit(OpCodes.Ldloc, listLocal);
            IL.Emit(OpCodes.Ldloc, indexLocal);
            IL.Emit(OpCodes.Callvirt,
                Types.GetMethod(Types.ListOfDouble, "get_Item", Types.Int32));
            IL.Emit(OpCodes.Box, Types.Double);
            IL.Emit(OpCodes.Br, doneLabel);
            IL.MarkLabel(outOfBoundsLabel);
            IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Sentinels.UndefinedInstance);
            IL.MarkLabel(doneLabel);
            SetStackUnknown();
            return;
        }

        // globalThis[key] → GlobalThisGetProperty(key)
        if (gi.Object is Expr.Variable gtGetIdx && gtGetIdx.Name.Lexeme == "globalThis"
            && CanUseStaticTypeStrategy(gtGetIdx.Name.Lexeme))
        {
            if (GlobalEvaluatorProvenanceAnalysis.CouldBeEvalKey(gi.Index, Ctx.TypeMap))
                Ctx.Runtime!.Deployment.Require("indirect eval");
            EmitExpression(gi.Index);
            EnsureBoxed();
            IL.Emit(OpCodes.Callvirt, Types.GetMethodNoParams(Types.Object, "ToString"));
            IL.Emit(OpCodes.Call, Ctx.Runtime!.GlobalObject.GetProperty);
            SetStackUnknown();
            return;
        }

        // Spill the object so an await inside Index doesn't suspend with it on the stack.
        var objLocal = SpillAwaitSafeArgument(gi.Object);

        if (gi.Optional)
        {
            var nullishLabel = IL.DefineLabel();
            var endLabel = IL.DefineLabel();

            // Check for null
            IL.Emit(OpCodes.Ldloc, objLocal);
            IL.Emit(OpCodes.Brfalse, nullishLabel);

            // Check for undefined
            IL.Emit(OpCodes.Ldloc, objLocal);
            IL.Emit(OpCodes.Isinst, Ctx.Runtime!.Sentinels.UndefinedType);
            IL.Emit(OpCodes.Brtrue, nullishLabel);

            // Not nullish — proceed with index access
            var idxLocal = SpillAwaitSafeArgument(gi.Index);
            EmitIndexReadCompletion(gi, () =>
            {
                IL.Emit(OpCodes.Ldloc, objLocal);
                IL.Emit(OpCodes.Ldloc, idxLocal);
                IL.Emit(OpCodes.Call, Ctx.Runtime!.ObjectRead.Index);
                SetStackUnknown();
            });
            IL.Emit(OpCodes.Br, endLabel);

            IL.MarkLabel(nullishLabel);
            IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Sentinels.UndefinedInstance);

            IL.MarkLabel(endLabel);
            SetStackUnknown();
        }
        else
        {
            var idxLocal = SpillAwaitSafeArgument(gi.Index);
            // RequireObjectCoercible: `undefined[k]` throws a guest TypeError instead
            // of silently yielding undefined (#701), and `null[k]` too now that sloppy
            // `this` is the globalThis sentinel (#735). Optional `o?.[k]` short-circuited above.
            EmitIndexReadCompletion(gi, () =>
            {
                EmitThrowIfUndefinedIndexReceiver(objLocal, idxLocal);
                IL.Emit(OpCodes.Ldloc, objLocal);
                IL.Emit(OpCodes.Ldloc, idxLocal);
                IL.Emit(OpCodes.Call, Ctx.Runtime!.ObjectRead.Index);
                SetStackUnknown();
            });
        }
    }

    protected virtual void EmitIndexReadCompletion(Expr.GetIndex read, Action emit) => emit();

    protected void EmitGlobalPropertyStore()
    {
        if (Ctx.IsStrictMode)
        {
            IL.Emit(OpCodes.Ldc_I4_1);
            IL.Emit(OpCodes.Call, Ctx.Runtime!.GlobalObject.SetPropertyStrict);
        }
        else IL.Emit(OpCodes.Call, Ctx.Runtime!.GlobalObject.SetProperty);
    }

    /// <summary>
    /// Emits a completed property write with an empty evaluation stack at entry and exit.
    /// Generator suspension can leave this step outside the surrounding synchronous try segment.
    /// </summary>
    protected virtual void EmitPropertyWriteOperation(Action emit) => emit();

    /// <summary>
    /// Emits an index set expression (obj[index] = value). Default saves value to local (SetIndex is void),
    /// emits obj + index, calls SetIndex, then pushes value back as expression result.
    /// ILEmitter overrides with IndexTarget dispatch.
    /// </summary>
    protected virtual void EmitSetIndex(Expr.SetIndex si)
    {
        // globalThis[key] = value → GlobalThisSetProperty(key, value)
        if (si.Object is Expr.Variable gtSetIdx && gtSetIdx.Name.Lexeme == "globalThis")
        {
            // Evaluate the raw key before the RHS and retain it across any
            // suspension. Property-key coercion stays after RHS evaluation.
            var indexTemp = SpillBoxed(si.Index);
            var valueTemp = SpillBoxed(si.Value);
            EmitPropertyWriteOperation(() =>
            {
                IL.Emit(OpCodes.Ldloc, indexTemp);
                IL.Emit(OpCodes.Call, Ctx.Runtime!.Reflect.ToPropertyKey);
                IL.Emit(OpCodes.Callvirt, Types.GetMethodNoParams(Types.Object, "ToString"));
                IL.Emit(OpCodes.Ldloc, valueTemp);
                EmitGlobalPropertyStore();
            });
            IL.Emit(OpCodes.Ldloc, valueTemp);
            SetStackUnknown();
            return;
        }

        // Evaluate the reference before the RHS and spill each component so a
        // suspension still occurs with an empty stack.
        var objLocal = SpillBoxed(si.Object);
        var idxLocal = SpillBoxed(si.Index);
        var valueLocal = SpillBoxed(si.Value);

        // RequireObjectCoercible (PutValue): a null/undefined base throws a guest
        // TypeError ("Cannot set properties of undefined|null (setting '<key>')")
        // instead of silently no-op'ing (#733). Null-placeholder globals are exempt.
        EmitPropertyWriteOperation(() =>
        {
            if (!IsNullPlaceholderGlobal(si.Object))
                EmitThrowIfUndefinedIndexReceiver(objLocal, idxLocal, isWrite: true);

            IL.Emit(OpCodes.Ldloc, objLocal);
            IL.Emit(OpCodes.Ldloc, idxLocal);
            IL.Emit(OpCodes.Ldloc, valueLocal);
            IL.Emit(OpCodes.Call, Ctx.Runtime!.ObjectWrite.Index);
        });

        IL.Emit(OpCodes.Ldloc, valueLocal);
        SetStackUnknown();
    }

    /// <summary>
    /// Emits 'this' expression. Default uses GetThisField() hook — loads from field if non-null,
    /// otherwise resolves to the globalThis sentinel (sloppy-mode `this` = globalThis) when an
    /// emitted runtime is available, so that value-position JS null stays distinct from a sloppy
    /// `this` receiver (#735/#733). ILEmitter overrides (Resolver.LoadThis). AsyncArrowMoveNextEmitter
    /// overrides (outer state machine capture).
    /// </summary>
    protected virtual void EmitThis()
    {
        if (TryEmitGuestThis()) return;
        var thisField = GetThisField();
        if (thisField != null)
        {
            IL.Emit(OpCodes.Ldarg_0);
            IL.Emit(OpCodes.Ldfld, thisField);
            SetStackUnknown();
        }
        else if (Ctx.Runtime?.GlobalObject.HasSingletonField == true)
        {
            IL.Emit(OpCodes.Ldsfld, Ctx.Runtime.GlobalObject.SingletonField);
            SetStackUnknown();
        }
        else
        {
            IL.Emit(OpCodes.Ldnull);
            SetStackType(StackType.Null);
        }
    }

    protected void EmitNewTargetValue()
    {
        if (Ctx.SuppressNewTarget)
            IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Sentinels.UndefinedInstance);
        else if (Ctx.NewTargetParameterIndex is { } argument)
            IL.Emit(OpCodes.Ldarg, argument);
        else if (!TryEmitNewTargetCapture())
            IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Sentinels.UndefinedInstance);
        SetStackUnknown();
    }

    protected virtual bool TryEmitNewTargetCapture() =>
        Resolver.TryLoadVariable(CompilationContext.NewTargetCaptureName) != null;

    /// <summary>
    /// Reads a super property from the lexical class home with the actual receiver.
    /// EmitThis supplies captured receivers for arrows and state machines.
    /// </summary>
    protected virtual void EmitSuper(Expr.Super s)
    {
        var receiver = SpillBoxed(new Expr.This(new Token(TokenType.THIS, "this", null, 0)));
        EmitGuestSuperValue(s.Method?.Lexeme ?? "constructor", receiver);
    }

    // Suspended function expressions capture the holder from the creating activation.
    // Test each eligible environment before falling back to the ordinary lexical read.
    private void EmitSuspendedEvalRead(Expr.Variable reference, IReadOnlyList<string> candidates)
    {
        var done = IL.DefineLabel();
        foreach (string storage in candidates)
        {
            var next = IL.DefineLabel();
            EmitVariable(new Expr.Variable(new Token(TokenType.IDENTIFIER, storage, null, reference.Name.Line)));
            IL.Emit(OpCodes.Castclass, Types.StrongBoxOfObject);
            IL.Emit(OpCodes.Ldfld, Types.StrongBoxOfObjectValueField);
            IL.Emit(OpCodes.Castclass, Types.StrongBoxOfObject);
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Brfalse, next);
            IL.Emit(OpCodes.Ldfld, Types.StrongBoxOfObjectValueField);
            IL.Emit(OpCodes.Br, done);
            IL.MarkLabel(next);
            IL.Emit(OpCodes.Pop);
        }
        EmitVariable(reference);
        EnsureBoxed();
        IL.MarkLabel(done);
        SetStackUnknown();
    }

    /// <summary>
    /// Emits a variable load. Default uses resolver fallback chain:
    /// resolver → TopLevelStaticVars → Functions → NamespaceFields → CapturedTopLevelVars → null.
    /// ILEmitter overrides (pseudo-variables, class types, inner functions, ReferenceError).
    /// AsyncArrowMoveNextEmitter overrides (capture indirection).
    /// </summary>
    protected virtual void EmitVariable(Expr.Variable v)
    {
        if (TryEmitClassDefinitionSelf(v)) return;
        if (TryEmitClassDefinitionCapture(v.Name.Lexeme)) return;
        string name = v.Name.Lexeme;

        if (TryEmitEnumInitializerMember(name))
            return;

        if (TryEmitDefaultParameterTdz(name))
            return;

        if (Ctx.LexicalInitializerTdzName == name)
        {
            IL.Emit(OpCodes.Ldstr, name);
            IL.Emit(OpCodes.Call, Ctx.Runtime!.Errors.ThrowUndefinedVariable);
            IL.Emit(OpCodes.Ldnull);
            SetStackUnknown();
            return;
        }

        var stackType = Resolver.TryLoadVariable(name);
        if (stackType != null)
        {
            SetStackType(stackType.Value);
            return;
        }

        // CommonJS: bare `exports` → ldsfld $exports of the current CJS module.
        if (TryEmitCjsVariable(name)) return;

        if (TryEmitGlobalVariable(name, v)) return;

        // The global object can provide an identifier with no compiled binding.
        IL.Emit(OpCodes.Ldstr, name);
        IL.Emit(OpCodes.Call, Ctx.Runtime!.GlobalObject.GetBinding);
        SetStackUnknown();
    }

    /// <summary>Emits the runtime ReferenceError required for a read from a parameter TDZ.</summary>
    protected bool TryEmitDefaultParameterTdz(string name)
    {
        if (Ctx.DefaultParameterTdzNames?.Contains(name) != true)
            return false;

        IL.Emit(OpCodes.Ldstr, name);
        IL.Emit(OpCodes.Call, Ctx.Runtime!.Errors.ThrowUndefinedVariable);
        // Unreachable, but keeps the evaluation stack valid for the expression path.
        IL.Emit(OpCodes.Ldnull);
        SetStackUnknown();
        return true;
    }

    /// <summary>
    /// Emits a variable assignment. Default emits value, dups, then tries global store or resolver.
    /// ILEmitter overrides (pseudo-variables, class types, inner functions, ReferenceError).
    /// AsyncArrowMoveNextEmitter overrides (capture indirection).
    /// </summary>
    protected virtual void EmitAssign(Expr.Assign a)
    {
        if (TryEmitArrayGlobalAssignment(a)) return;
        // CommonJS: `exports = X` → stsfld $exports (mirrors TryEmitCjsSet for module.exports).
        if (TryEmitCjsAssign(a)) return;

        string name = a.Name.Lexeme;

        var globalReference = CaptureUnresolvedAssignmentReference(name);
        EmitExpression(a.Value);
        EnsureBoxed();
        if (Ctx.LexicalInitializerTdzName == name)
        {
            IL.Emit(OpCodes.Pop);
            IL.Emit(OpCodes.Ldstr, name);
            IL.Emit(OpCodes.Call, Ctx.Runtime!.Errors.ThrowUndefinedVariable);
            IL.Emit(OpCodes.Ldnull);
            ReleaseUnresolvedAssignmentReference(globalReference);
            SetStackUnknown();
            return;
        }
        IL.Emit(OpCodes.Dup);

        if (TryEmitStoreClassDefinitionCapture(name))
        {
            ReleaseUnresolvedAssignmentReference(globalReference);
            SetStackUnknown();
            return;
        }
        if (TryEmitGlobalStore(name))
        {
            ReleaseUnresolvedAssignmentReference(globalReference);
            return;
        }

        if (!Resolver.TryStoreVariable(name))
            EmitUnresolvedAssignmentStore(name, globalReference);
        ReleaseUnresolvedAssignmentReference(globalReference);
        SetStackUnknown();
    }

    // Strict PutValue must retain whether the identifier resolved before the
    // RHS, even if an await or other RHS effect creates a global property.
    protected LocalBuilder? CaptureUnresolvedAssignmentReference(string name)
    {
        if (!Ctx.IsStrictMode || Resolver.HasVariable(name)
            || Ctx.LexicalInitializerTdzName == name
            || TryGetClassDefinitionCaptureSlot(name, out _)
            || Ctx.TopLevelStaticVars?.ContainsKey(name) == true
            || (Ctx.CapturedTopLevelVars?.Contains(name) == true
                && Ctx.EntryPointDisplayClassFields?.ContainsKey(name) == true
                && Ctx.EntryPointDisplayClassStaticField != null))
            return null;

        IL.Emit(OpCodes.Ldstr, name);
        IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.GlobalObject.SingletonField);
        IL.Emit(OpCodes.Call, Ctx.Runtime.Operators.HasIn);
        IL.Emit(OpCodes.Box, Ctx.Types.Boolean);
        // Destructuring in the RHS emits nested statements before its defaults
        // suspend; those statement boundaries must not discard the left reference.
        return _helpers.SpillStoreObject(retainAcrossStatements: true);
    }

    protected void ReleaseUnresolvedAssignmentReference(LocalBuilder? globalReference)
    {
        if (globalReference != null)
            _helpers.ReleaseSpill(globalReference);
    }

    /// <summary>
    /// Completes an assignment with no compiled binding. The stack contains the
    /// duplicated assignment value; leave exactly one result after PutValue.
    /// </summary>
    protected void EmitUnresolvedAssignmentStore(string name, LocalBuilder? globalReference)
    {
        IL.Emit(OpCodes.Pop);
        var value = IL.DeclareLocal(Ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, value);
        EmitPropertyWriteOperation(() =>
        {
            if (Ctx.IsStrictMode)
            {
                var missing = IL.DefineLabel();
                var present = IL.DefineLabel();
                if (globalReference != null)
                {
                    IL.Emit(OpCodes.Ldloc, globalReference);
                    IL.Emit(OpCodes.Unbox_Any, Ctx.Types.Boolean);
                    IL.Emit(OpCodes.Brfalse, missing);
                }
                IL.Emit(OpCodes.Ldstr, name);
                IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.GlobalObject.SingletonField);
                IL.Emit(OpCodes.Call, Ctx.Runtime.Operators.HasIn);
                IL.Emit(OpCodes.Brtrue, present);
                IL.MarkLabel(missing);
                IL.Emit(OpCodes.Ldstr, name);
                IL.Emit(OpCodes.Call, Ctx.Runtime!.Errors.ThrowUndefinedVariable);
                IL.MarkLabel(present);
            }
            IL.Emit(OpCodes.Ldstr, name);
            IL.Emit(OpCodes.Ldloc, value);
            EmitGlobalPropertyStore();
        });
        IL.Emit(OpCodes.Ldloc, value);
    }

    /// <summary>
    /// Emits a property set (obj.prop = value). Default checks static fields, TypeEmitterRegistry,
    /// then falls back to dynamic SetProperty.
    /// ILEmitter overrides (property descriptor, additional patterns).
    /// </summary>
    /// <summary>
    /// Built-in module live property reads (cluster.schedulingPolicy, #1170): opt-in
    /// members route through the module emitter at each access site instead of the
    /// import-time namespace-dict snapshot. Shared by EmitGet here and in ILEmitter
    /// (which overrides EmitGet without calling base).
    /// </summary>
    protected bool TryEmitBuiltInModuleLivePropertyGet(Expr.Get g)
    {
        if (g.Object is Expr.Variable modVar &&
            Ctx.BuiltInModuleNamespaces != null &&
            Ctx.BuiltInModuleNamespaces.TryGetValue(modVar.Name.Lexeme, out var moduleName) &&
            Ctx.BuiltInModuleEmitterRegistry?.GetEmitter(moduleName) is { } moduleEmitter &&
            moduleEmitter.HasLivePropertyGet(g.Name.Lexeme) &&
            moduleEmitter.TryEmitPropertyGet((IEmitterContext)this, g.Name.Lexeme))
        {
            SetStackUnknown();
            return true;
        }
        return false;
    }

    /// <summary>
    /// Built-in module property writes (cluster.schedulingPolicy = x, #1170): route
    /// through the module emitter so the write reaches the runtime singleton rather
    /// than landing on the namespace-dict snapshot. The module emitter leaves the
    /// assigned value on the stack.
    /// </summary>
    protected bool TryEmitBuiltInModulePropertySet(Expr.Set s)
    {
        if (s.Object is Expr.Variable modVar &&
            Ctx.BuiltInModuleNamespaces != null &&
            Ctx.BuiltInModuleNamespaces.TryGetValue(modVar.Name.Lexeme, out var moduleName) &&
            Ctx.BuiltInModuleEmitterRegistry?.GetEmitter(moduleName) is { } moduleEmitter &&
            moduleEmitter.TryEmitPropertySet((IEmitterContext)this, s.Name.Lexeme, s.Value))
        {
            SetStackUnknown();
            return true;
        }
        return false;
    }

    protected virtual void EmitSet(Expr.Set s)
    {
        if (TryEmitGuestThisSet(s)) return;
        // CommonJS: `module.exports = X` → stsfld $exports.
        if (TryEmitCjsSet(s)) return;

        if (TryEmitBuiltInModulePropertySet(s)) return;

        // Handle globalThis.x = value
        if (s.Object is Expr.Variable gtVar && gtVar.Name.Lexeme == "globalThis")
        {
            EmitExpression(s.Value);
            EnsureBoxed();
            var gtResultTemp = IL.DeclareLocal(typeof(object));
            IL.Emit(OpCodes.Stloc, gtResultTemp);
            EmitPropertyWriteOperation(() =>
            {
                IL.Emit(OpCodes.Ldstr, s.Name.Lexeme);
                IL.Emit(OpCodes.Ldloc, gtResultTemp);
                EmitGlobalPropertyStore();
            });
            IL.Emit(OpCodes.Ldloc, gtResultTemp);
            SetStackUnknown();
            return;
        }

        // Handle static field assignment: Class.field = value
        if (s.Object is Expr.Variable classVar &&
            Ctx.Classes.TryGetValue(Ctx.ResolveClassName(Ctx.TypeMap?.Get(classVar), classVar.Name.Lexeme), out var staticSetClassBuilder))
        {
            string resolvedClassName = Ctx.ResolveClassName(Ctx.TypeMap?.Get(classVar), classVar.Name.Lexeme);
            if (Ctx.ClassRegistry!.TryGetOwnCallableStaticField(resolvedClassName, s.Name.Lexeme, staticSetClassBuilder, out var staticField))
            {
                EmitExpression(s.Value);
                EnsureBoxed();
                IL.Emit(OpCodes.Dup);
                IL.Emit(OpCodes.Stsfld, staticField!);
                SetStackUnknown();
                return;
            }
        }

        // Type-first dispatch: property setter via TypeEmitterRegistry
        if (TryEmitTypeRegistryPropertySet(s)) return;

        // Default: dynamic property assignment.
        // Spill operands so an await inside Value doesn't suspend with the object on the stack.
        var objLocal = SpillBoxed(s.Object);
        var valueLocal = SpillBoxed(s.Value);

        // RequireObjectCoercible (PutValue): a null/undefined base throws a guest
        // TypeError ("Cannot set properties of undefined|null (setting 'X')") (#733).
        // Null-placeholder globals (e.g. `process`) are exempt.
        EmitPropertyWriteOperation(() =>
        {
            if (!IsNullPlaceholderGlobal(s.Object))
                EmitThrowIfReceiverUndefined(objLocal, s.Name.Lexeme, isWrite: true);

            IL.Emit(OpCodes.Ldloc, objLocal);
            IL.Emit(OpCodes.Ldstr, s.Name.Lexeme);
            IL.Emit(OpCodes.Ldloc, valueLocal);
            IL.Emit(OpCodes.Call, Ctx.Runtime!.ObjectWrite.Property);
        });
        IL.Emit(OpCodes.Ldloc, valueLocal);
        SetStackUnknown();
    }

    /// <summary>
    /// Emits a private field get (#field). Default uses ConditionalWeakTable pattern.
    /// ILEmitter overrides with its own implementation.
    /// </summary>
    protected virtual void EmitGetPrivate(Expr.GetPrivate gp)
    {
        if (TryEmitPrivateAccessor(gp.Object, gp.Name)) return;
        if (TryEmitPrivateMethodValue(gp)) return;
        if (TryEmitDefinitionPrivateField(gp.Object, gp.Name)) return;
        if (TryEmitGuestStaticPrivateField(gp.Object, gp.Name)) return;
        if (TryEmitGuestInstancePrivateField(gp.Object, gp.Name)) return;
        if (TryEmitGenericPrivateGet(gp))
            return;
        string fieldName = gp.Name.Lexeme;
        if (fieldName.StartsWith('#'))
            fieldName = fieldName[1..];

        string? className = Ctx.CurrentClassName;
        if (className == null)
        {
            IL.Emit(OpCodes.Ldstr, $"Cannot access private field '#{fieldName}' - class context not available");
            IL.Emit(OpCodes.Newobj, Types.InvalidOperationExceptionCtorString);
            IL.Emit(OpCodes.Throw);
            return;
        }
        className = Ctx.ResolvePrivateFieldOwner(className, fieldName);

        if (IsStaticPrivateReceiver(gp.Object) &&
            Ctx.ClassRegistry!.TryGetCallableStaticPrivateField(className, fieldName, out var staticField))
        {
            IL.Emit(OpCodes.Ldsfld, staticField!);
            SetStackUnknown();
            return;
        }

        var storageField = Ctx.ClassRegistry!.GetPrivateFieldStorage(className);
        if (storageField != null)
        {
            var cwtType = EmitGenerics.MakeGenericType(typeof(System.Runtime.CompilerServices.ConditionalWeakTable<,>), typeof(object), typeof(Dictionary<string, object?>));
            var dictType = typeof(Dictionary<string, object?>);
            var dictLocal = IL.DeclareLocal(dictType);

            IL.Emit(OpCodes.Ldsfld, storageField);
            EmitExpression(gp.Object);
            EnsureBoxed();
            IL.Emit(OpCodes.Ldloca, dictLocal);
            var tryGetValueMethod = Types.GetMethod(cwtType, "TryGetValue", typeof(object), dictType.MakeByRefType());
            IL.Emit(OpCodes.Callvirt, tryGetValueMethod);

            var successLabel = IL.DefineLabel();
            IL.Emit(OpCodes.Brtrue, successLabel);
            GuestErrorEmitter.ThrowTypeError(IL, Ctx.Runtime!,
                $"Cannot read private member #{fieldName} from an object whose class did not declare it");
            IL.MarkLabel(successLabel);

            EmitPrivateFieldInstalledCheck(dictLocal, fieldName);
            IL.Emit(OpCodes.Ldloc, dictLocal);
            IL.Emit(OpCodes.Ldstr, fieldName);
            IL.Emit(OpCodes.Callvirt, dictType.GetMethod("get_Item", [typeof(string)])!);
            SetStackUnknown();
            return;
        }

        if (Ctx.ClassRegistry!.TryGetCallableStaticPrivateField(className, fieldName, out var fallbackStaticField))
        {
            IL.Emit(OpCodes.Ldsfld, fallbackStaticField!);
            SetStackUnknown();
            return;
        }

        GuestErrorEmitter.ThrowTypeError(IL, Ctx.Runtime!,
            $"Private field '#{fieldName}' not found in class '{className}'");
    }

    /// <summary>
    /// Emits a private field set (#field = value). Default uses ConditionalWeakTable pattern.
    /// ILEmitter overrides with its own implementation.
    /// </summary>
    protected virtual void EmitSetPrivate(Expr.SetPrivate sp)
    {
        if (TryEmitPrivateAccessor(sp.Object, sp.Name, sp.Value)) return;
        if (TryEmitDefinitionPrivateField(sp.Object, sp.Name, sp.Value)) return;
        if (TryEmitGuestStaticPrivateField(sp.Object, sp.Name, sp.Value)) return;
        if (TryEmitGuestInstancePrivateField(sp.Object, sp.Name, sp.Value)) return;
        if (TryEmitGenericPrivateSet(sp))
            return;
        string fieldName = sp.Name.Lexeme;
        if (fieldName.StartsWith('#'))
            fieldName = fieldName[1..];

        string? className = Ctx.CurrentClassName;
        if (className == null)
        {
            IL.Emit(OpCodes.Ldstr, $"Cannot write private field '#{fieldName}' - class context not available");
            IL.Emit(OpCodes.Newobj, Types.InvalidOperationExceptionCtorString);
            IL.Emit(OpCodes.Throw);
            return;
        }
        className = Ctx.ResolvePrivateFieldOwner(className, fieldName);

        if (IsStaticPrivateReceiver(sp.Object) &&
            Ctx.ClassRegistry!.TryGetCallableStaticPrivateField(className, fieldName, out var staticField))
        {
            EmitExpression(sp.Value);
            EnsureBoxed();
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Stsfld, staticField!);
            SetStackUnknown();
            return;
        }

        var storageField = Ctx.ClassRegistry!.GetPrivateFieldStorage(className);
        if (storageField != null)
        {
            var cwtType = EmitGenerics.MakeGenericType(typeof(System.Runtime.CompilerServices.ConditionalWeakTable<,>), typeof(object), typeof(Dictionary<string, object?>));
            var dictType = typeof(Dictionary<string, object?>);
            var dictLocal = IL.DeclareLocal(dictType);
            var valueLocal = IL.DeclareLocal(typeof(object));

            IL.Emit(OpCodes.Ldsfld, storageField);
            EmitExpression(sp.Object);
            EnsureBoxed();
            IL.Emit(OpCodes.Ldloca, dictLocal);
            var tryGetValueMethod = Types.GetMethod(cwtType, "TryGetValue", typeof(object), dictType.MakeByRefType());
            IL.Emit(OpCodes.Callvirt, tryGetValueMethod);

            var successLabel = IL.DefineLabel();
            IL.Emit(OpCodes.Brtrue, successLabel);
            GuestErrorEmitter.ThrowTypeError(IL, Ctx.Runtime!,
                $"Cannot write private member #{fieldName} to an object whose class did not declare it");
            IL.MarkLabel(successLabel);

            EmitExpression(sp.Value);
            EnsureBoxed();
            IL.Emit(OpCodes.Stloc, valueLocal);
            IL.Emit(OpCodes.Ldloc, dictLocal);
            IL.Emit(OpCodes.Ldstr, fieldName);
            IL.Emit(OpCodes.Ldloc, valueLocal);
            IL.Emit(OpCodes.Callvirt, dictType.GetMethod("set_Item", [typeof(string), typeof(object)])!);
            IL.Emit(OpCodes.Ldloc, valueLocal);
            SetStackUnknown();
            return;
        }

        if (Ctx.ClassRegistry!.TryGetCallableStaticPrivateField(className, fieldName, out var fallbackStaticField))
        {
            EmitExpression(sp.Value);
            EnsureBoxed();
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Stsfld, fallbackStaticField!);
            SetStackUnknown();
            return;
        }

        GuestErrorEmitter.ThrowTypeError(IL, Ctx.Runtime!,
            $"Private field '#{fieldName}' not found in class '{className}'");
    }

    /// <summary>
    /// Emits a private method call (#method(args)). Default uses ConditionalWeakTable pattern.
    /// ILEmitter overrides with its own implementation.
    /// </summary>
    protected virtual void EmitCallPrivate(Expr.CallPrivate cp)
    {
        if (TryEmitPrivateFieldCall(cp)) return;
        if (TryEmitBrandedPrivateCall(cp)) return;
        if (TryEmitGenericPrivateCall(cp))
            return;
        string methodName = cp.Name.Lexeme;
        if (methodName.StartsWith('#'))
            methodName = methodName[1..];

        string? className = Ctx.CurrentClassName;
        if (className == null)
        {
            IL.Emit(OpCodes.Ldstr, $"Cannot call private method '#{methodName}' - class context not available");
            IL.Emit(OpCodes.Newobj, Types.InvalidOperationExceptionCtorString);
            IL.Emit(OpCodes.Throw);
            return;
        }
        className = Ctx.ResolvePrivateMethodOwner(className, methodName);

        if (IsStaticPrivateReceiver(cp.Object) &&
            Ctx.ClassRegistry!.TryGetCallableStaticPrivateMethod(className, methodName, out var staticMethod))
        {
            foreach (var arg in cp.Arguments)
            {
                EmitExpression(arg);
                EnsureBoxed();
            }
            EmitPrivateCallUndefinedPadding(cp.Arguments.Count, staticMethod!.GetParameters().Length);
            IL.Emit(OpCodes.Call, staticMethod!);
            SetStackUnknown();
            return;
        }

        if (Ctx.ClassRegistry!.TryGetPrivateMethod(className, methodName, out var instanceMethod))
        {
            var storageField = Ctx.ClassRegistry!.GetPrivateFieldStorage(className);
            if (storageField != null)
            {
                var cwtType = EmitGenerics.MakeGenericType(typeof(System.Runtime.CompilerServices.ConditionalWeakTable<,>), typeof(object), typeof(Dictionary<string, object?>));
                var dictType = typeof(Dictionary<string, object?>);
                var objLocal = IL.DeclareLocal(typeof(object));
                var dictLocal = IL.DeclareLocal(dictType);

                EmitExpression(cp.Object);
                EnsureBoxed();
                IL.Emit(OpCodes.Stloc, objLocal);

                var invalidLabel = IL.DefineLabel();
                IL.Emit(OpCodes.Ldloc, objLocal);
                IL.Emit(OpCodes.Brfalse, invalidLabel);
                IL.Emit(OpCodes.Ldsfld, storageField);
                IL.Emit(OpCodes.Ldloc, objLocal);
                IL.Emit(OpCodes.Ldloca, dictLocal);
                var tryGetValueMethod = Types.GetMethod(cwtType, "TryGetValue", typeof(object), dictType.MakeByRefType());
                IL.Emit(OpCodes.Callvirt, tryGetValueMethod);

                var validLabel = IL.DefineLabel();
                IL.Emit(OpCodes.Brtrue, validLabel);
                IL.MarkLabel(invalidLabel);
                GuestErrorEmitter.ThrowTypeError(IL, Ctx.Runtime!,
                    $"Cannot call private method #{methodName} on an object whose class did not declare it");
                IL.MarkLabel(validLabel);

                IL.Emit(OpCodes.Ldloc, objLocal);
                if (Ctx.ClassRegistry.TryGetClass(className, out var privateOwnerBuilder)
                    && privateOwnerBuilder != null)
                    IL.Emit(OpCodes.Castclass, privateOwnerBuilder);

                foreach (var arg in cp.Arguments)
                {
                    EmitExpression(arg);
                    EnsureBoxed();
                }

                EmitPrivateCallUndefinedPadding(cp.Arguments.Count, instanceMethod!.GetParameters().Length);
                IL.Emit(OpCodes.Callvirt, instanceMethod!);
                SetStackUnknown();
                return;
            }
            else
            {
                // No private field storage — skip brand check
                EmitExpression(cp.Object);
                EnsureBoxed();
                if (Ctx.ClassRegistry.TryGetClass(className, out var privateOwnerBuilder)
                    && privateOwnerBuilder != null)
                    IL.Emit(OpCodes.Castclass, privateOwnerBuilder);

                foreach (var arg in cp.Arguments)
                {
                    EmitExpression(arg);
                    EnsureBoxed();
                }

                EmitPrivateCallUndefinedPadding(cp.Arguments.Count, instanceMethod!.GetParameters().Length);
                IL.Emit(OpCodes.Callvirt, instanceMethod!);
                SetStackUnknown();
                return;
            }
        }

        GuestErrorEmitter.ThrowTypeError(IL, Ctx.Runtime!,
            $"Private method '#{methodName}' not found in class '{className}'");
    }

    /// <summary>
    /// Pads the evaluation stack with <c>undefined</c> sentinels for any trailing parameters a
    /// private method declares but the call omits. Private methods are emitted with a fixed,
    /// all-<c>object</c> signature (see <c>ILCompiler.Classes.cs</c>), so a call supplying fewer
    /// arguments than the method declares would otherwise leave <c>call</c>/<c>callvirt</c> short
    /// of operands (StackUnderflow → <c>InvalidProgramException</c>). The padded slots read as
    /// <c>undefined</c> in the body and fire any default-parameter prologue
    /// (<see cref="ILEmitter.EmitDefaultParameters"/>). Mirrors the undefined-padding that
    /// <c>$TSFunction.AdjustArgs</c> applies on the value-call path. (#696)
    /// </summary>
    protected void EmitPrivateCallUndefinedPadding(int argCount, int paramCount)
    {
        for (int i = argCount; i < paramCount; i++)
            EmitUndefinedConstant();
    }

    /// <summary>
    /// Emits a template literal. Default uses two-phase pattern (eval to temps, then build string)
    /// which is safe across await/yield boundaries.
    /// ILEmitter overrides with array-based ConcatTemplate approach.
    /// </summary>
    protected virtual void EmitTemplateLiteral(Expr.TemplateLiteral tl)
    {
        if (tl.Strings.Count == 0 && tl.Expressions.Count == 0)
        {
            IL.Emit(OpCodes.Ldstr, "");
            SetStackType(StackType.String);
            return;
        }

        // Phase 1: Evaluate all expressions to temps (awaits/yields happen here).
        // SpillBoxed registers each temp so an await in a later interpolation persists
        // the earlier ones across the suspension (#400).
        var exprTemps = new List<LocalBuilder>();
        for (int i = 0; i < tl.Expressions.Count; i++)
            exprTemps.Add(SpillBoxed(tl.Expressions[i]));

        // Phase 2: Build string from temps (no awaits, stack safe)
        IL.Emit(OpCodes.Ldstr, tl.Strings[0]);

        for (int i = 0; i < exprTemps.Count; i++)
        {
            IL.Emit(OpCodes.Ldloc, exprTemps[i]);
            // StringifyCoerce: interpolation is an implicit ToString coercion —
            // Symbol parts throw TypeError (ECMA-262 §7.1.17).
            IL.Emit(OpCodes.Call, Ctx.Runtime!.StringCoercion.StringifyCoerce);
            IL.Emit(OpCodes.Call, Types.StringConcat2);

            if (i + 1 < tl.Strings.Count)
            {
                IL.Emit(OpCodes.Ldstr, tl.Strings[i + 1]);
                IL.Emit(OpCodes.Call, Types.StringConcat2);
            }
        }
        SetStackType(StackType.String);
    }

    /// <summary>
    /// Emits a tagged template literal, retaining an ordinary member Reference's
    /// receiver and selected callable across interpolation suspension.
    /// </summary>
    protected virtual void EmitTaggedTemplateLiteral(Expr.TaggedTemplateLiteral ttl)
    {
        var (tagTemp, receiverTemp) = SpillTaggedTemplateReference(ttl.Tag);
        EmitTemplateObject(ttl);
        var templateTemp = _helpers.SpillStoreObject();

        var exprTemps = new List<LocalBuilder>();
        for (int i = 0; i < ttl.Expressions.Count; i++)
            exprTemps.Add(SpillBoxed(ttl.Expressions[i]));

        // Phase 2: Build arrays and call from temps
        IL.Emit(OpCodes.Ldloc, tagTemp);
        if (receiverTemp is not null) IL.Emit(OpCodes.Ldloc, receiverTemp);
        IL.Emit(OpCodes.Ldloc, templateTemp);

        IL.Emit(OpCodes.Ldc_I4, ttl.Expressions.Count);
        IL.Emit(OpCodes.Newarr, typeof(object));
        for (int i = 0; i < exprTemps.Count; i++)
        {
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Ldc_I4, i);
            IL.Emit(OpCodes.Ldloc, exprTemps[i]);
            IL.Emit(OpCodes.Stelem_Ref);
        }

        IL.Emit(OpCodes.Call, receiverTemp is null
            ? Ctx.Runtime!.Templates.Invoke : Ctx.Runtime!.Templates.InvokeWithThis);
        SetStackUnknown();
    }

    private void EmitTemplateObject(Expr.TaggedTemplateLiteral ttl)
    {
        var evalSite = Ctx.ClosureAnalyzer?.GetEvalTemplateSite(ttl.RawStrings);
        LocalBuilder? evalCache = null;
        FieldBuilder? field = null;
        if (evalSite is not null)
        {
            EmitVariable(new Expr.Variable(new Token(TokenType.IDENTIFIER, evalSite.Cache.Storage, null, 0)));
            EnsureBoxed();
            IL.Emit(OpCodes.Castclass, typeof(object[]));
            evalCache = IL.DeclareLocal(typeof(object[]));
            IL.Emit(OpCodes.Stloc, evalCache);
        }
        else if (!Ctx.TemplateObjectFields.TryGetValue(ttl.RawStrings, out field))
        {
            field = Ctx.ProgramType!.DefineField($"$templateSite{Ctx.TemplateObjectFields.Count}",
                Ctx.Runtime!.Templates.StringsListType, FieldAttributes.Public | FieldAttributes.Static);
            Ctx.TemplateObjectFields.Add(ttl.RawStrings, field);
        }
        var ready = IL.DefineLabel();
        if (evalCache is not null)
        {
            IL.Emit(OpCodes.Ldloc, evalCache);
            IL.Emit(OpCodes.Ldc_I4, evalSite!.Index);
            IL.Emit(OpCodes.Ldelem_Ref);
            IL.Emit(OpCodes.Castclass, Ctx.Runtime!.Templates.StringsListType);
        }
        else IL.Emit(OpCodes.Ldsfld, field!);
        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Brtrue, ready);
        IL.Emit(OpCodes.Pop);

        IL.Emit(OpCodes.Ldc_I4, ttl.CookedStrings.Count);
        IL.Emit(OpCodes.Newarr, typeof(object));
        for (int i = 0; i < ttl.CookedStrings.Count; i++)
        {
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Ldc_I4, i);
            if (ttl.CookedStrings[i] != null)
                IL.Emit(OpCodes.Ldstr, ttl.CookedStrings[i]!);
            else
                IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Sentinels.UndefinedInstance);
            IL.Emit(OpCodes.Stelem_Ref);
        }

        IL.Emit(OpCodes.Ldc_I4, ttl.RawStrings.Count);
        IL.Emit(OpCodes.Newarr, typeof(string));
        for (int i = 0; i < ttl.RawStrings.Count; i++)
        {
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Ldc_I4, i);
            IL.Emit(OpCodes.Ldstr, ttl.RawStrings[i]);
            IL.Emit(OpCodes.Stelem_Ref);
        }

        IL.Emit(OpCodes.Newobj, Ctx.Runtime!.Templates.StringsListCtor);
        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Call, Ctx.Runtime.ObjectState.Freeze);
        IL.Emit(OpCodes.Pop);
        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Callvirt, Ctx.Runtime.Templates.RawGetter);
        IL.Emit(OpCodes.Call, Ctx.Runtime.ObjectState.Freeze);
        IL.Emit(OpCodes.Pop);
        IL.Emit(OpCodes.Dup);
        if (evalCache is not null)
        {
            var value = IL.DeclareLocal(Ctx.Runtime!.Templates.StringsListType);
            IL.Emit(OpCodes.Stloc, value);
            IL.Emit(OpCodes.Ldloc, evalCache);
            IL.Emit(OpCodes.Ldc_I4, evalSite!.Index);
            IL.Emit(OpCodes.Ldloc, value);
            IL.Emit(OpCodes.Stelem_Ref);
        }
        else IL.Emit(OpCodes.Stsfld, field!);
        IL.MarkLabel(ready);
        SetStackUnknown();
    }

    private (LocalBuilder Tag, LocalBuilder? Receiver) SpillTaggedTemplateReference(Expr tag)
    {
        Expr reference = ExpressionUnwrapper.Unwrap(tag);
        if (!ReferenceHasOptionalLink(reference))
        {
            if (reference is Expr.Get get)
            {
                var receiver = SpillBoxed(get.Object);
                IL.Emit(OpCodes.Ldloc, receiver);
                if (!IsNullPlaceholderGlobal(get.Object))
                    EmitThrowIfUndefinedReceiverOnStack(get.Name.Lexeme);
                IL.Emit(OpCodes.Ldstr, get.Name.Lexeme);
                IL.Emit(OpCodes.Call, Ctx.Runtime!.ObjectRead.Property);
                SetStackUnknown();
                return (_helpers.SpillStoreObject(), receiver);
            }
            if (reference is Expr.GetIndex index)
            {
                // Both values must be registered before a key or interpolation
                // can suspend; no operand remains on the evaluation stack.
                var receiver = SpillBoxed(index.Object);
                var key = SpillBoxed(index.Index);
                if (!IsNullPlaceholderGlobal(index.Object))
                    EmitThrowIfUndefinedIndexReceiver(receiver, key);
                IL.Emit(OpCodes.Ldloc, receiver);
                IL.Emit(OpCodes.Ldloc, key);
                IL.Emit(OpCodes.Call, Ctx.Runtime!.ObjectRead.Index);
                SetStackUnknown();
                return (_helpers.SpillStoreObject(), receiver);
            }
        }
        // Optional chains and super keep their existing expression policy.
        // Comma/conditional values are detached, rather than References.
        return (SpillBoxed(tag), null);
    }

    private static bool ReferenceHasOptionalLink(Expr expression)
    {
        // The complete member expression was already unwrapped for classification.
        // A grouping within its receiver ends an optional chain, so do not peel
        // that boundary while following type-only wrappers on the chain itself.
        return expression switch
        {
            Expr.Instantiation instantiation => ReferenceHasOptionalLink(instantiation.Expression),
            Expr.TypeAssertion assertion => ReferenceHasOptionalLink(assertion.Expression),
            Expr.Satisfies satisfies => ReferenceHasOptionalLink(satisfies.Expression),
            Expr.NonNullAssertion assertion => ReferenceHasOptionalLink(assertion.Expression),
            Expr.Get get => get.Optional || ReferenceHasOptionalLink(get.Object),
            Expr.GetIndex index => index.Optional || ReferenceHasOptionalLink(index.Object),
            Expr.Call call => call.Optional || ReferenceHasOptionalLink(call.Callee),
            _ => false
        };
    }

    /// <summary>
    /// Emits an array literal with spread support. Default handles simple arrays and spread-concatenation.
    /// ILEmitter overrides with stack-type-tracked array/concat APIs.
    /// </summary>
    protected virtual void EmitArrayLiteral(Expr.ArrayLiteral a)
    {
        if (Ctx.TypeMap?.IsStablePrimitivePromiseAllInputInitializer(a) == true)
        {
            IL.Emit(OpCodes.Newobj, Types.GetDefaultConstructor(Types.ListOfDouble));
            SetStackUnknown();
            return;
        }

        bool hasSpreads = a.Elements.Any(e => e is Expr.Spread);

        // Evaluate all elements into locals first so an await inside any element
        // suspends with an empty stack (holes need no evaluation).
        var elementLocals = new LocalBuilder?[a.Elements.Count];
        for (int i = 0; i < a.Elements.Count; i++)
        {
            if (a.IsHole(i))
                continue;
            elementLocals[i] = SpillBoxed(a.Elements[i] is Expr.Spread spread ? spread.Expression : a.Elements[i]);
        }

        if (!hasSpreads)
        {
            IL.Emit(OpCodes.Ldc_I4, a.Elements.Count);
            IL.Emit(OpCodes.Newarr, typeof(object));

            for (int i = 0; i < a.Elements.Count; i++)
            {
                IL.Emit(OpCodes.Dup);
                IL.Emit(OpCodes.Ldc_I4, i);
                if (elementLocals[i] == null)
                {
                    // Elided position → true ECMA-262 hole, not an undefined element.
                    IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.ArrayStorage.HoleInstance);
                }
                else
                {
                    IL.Emit(OpCodes.Ldloc, elementLocals[i]!);
                }
                IL.Emit(OpCodes.Stelem_Ref);
            }

            IL.Emit(OpCodes.Call, Ctx.Runtime!.ArrayOperations.Create);
        }
        else
        {
            IL.Emit(OpCodes.Ldc_I4, a.Elements.Count);
            IL.Emit(OpCodes.Newarr, typeof(object));

            for (int i = 0; i < a.Elements.Count; i++)
            {
                IL.Emit(OpCodes.Dup);
                IL.Emit(OpCodes.Ldc_I4, i);

                if (a.Elements[i] is Expr.Spread)
                {
                    IL.Emit(OpCodes.Ldloc, elementLocals[i]!);
                }
                else
                {
                    IL.Emit(OpCodes.Ldc_I4, 1);
                    IL.Emit(OpCodes.Newarr, typeof(object));
                    IL.Emit(OpCodes.Dup);
                    IL.Emit(OpCodes.Ldc_I4_0);
                    if (elementLocals[i] == null)
                    {
                        IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.ArrayStorage.HoleInstance);
                    }
                    else
                    {
                        IL.Emit(OpCodes.Ldloc, elementLocals[i]!);
                    }
                    IL.Emit(OpCodes.Stelem_Ref);
                    IL.Emit(OpCodes.Call, Ctx.Runtime!.ArrayOperations.Create);
                }

                IL.Emit(OpCodes.Stelem_Ref);
            }

            IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Symbols.Iterator);
            IL.Emit(OpCodes.Ldtoken, Ctx.Runtime!.RuntimeClass.Type);
            IL.Emit(OpCodes.Call, Types.TypeGetTypeFromHandle);
            IL.Emit(OpCodes.Call, Ctx.Runtime!.ArrayOperations.ConcatSources);
        }
        SetStackUnknown();
    }

    // This call follows an actual fresh source literal allocation, never a
    // declaration, input conversion, or arbitrary CLR object observation.
    protected void RecordVmSourceObjectLiteral()
    {
        if (Ctx.Runtime?.Vm is { } vm)
        {
            // Preserve the constructor result's exact verifier type beneath
            // the receipt operation's object ABI.
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Call, vm.RecordSourceObject);
            IL.Emit(OpCodes.Pop);
        }
    }

    /// <summary>
    /// Emits an object literal with support for spreads, computed keys, and accessors.
    /// ILEmitter overrides with stack-type-tracked implementation.
    /// </summary>
    protected virtual void EmitObjectLiteral(Expr.ObjectLiteral o)
    {
        if (o.Properties.Any(p => p.Kind is Expr.ObjectPropertyKind.Getter or Expr.ObjectPropertyKind.Setter))
            EmitObjectLiteralWithAccessors(o);
        else
            EmitDictionaryObjectLiteral(o);
        RecordVmSourceObjectLiteral();
        SetStackUnknown();
    }

    // Keep the actual fresh target in the existing persistent-spill transport.
    // Each property is completed before evaluating the next property, including
    // spread getters and computed-key conversion across await/yield.
    protected void EmitDictionaryObjectLiteral(Expr.ObjectLiteral literal)
    {
        IL.Emit(OpCodes.Newobj, Types.DictionaryStringObjectCtor);
        var target = _helpers.SpillStoreObject();
        bool ordinaryData = literal.Properties.All(p => !p.IsSpread && !p.IsPrototypeSetter &&
            p.Kind is Expr.ObjectPropertyKind.Value or Expr.ObjectPropertyKind.Method);
        foreach (var property in literal.Properties)
        {
            if (property.IsSpread)
            {
                var source = SpillBoxed(property.Value);
                EmitPropertyWriteOperation(() =>
                {
                    IL.Emit(OpCodes.Ldloc, target);
                    IL.Emit(OpCodes.Castclass, Types.DictionaryStringObject);
                    IL.Emit(OpCodes.Ldloc, source);
                    IL.Emit(OpCodes.Call, Ctx.Runtime!.ObjectConstruction.MergeIntoDictionary);
                });
            }
            else if (property.IsPrototypeSetter)
            {
                var prototype = SpillBoxed(property.Value);
                EmitLiteralPrototypeSet(target, prototype);
            }
            else
            {
                var key = SpillObjectLiteralKey(property.Key!);
                var value = SpillBoxed(property.Value);
                if (ordinaryData || Ctx.RuntimeFeatures?.UsesObjectDefinitionRuntime == false)
                {
                    EmitPropertyWriteOperation(() => EmitFreshDictionaryData(
                        target, key, value, property.Key is Expr.ComputedKey));
                }
                else
                    EmitLiteralDataDefinition(target, key, value);
            }
        }
        IL.Emit(OpCodes.Ldloc, target);
        SetStackUnknown();
    }

    // The target is still private. Repeated keys replace only ordinary data
    // properties and must never invoke inherited setters. ToPropertyKey has
    // already run, so only computed keys can require separate symbol storage.
    private void EmitFreshDictionaryData(LocalBuilder target, LocalBuilder key, LocalBuilder value, bool computed)
    {
        var done = IL.DefineLabel();
        if (computed)
        {
            var stringKey = IL.DefineLabel();
            var runtime = Ctx.Runtime!;
            IL.Emit(OpCodes.Ldloc, key);
            IL.Emit(OpCodes.Isinst, Types.String);
            IL.Emit(OpCodes.Brtrue, stringKey);
            IL.Emit(OpCodes.Ldloc, target);
            IL.Emit(OpCodes.Call, runtime.Symbols.GetStorage);
            IL.Emit(OpCodes.Ldloc, key);
            // A fresh descriptor defaults to writable, enumerable and configurable.
            IL.Emit(OpCodes.Newobj, runtime.DescriptorStorage.DescriptorConstructor);
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Ldloc, value);
            IL.Emit(OpCodes.Callvirt, runtime.DescriptorStorage.DescriptorValue.GetSetMethod()!);
            IL.Emit(OpCodes.Callvirt, Types.DictionaryObjectObjectSetItem);
            IL.Emit(OpCodes.Br, done);
            IL.MarkLabel(stringKey);
        }
        IL.Emit(OpCodes.Ldloc, target);
        IL.Emit(OpCodes.Castclass, Types.DictionaryStringObject);
        IL.Emit(OpCodes.Ldloc, key);
        IL.Emit(OpCodes.Castclass, Types.String);
        IL.Emit(OpCodes.Ldloc, value);
        IL.Emit(OpCodes.Callvirt, Types.DictionaryStringObjectSetItem);
        IL.MarkLabel(done);
    }

    protected LocalBuilder SpillObjectLiteralKey(Expr.PropertyKey key)
    {
        if (key is Expr.ComputedKey computed)
        {
            var result = SpillBoxed(computed.Expression);
            EmitPropertyWriteOperation(() =>
            {
                IL.Emit(OpCodes.Ldloc, result);
                IL.Emit(OpCodes.Call, Ctx.Runtime!.Reflect.ToPropertyKey);
                IL.Emit(OpCodes.Stloc, result);
            });
            return result;
        }
        EmitStaticPropertyKey(key);
        return _helpers.SpillStoreObject();
    }

    protected void EmitLiteralPrototypeSet(LocalBuilder target, LocalBuilder prototype)
    {
        EmitPropertyWriteOperation(() =>
        {
            var kind = IL.DeclareLocal(Types.String);
            var set = IL.DefineLabel();
            var done = IL.DefineLabel();
            IL.Emit(OpCodes.Ldloc, prototype);
            IL.Emit(OpCodes.Call, Ctx.Runtime!.Operators.TypeOf);
            IL.Emit(OpCodes.Stloc, kind);
            foreach (var objectKind in new[] { "object", "function" })
            {
                IL.Emit(OpCodes.Ldloc, kind);
                IL.Emit(OpCodes.Ldstr, objectKind);
                IL.Emit(OpCodes.Call, Types.StringOpEquality);
                IL.Emit(OpCodes.Brtrue, set);
            }
            IL.Emit(OpCodes.Br, done);
            IL.MarkLabel(set);
            IL.Emit(OpCodes.Ldloc, target);
            IL.Emit(OpCodes.Ldloc, prototype);
            IL.Emit(OpCodes.Call, Ctx.Runtime.DescriptorStorage.SetPrototype);
            IL.MarkLabel(done);
        });
    }

    protected void EmitLiteralDataDefinition(LocalBuilder target, LocalBuilder key, LocalBuilder value)
    {
        EmitPropertyWriteOperation(() => LiteralPropertyEmitter.Emit(
            Types, IL, Ctx.Runtime!.DescriptorStorage, Ctx.Runtime.ObjectDescriptors.DefineProperty,
            () => IL.Emit(OpCodes.Ldloc, target),
            () => IL.Emit(OpCodes.Ldloc, key),
            () => IL.Emit(OpCodes.Ldloc, value)));
    }

    protected virtual void EmitObjectLiteralWithAccessors(Expr.ObjectLiteral literal)
    {
        IL.Emit(OpCodes.Newobj, Types.DictionaryStringObjectNullableCtor);
        NativePrototypeFieldsLookup.EmitCarrierCreate(Ctx.Runtime!.NativePrototypeFields, IL, Ctx.Runtime.ObjectStorage.Constructor);
        var target = _helpers.SpillStoreObject();
        foreach (var property in literal.Properties)
        {
            if (property.IsSpread)
            {
                var source = SpillBoxed(property.Value);
                EmitPropertyWriteOperation(() =>
                {
                    IL.Emit(OpCodes.Ldloc, target);
                    IL.Emit(OpCodes.Castclass, Ctx.Runtime.ObjectStorage.Type);
                    IL.Emit(OpCodes.Ldloc, source);
                    IL.Emit(OpCodes.Call, Ctx.Runtime.ObjectConstruction.MergeIntoObject);
                });
            }
            else if (property.IsPrototypeSetter)
            {
                var prototype = SpillBoxed(property.Value);
                EmitLiteralPrototypeSet(target, prototype);
            }
            else
            {
                var key = SpillObjectLiteralKey(property.Key!);
                var value = SpillBoxed(property.Value);
                if (property.Kind is Expr.ObjectPropertyKind.Getter or Expr.ObjectPropertyKind.Setter)
                {
                    EmitPropertyWriteOperation(() => LiteralPropertyEmitter.EmitAccessor(
                        Types, IL, Ctx.Runtime!.DescriptorStorage, Ctx.Runtime.ObjectDescriptors.DefineProperty,
                        () => IL.Emit(OpCodes.Ldloc, target),
                        () => IL.Emit(OpCodes.Ldloc, key),
                        () => IL.Emit(OpCodes.Ldloc, value),
                        property.Kind == Expr.ObjectPropertyKind.Getter));
                }
                else
                    EmitLiteralDataDefinition(target, key, value);
            }
        }
        IL.Emit(OpCodes.Ldloc, target);
        SetStackUnknown();
    }

    /// <summary>
    /// Extracts the string key from a property key expression.
    /// </summary>
    protected static string GetPropertyKeyString(Expr.PropertyKey key)
    {
        return key switch
        {
            Expr.IdentifierKey ik => ik.Name.Lexeme,
            Expr.LiteralKey lk when lk.Literal.Type == TokenType.STRING => (string)lk.Literal.Literal!,
            Expr.LiteralKey lk when lk.Literal.Type == TokenType.NUMBER => lk.Literal.Literal!.ToString()!,
            Expr.ComputedKey => throw new Diagnostics.Exceptions.CompileException("Computed keys not supported in accessor context"),
            _ => throw new Diagnostics.Exceptions.CompileException($"Unexpected property key type: {key.GetType().Name}")
        };
    }

    /// <summary>
    /// Emits a static property key (identifier, string literal, or number literal) as a string.
    /// </summary>
    protected virtual void EmitStaticPropertyKey(Expr.PropertyKey key)
    {
        switch (key)
        {
            case Expr.IdentifierKey ik:
                IL.Emit(OpCodes.Ldstr, ik.Name.Lexeme);
                break;
            case Expr.LiteralKey lk when lk.Literal.Type == TokenType.STRING:
                IL.Emit(OpCodes.Ldstr, (string)lk.Literal.Literal!);
                break;
            case Expr.LiteralKey lk when lk.Literal.Type == TokenType.NUMBER:
                IL.Emit(OpCodes.Ldstr, lk.Literal.Literal!.ToString()!);
                break;
            default:
                throw new Diagnostics.Exceptions.CompileException($"Unexpected static property key type: {key.GetType().Name}");
        }
    }

    /// <summary>
    /// Emits a new expression (constructor call). Default handles built-in, Intl, module-qualified,
    /// and user-class constructors with generic type support and Activator.CreateInstance fallback.
    /// ILEmitter overrides (60+ additional built-in cases, inner class constructors, enum constructors).
    /// </summary>
    protected virtual void EmitNew(Expr.New n)
    {
        if (TryEmitLiveArrayConstruction(n)) return;
        if (TryEmitNativeModuleConstructor(n)) return;
        if (Ctx.RuntimeFeatures?.UsesClassPrototypeMutation == true
            && Ctx.TypeMapper.IsDynamicClassInstance(Ctx.TypeMap?.Get(n)))
        {
            EmitDynamicConstruction(n);
            return;
        }
        if (Ctx.TypeMapper.HeldClassConstructions?.RequiresValueConstruction(n) == true)
        {
            EmitDynamicConstruction(n);
            return;
        }
        if (IsRuntimeClassDeclarationReference(n.Callee))
        {
            EmitDynamicConstruction(n);
            return;
        }
        var (namespaceParts, className) = ExtractQualifiedNameFromCallee(n.Callee);

        if (namespaceParts.Count == 0 && n.Callee is Expr.Variable
            && !Resolver.HasVariable(className) && !Ctx.HasVisibleValueBinding(className)
            && TryEmitBuiltInConstructor(className, n.Arguments))
            return;

        if (TryEmitIntlConstructor(namespaceParts, className, n))
            return;

        if (TryEmitModuleQualifiedConstructor(namespaceParts, className, n.Arguments))
            return;

        EmitUserClassNew(namespaceParts, className, n);
    }

    /// <summary>
    /// Emits a user-class constructor call with generic type support and a
    /// suspension-safe dynamic construction fallback.
    /// </summary>
    protected virtual void EmitUserClassNew(List<string> namespaceParts, string className, Expr.New n)
    {
        if (n.Callee is Expr.Variable variable && Ctx.VarToClassExpr?.ContainsKey(variable.Name.Lexeme) == true)
        {
            EmitDynamicConstruction(n);
            return;
        }
        string resolvedClassName = ResolveClassNameForNew(namespaceParts, className);

        // Check class expression constructors (e.g., const C = class { }; new C())
        if (Ctx.VarToClassExpr != null &&
            Ctx.VarToClassExpr.TryGetValue(className, out var classExpr) &&
            Ctx.ClassExprConstructors != null &&
            Ctx.ClassExprConstructors.TryGetValue(classExpr, out var classExprCtor))
        {
            EmitClassExprConstruction(classExprCtor, n);
            return;
        }

        var ctorBuilder = Ctx.ClassRegistry?.GetConstructorByQualifiedName(resolvedClassName);
        if (Ctx.Classes.TryGetValue(resolvedClassName, out var typeBuilder) && ctorBuilder != null)
        {
            if (Ctx.TypeMapper.HeldClassConstructions is { } bindings && !bindings.HasCanonicalReference(n.Callee))
            {
                EmitDynamicConstruction(n);
                return;
            }
            Type targetType = typeBuilder;
            ConstructorInfo targetCtor = ctorBuilder;

            // Handle generic class instantiation
            if (n.TypeArgs != null && n.TypeArgs.Count > 0 &&
                Ctx.ClassRegistry!.GetGenericParams(resolvedClassName) != null)
            {
                Type[] typeArgs = n.TypeArgs.Select(ResolveTypeArg).ToArray();
                targetType = EmitGenerics.MakeGenericType(typeBuilder, typeArgs);
                targetCtor = EmitterTypeHelpers.ResolveConstructor(targetType, ctorBuilder);
            }

            var ctorParams = ctorBuilder.GetParameters();
            int expectedParamCount = ctorParams.Length;

            // Pre-evaluate arguments to temps (safe across await/yield boundaries)
            List<LocalBuilder> argTemps = [];
            foreach (var arg in n.Arguments)
            {
                EmitExpression(arg);
                EnsureBoxed();
                var temp = IL.DeclareLocal(typeof(object));
                IL.Emit(OpCodes.Stloc, temp);
                argTemps.Add(temp);
            }

            PublishConstructorArgumentsIfNeeded(targetCtor, argTemps);

            // Load only arguments represented by the fixed CLR signature.
            // JavaScript surplus arguments were evaluated above and, when the
            // constructor observes `arguments`, published as the exact caller list.
            for (int i = 0; i < Math.Min(argTemps.Count, ctorParams.Length); i++)
            {
                IL.Emit(OpCodes.Ldloc, argTemps[i]);
                if (i < ctorParams.Length)
                {
                    var targetParamType = ctorParams[i].ParameterType;
                    if (targetParamType.IsValueType && targetParamType != typeof(object))
                    {
                        IL.Emit(OpCodes.Unbox_Any, targetParamType);
                    }
                    else if (Types.IsString(targetParamType)
                        || Ctx.TypeMapper.IsUserClassReferenceType(targetParamType))
                    {
                        IL.Emit(OpCodes.Castclass, targetParamType);
                    }
                }
            }

            // Pad omitted trailing arguments (object slot → `undefined` sentinel). (#739/#705)
            for (int i = n.Arguments.Count; i < expectedParamCount; i++)
            {
                EmitOmittedArgument(ctorParams[i].ParameterType);
            }

            NativeClosedSourceFamilies.EmitAllocation(Ctx.NativeClosedFamilies, IL, targetCtor, Ctx.CurrentMethod);
            IL.Emit(OpCodes.Call, Ctx.Runtime!.DynamicConstruction.ResolveClassReturn);
            SetStackUnknown();
        }
        else
        {
            // Dynamic-callee fallback (#224): the callee is not a known class
            // name, so evaluate it as a VALUE (aliased built-in constructor,
            // namespace-singleton member like `I.NumberFormat`, arbitrary
            // expression) and construct through ConstructDynamicValue, which
            // dispatches Type → Activator, callable → InvokeValue, and throws
            // TypeError for non-constructables. Replaces the old behavior of
            // silently yielding null when the name didn't resolve.
            EmitDynamicConstruction(n);
        }
    }

    /// <summary>
    /// Resolves a type argument consistently in ordinary and suspended expression emitters.
    /// </summary>
    protected virtual Type ResolveTypeArg(string typeArg)
    {
        if (typeArg == "number") return Types.Double;
        if (typeArg == "string") return Types.String;
        if (typeArg == "boolean") return Types.Boolean;
        string qualified = Ctx.ResolveClassName(typeArg);
        if (Ctx.GenericTypeParameters.TryGetValue(typeArg, out var owned)) return owned;
        if (Ctx.TypeMapper.ExternalTypes.TryGetValue(typeArg, out var external)
            || Ctx.TypeMapper.ExternalTypes.TryGetValue(qualified, out external)) return external;
        if (Ctx.Classes.TryGetValue(qualified, out var builder))
            return Ctx.TypeMapper.IsDynamicClassInstance(Ctx.TypeMap?.GetClassType(qualified)) ? Types.Object : builder;
        // Friendly CLR spellings may use this compilation's references and framework
        // metadata, but never the interpreter's ambient loaded-assembly/name cache.
        // In particular, an unsupported source spelling such as T[] must not bind
        // to a class named T left behind by a different guest compilation.
        return SharpTS.Runtime.DotNet.DotNetTypeRegistry.ResolveFriendly(typeArg, ResolveExternalTypeArgument) ?? Types.Object;
    }

    private Type? ResolveExternalTypeArgument(string name)
    {
        // Composite source arguments keep their existing erasure; an outer CLR
        // alias cannot replace a parameter owned by the current generic context.
        if (Ctx.GenericTypeParameters.ContainsKey(name)) return null;
        if (Ctx.TypeMapper.ExternalTypes.TryGetValue(name, out var declared)) return declared;
        if (Ctx.TypeMapper.ExternalMetadata?.TryResolve(name) is { } referenced)
            return Ctx.TypeMapper.ForEmission(referenced);
        try { return Types.Resolve(name); }
        catch (CompileException) { return null; }
    }

    /// <summary>
    /// Resolves class name considering namespace imports and imported class aliases.
    /// Overridden by ILEmitter for additional resolution paths (external types, etc.).
    /// </summary>
    protected virtual string ResolveClassNameForNew(List<string> namespaceParts, string className)
    {
        if (namespaceParts.Count > 0)
        {
            string nsAlias = namespaceParts[0];
            if (Ctx.NamespaceImports?.TryGetValue(nsAlias, out var modulePath) == true)
            {
                if (Ctx.ExportedClasses?.TryGetValue(modulePath, out var exportedClasses) == true &&
                    exportedClasses.TryGetValue(className, out var qualifiedName))
                    return qualifiedName;
            }

            string nsPath = string.Join("_", namespaceParts);
            return $"{nsPath}_{className}";
        }

        if (Ctx.ImportedClassAliases?.TryGetValue(className, out var importedClassName) == true)
            return importedClassName;

        return Ctx.ResolveClassName(className);
    }

    /// <summary>
    /// Emits class expression construction with argument temps (safe across await/yield).
    /// </summary>
    private void EmitClassExprConstruction(ConstructorBuilder classExprCtor, Expr.New n)
    {
        var ctorParams = classExprCtor.GetParameters();
        int expectedParamCount = ctorParams.Length;

        // Pre-evaluate arguments to temps (safe across await/yield boundaries)
        List<LocalBuilder> argTemps = [];
        foreach (var arg in n.Arguments)
        {
            EmitExpression(arg);
            EnsureBoxed();
            var temp = IL.DeclareLocal(typeof(object));
            IL.Emit(OpCodes.Stloc, temp);
            argTemps.Add(temp);
        }

        PublishConstructorArgumentsIfNeeded(classExprCtor, argTemps);

        for (int i = 0; i < Math.Min(argTemps.Count, ctorParams.Length); i++)
        {
            IL.Emit(OpCodes.Ldloc, argTemps[i]);
            if (i < ctorParams.Length)
            {
                var targetParamType = ctorParams[i].ParameterType;
                if (targetParamType.IsValueType && targetParamType != typeof(object))
                {
                    IL.Emit(OpCodes.Unbox_Any, targetParamType);
                }
                else if (Types.IsString(targetParamType)
                    || Ctx.TypeMapper.IsUserClassReferenceType(targetParamType))
                {
                    IL.Emit(OpCodes.Castclass, targetParamType);
                }
            }
        }

        for (int i = n.Arguments.Count; i < expectedParamCount; i++)
            EmitOmittedArgument(ctorParams[i].ParameterType);

        NativeClosedSourceFamilies.EmitAllocation(Ctx.NativeClosedFamilies, IL, classExprCtor, Ctx.CurrentMethod);
        IL.Emit(OpCodes.Call, Ctx.Runtime!.DynamicConstruction.ResolveClassReturn);
        SetStackUnknown();
    }

    private void PublishConstructorArgumentsIfNeeded(
        MethodBase constructor,
        IReadOnlyList<LocalBuilder> argumentTemps)
    {
        if (Ctx.MethodsCapturingArguments?.Contains(constructor) != true
            || Ctx.Runtime?.Arguments.CurrentField == null)
        {
            return;
        }

        IL.Emit(OpCodes.Ldc_I4, argumentTemps.Count);
        IL.Emit(OpCodes.Newarr, Types.Object);
        for (int i = 0; i < argumentTemps.Count; i++)
        {
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Ldc_I4, i);
            IL.Emit(OpCodes.Ldloc, argumentTemps[i]);
            IL.Emit(OpCodes.Stelem_Ref);
        }
        IL.Emit(OpCodes.Stsfld, Ctx.Runtime.Arguments.CurrentField);
    }

    /// <summary>
    /// Emits an arrow function. Default looks up in ArrowMethods and creates TSFunction.
    /// ILEmitter overrides (display class, non-capturing optimization).
    /// AsyncMoveNextEmitter overrides (async arrow dispatch, display class capture).
    /// AsyncArrowMoveNextEmitter overrides (nested async arrows).
    /// </summary>
    protected virtual void EmitArrowFunction(Expr.ArrowFunction af)
    {
        if (Ctx.ArrowMethods == null || !Ctx.ArrowMethods.TryGetValue(af, out var method))
        {
            IL.Emit(OpCodes.Ldnull);
            SetStackUnknown();
            return;
        }

        // Capturing arrow: its body is emitted as an instance method on a display class, so the
        // $TSFunction must be bound to a freshly-constructed display-class instance whose fields
        // hold the captured values. Emitting a null target here (the old behaviour) produced
        // "Non-static method requires a target" when the arrow was later invoked (#435/#669,
        // sync generator bodies). Captured values are read through the GetHoistedVariableField /
        // GetThisField hooks plus Ctx.Locals, which every emitter that reaches this base default
        // already implements. GeneratorMoveNextEmitter is currently the only such emitter — all
        // others (ILEmitter, Async/AsyncArrow/AsyncGenerator MoveNext) override EmitArrowFunction.
        if (Ctx.DisplayClasses?.ContainsKey(af) == true &&
            Ctx.DisplayClassConstructors?.TryGetValue(af, out var displayCtor) == true)
        {
            EmitCapturingArrowViaHooks(af, method, displayCtor);
            return;
        }

        // Non-capturing arrow: static method, null target.
        // The helper's trailing Castclass is load-bearing here: GetMethodFromHandle
        // returns MethodBase while $TSFunctionCtor expects MethodInfo, and without
        // it a path leading here from a state-machine label with a different stack
        // state trips ILVerify PathStackDepth into an InvalidProgramException.
        IL.Emit(OpCodes.Ldnull);
        Types.EmitLoadMethodInfoViaHandle(IL, method);
        NativeSourceFunctionEmission.EmitConstructor(IL, Types, Ctx.Runtime!, method,
            generics: Ctx.FunctionGenericParameters);
        SetStackUnknown();
    }

    /// <summary>
    /// Emits a capturing arrow as a $TSFunction bound to a new display-class instance, populating
    /// the display class's captured fields from the emitter's storage (hoisted state-machine
    /// fields, <c>this</c>, or IL locals). Mirrors the per-emitter overrides in
    /// AsyncMoveNextEmitter / AsyncGeneratorMoveNextEmitter, but resolves storage through the
    /// shared GetHoistedVariableField / GetThisField hooks so a single implementation serves any
    /// emitter that uses the base <see cref="EmitArrowFunction"/>.
    /// </summary>
    /// <summary>
    /// Pivots the SOURCE name a capturing arrow reads its display-class field from (#767). When a
    /// nested-block <c>let</c>/<c>const</c> that shadows an enclosing binding is renamed to its own
    /// storage and an inner arrow captures it, the arrow's field must be populated from that storage,
    /// not the outer same-named binding. The default is identity (no shadow); GeneratorMoveNextEmitter
    /// overrides it. The async / async-generator / async-arrow emitters apply the same pivot inline via
    /// <see cref="PivotCaptureSource"/> in their own capture-population loops.
    /// </summary>
    protected virtual string ResolveCaptureSourceName(Expr.ArrowFunction af, string capturedVar) => capturedVar;

    /// <summary>
    /// Looks up the renamed generator storage for <paramref name="capturedVar"/> as captured by
    /// <paramref name="af"/> in <paramref name="captureRenames"/> (#767), or returns the name unchanged.
    /// Shared by every state-machine capture-population path.
    /// </summary>
    protected static string PivotCaptureSource(
        IReadOnlyDictionary<object, IReadOnlyDictionary<string, string>>? captureRenames,
        Expr.ArrowFunction af, string capturedVar) =>
        captureRenames != null
        && captureRenames.TryGetValue(af, out var names)
        && names.TryGetValue(capturedVar, out var storage)
            ? storage : capturedVar;

    protected void EmitCapturingArrowViaHooks(Expr.ArrowFunction af, MethodBuilder method, ConstructorBuilder displayCtor)
    {
        EmitCapturingArrowDisplayViaHooks(af, displayCtor);
        Types.EmitLoadMethodInfoViaHandle(IL, method);
        NativeSourceFunctionEmission.EmitConstructor(IL, Types, Ctx.Runtime!, method,
            generics: Ctx.FunctionGenericParameters);
        SetStackUnknown();
    }

    private void EmitCapturingArrowDisplayViaHooks(
        Expr.ArrowFunction af,
        ConstructorBuilder displayCtor,
        bool generatorExpression = false)
    {
        IL.Emit(OpCodes.Newobj, displayCtor);

        // Thread the entry-point display class into the arrow's $entryPointDC field so the arrow
        // reads captured TOP-LEVEL (module-level) variables through shared storage. The generator
        // body itself reads top-level vars live via the static entry-point DC field; an arrow
        // nested in that body needs the same reference, or dereferencing the (null) $entryPointDC
        // field throws a NullReferenceException when the arrow runs (#732). Mirrors the per-emitter
        // override in AsyncMoveNextEmitter; the static field is the only entry-point DC source
        // reachable from a generator MoveNext (no local, no parent-arrow DC field).
        if (Ctx.ArrowEntryPointDCFields?.TryGetValue(af, out var entryPointDCField) == true &&
            Ctx.EntryPointDisplayClassStaticField != null)
        {
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Ldsfld, Ctx.EntryPointDisplayClassStaticField);
            IL.Emit(OpCodes.Stfld, entryPointDCField);
        }

        // Thread the enclosing state machine's function display class into the arrow's $functionDC
        // field so the arrow reads/writes captured-and-mutated locals through shared storage rather
        // than a by-value snapshot — the write case that was previously rejected (#674). The arrow's
        // own snapshot fields (populated below) deliberately omit these vars (see the function-DC
        // skip in CollectAndDefineArrowFunctions), so the two paths don't both materialize them.
        if (Ctx.ArrowFunctionDCFields?.TryGetValue(af, out var arrowFunctionDCField) == true)
        {
            IL.Emit(OpCodes.Dup);
            if (GetFunctionDCField() is FieldBuilder stateMachineFunctionDC &&
                stateMachineFunctionDC.FieldType == arrowFunctionDCField.FieldType)
            {
                IL.Emit(OpCodes.Ldarg_0);
                IL.Emit(OpCodes.Ldfld, stateMachineFunctionDC);
                IL.Emit(OpCodes.Stfld, arrowFunctionDCField);
            }
            // A generator expression can relay an ancestor's environment even
            // when that environment is distinct from its own invocation scope.
            else if (TryEmitRetainedGeneratorCaptureOwner(arrowFunctionDCField.FieldType)
                || TryEmitClassDefinitionEnvironment(arrowFunctionDCField.FieldType))
                IL.Emit(OpCodes.Stfld, arrowFunctionDCField);
            else IL.Emit(OpCodes.Pop);
        }

        // Iterator expressions keep their per-invocation arrow scope in the state machine's
        // function-DC slot. A body closure must retain that same scope, not snapshot its values.
        if (Ctx.ArrowScopeDCFields?.TryGetValue(af, out var arrowScopeDCField) == true)
        {
            IL.Emit(OpCodes.Dup);
            if (GetFunctionDCField() is FieldBuilder stateMachineArrowScope &&
                stateMachineArrowScope.FieldType == arrowScopeDCField.FieldType)
            {
                IL.Emit(OpCodes.Ldarg_0);
                IL.Emit(OpCodes.Ldfld, stateMachineArrowScope);
                IL.Emit(OpCodes.Stfld, arrowScopeDCField);
            }
            else if (TryEmitRetainedGeneratorCaptureOwner(arrowScopeDCField.FieldType))
                IL.Emit(OpCodes.Stfld, arrowScopeDCField);
            else IL.Emit(OpCodes.Pop);
        }

        if (Ctx.CurrentGeneratorExpression is not null &&
            Ctx.ArrowScopeDCExtraFieldsByArrow?.TryGetValue(af, out var extraOwners) == true)
        {
            foreach (var field in extraOwners.Values)
            {
                IL.Emit(OpCodes.Dup);
                if (TryEmitRetainedGeneratorCaptureOwner(field.FieldType)) IL.Emit(OpCodes.Stfld, field);
                else IL.Emit(OpCodes.Pop);
            }
        }

        if (Ctx.DisplayClassFields?.TryGetValue(af, out var fieldMap) == true)
        {
            foreach (var (capturedVar, field) in fieldMap)
            {
                if (generatorExpression && af.Name?.Lexeme == capturedVar) continue;
                IL.Emit(OpCodes.Dup);

                // #767: a captured nested-block shadow was renamed to its own generator storage; source
                // the field from that storage rather than the outer same-named binding. The arrow's own
                // DC field (`field`) keeps the original name. Identity for non-shadow captures.
                var sourceVar = ResolveCaptureSourceName(af, capturedVar);

                // Per-iteration cell capture (#650): snapshot the StrongBox REFERENCE so the
                // closure shares this iteration's cell (the cell local is repointed to a fresh
                // box each iteration). Checked first; cell bindings are never hoisted fields.
                if (capturedVar == "this" && Resolver.TryLoadThisBindingCell()) { }
                else if (capturedVar == CompilationContext.NewTargetCaptureName) EmitNewTargetValue();
                else if (capturedVar == CompilationContext.SuperOwnerCaptureName && TryEmitOwnedClassDefinition()) { }
                else if (LexicalEnvironmentCellAccess.TryEmitCaptureReference(IL, Ctx, af, capturedVar)) { }
                else if (Ctx.CellBindingLocals.TryGetValue(capturedVar, out var cellLocal))
                {
                    IL.Emit(OpCodes.Ldloc, cellLocal);
                }
                // `this` is checked before the hoisted-variable map: the generator's
                // hoisting analyzer can mint a state-machine field keyed "this" that the
                // stub never populates, so resolving it via the map would snapshot null
                // (NRE when the arrow dereferences `this`). The real receiver lives in the
                // builder's dedicated ThisField (set by the instance-method stub).
                else if (capturedVar == "this" && TryEmitGuestThis()) { }
                else if (capturedVar == "this" && GetThisField() is FieldBuilder thisField)
                {
                    IL.Emit(OpCodes.Ldarg_0);
                    IL.Emit(OpCodes.Ldfld, thisField);
                }
                else if (GetHoistedVariableField(sourceVar) is FieldBuilder hoistedField)
                {
                    IL.Emit(OpCodes.Ldarg_0);
                    IL.Emit(OpCodes.Ldfld, hoistedField);
                    EmitCaptureFieldConversion(hoistedField.FieldType, field.FieldType);
                }
                else if (Ctx.Locals.TryGetLocal(sourceVar, out var local))
                {
                    IL.Emit(OpCodes.Ldloc, local);
                    EmitCaptureFieldConversion(local.LocalType, field.FieldType);
                }
                else if (!TryEmitClassDefinitionCapture(sourceVar) && !TryEmitGlobalVariable(sourceVar))
                {
                    IL.Emit(OpCodes.Ldnull);
                }

                IL.Emit(OpCodes.Stfld, field);
                SetStackUnknown();
            }
        }

    }

    /// <summary>
    /// Converts a loaded capture from its CLR storage type to the closure field's representation.
    /// </summary>
    /// <param name="sourceType">The CLR type of the value already on the IL stack.</param>
    /// <param name="targetType">The CLR type of the capture field that will receive the value.</param>
    /// <remarks>
    /// Stable numeric captures use double fields even when suspension hoists their source as object.
    /// Other value-type captures must be boxed for object fields; reference captures, including
    /// per-iteration cells, retain their identity.
    /// </remarks>
    protected void EmitCaptureFieldConversion(Type sourceType, Type targetType)
    {
        if (targetType == Types.Double)
        {
            if (sourceType == Types.Double) return;
            if (sourceType.IsValueType) IL.Emit(OpCodes.Box, sourceType);
            EmitConvertToDouble();
        }
        else if (targetType == Types.Object && sourceType.IsValueType)
        {
            IL.Emit(OpCodes.Box, sourceType);
        }
    }

    // EmitCall is virtual with a default implementation in ExpressionEmitterBase.CallHelpers.cs
    // EmitCompoundAssign, EmitLogicalAssign, EmitPrefixIncrement, EmitPostfixIncrement
    // are implemented in ExpressionEmitterBase.Operators.cs as virtual methods.
    // ILEmitter and AsyncArrowMoveNextEmitter override with their own implementations.
    protected abstract void EmitClassExpression(Expr.ClassExpr ce);
    protected abstract void EmitDelete(Expr.Delete del);
    #endregion

    #region Global Variable Resolution Helpers

    /// <summary>
    /// Emits the JavaScript global constants that are not real bindings: <c>NaN</c>,
    /// <c>Infinity</c>, and <c>undefined</c>. Every variable-emission path must consult this
    /// before falling back to a null load — otherwise a bare <c>NaN</c>/<c>Infinity</c>
    /// reference compiles to a null load, so e.g. <c>NaN === NaN</c> silently degrades to
    /// <c>null === null</c> → <c>true</c> (that was the #648 async-arrow gap). Callers must run
    /// their local/parameter/capture resolver first so a same-named user binding still shadows
    /// the global, matching ECMA-262 lexical lookup.
    /// </summary>
    /// <returns><c>true</c> if <paramref name="name"/> is a global constant and was emitted.</returns>
    protected bool TryEmitJsGlobalConstant(string name)
    {
        switch (name)
        {
            case "NaN": EmitDoubleConstant(double.NaN); return true;
            case "Infinity": EmitDoubleConstant(double.PositiveInfinity); return true;
            case "undefined": EmitUndefinedConstant(); return true;
            default: return false;
        }
    }

    /// <summary>
    /// Tries to emit a global variable load (after resolver fails).
    /// Real module storage precedes checked external class values and name-based fallbacks.
    /// </summary>
    protected virtual bool TryEmitGlobalVariable(string name, Expr.Variable? reference = null)
    {
        // JavaScript global constants — must be checked before user-defined variables. State
        // machine emitters (Async/Generator/AsyncGenerator MoveNextEmitter) reach this via the
        // base EmitVariable; ILEmitter and AsyncArrowMoveNextEmitter call the helper directly.
        // A checked external alias is a module binding, even when it has a global's spelling.
        if ((reference == null || !TryResolveExternalClassValue(reference, out _)) &&
            TryEmitJsGlobalConstant(name)) return true;

        if (Ctx.TopLevelStaticVars?.TryGetValue(name, out var topLevelField) == true)
        {
            SetStackType(Ctx.EmitTopLevelStaticLoad(IL, name, topLevelField));
            return true;
        }

        // A captured top-level variable (a real let/const/var binding closed over by this
        // body) must be resolved BEFORE Functions: a variable binding in scope shadows a
        // same-named top-level function from another module. The EntryPointDisplayClassFields
        // guard means only genuine variable bindings stored on the display class match here;
        // function references aren't in that map and correctly fall through to Functions below.
        // Without this ordering, a generator capturing e.g. `const composeDoc = require(...)`
        // whose name collides with a cross-module `composeDoc` function resolved to the
        // function and threw "object is not a function" (#541).
        if (Ctx.CapturedTopLevelVars?.Contains(name) == true &&
            Ctx.EntryPointDisplayClassFields?.TryGetValue(name, out var capturedEntryField) == true &&
            Ctx.EntryPointDisplayClassStaticField != null)
        {
            Ctx.EmitTopLevelLexicalTdzCheck(IL, name);
            IL.Emit(OpCodes.Ldsfld, Ctx.EntryPointDisplayClassStaticField);
            IL.Emit(OpCodes.Ldfld, capturedEntryField);
            SetStackUnknown();
            return true;
        }

        if (reference != null && TryEmitExternalClassValue(reference)) return true;

        if (Ctx.Functions.TryGetValue(Ctx.ResolveFunctionName(name), out var funcMethod))
        {
            // Stage 6r: route through GetOrCreate (MethodInfo-keyed instance cache)
            // so multiple references to the same function decl produce the SAME
            // $TSFunction wrapper. Mirrors ILEmitter.Expressions.cs.
            IL.Emit(OpCodes.Ldtoken, funcMethod);
            if (Ctx.ProgramType != null)
            {
                IL.Emit(OpCodes.Ldtoken, Ctx.ProgramType);
                IL.Emit(OpCodes.Call, Types.MethodBaseGetMethodFromHandleWithType);
            }
            else
            {
                IL.Emit(OpCodes.Call, Types.MethodBaseGetMethodFromHandle);
            }
            IL.Emit(OpCodes.Castclass, typeof(MethodInfo));
            int arity = Ctx.GetFunctionLength(funcMethod);
            IL.Emit(OpCodes.Ldstr, Ctx.GetFunctionName(funcMethod, name));
            IL.Emit(OpCodes.Ldc_I4, arity);
            IL.Emit(OpCodes.Call, Ctx.Runtime!.FunctionConstruction.GetOrCreate);
            SetStackUnknown();
            return true;
        }

        // ResolveNamespaceField walks enclosing namespace prefixes so a nested namespace's member
        // body can name a sibling/enclosing namespace by its simple name (#665). Shared with
        // ILEmitter's sync path so state-machine bodies resolve namespaces identically.
        if (Ctx.ResolveNamespaceField(name) is { } nsField)
        {
            IL.Emit(OpCodes.Ldsfld, nsField);
            SetStackUnknown();
            return true;
        }

        if (TryEmitEnumVariable(name)) return true;

        // User class identifiers used as values: emit the class's Type token
        // (the same representation ILEmitter's sync path produces) so
        // `x instanceof MyClass` works inside state-machine bodies. Before
        // the built-in arms so a user class shadowing a built-in name wins.
        if (Ctx.Classes.TryGetValue(Ctx.ResolveClassName(name), out var userClassType))
        {
            EmitConstructorTypeValue(userClassType, NativeConstructorValueProducerKind.SourceClass);
            SetStackUnknown();
            return true;
        }

        // Worker-scoped ambient globals are a fallback after every user binding so lexical
        // declarations with the same spelling retain normal JavaScript shadowing semantics.
        if (TryEmitWorkerGlobal(name)) return true;

        // Built-in constructor identifiers used as values (#232): without these
        // arms, state-machine bodies (async/generator MoveNext emitters, which
        // don't run ILEmitter's EmitVariable) emit null for `Error`, `Date`,
        // `Map`, … — so `e instanceof Error` inside an async function was
        // always false. Positioned after the user-variable checks so local
        // shadowing wins, mirroring ILEmitter's resolution order.
        if (TryEmitErrorTypeToken(name)) return true;
        if (TryEmitBuiltInClassType(name)) return true;
        if (TryEmitNamespaceSingleton(name)) return true;

        // A value-form eval can escape through a holder, callback or alias before
        // receiving dynamic source. Record its soft bridge dependency at acquisition,
        // including state-machine bodies; direct static eval keeps its own lowering.
        if (TryEmitIndirectEvalValue(name)) return true;

        if (TryEmitGlobalFunctionBinding(name)) return true;

        if (name == "parseInt")
        {
            EmitGlobalParseIntRead(IL, Ctx);
            SetStackUnknown();
            return true;
        }

        // Match the synchronous emitter's last-resort constructor value lookup.
        // Real bindings and built-in Type tokens above keep their precedence.
        if (name is "Object" or "Function" or "Number" or "String" or "Boolean")
        {
            IL.Emit(OpCodes.Ldstr, name);
            IL.Emit(OpCodes.Call, Ctx.Runtime!.GlobalObject.GetProperty);
            SetStackUnknown();
            return true;
        }

        return false;
    }

    protected bool TryEmitGlobalFunctionBinding(string name)
    {
        if (name is not ("setTimeout" or "clearTimeout" or "setInterval" or "clearInterval"
            or "setImmediate" or "clearImmediate" or "queueMicrotask"
            or "encodeURIComponent" or "decodeURIComponent" or "parseFloat") || Ctx.HasVisibleValueBinding(name)) return false;
        IL.Emit(OpCodes.Ldstr, name);
        IL.Emit(OpCodes.Call, Ctx.Runtime!.GlobalObject.GetBinding);
        SetStackUnknown();
        return true;
    }
    // A global identifier read must distinguish a missing binding from a present
    // property whose value is undefined. Qualified property reads remain unchecked.
    internal static void EmitGlobalParseIntRead(
        ILGenerator il, CompilationContext ctx, bool allowMissing = false)
    {
        il.Emit(OpCodes.Ldstr, "parseInt");
        il.Emit(OpCodes.Call, allowMissing
            ? ctx.Runtime!.GlobalObject.GetProperty
            : ctx.Runtime!.GlobalObject.GetBinding);
    }

    protected bool TryEmitMutableGlobalTypeOf(Expr operand)
    {
        if (ExpressionUnwrapper.Unwrap(operand) is not Expr.Variable variable
            || variable.Name.Lexeme is not ("parseInt" or "parseFloat" or "queueMicrotask" or "process" or "Intl"
                or "encodeURIComponent" or "decodeURIComponent") &&
                !(variable.Name.Lexeme == "Array" && Ctx.RuntimeFeatures?.UsesArrayConstructorMutation == true)
            || Resolver.HasVariable(variable.Name.Lexeme) || Ctx.HasVisibleValueBinding(variable.Name.Lexeme))
            return false;

        // Parentheses preserve an identifier reference's typeof exemption.
        // Still perform the property read so present accessors run normally.
        IL.Emit(OpCodes.Ldstr, variable.Name.Lexeme);
        IL.Emit(OpCodes.Call, Ctx.Runtime!.GlobalObject.GetProperty);
        IL.Emit(OpCodes.Call, Ctx.Runtime!.Operators.TypeOf);
        SetStackType(StackType.String);
        return true;
    }

    protected void EmitUnresolvedGlobalTypeOf(string name)
    {
        IL.Emit(OpCodes.Ldstr, name);
        IL.Emit(OpCodes.Call, Ctx.Runtime!.GlobalObject.GetProperty);
        IL.Emit(OpCodes.Call, Ctx.Runtime.Operators.TypeOf);
        SetStackType(StackType.String);
    }

    protected bool TryEmitIndirectEvalValue(string name)
    {
        if (name != "eval") return false;
        Ctx.Runtime!.Deployment.Require("indirect eval");
        IL.Emit(OpCodes.Ldstr, name);
        IL.Emit(OpCodes.Call, Ctx.Runtime.GlobalObject.GetProperty);
        SetStackUnknown();
        return true;
    }

    /// <summary>
    /// Emits worker-scoped globals from the realm bootstrap. The type checker exposes these
    /// names only while compiling a worker entry, while the runtime getters safely retain
    /// main-thread defaults for ordinary compiled assemblies.
    /// </summary>
    protected bool TryEmitWorkerGlobal(string name)
    {
        switch (name)
        {
            case "isMainThread":
                IL.Emit(OpCodes.Call, Ctx.Runtime!.Workers.IsMainThread);
                IL.Emit(OpCodes.Box, Types.Boolean);
                SetStackUnknown();
                return true;
            case "threadId":
                IL.Emit(OpCodes.Call, Ctx.Runtime!.Workers.ThreadId);
                IL.Emit(OpCodes.Box, Types.Double);
                SetStackUnknown();
                return true;
            case "workerData":
                IL.Emit(OpCodes.Call, Ctx.Runtime!.Workers.WorkerData);
                SetStackUnknown();
                return true;
            case "parentPort":
                IL.Emit(OpCodes.Call, Ctx.Runtime!.Workers.ParentPort);
                SetStackUnknown();
                return true;
            case "postMessage":
                IL.Emit(OpCodes.Call, Ctx.Runtime!.Workers.ParentPort);
                IL.Emit(OpCodes.Ldstr, "postMessage");
                IL.Emit(OpCodes.Call, Ctx.Runtime!.ObjectRead.Property);
                SetStackUnknown();
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Resolves namespace values for synchronous and state-machine emitters.
    /// Globals with ordinary property descriptors use their current bindings.
    /// </summary>
    protected bool TryEmitNamespaceSingleton(string name)
    {
        if (name is "console" or "process" or "Intl")
        {
            IL.Emit(OpCodes.Ldstr, name);
            IL.Emit(OpCodes.Call, Ctx.Runtime!.GlobalObject.GetBinding);
            SetStackUnknown();
            return true;
        }

        if (name == "Math")
        {
            IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Math.SingletonField);
            SetStackUnknown();
            return true;
        }

        if (name == "JSON")
        {
            IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Json.SingletonField);
            SetStackUnknown();
            return true;
        }

        if (name == "AbortController" && Ctx.Runtime!.Abort is not null)
        {
            IL.Emit(OpCodes.Call, Ctx.Runtime.RequireAbort().GetControllerConstructor);
            SetStackUnknown();
            return true;
        }

        if (name == "AbortSignal" && Ctx.Runtime!.Abort is not null)
        {
            IL.Emit(OpCodes.Call, Ctx.Runtime!.RequireAbort().NamespacePopulate);
            IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.RequireAbort().NamespaceField);
            SetStackUnknown();
            return true;
        }

        if (name == "Reflect" && Ctx.Runtime!.Reflect.Namespace is not null)
        {
            IL.Emit(OpCodes.Call, Ctx.Runtime.Reflect.RequireNamespace().SingletonPopulateMethod);
            IL.Emit(OpCodes.Ldsfld, Ctx.Runtime.Reflect.RequireNamespace().SingletonField!);
            SetStackUnknown();
            return true;
        }

        return false;
    }

    /// <summary>
    /// Resolves a built-in Error constructor name (Error, TypeError, …,
    /// AggregateError) by emitting the matching emitted-runtime Type token.
    /// The InstanceOf runtime helper uses Type.IsAssignableFrom against it.
    /// </summary>
    protected bool TryEmitErrorTypeToken(string name)
    {
        if (!Runtime.BuiltIns.BuiltInNames.IsErrorTypeName(name)) return false;
        var errorType = name switch
        {
            "Error" => Ctx.Runtime!.Errors.Type,
            "TypeError" => Ctx.Runtime!.Errors.TypeErrorType,
            "RangeError" => Ctx.Runtime!.Errors.RangeErrorType,
            "ReferenceError" => Ctx.Runtime!.Errors.ReferenceErrorType,
            "SyntaxError" => Ctx.Runtime!.Errors.SyntaxErrorType,
            "URIError" => Ctx.Runtime!.Errors.URIErrorType,
            "EvalError" => Ctx.Runtime!.Errors.EvalErrorType,
            "AggregateError" => Ctx.Runtime!.Errors.AggregateErrorType,
            _ => Ctx.Runtime!.Errors.Type
        };
        EmitConstructorTypeValue(errorType, NativeConstructorValueProducerKind.BuiltInConstructor);
        SetStackUnknown();
        return true;
    }

    /// <summary>
    /// Resolves a bare reference to a built-in global class name (Date, Map,
    /// Set, etc.) by emitting the matching .NET Type token. The InstanceOf
    /// runtime helper then uses Type.IsAssignableFrom to check membership
    /// against `new X()` instances, so `instanceof Date` works whether the
    /// user is in script code or inside an embedded stdlib module.
    /// </summary>
    protected bool TryEmitBuiltInClassType(string name)
    {
        if (name == "Buffer" || (name == "Array" && Ctx.RuntimeFeatures?.UsesArrayConstructorMutation == true))
        {
            IL.Emit(OpCodes.Ldstr, name);
            IL.Emit(OpCodes.Call, Ctx.Runtime!.GlobalObject.GetBinding);
            SetStackUnknown();
            return true;
        }
        Type? t = name switch
        {
            "Date" => Ctx.Runtime!.Dates.Implementation?.Type,
            "RegExp" => Ctx.Runtime!.RegExps.Implementation?.Type,
            "TextEncoder" => Ctx.Runtime!.RequireTextEncoding().EncoderType,
            "TextDecoder" => Ctx.Runtime!.RequireTextEncoding().DecoderType,
            "Array" => Types.IListOfObject, // covers both List<object> and $Array
            "Map" => Types.DictionaryObjectObject,
            "Set" => Types.HashSetOfObject,
            "WeakMap" => Types.ConditionalWeakTableObjectObject,
            "WeakSet" => Types.ConditionalWeakTableObjectObject,
            // WeakRef and FinalizationRegistry are backed by BCL containers in
            // standalone output.  Their Type tokens provide the constructor
            // object in value position (typeof/isConstructor/prototype), while
            // `new` remains routed through the dedicated emitted factories.
            "WeakRef" => Types.WeakReferenceObject,
            "FinalizationRegistry" => Types.ObjectArray,
            "Promise" => Types.TaskOfObject,
            "Function" => Ctx.Runtime!.FunctionValues.Type,
            // Symbol (#234): the value-form $TSSymbol token. ILEmitter handles
            // bare Symbol in its own pseudo-variable arm; this entry covers the
            // state-machine emitters that resolve through this base path.
            "Symbol" => Ctx.Runtime!.Symbols.Type,
            "BigInt" => Types.BigInteger,
            // Omitted Web stream constructors fall through to ThrowUndefinedVariable.
            "ReadableStream" => Ctx.Runtime!.WebStreams?.ReadableType,
            "WritableStream" => Ctx.Runtime!.WebStreams?.WritableType,
            "TransformStream" => Ctx.Runtime!.WebStreams?.TransformType,
            // Real emitted types since #222 (always emitted).
            "MessageChannel" => Ctx.Runtime!.MessageChannels.Type,
            "MessagePort" => Ctx.Runtime!.MessageChannels.Port.Type,
            // Typed-array / buffer constructors in value position (#331) — the
            // bare-identifier form (`var x = Int8Array`, `typeof Uint8Array`,
            // `x instanceof ArrayBuffer`). `new Int8Array(...)` is intercepted
            // earlier as a New expression; these tokens only serve value uses.
            // Null (feature off) falls through to ThrowUndefinedVariable, exactly
            // like the web-streams entries above — and the same bare identifier
            // that reaches here flags HasAnyTypedArray, so the type is emitted.
            "ArrayBuffer" => Ctx.Runtime!.ArrayBuffer?.Type,
            "SharedArrayBuffer" => Ctx.Runtime!.RequireSharedArrayBuffer().Type,
            "DataView" => Ctx.Runtime!.RequireDataView().Type,
            "Int8Array" => Ctx.Runtime!.TypedArrays.RequireImplementation().Int8ArrayType,
            "Uint8Array" => Ctx.Runtime!.TypedArrays.RequireImplementation().Uint8ArrayType,
            "Uint8ClampedArray" => Ctx.Runtime!.TypedArrays.RequireImplementation().Uint8ClampedArrayType,
            "Int16Array" => Ctx.Runtime!.TypedArrays.RequireImplementation().Int16ArrayType,
            "Uint16Array" => Ctx.Runtime!.TypedArrays.RequireImplementation().Uint16ArrayType,
            "Int32Array" => Ctx.Runtime!.TypedArrays.RequireImplementation().Int32ArrayType,
            "Uint32Array" => Ctx.Runtime!.TypedArrays.RequireImplementation().Uint32ArrayType,
            "Float32Array" => Ctx.Runtime!.TypedArrays.RequireImplementation().Float32ArrayType,
            "Float64Array" => Ctx.Runtime!.TypedArrays.RequireImplementation().Float64ArrayType,
            "BigInt64Array" => Ctx.Runtime!.TypedArrays.RequireImplementation().BigInt64ArrayType,
            "BigUint64Array" => Ctx.Runtime!.TypedArrays.RequireImplementation().BigUint64ArrayType,
            _ => null
        };
        if (t == null) return false;
        EmitConstructorTypeValue(t, NativeConstructorValueProducerKind.BuiltInConstructor);
        SetStackUnknown();
        return true;
    }

    /// <summary>
    /// Tries to emit a global variable store.
    /// Checks CapturedTopLevelVars → TopLevelStaticVars.
    /// Returns true if handled (value consumed from stack).
    /// </summary>
    protected virtual bool TryEmitGlobalStore(string name)
    {
        if (Ctx.CapturedTopLevelVars?.Contains(name) == true &&
            Ctx.EntryPointDisplayClassFields?.TryGetValue(name, out var entryPointField) == true &&
            Ctx.EntryPointDisplayClassStaticField != null)
        {
            Ctx.EmitTopLevelLexicalTdzCheck(IL, name);
            var temp = IL.DeclareLocal(Types.Object);
            IL.Emit(OpCodes.Stloc, temp);
            IL.Emit(OpCodes.Ldsfld, Ctx.EntryPointDisplayClassStaticField);
            IL.Emit(OpCodes.Ldloc, temp);
            IL.Emit(OpCodes.Stfld, entryPointField);
            SetStackUnknown();
            return true;
        }

        if (Ctx.TopLevelStaticVars?.TryGetValue(name, out var topLevelField) == true)
        {
            Ctx.EmitTopLevelLexicalTdzCheck(IL, name);
            IL.Emit(OpCodes.Stsfld, topLevelField);
            SetStackUnknown();
            return true;
        }

        return false;
    }

    #endregion

    #region Static Field Access

    /// <summary>
    /// Tries to emit static field access for Class.field patterns.
    /// Default checks ClassRegistry for static fields.
    /// </summary>
    protected virtual bool TryEmitStaticFieldAccess(Expr.Get g)
    {
        if (g.Object is Expr.Variable classVar &&
            Ctx.Classes.TryGetValue(Ctx.ResolveClassName(Ctx.TypeMap?.Get(classVar), classVar.Name.Lexeme), out var staticFieldClassBuilder))
        {
            string resolvedClassName = Ctx.ResolveClassName(Ctx.TypeMap?.Get(classVar), classVar.Name.Lexeme);
            if (Ctx.ClassRegistry!.TryGetCallableStaticField(resolvedClassName, g.Name.Lexeme, staticFieldClassBuilder, out var staticField))
            {
                EmitStaticFieldLoadWithShadow(resolvedClassName, staticFieldClassBuilder, g.Name.Lexeme, staticField!);
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Emits a static class method used as a value through <c>this.method</c>.
    /// Compiler metadata identifies eligible static members; the actual constructor
    /// receiver selects their live runtime value, including inherited overrides.
    /// </summary>
    protected bool TryEmitStaticClassMethodValue(Expr.Get g)
    {
        if (Ctx.ClassDefinitionParameterIndex != null || Ctx.ClassDefinitionVariableName != null
            || Ctx.HasGuestReceiver || Ctx.GuestThisVariableName != null) return false;
        if (g.Optional || g.Object is not Expr.This || Ctx.IsInstanceMethod || Ctx.CurrentClassBuilder == null)
            return false;

        System.Reflection.MethodInfo? method = null;
        if (Ctx.CurrentClassName is { } className)
        {
            Ctx.ClassRegistry!.TryGetCallableStaticMethod(
                className, g.Name.Lexeme, Ctx.CurrentClassBuilder, out method);
        }

        if (method == null && Ctx.ClassExprStaticMethods != null)
        {
            Parsing.Expr.ClassExpr? classExpr = Ctx.CurrentClassExpr;
            if (classExpr == null && Ctx.ClassExprBuilders != null)
            {
                classExpr = Ctx.ClassExprBuilders
                    .FirstOrDefault(pair => ReferenceEquals(pair.Value, Ctx.CurrentClassBuilder))
                    .Key;
            }

            if (classExpr != null
                && Ctx.ClassExprStaticMethods.TryGetValue(classExpr, out var methods)
                && methods.TryGetValue(g.Name.Lexeme, out var classExprMethod))
            {
                method = classExprMethod;
            }
        }

        if (method == null)
            return false;

        EmitExpression(g.Object);
        EnsureBoxed();
        IL.Emit(OpCodes.Ldstr, g.Name.Lexeme);
        IL.Emit(OpCodes.Call, Ctx.Runtime!.ObjectRead.Property);
        SetStackUnknown();
        return true;
    }

    /// <summary>
    /// Loads a static data field read through <paramref name="resolvedClassName"/>. For a field the
    /// class declares itself this is a plain <c>Ldsfld</c>. For an <em>inherited</em> static field
    /// (declared on a base, resolved via the superclass walk), the runtime lookup respects own
    /// shadows and the constructor's current internal prototype. Own-field reads remain a single load.
    /// </summary>
    protected void EmitStaticFieldLoadWithShadow(string resolvedClassName, System.Reflection.Emit.TypeBuilder classBuilder, string fieldName, System.Reflection.FieldInfo resolvedField)
    {
        // Own field: no subclass shadow can exist, emit a direct load.
        if (Ctx.ClassRegistry!.TryGetOwnStaticField(resolvedClassName, fieldName, out _))
        {
            IL.Emit(OpCodes.Ldsfld, resolvedField);
            SetStackUnknown();
            return;
        }

        // The selected prototype can differ from the statically resolved base.
        IL.Emit(OpCodes.Ldtoken, classBuilder);
        IL.Emit(OpCodes.Call, Types.TypeGetTypeFromHandle);
        IL.Emit(OpCodes.Ldstr, fieldName);
        IL.Emit(OpCodes.Call, Ctx.Runtime!.ObjectRead.Property);
        SetStackUnknown();
    }

    #endregion

    #region Virtual Methods - Comma operator
    /// <summary>
    /// Emits a comma (sequence) expression: evaluates left for side effects, discards its value, returns right.
    /// </summary>
    protected virtual void EmitComma(Expr.Comma c)
    {
        EmitExpression(c.Left);
        EnsureBoxed();
        IL.Emit(OpCodes.Pop);
        EmitExpression(c.Right);
        EnsureBoxed();
    }

    /// <summary>
    /// Emits an assignment-destructuring expression (#754) by running its lowered statements and then
    /// leaving the result value on the stack. Overridden in <see cref="StatementEmitterBase"/> (the
    /// concrete emitters' base), which has access to <c>EmitStatement</c>; declared here only so the
    /// shared <see cref="EmitExpression"/> dispatch can reach it.
    /// </summary>
    protected virtual void EmitDestructuringAssign(Expr.DestructuringAssign da) =>
        throw new NotSupportedException(
            "DestructuringAssign requires statement emission; emit it from a StatementEmitterBase subclass.");
    #endregion

    #region Virtual Methods - Pass-through expressions
    /// <summary>
    /// Emits a grouping expression by evaluating its inner expression.
    /// </summary>
    protected virtual void EmitGrouping(Expr.Grouping g) => EmitExpression(g.Expression);

    /// <summary>
    /// Evaluates a class heritage expression at the class definition's source
    /// position and discards its value. The emitted CLR base type is selected
    /// statically, but ECMAScript still requires the expression's side effects
    /// and abrupt completions to occur at runtime.
    /// </summary>
    protected void EmitClassHeritageExpression(Expr? heritage, string? innerClassName)
    {
        if (heritage == null)
            return;

        EmitClassHeritageValue(heritage, innerClassName);
        EnsureBoxed();
        IL.Emit(OpCodes.Pop);
    }

    protected void EmitClassHeritageValue(Expr heritage, string? innerClassName)
    {
        switch (heritage)
        {
            case Expr.Grouping grouping:
                EmitClassHeritageValue(grouping.Expression, innerClassName);
                return;
            case Expr.Comma comma:
                EmitExpression(comma.Left);
                EnsureBoxed();
                IL.Emit(OpCodes.Pop);
                EmitClassHeritageValue(comma.Right, innerClassName);
                return;
            case Expr.Variable variable when innerClassName != null
                && variable.Name.Lexeme == innerClassName:
                // A class's inner name is in TDZ while its extends expression is
                // evaluated, even if an outer binding has the same spelling.
                IL.Emit(OpCodes.Ldstr, innerClassName);
                IL.Emit(OpCodes.Call, Ctx.Runtime!.Errors.ThrowUndefinedVariable);
                IL.Emit(OpCodes.Ldnull); // unreachable stack balance
                SetStackUnknown();
                return;
            default:
                EmitExpression(heritage);
                return;
        }
    }

    /// <summary>
    /// Emits a type assertion. Type assertions are compile-time only, just emit the inner expression.
    /// </summary>
    protected virtual void EmitTypeAssertion(Expr.TypeAssertion ta) => EmitExpression(ta.Expression);

    /// <summary>
    /// Emits a satisfies expression. Satisfies is compile-time only, just emit the inner expression.
    /// </summary>
    protected virtual void EmitSatisfies(Expr.Satisfies sat) => EmitExpression(sat.Expression);

    /// <summary>
    /// Emits a non-null assertion. These are compile-time only, just emit the inner expression.
    /// </summary>
    protected virtual void EmitNonNullAssertion(Expr.NonNullAssertion nna) => EmitExpression(nna.Expression);

    /// <summary>
    /// Emits a spread expression. Spread is handled contextually in array/object literals.
    /// When encountered standalone, just emit the expression.
    /// </summary>
    protected virtual void EmitSpread(Expr.Spread sp) => EmitExpression(sp.Expression);

    /// <summary>
    /// Emits a regex literal as a <c>$RegExp</c> instance. Lives in the shared base (not just
    /// <see cref="ILEmitter"/>) so regex literals work identically in every emission context —
    /// plain functions, arrows, and the four state-machine bodies (async / async-arrow /
    /// generator / async-generator). It needs no sync-only state: the per-site hoist fields
    /// hang off the shared <see cref="EmittedRuntime.RegexLiteralCache"/>, reachable everywhere
    /// (#1105 — previously the base pushed <c>null</c>, silently miscompiling every regex inside
    /// an async or generator body).
    /// </summary>
    protected virtual void EmitRegexLiteral(Expr.RegexLiteral re)
    {
        // Hoisted literal (RegexLiteralHoistAnalyzer flagged this exact node as
        // used in a safe consuming position): load the per-site static $RegExp,
        // constructing it once on first evaluation. This removes the
        // per-evaluation allocation + $RegExp ctor for literals in hot loops.
        // Lazy init (vs. a .cctor) preserves SyntaxError throw-on-evaluation for
        // an invalid pattern, and a rare concurrent double-construct just yields
        // an equivalent instance (we only hoist where lastIndex is irrelevant).
        if (Ctx.Runtime?.RegexLiteralCache.Fields is { } hoistFields
            && hoistFields.TryGetValue(re, out var field))
        {
            var done = IL.DefineLabel();
            IL.Emit(OpCodes.Ldsfld, field);          // [field]
            IL.Emit(OpCodes.Dup);                    // [field, field]
            IL.Emit(OpCodes.Brtrue, done);           // non-null → done with [field]
            IL.Emit(OpCodes.Pop);                    // []
            IL.Emit(OpCodes.Ldstr, re.Pattern);
            IL.Emit(OpCodes.Ldstr, re.Flags);
            IL.Emit(OpCodes.Call, Ctx.Runtime!.RegExps.RequireImplementation().CreateWithFlags); // [new]
            IL.Emit(OpCodes.Dup);                    // [new, new]
            IL.Emit(OpCodes.Stsfld, field);          // [new]
            IL.MarkLabel(done);                      // [regex] on both paths
            SetStackUnknown();
            return;
        }

        IL.Emit(OpCodes.Ldstr, re.Pattern);
        IL.Emit(OpCodes.Ldstr, re.Flags);
        EmitCallUnknown(Ctx.Runtime!.RegExps.RequireImplementation().CreateWithFlags);
    }
    #endregion

    #region Virtual Methods - Helper delegations
    /// <summary>
    /// Emits a logical AND/OR expression with short-circuit evaluation.
    /// </summary>
    protected virtual void EmitLogical(Expr.Logical l)
    {
        bool isAnd = l.Operator.Type == TokenType.AND_AND;
        _helpers.EmitLogical(
            isAnd,
            () => { EmitExpression(l.Left); EnsureBoxed(); },
            () => { EmitExpression(l.Right); EnsureBoxed(); },
            Ctx.Runtime!.Booleans.IsTruthy);
    }

    /// <summary>
    /// Emits a unary expression (-, !, typeof, ~).
    /// </summary>
    protected virtual void EmitUnary(Expr.Unary u)
    {
        if (TryEmitRawNumericUnary(u)) return;
        if (u.Operator.Type == TokenType.INTERNAL_TO_PROPERTY_KEY)
        {
            EmitExpression(u.Right);
            EnsureBoxed();
            IL.Emit(OpCodes.Call, Ctx.Runtime!.Reflect.ToPropertyKey);
            if (Ctx.TypeMap?.Get(u) is TypeSystem.TypeInfo.String or TypeSystem.TypeInfo.StringLiteral
                or TypeSystem.TypeInfo.TemplateLiteralType
                or TypeSystem.TypeInfo.Primitive { Type: TokenType.TYPE_STRING })
            {
                IL.Emit(OpCodes.Castclass, Types.String);
                SetStackType(StackType.String);
            }
            else
            {
                SetStackUnknown();
            }
            return;
        }

        if (u.Operator.Type == TokenType.MINUS && u.Right is Expr.Literal { Value: System.Numerics.BigInteger value })
        {
            EmitBigIntConstant(-value);
            return;
        }

        switch (u.Operator.Type)
        {
            case TokenType.MINUS:
                _helpers.EmitUnaryMinus(() => EmitExpression(u.Right));
                break;
            case TokenType.PLUS:
                _helpers.EmitUnaryPlus(() => EmitExpression(u.Right));
                break;
            case TokenType.BANG:
                _helpers.EmitUnaryNot(() => EmitExpression(u.Right), Ctx.Runtime!.Booleans.IsTruthy);
                break;
            case TokenType.TYPEOF:
                // typeof never throws on undeclared variables - returns "undefined"
                if (TryEmitMutableGlobalTypeOf(u.Right))
                {
                    break;
                }
                else if (u.Right is Expr.Variable { Name.Lexeme: "Proxy" })
                {
                    _helpers.IL.Emit(OpCodes.Ldstr, "function");
                    _helpers.SetStackUnknown();
                }
                else if (u.Right is Expr.Variable tv && !IsKnownVariable(tv))
                {
                    EmitUnresolvedGlobalTypeOf(tv.Name.Lexeme);
                }
                // Error constructors are functions
                else if (u.Right is Expr.Variable ev
                    && Runtime.BuiltIns.BuiltInNames.IsErrorTypeName(ev.Name.Lexeme))
                {
                    _helpers.IL.Emit(OpCodes.Ldstr, "function");
                    _helpers.SetStackUnknown();
                }
                else
                {
                    _helpers.EmitUnaryTypeOf(() => EmitExpression(u.Right), Ctx.Runtime!.Operators.TypeOf);
                }
                break;
            case TokenType.TILDE:
                _helpers.EmitUnaryBitwiseNot(() => EmitExpression(u.Right));
                break;
            case TokenType.VOID:
                // void operator: evaluate the operand for its side effects, discard the
                // result, and yield undefined. EmitExpression handles any nested
                // yield/await suspension in the operand, so this works inside the
                // generator/async state machines that inherit this base implementation.
                EmitExpression(u.Right);
                EnsureBoxed();
                IL.Emit(OpCodes.Pop);
                IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Sentinels.UndefinedInstance);
                SetStackUnknown();
                break;
            default:
                throw new NotImplementedException($"Unary operator {u.Operator.Type} not implemented");
        }
    }

    /// <summary>
    /// Checks whether a variable name is known at compile time (without emitting IL).
    /// Used by typeof to return "undefined" for unknown variables instead of throwing.
    /// Checks context-level lookups (pseudo-variables, globals, classes, functions, etc).
    /// Subclasses should override to also check resolver-level variables.
    /// </summary>
    protected virtual bool IsKnownVariable(string name)
    {
        // Check resolver (parameters, locals, captured variables, state machine fields)
        if (Resolver.HasVariable(name)) return true;
        // Check pseudo-variables and global constants
        if (name is "Math" or "JSON" or "process" or "globalThis" or "global" or "Symbol" or "BigInt" or "NaN" or "Infinity"
            or "undefined" or "fetch" or "crypto" or "__filename" or "__dirname"
            or "parseFloat" or "parseInt" or "isNaN" or "isFinite"
            or "encodeURIComponent" or "decodeURIComponent"
            or "setTimeout" or "clearTimeout" or "setInterval" or "clearInterval"
            or "setImmediate" or "clearImmediate"
            or "queueMicrotask" or "structuredClone") return true;
        if (Ctx.TopLevelStaticVars?.ContainsKey(name) == true) return true;
        if (Ctx.Classes.ContainsKey(Ctx.ResolveClassName(name))) return true;
        if (Ctx.Functions.ContainsKey(Ctx.ResolveFunctionName(name))) return true;
        if (Ctx.InnerFunctionMethodsByName?.ContainsKey(name) == true) return true;
        if (Ctx.NamespaceFields?.ContainsKey(name) == true) return true;
        if (Ctx.EnumValueFields?.ContainsKey(Ctx.ResolveEnumName(name)) == true) return true;
        if (Runtime.BuiltIns.BuiltInNames.IsErrorTypeName(name)) return true;
        // Built-in constructor types (Array/Date/Map/Set/RegExp/Promise/Buffer/etc.) —
        // without this, `typeof Array` returns `"undefined"` in compiled mode even though
        // these names resolve fine everywhere else via TryEmitBuiltInClassType.
        if (name is "Array" or "Date" or "RegExp" or "Map" or "Set"
            or "WeakMap" or "WeakSet" or "WeakRef" or "FinalizationRegistry"
            or "Promise" or "Buffer" or "Function" or "AbortController"
            or "Object" or "String" or "Number" or "Boolean"
            or "TextEncoder" or "TextDecoder") return true;
        // Typed-array / buffer constructors as values (#331) — without this,
        // `typeof Int8Array` is "undefined" though TryEmitBuiltInClassType
        // resolves them. The same identifier flags HasAnyTypedArray, so the
        // backing type is emitted.
        if (name is "ArrayBuffer" or "SharedArrayBuffer" or "DataView"
            || Runtime.BuiltIns.BuiltInNames.IsTypedArrayName(name)) return true;
        // CJS magic names visible in CJS bodies: `module` is registered in TopLevelStaticVars
        // so the earlier check catches it; `exports` and `require` are handled by special
        // emitter paths (TryEmitCjsVariable, TryEmitCjsRequireCall) — without this,
        // `typeof exports === 'object'` short-circuits to `"undefined"`.
        if (InCjsContext && (name is "exports" or "require")) return true;
        return false;
    }

    /// <summary>
    /// Emits a ternary conditional expression (condition ? thenBranch : elseBranch).
    /// </summary>
    protected virtual void EmitTernary(Expr.Ternary t)
    {
        _helpers.EmitTernary(
            () => { EmitExpression(t.Condition); EnsureBoxed(); },
            () => { EmitExpression(t.ThenBranch); EnsureBoxed(); },
            () => { EmitExpression(t.ElseBranch); EnsureBoxed(); },
            Ctx.Runtime!.Booleans.IsTruthy);
    }

    /// <summary>
    /// Emits a nullish coalescing expression (left ?? right).
    /// </summary>
    protected virtual void EmitNullishCoalescing(Expr.NullishCoalescing nc)
    {
        _helpers.EmitNullishCoalescing(
            () => { EmitExpression(nc.Left); EnsureBoxed(); },
            () => { EmitExpression(nc.Right); EnsureBoxed(); });
    }
    #endregion

    #region Virtual Methods - Property Access (EmitGet)

    /// <summary>
    /// Tries to emit a Symbol well-known property access (e.g., Symbol.iterator).
    /// Returns true if the expression was handled.
    /// </summary>
    protected bool TryEmitSymbolWellKnown(Expr.Get g)
    {
        if (g.Object is not Expr.Variable { Name.Lexeme: "Symbol" }) return false;
        switch (g.Name.Lexeme)
        {
            case "iterator":
                IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Symbols.Iterator);
                break;
            case "asyncIterator":
                IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Symbols.AsyncIterator);
                break;
            case "toStringTag":
                IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Symbols.ToStringTag);
                break;
            case "hasInstance":
                IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Symbols.HasInstance);
                break;
            case "isConcatSpreadable":
                IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Symbols.IsConcatSpreadable);
                break;
            case "toPrimitive":
                IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Symbols.ToPrimitive);
                break;
            case "species":
                IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Symbols.Species);
                break;
            case "unscopables":
                IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Symbols.Unscopables);
                break;
            default:
                return false;
        }
        SetStackUnknown();
        return true;
    }

    /// <summary>
    /// Attempts to emit a property set via TypeEmitterRegistry strategy dispatch.
    /// Call from EmitSet before falling through to dynamic SetProperty.
    /// </summary>
    protected bool TryEmitTypeRegistryPropertySet(Expr.Set s)
    {
        var objType = Ctx.TypeMap?.Get(s.Object);
        if (objType != null && Ctx.TypeEmitterRegistry != null)
        {
            var ctx = (IEmitterContext)this;
            var strategy = Ctx.TypeEmitterRegistry.GetStrategy(objType);
            if (strategy != null && strategy.TryEmitPropertySet(ctx, s.Object, s.Name.Lexeme, s.Value))
            {
                SetStackUnknown();
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Emits a property access expression (obj.prop).
    /// Default implementation handles Symbol well-known properties, static field access,
    /// and falls back to dynamic property access via GetProperty.
    /// </summary>
    /// <summary>
    /// Emits a read of a namespace-level variable through its static backing field when
    /// <paramref name="g"/> is <c>N.x</c> (or nested <c>N.M.x</c>) and <c>x</c> is a known
    /// namespace var/let/const. This makes external access observe the live binding that member
    /// functions mutate, rather than the snapshot stored in the namespace object at declaration
    /// (#623). Returns false (leaving the normal property-get path) when the object is not a
    /// namespace path or the member is not a namespace variable. Shared by ILEmitter and the
    /// state-machine emitters so async/generator bodies see live bindings too (#656).
    /// </summary>
    protected bool TryEmitNamespaceVarGet(Expr.Get g)
    {
        if (Ctx.NamespaceVarFields == null) return false;

        string? nsPath = ResolveNamespacePathForGet(g.Object);
        if (nsPath == null) return false;

        if (Ctx.NamespaceVarFields.TryGetValue(nsPath, out var fields) &&
            fields.TryGetValue(g.Name.Lexeme, out var field))
        {
            IL.Emit(OpCodes.Ldsfld, field);
            SetStackUnknown();
            return true;
        }
        return false;
    }

    /// <summary>
    /// Resolves an expression to the dotted path of the namespace it denotes (e.g. <c>N</c> or
    /// <c>N.M</c>), or null if it is not a reference to a known namespace. Used by
    /// <see cref="TryEmitNamespaceVarGet"/> to locate a namespace var's backing field.
    /// </summary>
    private string? ResolveNamespacePathForGet(Expr obj)
    {
        switch (obj)
        {
            case Expr.Variable v when Ctx.NamespaceFields?.ContainsKey(v.Name.Lexeme) == true:
                return v.Name.Lexeme;
            case Expr.Get get when ResolveNamespacePathForGet(get.Object) is { } parent:
                string candidate = $"{parent}.{get.Name.Lexeme}";
                return Ctx.NamespaceFields?.ContainsKey(candidate) == true ? candidate : null;
            default:
                return null;
        }
    }

    protected virtual void EmitGet(Expr.Get g)
    {
        if (!g.Optional && TryEmitConstEnumMember(g.Object, g.Name.Lexeme)) return;
        if (TryEmitGuestThisGet(g)) return;
        if (StringEmitter.TryEmitPrimitiveStringLengthGet(this, g))
            return;

        // CommonJS: `module.exports` reads → ldsfld $exports.
        if (TryEmitCjsGet(g)) return;

        // Namespace var live-binding redirect (#623): external `N.x` reads of a namespace
        // var/let/const go to the var's static backing field — the same field member functions
        // write — so external access observes the live binding, not the declaration-time
        // snapshot. Lives here in the shared base (not just ILEmitter) so state-machine bodies
        // (async/generator MoveNext emitters) observe live bindings too (#656).
        if (TryEmitNamespaceVarGet(g)) return;

        if (!g.Optional
            && g.Name.Lexeme == "length"
            && g.Object is Expr.Variable stableAllResult
            && Ctx.TypeMap?.IsStablePrimitivePromiseAllResultUse(stableAllResult) == true)
        {
            EmitExpression(g.Object);
            EnsureBoxed();
            IL.Emit(OpCodes.Castclass, Types.ListOfDouble);
            IL.Emit(OpCodes.Callvirt,
                Types.GetProperty(Types.ListOfDouble, "Count").GetGetMethod()!);
            IL.Emit(OpCodes.Conv_R8);
            SetStackType(StackType.Double);
            return;
        }

        if (TryEmitSymbolWellKnown(g)) return;
        if (TryEmitStaticClassMethodValue(g)) return;
        if (TryEmitStaticFieldAccess(g)) return;

        // Static type property dispatch via registry (Math.PI, Number.MAX_VALUE, Symbol.iterator, etc.)
        var ctx = (IEmitterContext)this;
        if (g.Object is Expr.Variable staticVar
            && CanUseStaticTypeStrategy(staticVar.Name.Lexeme)
            && Ctx.TypeEmitterRegistry != null)
        {
            var staticStrategy = Ctx.TypeEmitterRegistry.GetStaticStrategy(staticVar.Name.Lexeme);
            if (staticStrategy != null && staticStrategy.TryEmitStaticPropertyGet(ctx, g.Name.Lexeme))
            {
                SetStackUnknown();
                return;
            }
        }

        // Type-first dispatch: Use TypeEmitterRegistry for property getters (AbortController.signal, etc.)
        var objType = Ctx.TypeMap?.Get(g.Object);
        if (objType != null && Ctx.TypeEmitterRegistry != null)
        {
            var strategy = Ctx.TypeEmitterRegistry.GetStrategy(objType);
            if (strategy != null && strategy.TryEmitPropertyGet(ctx, g.Object, g.Name.Lexeme))
            {
                SetStackUnknown();
                return;
            }
        }

        if (TryEmitBuiltInModuleLivePropertyGet(g)) return;

        EmitDynamicPropertyRead(g);
    }

    protected virtual void EmitDynamicPropertyRead(Expr.Get read)
    {
        EmitExpression(read.Object);
        EnsureBoxed();
        EmitDynamicPropertyReadFromStack(read);
    }

    protected void EmitDynamicPropertyReadFromStack(Expr.Get g)
    {
        if (g.Optional)
        {
            // `o?.x`: short-circuit to undefined when the base is nullish. This base
            // emitter (used by the async/generator state-machine emitters) previously
            // leaned on GetProperty's leniency for a nullish base; the explicit
            // short-circuit is required now that the non-optional path throws on
            // $Undefined below, and is otherwise behaviour-preserving.
            var nullishLabel = IL.DefineLabel();
            var endLabel = IL.DefineLabel();
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Brfalse, nullishLabel);          // CLR null → nullish
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Isinst, Ctx.Runtime!.Sentinels.UndefinedType);
            IL.Emit(OpCodes.Brtrue, nullishLabel);           // $Undefined → nullish
            IL.Emit(OpCodes.Ldstr, g.Name.Lexeme);
            IL.Emit(OpCodes.Call, Ctx.Runtime!.ObjectRead.Property);
            IL.Emit(OpCodes.Br, endLabel);
            IL.MarkLabel(nullishLabel);
            IL.Emit(OpCodes.Pop);
            IL.Emit(OpCodes.Ldsfld, Ctx.Runtime!.Sentinels.UndefinedInstance);
            IL.MarkLabel(endLabel);
        }
        else
        {
            // RequireObjectCoercible: a non-optional read on `undefined` throws a
            // guest TypeError instead of silently yielding undefined (#701), and on
            // a genuine value-null now that sloppy `this` is the globalThis sentinel
            // (#735).
            EmitThrowIfUndefinedReceiverOnStack(g.Name.Lexeme);
            IL.Emit(OpCodes.Ldstr, g.Name.Lexeme);
            IL.Emit(OpCodes.Call, Ctx.Runtime!.ObjectRead.Property);
        }
        SetStackUnknown();
    }

    /// <summary>
    /// Returns whether a bare built-in name may use its registry-backed static
    /// property representation. Lexical Number/Math/ArrayBuffer/globalThis/Reflect bindings require ordinary member reads.
    /// Promise additionally checks mutation because primitive-await
    /// lowering must preserve a shadowed or mutated <c>Promise.resolve</c> call
    /// all the way through method materialization and receiver binding.
    /// </summary>
    protected bool CanUseStaticTypeStrategy(string name)
    {
        if (name == "Array")
            return Ctx.RuntimeFeatures?.UsesArrayConstructorMutation != true &&
                !Resolver.HasVariable(name) && !Ctx.HasVisibleValueBinding(name);
        if (name is "Number" or "Math" or "ArrayBuffer" or "globalThis" or "Reflect")
            return !Resolver.HasVariable(name) && !Ctx.HasVisibleValueBinding(name);

        return name != "Promise"
            || (Ctx.RuntimeFeatures?.UsesPromisePrototypeMutation != true
                && !Resolver.HasVariable(name)
                && !Ctx.HasVisibleValueBinding(name));
    }

    #endregion

    #region Virtual Methods (override in async/generator emitters)
    /// <summary>
    /// Emits an await expression. Override in async emitters.
    /// </summary>
    protected virtual void EmitAwait(Expr.Await aw)
    {
        throw new CompileException("Await not supported in this context");
    }

    /// <summary>
    /// Emits a yield expression. Override in generator emitters.
    /// </summary>
    protected virtual void EmitYield(Expr.Yield y)
    {
        throw new CompileException("Yield not supported in this context");
    }
    #endregion
}
