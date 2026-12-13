using SharpTS.Configuration;
using SharpTS.Modules;
using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Cli;

/// <summary>
/// Global options that apply across all execution modes.
/// </summary>
/// <param name="DecoratorMode">Decorator parsing mode (None, Legacy, Stage3). Defaults to Stage3.</param>
/// <param name="EmitDecoratorMetadata">Whether to emit design-time type metadata</param>
/// <param name="CheckJs">When true, type-check `.js`/`.cjs`/`.mjs`/`.jsx` files like `.ts`. Mirrors tsc's `checkJs` tsconfig option. Defaults to false (matches tsc).</param>
/// <param name="References">Assembly references from -r/--reference, applied in every mode
/// (run, compile, --gen-decl, REPL) on top of any sharpts.json manifest. Paths resolve
/// against the current working directory.</param>
/// <param name="Strictness">
/// Raw, per-flag record of the strictness flags the command line carried. Nullable per key so
/// the tsconfig layer can tell "explicitly false" from "absent". Fold it with
/// <see cref="Configuration.StrictnessOptions.Resolve"/> to get the checker's options.
/// </param>
/// <param name="NoEmit">
/// tsc's <c>--noEmit</c>: type-check only, then stop. CLI-only — deliberately not read from
/// tsconfig.json, where <c>"noEmit": true</c> is common in bundler setups and would silently
/// stop <c>sharpts app.ts</c> from running the program.
/// </param>
/// <param name="ProjectPath">
/// <c>-p</c>/<c>--project</c>: an explicit tsconfig.json file or a directory containing one.
/// Suppresses the upward walk — an explicit project that resolves to nothing must never
/// silently fall back to discovery.
/// </param>
/// <param name="NoTsConfig">
/// <c>--no-tsconfig</c>: skip tsconfig.json discovery entirely. SharpTS-specific (hence
/// kebab-case). The MSBuild SDK passes it so MSBuild stays the single source of truth for SDK
/// builds, and it makes CI runs immune to an ambient tsconfig.json further up the tree.
/// </param>
/// <param name="ShowConfig">
/// <c>--showConfig</c>: print the resolved configuration, with the source of each value, then
/// exit 0.
/// </param>
/// <param name="Watch">Recheck a project when its inputs change.</param>
/// <param name="Incremental">Reuse SharpTS project build state when inputs are unchanged.</param>
/// <param name="Force">Ignore build state and check every project.</param>
/// <param name="Declaration">Emit TypeScript declaration files for project-owned sources.</param>
/// <param name="EmitDeclarationOnly">Emit declarations without running or producing a .NET assembly.</param>
/// <param name="DeclarationDir">Optional root directory for generated declaration files.</param>
/// <param name="Lib">TypeScript declaration libraries to load.</param>
/// <param name="NoLib">Suppresses the default TypeScript declaration library.</param>
/// <param name="Types">Ambient type packages to include.</param>
/// <param name="TypeRoots">Directories containing ambient type packages.</param>
/// <param name="Jsx">JSX transform mode; null = not set on the CLI (tsconfig, then default, applies).</param>
/// <param name="JsxFactory">Classic-mode JSX factory expression.</param>
/// <param name="JsxFragmentFactory">Classic-mode JSX fragment expression.</param>
/// <param name="JsxImportSource">Automatic-mode package to import the JSX runtime from.</param>
public record GlobalOptions(
    DecoratorMode DecoratorMode = DecoratorMode.Stage3,
    bool EmitDecoratorMetadata = false,
    bool CheckJs = false,
    IReadOnlyList<string>? References = null,
    StrictnessOptions? Strictness = null,
    bool NoEmit = false,
    string? ProjectPath = null,
    bool NoTsConfig = false,
    bool ShowConfig = false,
    bool Watch = false,
    bool Incremental = false,
    bool Force = false,
    bool Declaration = false,
    bool EmitDeclarationOnly = false,
    string? DeclarationDir = null,
    IReadOnlyList<string>? Lib = null,
    bool? NoLib = null,
    IReadOnlyList<string>? Types = null,
    IReadOnlyList<string>? TypeRoots = null,
    JsxMode? Jsx = null,
    string? JsxFactory = null,
    string? JsxFragmentFactory = null,
    string? JsxImportSource = null
)
{
    public IReadOnlyList<string> References { get; init; } = References ?? [];

    public StrictnessOptions Strictness { get; init; } = Strictness ?? new StrictnessOptions();

    /// <summary>
    /// Apply project defaults without losing explicit false values on nullable options.
    /// The plain boolean flags can only enable a setting. Stage3 is the CLI default.
    /// </summary>
    internal (GlobalOptions Options, TsConfigResult Config) ResolveProject(TsConfigResult config)
    {
        var options = this with
        {
            Strictness = Strictness.WithFallback(config.Strictness),
            CheckJs = CheckJs || config.CheckJs == true,
            EmitDecoratorMetadata = EmitDecoratorMetadata || config.EmitDecoratorMetadata == true,
            Declaration = Declaration || config.Declaration == true ||
                config.EmitDeclarationOnly == true || config.Composite == true,
            EmitDeclarationOnly = EmitDeclarationOnly || config.EmitDeclarationOnly == true,
            DeclarationDir = DeclarationDir is null ? config.DeclarationDir : Path.GetFullPath(DeclarationDir),
            DecoratorMode = DecoratorMode == DecoratorMode.Stage3 && config.DecoratorMode is { } configured
                ? configured
                : DecoratorMode,
            Lib = Lib ?? config.Lib,
            NoLib = NoLib ?? config.NoLib,
            Types = Types ?? config.Types,
            TypeRoots = TypeRoots ?? config.TypeRoots,
            Jsx = Jsx ?? config.Jsx,
            JsxFactory = JsxFactory ?? config.JsxFactory,
            JsxFragmentFactory = JsxFragmentFactory ?? config.JsxFragmentFactory,
            JsxImportSource = JsxImportSource ?? config.JsxImportSource,
        };

        // The loader selected ambient declarations before it knew about CLI overrides.
        // Keep the original config values for --showConfig, but load only the selected packages.
        if (Types is not null || TypeRoots is not null)
        {
            config = config with
            {
                DeclarationFiles = TsConfigDeclarationResolver.Resolve(
                    Path.GetDirectoryName(config.ConfigPath)!, options.Types, options.TypeRoots),
            };
        }
        return (options, config);
    }

    /// <summary>Resolve the strictness layers before applying checker defaults.</summary>
    public TypeCheckerOptions TypeCheckerOptions => StrictnessOptions.Resolve(Strictness, null);

    /// <summary>
    /// The parser-facing JSX settings after applying SharpTS defaults (automatic runtime,
    /// React factories, "react" import source). Only consulted for .tsx/.jsx sources.
    /// </summary>
    public JsxParseOptions ResolvedJsxOptions => new(
        Jsx ?? JsxParseOptions.Default.Mode,
        JsxFactory ?? JsxParseOptions.Default.Factory,
        JsxFragmentFactory ?? JsxParseOptions.Default.FragmentFactory,
        JsxImportSource ?? JsxParseOptions.Default.ImportSource);

    public TypeScriptProgramOptions TypeScriptProgramOptions => TypeScriptProgramOptions.Default with
    {
        NoLib = NoLib ?? false,
        Lib = Lib,
        Types = Types,
        TypeRoots = TypeRoots,
    };
}
