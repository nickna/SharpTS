using SharpTS.Cli;
using SharpTS.Modules;
using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Projects;

/// <summary>
/// The resolved options consumed by a project check and its incremental cache.
/// Command controls such as watch and force do not affect the result.
/// </summary>
internal sealed record ProjectCheckOptions(
    TypeCheckerOptions Checker,
    TypeScriptProgramOptions Program,
    JsxParseOptions Jsx,
    DecoratorMode DecoratorMode,
    bool CheckJs,
    IReadOnlyList<string> References,
    bool EmitDeclarations,
    string? DeclarationDir)
{
    internal static ProjectCheckOptions From(GlobalOptions options) => new(
        options.TypeCheckerOptions,
        options.TypeScriptProgramOptions,
        options.ResolvedJsxOptions,
        options.DecoratorMode,
        options.CheckJs,
        options.References,
        options.Declaration && !options.NoEmit,
        options.DeclarationDir);
}
