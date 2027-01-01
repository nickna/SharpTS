using System.Runtime.CompilerServices;
using SharpTS.Modules;
using SharpTS.Parsing;
using SharpTS.TypeSystem.Exceptions;

namespace SharpTS.TypeSystem;

/// <summary>
/// Initializers of ambient variables. An ambient const without an annotation takes its type from a
/// literal or an enum member (<c>declare const id = -1;</c>); every other initializer is an error.
/// </summary>
public partial class TypeChecker
{
    /// <summary>
    /// The blocks that declare a namespace, each with its document. A const can name an enum of a block after it.
    /// </summary>
    private readonly ConditionalWeakTable<BindingSymbol, Dictionary<Stmt.Namespace, SourceDocument?>> _namespaceBlocks = new();

    private void RegisterNamespaceBlock(Stmt.Namespace block) =>
        _namespaceBlocks.GetValue(
            RegisterTypeDeclaration(block.Name, mergeWithLocal: true),
            _ => new Dictionary<Stmt.Namespace, SourceDocument?>(ReferenceEqualityComparer.Instance))
            .TryAdd(block, CurrentSourceDocument);

    /// <summary>Several ambient variables in one statement: <c>declare const first = 1, second = 2;</c>.</summary>
    private static bool IsAmbientVariableList(Stmt.Sequence sequence) =>
        sequence.Statements.TrueForAll(part => part is Stmt.Var { IsDeclare: true });

    private static bool InfersAmbientConstant(Stmt.Var variable) =>
        variable is { IsAmbientConst: true, TypeAnnotation: null, TypeAnnotationNode: null, AmbientInitializer: not null };

    /// <summary>Resolves the annotation of a variable, or the type an ambient const's initializer gives it.</summary>
    private TypeInfo? ResolveVariableType(Stmt.Var variable)
    {
        TypeInfo? inferred = InfersAmbientConstant(variable) &&
            variable.AmbientInitializer is Expr.Literal or Expr.Get or Expr.GetIndex { Index: Expr.Literal }
            ? CheckLaterEnumReference(variable.AmbientInitializer) ??
              (StartsAtLaterNamespace(variable.AmbientInitializer) ? null : CheckExpr(variable.AmbientInitializer))
            : null;
        if (AmbientInitializerError(variable) is { } error)
        {
            if (_suppressDiagnostics == 0) throw error;
            inferred = null;
        }
        return inferred ?? ResolveAnnotation(variable.TypeAnnotation, variable.TypeAnnotationNode, variable);
    }

    private TypeCheckException? AmbientInitializerError(Stmt.Var variable)
    {
        if (variable.AmbientInitializer is not { } initializer)
            return null;
        if (!InfersAmbientConstant(variable))
            return new TypeCheckException(
                "Initializers are not allowed in ambient contexts.", variable.Name.Line, tsCode: "TS1039");

        bool allowed = initializer switch
        {
            Expr.Literal literal => literal.Value is not null,
            Expr.Get or Expr.GetIndex { Index: Expr.Literal } => _typeMap.Get(initializer) switch
            {
                // A declaration file can name an enum of a file that is read after it.
                null or TypeInfo.Enum { IsScalar: true } => true,
                TypeInfo.Any => _currentModule is { IsDeclarationFile: true } module && StartsAtImport(module, initializer),
                _ => false
            },
            _ => false
        };
        return allowed ? null : new TypeCheckException(
            "A 'const' initializer in an ambient context must be a string or numeric literal or literal enum reference.",
            variable.Name.Line, tsCode: "TS1254");
    }

    private static string? RootName(Expr reference)
    {
        while (reference is Expr.Get or Expr.GetIndex)
            reference = reference is Expr.Get get ? get.Object : ((Expr.GetIndex)reference).Object;
        return (reference as Expr.Variable)?.Name.Lexeme;
    }

    private static Token[]? EntityName(Expr reference) => reference switch
    {
        Expr.Variable variable => [variable.Name],
        Expr.Get get when EntityName(get.Object) is { } path => [.. path, get.Name],
        Expr.GetIndex { Index: Expr.Literal { Value: string key } } index when EntityName(index.Object) is { } path =>
            [.. path, new Token(TokenType.IDENTIFIER, key, null, path[^1].Line)],
        _ => null
    };

