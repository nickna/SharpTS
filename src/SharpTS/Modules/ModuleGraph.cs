using SharpTS.Configuration;
using SharpTS.Diagnostics;
using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Modules;

internal sealed record CheckedModuleGraph(
    List<ParsedModule> RuntimeModules,
    List<ParsedModule> TypeModules,
    TypeMap TypeMap,
    IReadOnlyList<Diagnostic> Diagnostics) : TypeCheckDiagnosticResult(TypeMap, Diagnostics);

/// <summary>
/// Static dependencies of a single entry point. Compilation and hosting also discover
/// literal dynamic imports, while ordinary interpretation resolves them at runtime.
/// </summary>
internal sealed class ModuleGraph(
    ModuleResolver resolver,
    ParsedModule entry,
    IReadOnlyList<ParsedModule> declarations,
    DecoratorMode decoratorMode)
{
    private readonly List<ParsedModule> _runtimeModules = resolver.GetRuntimeModulesInOrder(entry);
    private readonly List<ParsedModule> _typeModules = resolver.GetModulesInOrder(declarations.Append(entry));

    public ModuleResolver Resolver => resolver;

    // Runtime requests must fail even when a checking library is absent.
    // The engines also validate directly supplied and dynamically loaded modules.
    public void EnsureRuntimeImportsSupported()
    {
        foreach (var module in _runtimeModules)
            module.EnsureRuntimeImportsSupported();
    }

    public static ModuleGraph Load(
        string entryPath,
        TsConfigResult? project,
        TypeScriptProgramOptions programOptions,
        JsxParseOptions jsxOptions,
        DecoratorMode decoratorMode)
    {
        var resolver = new ModuleResolver(
            entryPath,
            project?.ModuleResolution ?? ModuleResolutionOptions.Default,
            virtualFiles: null,
            programOptions)
        {
            JsxOptions = jsxOptions,
        };

        // DeclarationFiles contains automatic type packages. A project's own
        // .d.ts inputs from files/include are roots and may also declare assets.
        var declarationRoots = (project?.RootFiles ?? []).Where(ModuleResolver.IsDeclarationFilePath)
            .ToHashSet(StringComparer.Ordinal);
        var declarations = (project?.DeclarationFiles ?? [])
            .Union(declarationRoots, StringComparer.Ordinal)
            .Select(path => resolver.LoadModule(path, decoratorMode))
            .ToArray();
        foreach (var declaration in declarations)
            if (declarationRoots.Contains(declaration.Path))
                declaration.ReportDeclarationDiagnostics = true;
        resolver.RegisterAmbientModuleDeclarations(declarations);
        var entry = resolver.LoadProgram(entryPath, decoratorMode);
        return new ModuleGraph(resolver, entry, declarations, decoratorMode);
    }

    public CheckedModuleGraph CheckStaticImports(TypeChecker checker, ExecutionTimingCollector? timings = null)
    {
        checker.SetDecoratorMode(decoratorMode);
        return CheckModules(checker, _runtimeModules, _typeModules, timings, ExecutionPhaseTiming.TypeCheck);
    }

    public CheckedModuleGraph CheckWithDynamicImports(
        TypeChecker checker,
        ExecutionTimingCollector? timings = null)
    {
        var result = CheckStaticImports(checker, timings);
        if (!result.IsSuccess || checker.DynamicImportReferences.Count == 0)
            return result;

        var dynamicModules = new List<ParsedModule>();
        var runtimePaths = _runtimeModules.Select(module => module.Path)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var processed = new HashSet<(string Specifier, string ImportingModulePath)>();

        while (result.IsSuccess)
        {
            // The checker accumulates references across passes. Identical relative specifiers
            // in different modules can point to different files.
            var pending = checker.DynamicImportReferences.Where(processed.Add).ToArray();
            if (pending.Length == 0)
                break;

            List<ParsedModule> LoadPending() => pending
                .SelectMany(reference => resolver.LoadDynamicImportModules(
                    [reference.Specifier], reference.ImportingModulePath, decoratorMode, runtimePaths))
                .Where(module => runtimePaths.Add(module.Path))
                .ToList();

            var discovered = timings is null
                ? LoadPending()
                : timings.Measure(ExecutionPhaseTiming.LoadDynamicImports, LoadPending);
            if (discovered.Count == 0)
                break;

            dynamicModules.AddRange(discovered);
            var roots = dynamicModules.Append(entry);
            result = CheckModules(
                checker,
                resolver.GetRuntimeModulesInOrder(roots),
                resolver.GetModulesInOrder(declarations.Concat(roots)),
                timings,
                ExecutionPhaseTiming.TypeCheckDynamicImports);
        }

        return result;
    }

    private CheckedModuleGraph CheckModules(
        TypeChecker checker,
        List<ParsedModule> runtimeModules,
        List<ParsedModule> typeModules,
        ExecutionTimingCollector? timings,
        string phase)
    {
        var startedAt = timings?.Start() ?? 0;
        bool success = false;
        try
        {
            var typeMap = checker.CheckModules(typeModules, resolver);
            var result = new CheckedModuleGraph(runtimeModules, typeModules, typeMap, checker.GetDiagnostics().ToArray());
            success = result.IsSuccess;
            return result;
        }
        finally
        {
            // Type errors are returned as diagnostics. Both errors and exceptions fail the phase.
            if (success)
                timings?.Complete(phase, startedAt);
            else
                timings?.Fail(phase, startedAt);
        }
    }
}
