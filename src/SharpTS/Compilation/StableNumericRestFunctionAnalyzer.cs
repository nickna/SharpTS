using SharpTS.Parsing;
using SharpTS.Parsing.Visitors;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

/// <summary>
/// Finds stable synchronous functions whose numeric rest array can be represented by a
/// fixed set of native <see cref="double"/> parameters at proven call sites.
/// The ordinary List&lt;object&gt; ABI remains available for unknown or dynamic calls.
/// </summary>
internal static class StableNumericRestFunctionAnalyzer
{
    internal const int MaximumVariantsPerFunction = 8;
    internal const int MaximumVariantsPerCompilation = 64;
    internal const int MaximumRestArity = 32;
    private const int MaximumOffsetCount = 4;

    internal sealed record Variant(int RestArity,
        IReadOnlyDictionary<Expr.GetIndex, int> Reads, List<Expr.Call> Calls,
        IReadOnlyDictionary<Expr.SetIndex, int>? Writes = null)
    {
        public bool HasLiteralIndices => Reads.Keys.All(read =>
            TryEvaluateIndex(read.Index, EmptyConstants, out _));

        public bool Matches(int arity, IReadOnlyDictionary<Expr.GetIndex, int> reads) =>
            RestArity == arity && Reads.Count == reads.Count &&
            Reads.All(pair => reads.TryGetValue(pair.Key, out int index) && index == pair.Value);
    }

    private static readonly IReadOnlyDictionary<string, double> EmptyConstants = new Dictionary<string, double>();

    // The public rest array may be short or contain arbitrary values. A private
    // variant replaces each admitted read with an actual double argument.
    internal static bool IsNumericExpression(Expr value, Func<Expr.GetIndex, bool> provenRead) => value switch
    {
        Expr.GetIndex read => provenRead(read),
        Expr.Literal { Value: double } => true,
        Expr.Grouping group => IsNumericExpression(group.Expression, provenRead),
        Expr.Binary binary when binary.Operator.Type is TokenType.PLUS or TokenType.MINUS
            or TokenType.STAR or TokenType.SLASH or TokenType.PERCENT =>
            IsNumericExpression(binary.Left, provenRead) && IsNumericExpression(binary.Right, provenRead),
        _ => false
    };

    internal static bool ReturnsNumberForArity(Stmt.Function function, int arity) =>
        function.Parameters is [{ IsRest: true } rest] &&
        function.Body is [Stmt.Return { Value: { } value }] &&
        IsNumericExpression(value, read => !read.Optional &&
            TryRestSlot(read.Object, read.Index, rest.Name.Lexeme, arity, out _));

    private static bool TryRestSlot(Expr receiver, Expr key, string name, int arity, out int slot)
    {
        slot = -1;
        if (receiver is not Expr.Variable variable || variable.Name.Lexeme != name ||
            !TryEvaluateIndex(key, EmptyConstants, out double index) ||
            index < 0 || index >= arity || index != Math.Truncate(index))
            return false;
        slot = (int)index;
        return true;
    }

    // The guarded entry receives four actual Numbers. Every statement before
    // the return must update an existing element using only those slots and
    // numeric arithmetic. No reference to the fresh array can escape this body.
    private static Variant? AnalyzeUpdatedRest4(Stmt.Function function, Stmt.Parameter rest)
    {
        if (function.Body is not { Count: >= 2 } body || body[^1] is not Stmt.Return { Value: { } result } ||
            function.HasDynamicThis || function.ThisType != null || function.Decorators is { Count: > 0 } ||
            rest.HasBindingExpressions || rest.DestructuredProperties != null || rest.Decorators is { Count: > 0 } ||
            rest.DefaultValue != null || rest.IsOptional || rest.Name.Lexeme == "arguments")
            return null;

        var reads = new Dictionary<Expr.GetIndex, int>(ReferenceEqualityComparer.Instance);
        var writes = new Dictionary<Expr.SetIndex, int>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < body.Count - 1; i++)
        {
            if (body[i] is not Stmt.Expression { Expr: Expr.SetIndex write } ||
                !TryRestSlot(write.Object, write.Index, rest.Name.Lexeme, 4, out int slot) ||
                !IsNumericExpression(write.Value, RecordRead))
                return null;
            writes[write] = slot;
        }
        return IsNumericExpression(result, RecordRead) ? new Variant(4, reads, [], writes) : null;

