using SharpTS.Diagnostics;
using SharpTS.Parsing;
using SharpTS.Parsing.Visitors;
using SharpTS.TypeSystem;

namespace SharpTS.Modules;

/// <summary>
/// Represents a parsed TypeScript module with its exports and dependencies.
/// </summary>
/// <remarks>
/// Used by <see cref="ModuleResolver"/> to track loaded modules and their relationships.
/// Populated with export information during type checking and used by the interpreter
/// and IL compiler for module execution and compilation.
/// </remarks>
public class ParsedModule
{
    /// <summary>
    /// Absolute file path to the module.
    /// </summary>
    public string Path { get; }

    /// <summary>
    /// Module name derived from filename (without extension).
    /// </summary>
    public string ModuleName { get; }

    /// <summary>
    /// Parsed AST statements from the module.
    /// </summary>
    public List<Stmt> Statements { get; }

    private readonly Token? _firstDynamicSourceImport;
    internal const string SourcePhaseImportMessage =
        "Source-phase imports are not supported at runtime or in .NET IL. " +
        "Use --noEmit for type checking or --emitDeclarationOnly for declarations.";

    internal static NotSupportedException UnsupportedSourceImport(string? path, Token keyword) =>
        new($"Module Error at {path ?? "<source>"}:{keyword.Line}: {SourcePhaseImportMessage}");

    // Ambient declarations provide types, but no loader. Check the entire
    // executable graph before evaluating dependencies or emitting any IL.
    internal void EnsureRuntimeImportsSupported()
    {
        if (IsDeclarationFile) return;
        foreach (var statement in Statements)
        {
            switch (statement)
            {
                case Stmt.Import { IsSourcePhase: true } source:
                    throw UnsupportedSourceImport(Path, source.Keyword);
                case Stmt.Import { ImportAttributes.Count: > 0, HasRuntimeBinding: true } import:
                    Reject(import.ModulePath, import.Keyword.Line);
                    break;
                case Stmt.Export { ImportAttributes.Count: > 0, HasRuntimeBinding: true, FromModulePath: { } path } export:
                    Reject(path, export.Keyword.Line);
                    break;
            }
        }

        if (_firstDynamicSourceImport is { } keyword)
            throw UnsupportedSourceImport(Path, keyword);

        void Reject(string specifier, int line) =>
            throw new NotSupportedException(
                $"Module Error at {Path}:{line}: Loading '{specifier}' with import attributes is not supported at runtime. " +
                "Use --noEmit for type checking or --emitDeclarationOnly for declarations.");
    }

    /// <summary>Source tokens retained with this parse, empty for synthetic modules.</summary>
    public IReadOnlyList<Token> Tokens { get; set; } = [];

    /// <summary>File and line directives retained from this source's lexer.</summary>
    public TypeScriptPragmas Pragmas { get; set; } = TypeScriptPragmas.Empty;

    /// <summary>
    /// Recoverable syntax diagnostics produced while parsing this module. Empty during
    /// normal product loading, which remains fail-fast; conformance and editor-style
    /// callers can opt into retaining the partial AST and these diagnostics.
    /// </summary>
    public List<Diagnostic> ParseDiagnostics { get; } = [];

    /// <summary>Whether parser recovery stopped at its diagnostic limit.</summary>
    public bool HitParseErrorLimit { get; set; }

    /// <summary>
    /// True for a synthetic module created from <c>declare module "name"</c>.
    /// Declarations inside these modules are implicitly exported by TypeScript.
    /// </summary>
    public bool IsAmbientModule { get; set; }

    /// <summary>
    /// The text this module was parsed from, together with its line index, content checksum, and
    /// the source spans of <see cref="Statements"/>.
    /// </summary>
    /// <remarks>
    /// Null for modules that have no text of their own — built-in and <c>dotnet:</c> interop
    /// modules — and for callers that parsed without retaining the source. Consumers that need a
    /// position must handle its absence rather than assume every module is source-backed.
    /// </remarks>
    public SourceDocument? Document { get; set; }

    /// <summary>
    /// Direct dependencies of this module (modules it imports).
    /// </summary>
    public List<ParsedModule> Dependencies { get; } = [];

