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
    private static bool InfersAmbientConstant(Stmt.Var variable) =>
        variable is { IsAmbientConst: true, TypeAnnotation: null, TypeAnnotationNode: null, AmbientInitializer: not null };

    /// <summary>Resolves the annotation of a variable, or the type an ambient const's initializer gives it.</summary>
    private TypeInfo? ResolveVariableType(Stmt.Var variable)
    {
        TypeInfo? inferred = InfersAmbientConstant(variable) &&
            variable.AmbientInitializer is Expr.Literal or Expr.Get or Expr.GetIndex { Index: Expr.Literal } &&
            !StartsAtLaterNamespace(variable.AmbientInitializer)
            ? CheckExpr(variable.AmbientInitializer)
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
    /// Registers what an ambient const of a global augmentation can name before its declaration. The
    /// block's interfaces are not registered: they merge with the global ones when they are checked.
    /// </summary>
    private void PreRegisterAmbientInitializerRoots(IEnumerable<Stmt> members)
    {
        foreach (Stmt member in members)
        {
            switch (member is Stmt.Export { Declaration: { } declaration } ? declaration : member)
            {
                case Stmt.Enum @enum:
                    RegisterTypeDeclaration(@enum.Name, mergeWithLocal: true);
                    PreRegisterEnum(@enum);
                    break;
                case Stmt.Namespace @namespace:
                    RegisterTypeDeclaration(@namespace.Name, mergeWithLocal: true);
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
