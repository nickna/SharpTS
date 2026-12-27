using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

internal sealed class NumericRest4Hint(MethodBuilder method, MethodBuilder companion)
{
    public MethodBuilder Method { get; } = method;
    public MethodBuilder Companion { get; } = companion;
    public FieldBuilder? CachedMethod { get; set; }
}

public partial class CompilationContext
{
    // ============================================
    // Function Compilation State
    // ============================================

    public Dictionary<string, MethodBuilder> Functions { get; }

    internal bool StablePromiseIntrinsics { get; set; }
    // Only the static emitter that actually selected Task.FromResult can
    // certify an initializer. Match the call's argument list by identity.
    internal List<Expr>? FulfilledPromiseArguments { get; set; }
    internal PrivateNumericAwait? PrivateNumericAwait { get; set; }
    internal Func<Expr.Variable, (MethodBuilder Stub, MethodBuilder Prepare)?>? ResolveDirectAwait { get; set; }
    internal Func<CompilationContext, Expr.Variable, Expr.Literal?>? ResolvePureAsyncLiteral { get; set; }
    internal IReadOnlyDictionary<BindingSymbol, MethodBuilder>? StableNumericAsyncIdentities { get; set; }

    /// <summary>
    /// Legacy metadata for assembly-internal primitive async cores, retained for compiler-context
    /// compatibility. Explicit awaits retain the public Promise wrapper and ordinary Promise-job
    /// suspension path; this catalog does not authorize await elision.
    /// </summary>
    public Dictionary<string, MethodBuilder>? SuspensionFreePrimitiveAsyncCores { get; set; }

    /// <summary>
    /// Legacy await metadata retained for compiler-context compatibility. The compiler no longer
    /// populates or consumes this set as an await-elision proof; every syntactic await retains
    /// the ordinary suspension path.
    /// </summary>
    public IReadOnlySet<Expr.Await>? SuspensionFreePrimitiveAsyncAwaits { get; set; }

    /// <summary>
    /// The exact emitted method that may bypass a value-backed module binding for recursive
    /// self-calls. Null unless whole-module analysis proved that function declaration's binding is
    /// never reassigned. Matching by builder identity prevents this exception from applying to an
    /// imported or same-named function.
    /// </summary>
    public MethodBuilder? StableDirectSelfCallTarget { get; set; }

    /// <summary>
    /// Stable directly callable generator declarations whose emitted state
    /// machine implements the private native-number generator bridge.
    /// </summary>
    public IReadOnlySet<string>? StableNativeNumberGeneratorFunctions { get; set; }

    /// <summary>
    /// The $Program type where top-level functions are defined.
    /// Used for GetMethodFromHandle to properly resolve MethodBuilder tokens in persisted assemblies.
    /// </summary>
    public TypeBuilder? ProgramType { get; set; }

    // Compiler-owned typed call wrapper; not a guest callable or runtime service.
    internal Func<TypeBuilder, MethodInfo, MethodInfo>? GetStaticReceiverCall { get; set; }

    // Rest parameter info: function name -> (restParamIndex, regularParamCount)
    // If a function has a rest param, restParamIndex is its index, regularParamCount is non-rest param count
    public Dictionary<string, (int RestParamIndex, int RegularParamCount)>? FunctionRestParams { get; set; }

    /// <summary>
    /// Exact call nodes whose lexical binding and numeric rest reads have been
    /// proven eligible for a private typed companion.
    /// </summary>
    public Dictionary<Expr.Call, MethodBuilder>? NumericRestCallMethods { get; set; }
    internal IReadOnlyDictionary<Expr.Call, (MethodBuilder Target, MethodBuilder[] Variants)>? NumericRestOffsetMethods { get; set; }
    internal IReadOnlyDictionary<MethodBuilder, (Token Declaration, MethodBuilder Companion)>? NumericRest4Companions { get; set; }
    internal IReadOnlyDictionary<BindingSymbol, NumericRest4Hint?>? NumericRest4Hints { get; set; }
    internal IReadOnlySet<MethodInfo>? NumberThrowForwarders { get; set; }
    public Dictionary<string, Dictionary<int, MethodBuilder>>? LiteralNumericRestMethods { get; set; }