    /// <summary>
    /// Executable counterparts of declaration dependencies. TypeScript resolves a package
    /// import through its <c>types</c> entry for checking while Node resolves the same
    /// specifier through <c>import</c>/<c>require</c> for execution.
    /// </summary>
    public List<ParsedModule> RuntimeDependencies { get; } = [];

    /// <summary>
    /// Named exports from this module (name -> type).
    /// Populated during type checking.
    /// </summary>
    public Dictionary<string, TypeInfo> ExportedTypes { get; } = [];

    /// <summary>
    /// Checker binding identities for named value exports. These preserve declaration provenance
    /// through imports and re-exports for editor features; runtime export behavior remains in
    /// <see cref="ExportedValues"/>.
    /// </summary>
    public Dictionary<string, BindingSymbol> ExportedValueBindings { get; } = [];

    /// <summary>
    /// Checker binding identities for named type exports. TypeScript's type and value facets are
    /// tracked independently because declarations such as classes and enums participate in both.
    /// </summary>
    public Dictionary<string, BindingSymbol> ExportedTypeBindings { get; } = [];

    /// <summary>
    /// Named exports from this module (name -> runtime value).
    /// Populated during interpretation.
    /// </summary>
    public Dictionary<string, object?> ExportedValues { get; } = [];

    /// <summary>
    /// Default export type, if any.
    /// Populated during type checking.
    /// </summary>
    public TypeInfo? DefaultExportType { get; set; }

    /// <summary>Binding provenance for the default export's value facet, when source-backed.</summary>
    public BindingSymbol? DefaultValueBinding { get; set; }

    /// <summary>Binding provenance for the default export's type facet, when source-backed.</summary>
    public BindingSymbol? DefaultTypeBinding { get; set; }

    /// <summary>
    /// Default export value, if any.
    /// Populated during interpretation.
    /// </summary>
    public object? DefaultExportValue { get; set; }

    /// <summary>
    /// True if module uses 'export = value' syntax (CommonJS-style).
    /// When true, the module has a single export assignment instead of named exports.
    /// </summary>
    public bool HasExportAssignment { get; set; }

    /// <summary>
    /// Type of the export assignment value (for type checker).
    /// Only set when HasExportAssignment is true.
    /// </summary>
    public TypeInfo? ExportAssignmentType { get; set; }

    /// <summary>
    /// Runtime value of export assignment (for interpreter).
    /// Only set when HasExportAssignment is true.
    /// </summary>
    public object? ExportAssignmentValue { get; set; }

    /// <summary>
    /// Whether the module has been executed (for interpreter).
    /// </summary>
    public bool IsExecuted { get; set; }

    /// <summary>
    /// True when the module was discovered only through a literal dynamic import
    /// and is compiled for on-demand initialization rather than the entry graph.
    /// </summary>
    public bool IsDynamicImportOnly { get; set; }

    /// <summary>
    /// Whether the module has been type-checked.
    /// </summary>
    public bool IsTypeChecked { get; set; }

    /// <summary>
    /// Whether this is a built-in module (fs, path, os, etc.).
    /// Built-in modules are not loaded from files.
    /// </summary>
    public bool IsBuiltIn { get; set; }

    /// <summary>True for a <c>.d.ts</c>/<c>.d.mts</c>/<c>.d.cts</c> input.</summary>
    public bool IsDeclarationFile { get; set; }

    /// <summary>
    /// Whether diagnostics inside this declaration file belong to the user's root program.
    /// Dependency and library declarations remain trusted inputs; explicit roots can opt into the
    /// same authoritative diagnostic pass as ordinary source files.
    /// </summary>
    public bool ReportDeclarationDiagnostics { get; set; }

    /// <summary>
    /// True for an embedded TypeScript <c>lib.*.d.ts</c>. These files are trusted
    /// compiler inputs and never emitted or executed.
    /// </summary>
    public bool IsDefaultLibrary { get; set; }

    /// <summary>Whether this file carries <c>/// &lt;reference no-default-lib="true"/&gt;</c>.</summary>
    public bool NoDefaultLib { get; set; }

    /// <summary>
    /// For <c>dotnet:</c>-scheme modules only: exported names mapped to their resolved CLR
    /// types. Null for every other module kind. Populated incrementally by
    /// <see cref="DotNetImports.EnsureImports"/> as import statements naming this module are
    /// discovered — the export surface of a <c>dotnet:</c> namespace module is defined by what
    /// programs import from it, not by enumerating the namespace.
    /// </summary>
    public Dictionary<string, Type>? DotNetExports { get; set; }