    /// <summary>
    /// Checks a reference to an enum in a namespace block that is not checked yet. Returns null when
    /// the blocks read so far have the enum, or none has it.
    /// </summary>
    private TypeInfo? CheckLaterEnumReference(Expr reference)
    {
        if (EntityName(reference) is not { Length: > 1 } path ||
            _environment.Get(path[0].Lexeme) is not (null or TypeInfo.Namespace) ||
            _environment.GetTypeSymbol(path[0].Lexeme) is not { } root ||
            !_namespaceBlocks.TryGetValue(root, out var rootBlocks))
            return null;

        var blocks = rootBlocks.Select(block => (Block: block.Key, Document: block.Value)).ToList();
        var known = _environment.Get(path[0].Lexeme) as TypeInfo.Namespace;
        for (int i = 1; i < path.Length && blocks.Count > 0; i++)
        {
            string name = path[i].Lexeme;
            TypeInfo? knownMember = known?.GetMember(name);
            if (knownMember is not (null or TypeInfo.Namespace))
                return null;
            var members = blocks.SelectMany(
                block => block.Block.Members,
                (block, member) => (Member: member is Stmt.Export { Declaration: { } inner } ? inner : member, block.Document))
                .ToList();
            var enums = members.Where(m => m.Member is Stmt.Enum @enum && @enum.Name.Lexeme == name)
                .Select(m => (Declaration: (Stmt.Enum)m.Member, m.Document)).ToList();
            if (knownMember is null && enums.Count > 0)
            {
                BindingSymbol? symbol = null;
                foreach (var (declaration, document) in enums)
                    symbol = Bindings.Declare(declaration.Name, document, BindingNamespace.Value, symbol);
                Token? member = i == path.Length - 2 ? path[^1] : null;
                Stmt.Enum declared = enums.Find(e =>
                    e.Declaration.Members.Any(m => m.Name.Lexeme == member?.Lexeme)).Declaration ?? enums[0].Declaration;
                TypeInfo.Enum type = CreateDeclaredEnumType(declared, symbol!);
                TypeInfo result = member is null ? type : CheckGetOnEnum(type, member);
                _typeMap.Set(reference, result);
                return result;
            }
            known = knownMember as TypeInfo.Namespace;
            blocks = members.Where(m => m.Member is Stmt.Namespace nested && nested.Name.Lexeme == name)
                .Select(m => (Block: (Stmt.Namespace)m.Member, m.Document)).ToList();
        }
        return null;
    }

    /// <summary>A namespace has only its name until its own declaration is checked.</summary>
    private bool StartsAtLaterNamespace(Expr reference) =>
        RootName(reference) is { } root && _environment.Get(root) is null &&
        _environment.GetTypeSymbol(root) is not null && _environment.GetTypeBinding(root) is null &&
        _environment.GetTypeAlias(root) is null && _environment.GetGenericTypeAlias(root) is null;

    private static bool StartsAtImport(ParsedModule module, Expr reference)
    {
        return RootName(reference) is { } root && module.Statements.Any(statement => statement switch
        {
            Stmt.Import import => import.DefaultImport?.Lexeme == root || import.NamespaceImport?.Lexeme == root ||
                (import.NamedImports ?? []).Any(name => (name.LocalName ?? name.Imported).Lexeme == root),
            Stmt.ImportRequire require => require.AliasName.Lexeme == root,
            Stmt.ImportAlias alias => alias.AliasName.Lexeme == root,
            _ => false
        });
    }

    /// <summary>
    /// Registers names used by ambient initializers and namespace export lists in a global augmentation.
    /// Register only the symbol for an interface so MergeGlobalInterface can still merge its members.
    /// </summary>
    private void PreRegisterGlobalDeclarationRoots(IEnumerable<Stmt> members)
    {
        foreach (Stmt member in members)
        {
            switch (member is Stmt.Export { Declaration: { } declaration } ? declaration : member)
            {
                case Stmt.Interface itf:
                    RegisterTypeDeclaration(itf.Name, mergeWithLocal: true);
                    break;
                case Stmt.TypeAlias alias:
                    RegisterTypeDeclaration(alias.Name);
                    PreRegisterTypeAlias(alias);
                    break;
                case Stmt.Enum @enum:
                    RegisterTypeDeclaration(@enum.Name, mergeWithLocal: true);
                    PreRegisterEnum(@enum);
                    break;
                case Stmt.Namespace @namespace:
                    RegisterNamespaceBlock(@namespace);
                    break;
            }
        }
    }

    private void DefineAmbientVariable(Stmt.Var variable)
    {
        TypeInfo type = ResolveVariableType(variable) ?? TypeInfo.Any.Shared;
        // Define would hand an enclosing const of the same name, with its widening, to this scope.
        if (InfersAmbientConstant(variable))
            RegisterValueDeclaration(variable.Name, mergeWithLocal: true);
        _environment.Define(variable.Name.Lexeme, type);
        RecordAmbientConstWidening(variable, type);
    }

    /// <summary>Lets a mutable copy of an ambient const widen, as for any other const.</summary>
    private void RecordAmbientConstWidening(Stmt.Var variable, TypeInfo type)
    {
        if (InfersAmbientConstant(variable))
            RecordClassFieldConstWidening(new Stmt.Const(variable.Name, null, variable.AmbientInitializer!), type);
    }

    /// <summary>
    /// Reports wrong ambient initializers of a declaration file, whose statements are otherwise trusted.
    /// </summary>
    private void ReportAmbientInitializers(IEnumerable<Stmt> statements)
    {
        foreach (Stmt statement in statements)
        {
            switch (statement)
            {
                case Stmt.Var variable when AmbientInitializerError(variable) is { } error:
                    RecordTypeError(error);
                    break;
                case Stmt.Export { Declaration: { } declaration }:
                    ReportAmbientInitializers([declaration]);
                    break;
                case Stmt.Sequence sequence:
                    ReportAmbientInitializers(sequence.Statements);
                    break;
                case Stmt.Namespace @namespace:
                    ReportAmbientInitializers(@namespace.Members);
                    break;
                case Stmt.DeclareModule module:
                    ReportAmbientInitializers(module.Members);
                    break;
                case Stmt.DeclareGlobal global:
                    ReportAmbientInitializers(global.Members);
                    break;
            }
        }
    }
}