    /// <summary>
    /// Set only while emitting one flattened companion body. Constant rest-element
    /// reads are redirected to native double arguments and <c>length</c> to a literal.
    /// </summary>
    public FlattenedNumericRestParameter? FlattenedNumericRestParameter { get; set; }

    internal GuardedNumericLoopBounds? NumericLoopBounds { get; set; }

    // Function overloads for default parameters: function name -> list of overload methods
    public Dictionary<string, List<MethodBuilder>>? FunctionOverloads { get; set; }

    // Method overloads for default parameters: class name -> method name -> list of overload methods
    public Dictionary<string, Dictionary<string, List<MethodBuilder>>>? MethodOverloads { get; set; }

    public FunctionGenericParameterRegistry? FunctionGenericParameters { get; set; }

    /// <summary>
    /// ECMAScript <c>Function.length</c> values keyed by emitted user method. Unlike CLR
    /// parameter metadata, these retain the position of the first default initializer.
    /// </summary>
    public Dictionary<MethodBase, int>? FunctionLengths { get; set; }
    public Dictionary<MethodBase, string>? FunctionNames { get; set; }

    public int GetFunctionLength(MethodBase method)
    {
        if (FunctionLengths?.TryGetValue(method, out int length) == true)
            return length;

        int fallback = 0;
        foreach (var parameter in method.GetParameters())
        {
            if (parameter.IsOptional) continue;
            if (parameter.ParameterType == typeof(List<object>)) continue;
            if (parameter.Name?.StartsWith("__", StringComparison.Ordinal) == true) continue;
            fallback++;
        }
        return fallback;
    }

    public string GetFunctionName(MethodBase method, string fallback) =>
        FunctionNames?.TryGetValue(method, out string? name) == true ? name : fallback;

    /// <summary>
    /// Qualified names of functions whose body references JS <c>arguments</c> (directly,
    /// or through a nested arrow — arrows inherit their enclosing non-arrow's binding).
    /// Direct call sites to any of these must publish the caller's raw arg array to the
    /// <c>$TSFunction._currentArguments</c> thread-static before emitting <c>OpCodes.Call</c>,
    /// so the prologue can materialize <c>arguments</c> including values past the declared
    /// arity (lodash overRest pattern; #64). Indirect calls through <c>$TSFunction.Invoke</c>
    /// publish automatically — this set only matters for in-module direct dispatch.
    /// </summary>
    public HashSet<string>? FunctionsCapturingArguments { get; set; }

    /// <summary>
    /// Statically emitted class methods whose body observes the ECMAScript
    /// <c>arguments</c> binding (including through a direct eval or nested arrow).
    /// Static call lowering uses this to publish the untrimmed caller argument list
    /// before invoking the fixed-arity CLR method.
    /// </summary>
    public HashSet<MethodBase>? MethodsCapturingArguments { get; set; }

    /// <summary>
    /// Applies the namespace prefix to an already module-qualified function name. A namespace
    /// member function lives in its own registry slot keyed by the namespace path, so two
    /// namespaces declaring a same-named function (and a same-named module/global function) no
    /// longer collide on the simple/module name (#657). Kept distinct from the namespace FIELD
    /// name (<c>$ns_…</c>) and var-backing field (<c>$nsvar_…</c>) by its own <c>$nsfn_</c> prefix.
    /// </summary>
    private static string ApplyNamespacePrefix(string namespacePath, string baseName)
        => $"$nsfn_{namespacePath.Replace('.', '_')}_{baseName}";

    private string ModuleQualify(string simpleFunctionName)
        // A script initializer retains its source path for diagnostics/imports,
        // while its function declarations belong to the shared script scope.
        => CurrentModulePath == null || IsScriptTopLevel
            ? simpleFunctionName
            : $"$M_{GetSanitizedModuleName(CurrentModulePath)}_{simpleFunctionName}";