    /// <summary>True if this is a synthesized <c>dotnet:</c>-scheme interop module.</summary>
    public bool IsDotNetModule => DotNetExports != null;

    /// <summary>
    /// For a <c>dotnet-extensions:</c> virtual module, the public static container whose
    /// extension methods the importing source module activates.
    /// </summary>
    public Type? DotNetExtensionContainer { get; set; }

    /// <summary>Extension containers activated only within this source module.</summary>
    public List<Type> DotNetExtensionTypes { get; } = [];

    public bool IsDotNetExtensionModule => DotNetExtensionContainer != null;

    /// <summary>
    /// True if file has no import/export statements (is a "script" file).
    /// Scripts share global scope; modules have isolated scope.
    /// </summary>
    public bool IsScript { get; set; }

    /// <summary>
    /// True if file is a CommonJS module (uses require/module.exports semantics).
    /// Determined by <see cref="CommonJsDetector"/> at load time.
    /// </summary>
    public bool IsCommonJs { get; set; }

    /// <summary>
    /// Triple-slash path references from this file.
    /// Only applicable for script files.
    /// </summary>
    public List<TripleSlashDirective> PathReferences { get; set; } = [];

    /// <summary>
    /// Type-only references excluded from the executable dependency graph.
    /// Referenced scripts contribute global declarations. Referenced modules keep isolated scope.
    /// </summary>
    public List<ParsedModule> ReferencedScripts { get; set; } = [];

    /// <summary>
    /// The executable files among <see cref="ReferencedScripts"/> that a triple-slash path reference
    /// names. A worker runs them. It does not run a module that is loaded for its types alone.
    /// </summary>
    public List<ParsedModule> PathReferencedScripts { get; } = [];

    /// <summary>
    /// Module augmentations declared in this file (declare module 'path' { ... }).
    /// Key: the module path, or a canonical key for patterns and attributed declarations.
    /// Value: list of member statements from the augmentation block.
    /// </summary>
    public Dictionary<string, List<Stmt>> ModuleAugmentations { get; } = [];

    /// <summary>
    /// Global augmentation declarations in this file (declare global { ... }).
    /// Contains statements to merge into the global scope.
    /// </summary>
    public List<Stmt> GlobalAugmentations { get; } = [];

    /// <summary>
    /// Ambient module declarations (for packages without source).
    /// Ordinary module specifiers (e.g., 'lodash') are keyed by name. Patterns and
    /// attributed declarations use <see cref="ModuleResolver.AmbientModuleKey"/>.
    /// These provide type information for external packages.
    /// </summary>
    public Dictionary<string, List<Stmt>> AmbientModules { get; } = [];

    /// <summary>
    /// Reverse reference - which modules augment this one.
    /// Populated during type checking when augmentations are applied.
    /// </summary>
    public List<ParsedModule> AugmentedBy { get; } = [];

    public ParsedModule(string path, List<Stmt> statements)
        : this(path, statements, SourceImportFinder.Find(statements))
    {
    }

    // The parser already found nested import.source calls while reading the
    // module. Only callers supplying a bare AST need the extra traversal.
    internal ParsedModule(string path, List<Stmt> statements, Token? firstDynamicSourceImport)
    {
        Path = path;
        ModuleName = System.IO.Path.GetFileNameWithoutExtension(path);
        Statements = statements;
        _firstDynamicSourceImport = firstDynamicSourceImport;
    }

    private sealed class SourceImportFinder : AstVisitorBase
    {
        private Token? _keyword;

        internal static Token? Find(List<Stmt> statements)
        {
            if (statements.Count == 0) return null;
            var finder = new SourceImportFinder();
            foreach (var statement in statements)
            {
                finder.Visit(statement);
                if (finder._keyword is not null) break;
            }
            return finder._keyword;
        }

        protected override void VisitDynamicImport(Expr.DynamicImport expr)
        {
            if (!expr.IsSourcePhase)
            {
                base.VisitDynamicImport(expr);
                return;
            }
            _keyword = expr.Keyword;
            ShouldContinue = false;
        }
    }

    public override string ToString() => $"Module({ModuleName})";
}