        bool RecordRead(Expr.GetIndex read)
        {
            if (read.Optional || !TryRestSlot(read.Object, read.Index, rest.Name.Lexeme, 4, out int slot))
                return false;
            reads[read] = slot;
            return true;
        }
    }

    internal sealed record Info(string RestName, int RegularParameterCount,
        IReadOnlyList<Variant> Variants, IReadOnlyDictionary<Expr.Call, int[]>? OffsetVariants = null);

    public static void Analyze(
        IReadOnlyList<Stmt> statements,
        TypeMap typeMap,
        IReadOnlySet<Stmt.Function> stableFunctions,
        ClosureAnalyzer closureAnalyzer,
        IDictionary<Stmt.Function, Info> results, RuntimeFeatureSet? features = null)
    {
        var functions = new List<Stmt.Function>();
        foreach (var statement in statements)
            CollectTopLevelFunctions(statement, functions);

        var offsetLoops = new Dictionary<Expr.Call, Stmt.For>(ReferenceEqualityComparer.Instance);
        var callsByTarget = NumericRestCallBindingAnalyzer.Analyze(statements, functions, stableFunctions,
            offsetLoops: offsetLoops);
        int remainingVariants = MaximumVariantsPerCompilation - results.Values.Sum(info => info.Variants.Count);
        var indirectCandidates = new List<(Stmt.Function Function, string RestName, Variant Candidate)>();

        foreach (var function in functions)
        {
            if (!stableFunctions.Contains(function)
                || function.Body == null
                || function.IsAsync
                || function.IsGenerator
                || function.TypeParams is { Count: > 0 }
                || function.Parameters.Count == 0
                || function.Parameters[^1] is not { IsRest: true } rest
                || function.Parameters.Take(function.Parameters.Count - 1)
                    .Any(parameter => parameter.DefaultValue != null || parameter.IsOptional)
                || closureAnalyzer.GetCapturedLocals(function).Count != 0
                || !HasNumericRestType(function, typeMap))
            {
                continue;
            }

            int regularCount = function.Parameters.Count - 1;
            var variants = new List<Variant>();
            Dictionary<Expr.Call, int[]>? offsetVariants = null;
            // Preserve existing direct-call specialization in closures/methods.
            // These arity-only companions never substitute regular parameters;
            // the emitter's ordinary lexical/receiver guards still select them.
            var literalUsage = new RestUsageAnalyzer(rest.Name.Lexeme, EmptyConstants);
            foreach (var statement in function.Body) literalUsage.Visit(statement);
            if (regularCount == 0 && IsNumeric(typeMap.GetFunctionType(function.Name.Lexeme)?.ReturnType))
            {
                if (literalUsage.IsEligible && literalUsage.MaximumReadIndex < 4)
                    indirectCandidates.Add((function, rest.Name.Lexeme, new Variant(4, literalUsage.Reads, [])));
                else if (AnalyzeUpdatedRest4(function, rest) is { } updated)
                    indirectCandidates.Add((function, rest.Name.Lexeme, updated));
            }
            if (literalUsage.IsEligible)
            {
                var directCalls = new LiteralArityCollector(function.Name.Lexeme, regularCount,
                    literalUsage.MaximumReadIndex, typeMap);
                foreach (var statement in statements) directCalls.Visit(statement);
                foreach (int arity in directCalls.Arities.Order())
                {
                    if (variants.Count >= MaximumVariantsPerFunction || remainingVariants <= 0) break;
                    variants.Add(new Variant(arity, literalUsage.Reads, []));
                    remainingVariants--;
                }
            }
            var calls = callsByTarget.GetValueOrDefault(function) ?? [];
            foreach (var call in calls)
            {
                var arguments = features?.NumericRestSpreadArguments.GetValueOrDefault(call) ?? call.Arguments;
                int arity = arguments.Count - regularCount;
                if (call.Optional || arity < 0 || arity > MaximumRestArity
                    || arguments.Any(arg => arg is Expr.Spread)
                    || !arguments.All(arg => IsNumeric(typeMap.Get(arg)) && !typeMap.IsUndefinedReachableReturn(arg))
                    || (arguments != call.Arguments && arguments.Any(arg => arg is Expr.Variable variable
                        && typeMap.IsRawNumericStorage(variable.Name))))
                    continue;

                var constants = new Dictionary<string, double>(StringComparer.Ordinal);
                for (int i = 0; i < regularCount; i++)
                    if (TryEvaluateIndex(arguments[i], EmptyConstants, out double value))
                        constants[function.Parameters[i].Name.Lexeme] = value;

                var usage = new RestUsageAnalyzer(rest.Name.Lexeme, constants);
                foreach (var statement in function.Body) usage.Visit(statement);
                if (!usage.IsEligible || usage.MaximumReadIndex >= arity)
                {
                    if (regularCount == 1 && offsetLoops.TryGetValue(call, out var loop) &&
                        TryPlanOffsetVariants(function, call, arity, loop, typeMap, variants, ref remainingVariants) is { } offsets)
                        (offsetVariants ??= new(ReferenceEqualityComparer.Instance))[call] = offsets;
                    continue;
                }

                // The emitted body substitutes only these proven index reads.
                // All regular arguments remain real arguments: no shared AST is
                // cloned or rewritten, and arithmetic elsewhere is untouched.
                var existing = variants.FirstOrDefault(v => v.Matches(arity, usage.Reads));
                if (existing != null)
                    existing.Calls.Add(call);
                else if (variants.Count < MaximumVariantsPerFunction && remainingVariants > 0)
                {
                    variants.Add(new Variant(arity, usage.Reads, new List<Expr.Call> { call }));
                    remainingVariants--;
                }
            }
            if (variants.Count > 0)
                results[function] = new Info(rest.Name.Lexeme, regularCount, variants, offsetVariants);
        }

        // Function values can arrive through another module or a parameter, so
        // an observed direct call is not required. Give existing direct variants
        // priority, then expose one bounded four-double capability per target.
        foreach (var (function, restName, candidate) in indirectCandidates)
        {
            var variants = results.TryGetValue(function, out var existing)
                ? existing.Variants.ToList() : [];
            if (variants.Any(v => v.RestArity == 4 && v.HasLiteralIndices)
                || variants.Count >= MaximumVariantsPerFunction || remainingVariants <= 0)
                continue;
            variants.Add(candidate);
            remainingVariants--;
            results[function] = new Info(restName, 0, variants);
        }
    }

    // Reserve a complete set of variants or none. Only the emitter can prove
    // that the dividend actually uses an ascending, nonnegative integer slot.
    private static int[]? TryPlanOffsetVariants(Stmt.Function function, Expr.Call call, int arity,
        Stmt.For loop, TypeMap types, List<Variant> variants, ref int remainingVariants)
    {
        if (!ForLoopAnalyzer.IntegerCounterEnabled || !ForLoopAnalyzer.IntegerModuloEnabled ||
            call.Callee is not Expr.Variable target || target.Name.Lexeme != function.Name.Lexeme ||
            call.Arguments[0] is not Expr.Binary { Operator.Type: TokenType.PERCENT, Left: Expr.Variable counter } modulo ||
            loop.Initializer is not Stmt.Var declaration ||
            types.GetValueBinding(declaration.Name) is not { } binding || types.GetValueBinding(counter.Name) != binding ||
            !ForLoopAnalyzer.TryGetExactIntegerLiteral(declaration.Initializer, out long start) || start < 0 ||
            loop.Increment is not (Expr.PostfixIncrement { Operator.Type: TokenType.PLUS_PLUS }
                or Expr.PrefixIncrement { Operator.Type: TokenType.PLUS_PLUS }) ||
            !ForLoopAnalyzer.TryGetExactIntegerLiteral(modulo.Right, out long count) ||
            count is < 2 or > MaximumOffsetCount ||
            function.HasDynamicThis || function.ThisType != null || function.Decorators is { Count: > 0 } ||
            function.Parameters.Any(p => p.HasBindingExpressions || p.DestructuredProperties != null ||
                p.Decorators is { Count: > 0 } || p.Name.Lexeme == "arguments") ||
            function.Body is not [Stmt.Return { Value: { } value }])
            return null;

        var offsets = new int[count];
        var candidates = new List<Variant>(variants);
        var constants = new Dictionary<string, double>(StringComparer.Ordinal);
        for (int offset = 0; offset < count; offset++)
        {
            constants[function.Parameters[0].Name.Lexeme] = offset;
            var usage = new RestUsageAnalyzer(function.Parameters[1].Name.Lexeme, constants);
            usage.Visit(value);
            if (!usage.IsEligible || usage.MaximumReadIndex >= arity ||
                !IsNumericExpression(value, usage.Reads.ContainsKey))
                return null;

            int index = candidates.FindIndex(v => v.Matches(arity, usage.Reads));
            if (index < 0)
            {
                if (candidates.Count >= MaximumVariantsPerFunction ||
                    candidates.Count - variants.Count >= remainingVariants)
                    return null;
                index = candidates.Count;
                candidates.Add(new Variant(arity, usage.Reads, []));
            }
            offsets[offset] = index;
        }
        remainingVariants -= candidates.Count - variants.Count;
        variants.AddRange(candidates.Skip(variants.Count));
        return offsets;
    }

    private static bool HasNumericRestType(Stmt.Function function, TypeMap typeMap)
    {
        var functionType = typeMap.GetFunctionType(function.Name.Lexeme);
        if (functionType == null || functionType.ParamTypes.Count != function.Parameters.Count)
            return false;

        return functionType.ParamTypes
                .Take(functionType.ParamTypes.Count - 1)
                .All(IsNumeric)
            && functionType.ParamTypes[^1] is TypeInfo.Array
            {
                ElementType: TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER }
            };
    }

    private static void CollectTopLevelFunctions(Stmt statement, ICollection<Stmt.Function> functions)
    {
        switch (statement)
        {
            case Stmt.Function function:
                functions.Add(function);
                break;
            case Stmt.Export { Declaration: { } declaration }:
                CollectTopLevelFunctions(declaration, functions);
                break;
            case Stmt.Sequence sequence:
                foreach (var inner in sequence.Statements)
                    CollectTopLevelFunctions(inner, functions);
                break;
        }
    }

    private sealed class RestUsageAnalyzer(string restName, IReadOnlyDictionary<string, double> constants) : AstVisitorBase
    {
        public bool IsEligible { get; private set; } = true;
        public int MaximumReadIndex { get; private set; } = -1;
        public Dictionary<Expr.GetIndex, int> Reads { get; } = new(ReferenceEqualityComparer.Instance);

        protected override void VisitVariable(Expr.Variable expression)
        {
            if (expression.Name.Lexeme == restName
                || expression.Name.Lexeme == "arguments")
            {
                IsEligible = false;
                ShouldContinue = false;
            }
        }

        protected override void VisitVar(Stmt.Var statement)
        {
            if (statement.Name.Lexeme == restName || constants.ContainsKey(statement.Name.Lexeme))
            {
                IsEligible = false;
                ShouldContinue = false;
                return;
            }
            base.VisitVar(statement);
        }

        protected override void VisitConst(Stmt.Const statement)
        {
            if (statement.Name.Lexeme == restName || constants.ContainsKey(statement.Name.Lexeme))
            {
                IsEligible = false;
                ShouldContinue = false;
                return;
            }
            base.VisitConst(statement);
        }

        protected override void VisitAssign(Expr.Assign expression)
        {
            if (expression.Name.Lexeme == restName || constants.ContainsKey(expression.Name.Lexeme))
            {
                Reject();
                return;
            }
            base.VisitAssign(expression);
        }

        protected override void VisitCompoundAssign(Expr.CompoundAssign expression)
        {
            if (expression.Name.Lexeme == restName || constants.ContainsKey(expression.Name.Lexeme))
            {
                Reject();
                return;
            }
            base.VisitCompoundAssign(expression);
        }

        protected override void VisitLogicalAssign(Expr.LogicalAssign expression)
        {
            if (expression.Name.Lexeme == restName || constants.ContainsKey(expression.Name.Lexeme))
            {
                Reject();
                return;
            }
            base.VisitLogicalAssign(expression);
        }

        protected override void VisitDelete(Expr.Delete expression)
        {
            if (IsRestMember(expression.Operand) || IsConstantVariable(expression.Operand))
            {
                Reject();
                return;
            }
            base.VisitDelete(expression);
        }

        protected override void VisitPrefixIncrement(Expr.PrefixIncrement expression)
        {
            if (IsRestMember(expression.Operand) || IsConstantVariable(expression.Operand))
            {
                Reject();
                return;
            }
            base.VisitPrefixIncrement(expression);
        }

        protected override void VisitPostfixIncrement(Expr.PostfixIncrement expression)
        {
            if (IsRestMember(expression.Operand) || IsConstantVariable(expression.Operand))
            {
                Reject();
                return;
            }
            base.VisitPostfixIncrement(expression);
        }

        protected override void VisitForOf(Stmt.ForOf statement)
        {
            if (statement.Variable.Lexeme == restName || constants.ContainsKey(statement.Variable.Lexeme))
            {
                Reject();
                return;
            }
            base.VisitForOf(statement);
        }

        protected override void VisitForIn(Stmt.ForIn statement)
        {
            if (statement.Variable.Lexeme == restName || constants.ContainsKey(statement.Variable.Lexeme))
            {
                Reject();
                return;
            }
            base.VisitForIn(statement);
        }

        protected override void VisitTryCatch(Stmt.TryCatch statement)
        {
            if (statement.CatchParam?.Lexeme == restName
                || statement.CatchParam != null && constants.ContainsKey(statement.CatchParam.Lexeme))
            {
                Reject();
                return;
            }
            base.VisitTryCatch(statement);
        }

        protected override void VisitGetIndex(Expr.GetIndex expression)
        {
            if (expression.Object is Expr.Variable variable && variable.Name.Lexeme == restName)
            {
                if (expression.Optional
                    || !TryEvaluateIndex(expression.Index, constants, out double index)
                    || index < 0
                    || index != Math.Truncate(index)
                    || index > int.MaxValue)
                {
                    IsEligible = false;
                    ShouldContinue = false;
                    return;
                }

                MaximumReadIndex = Math.Max(MaximumReadIndex, (int)index);
                Reads[expression] = (int)index;
                return;
            }

            base.VisitGetIndex(expression);
        }

        protected override void VisitGet(Expr.Get expression)
        {
            if (expression.Object is Expr.Variable variable && variable.Name.Lexeme == restName)
            {
                if (!expression.Optional && expression.Name.Lexeme == "length")
                    return;

                IsEligible = false;
                ShouldContinue = false;
                return;
            }

            base.VisitGet(expression);
        }

        // The specialized body deliberately has no closure/display-class setup.
        // Retain the ordinary ABI for bodies containing nested callable scopes.
        protected override void VisitFunction(Stmt.Function statement)
        {
            IsEligible = false;
            ShouldContinue = false;
        }

        protected override void VisitArrowFunction(Expr.ArrowFunction expression)
        {
            Reject();
        }

        private bool IsRestMember(Expr expression) => expression switch
        {
            Expr.Get { Object: Expr.Variable variable } => variable.Name.Lexeme == restName,
            Expr.GetIndex { Object: Expr.Variable variable } => variable.Name.Lexeme == restName,
            _ => false
        };

        private bool IsConstantVariable(Expr expression) => expression switch
        {
            Expr.Variable variable => constants.ContainsKey(variable.Name.Lexeme),
            Expr.Grouping grouping => IsConstantVariable(grouping.Expression),
            _ => false
        };

        protected override void VisitClass(Stmt.Class statement) => Reject();
        protected override void VisitClassExpr(Expr.ClassExpr expression) => Reject();
        protected override void VisitThis(Expr.This expression) => Reject();
        protected override void VisitSuper(Expr.Super expression) => Reject();

        protected override void VisitDestructuringAssign(Expr.DestructuringAssign expression) => Reject();

        // Using bindings can shadow both the rest array and constant index
        // parameters; their patterns are not visited as ordinary declarations.
        protected override void VisitUsing(Stmt.Using statement) => Reject();

        protected override void VisitCall(Expr.Call expression)
        {
            if (expression.Callee is Expr.Variable { Name.Lexeme: "eval" }) Reject();
            else base.VisitCall(expression);
        }

        private void Reject()
        {
            IsEligible = false;
            ShouldContinue = false;
        }
    }

    private static bool TryEvaluateIndex(Expr expression, IReadOnlyDictionary<string, double> constants,
        out double value)
    {
        switch (expression)
        {
            case Expr.Literal { Value: double number }:
                value = number;
                return double.IsFinite(value);
            case Expr.Variable variable:
                return constants.TryGetValue(variable.Name.Lexeme, out value);
            case Expr.Grouping grouping:
                return TryEvaluateIndex(grouping.Expression, constants, out value);
            case Expr.Unary { Operator.Type: TokenType.MINUS } unary
                when TryEvaluateIndex(unary.Right, constants, out double operand):
                value = -operand;
                return true;
            case Expr.Binary binary when binary.Operator.Type is TokenType.PLUS or TokenType.MINUS
                && TryEvaluateIndex(binary.Left, constants, out double left)
                && TryEvaluateIndex(binary.Right, constants, out double right):
                value = binary.Operator.Type == TokenType.PLUS ? left + right : left - right;
                return double.IsFinite(value);
            default:
                value = 0;
                return false;
        }
    }

    private sealed class LiteralArityCollector(string functionName, int regularCount,
        int maximumIndex, TypeMap types) : AstVisitorBase
    {
        public HashSet<int> Arities { get; } = [];
        protected override void VisitCall(Expr.Call call)
        {
            int arity = call.Arguments.Count - regularCount;
            if (!call.Optional && call.Callee is Expr.Variable variable
                && variable.Name.Lexeme == functionName && arity > maximumIndex
                && arity >= 0 && arity <= MaximumRestArity
                && call.Arguments.All(arg => arg is not Expr.Spread)
                && call.Arguments.Skip(regularCount).All(arg => IsNumeric(types.Get(arg)) && !types.IsUndefinedReachableReturn(arg)))
                Arities.Add(arity);
            base.VisitCall(call);
        }
    }

    private static bool IsNumeric(TypeInfo? type) => type is
        TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER }
        or TypeInfo.NumberLiteral;
}