    /// <summary>
    /// Resolves a simple function name to its qualified name for lookup in the Functions dictionary.
    /// </summary>
    public string ResolveFunctionName(string simpleFunctionName)
    {
        // Namespace-scoped resolution: a function declared in the current namespace (or an
        // enclosing one) shadows a same-named module/global function. Walk innermost → outermost
        // and return the first namespace-qualified key that actually exists, so a sibling/self
        // call inside a namespace member body reaches its own namespace's function (#657). When
        // none matches (the name is a plain module/global function), fall through.
        if (CurrentNamespacePath != null)
        {
            string moduleBase = ModuleQualify(simpleFunctionName);
            var parts = CurrentNamespacePath.Split('.');
            for (int i = parts.Length; i >= 1; i--)
            {
                string nsPrefix = string.Join('.', parts.Take(i));
                string key = ApplyNamespacePrefix(nsPrefix, moduleBase);
                if (Functions.ContainsKey(key))
                    return key;
            }
        }

        // Module-local declarations take precedence over the legacy simple-name map,
        // which contains only the last module declaring a given name. State-machine
        // bodies also use this resolver for calls to their private helpers.
        string localName = ModuleQualify(simpleFunctionName);
        if (Functions.ContainsKey(localName))
            return localName;

        if (FunctionToModule != null && FunctionToModule.TryGetValue(simpleFunctionName, out var modulePath))
        {
            // The simple-name map describes declarations across every module,
            // not bindings visible in this source body. Real imports resolve
            // through their scoped value fields before this fallback.
            if (CurrentModulePath is not null && !IsScriptTopLevel && modulePath != CurrentModulePath)
                return localName;
            string sanitizedModule = GetSanitizedModuleName(modulePath);
            return $"$M_{sanitizedModule}_{simpleFunctionName}";
        }
        return simpleFunctionName;
    }

    /// <summary>
    /// Resolves a bare identifier to a namespace's static backing field. Namespace fields are keyed
    /// by full dotted path (e.g. <c>O.A</c>), so a nested/enclosing namespace referenced by its
    /// simple name from inside a namespace member body — <c>A</c> inside <c>O.B.f</c>, where
    /// <c>A</c> is <c>O.A</c> — does not match a direct lookup. Walks the current namespace path
    /// innermost → outermost (<c>O.B.A</c>, then <c>O.A</c>) and returns the first existing field,
    /// mirroring <see cref="ResolveFunctionName"/>'s namespace-scoped function resolution so a
    /// nested namespace can reference an enclosing namespace's namespace-typed member (#665). The
    /// namespace-scoped pass runs first so an inner namespace shadows a same-named top-level one;
    /// the direct lookup then covers a top-level namespace reference (or any reference outside a
    /// namespace). Returns null when no namespace matches.
    /// </summary>
    public FieldBuilder? ResolveNamespaceField(string name)
    {
        if (NamespaceFields == null)
            return null;

        if (CurrentNamespacePath != null)
        {
            var parts = CurrentNamespacePath.Split('.');
            for (int i = parts.Length; i >= 1; i--)
            {
                string nsPrefix = string.Join('.', parts.Take(i));
                if (NamespaceFields.TryGetValue($"{nsPrefix}.{name}", out var scoped))
                    return scoped;
            }
        }

        return NamespaceFields.TryGetValue(name, out var direct) ? direct : null;
    }

    /// <summary>
    /// Gets the qualified function name for the current module + namespace context. Module
    /// qualification (#418) keeps same-named functions in different modules distinct; namespace
    /// qualification (#657) keeps same-named members of different namespaces distinct. Both are
    /// gated: a plain top-level function in single-file compilation keeps its simple name.
    /// </summary>
    public string GetQualifiedFunctionName(string simpleFunctionName)
    {
        string baseName = ModuleQualify(simpleFunctionName);
        return CurrentNamespacePath == null
            ? baseName
            : ApplyNamespacePrefix(CurrentNamespacePath, baseName);
    }
}

public sealed record FlattenedNumericRestParameter(
    string Name,
    int FirstArgumentIndex,
    int Length,
    IReadOnlyDictionary<Expr.GetIndex, int> Reads)
{
    internal IReadOnlyDictionary<Expr.SetIndex, int>? Writes { get; init; }
}
