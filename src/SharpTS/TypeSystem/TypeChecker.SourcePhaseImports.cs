using System.Collections.Frozen;
using SharpTS.Diagnostics;
using SharpTS.Parsing;
using SharpTS.TypeSystem.Exceptions;

namespace SharpTS.TypeSystem;

public partial class TypeChecker
{
    // Track the declaration identity so local variables with the same spelling
    // and separate type declarations keep their own meaning.
    private HashSet<BindingSymbol>? _sourceImportBindings;

    private bool IsSourceImportBinding(string name) =>
        _sourceImportBindings is not null && _environment.GetValueBinding(name) is { } symbol &&
        _sourceImportBindings.Contains(symbol);

    private void CheckSourceImportWrite(Token name)
    {
        if (IsSourceImportBinding(name.Lexeme))
            throw new TypeCheckException($"Cannot assign to '{name.Lexeme}' because it is an import.",
                name.Line, tsCode: "TS2632");
    }

    // The global declaration describes an uninstantiated module source. Neither
    // form of source import needs to inspect the target module or its exports.
    private TypeInfo GetModuleSourceType(bool reportErrors)
    {
        if (_globalDeclarationEnvironment?.GetTypeBinding("AbstractModuleSource") is { } type)
            return type;

        if (reportErrors)
            ReportMissingSourceImportGlobal("TS2318", "Cannot find global type 'AbstractModuleSource'.");
        return new TypeInfo.Record(FrozenDictionary<string, TypeInfo>.Empty);
    }

    private void ReportMissingSourceImportGlobal(string code, string message)
    {
        // A missing lib declaration is a single program diagnostic, even when
        // several modules use source imports or both forms appear together.
        if (_suppressDiagnostics == 0 && !_diagnostics.Diagnostics.Any(d => d.TsCode == code && d.Message == message))
            _diagnostics.AddError(DiagnosticCode.TypeError, message, tsCode: code);
    }

    private void BindSourcePhaseImport(Stmt.Import import, TypeEnvironment env, bool reportErrors)
    {
        var type = GetModuleSourceType(reportErrors);
        if (import.DefaultImport is not { } name) return;
        env.Define(name.Lexeme, type);
        var binding = BindImportedDeclaration(env, name, BindingNamespace.Value);
        (_sourceImportBindings ??= []).Add(binding);
    }

    private TypeInfo CheckDynamicSourceImport(Expr.DynamicImport import)
    {
        var source = GetModuleSourceType(reportErrors: true);
        if (_hasDefaultLibraries && _globalDeclarationEnvironment?.GetValueBinding("Promise") is null)
        {
            ReportMissingSourceImportGlobal("TS2468", "Cannot find global value 'Promise'.");
            RecordTypeError(new TypeCheckException(
                "A dynamic import call requires the 'Promise' constructor. Include 'ES2015' in your '--lib' option.",
                import.Keyword.Line, tsCode: "TS2712"));
        }

        var path = CheckExpr(import.PathExpression);
        if (!IsCompatible(TypeInfo.String.Shared, path))
            RecordTypeError(new TypeCheckException(
                $"Dynamic import's specifier must be of type 'string', but here has type '{path}'.",
                TryGetExprLine(import.PathExpression) ?? import.Keyword.Line, tsCode: "TS7036"));

        if (import.Options is { } options)
            CheckSourceImportOptions(options, TryGetExprLine(options) ?? import.Keyword.Line);

        return new TypeInfo.Promise(source);
    }

    private void CheckSourceImportOptions(Expr options, int line)
    {
        var expected = _globalDeclarationEnvironment?.GetTypeBinding("ImportCallOptions");
        var actual = CheckExprWithContext(options, expected);
        if (expected is null) return;

        if (options is Expr.ObjectLiteral literal && actual is TypeInfo.Record record)
        {
            if (literal.Properties.Any(property => FreshCallPropertyName(property.Key) == "assert"))
                RecordTypeError(new TypeCheckException(
                    "Import assertions have been replaced by import attributes. Use 'with' instead of 'assert'.",
                    line, tsCode: "TS2880"));
            CheckExcessProperties(record, expected, literal);
        }

        // The optional second argument is ImportCallOptions | undefined.
        // Its optional members still require an object with a compatible shape.
        foreach (var part in actual is TypeInfo.Union union ? union.FlattenedTypes : [actual])
        {
            if (part is TypeInfo.Undefined or TypeInfo.Any or TypeInfo.Never || ReferenceEquals(part, expected))
                continue;
            if (IsPrimitiveType(part) || part is TypeInfo.Function or TypeInfo.GenericFunction)
            {
                RecordTypeError(new TypeCheckException(
                    $"Type '{part}' has no properties in common with type 'ImportCallOptions'.",
                    line, tsCode: "TS2559"));
                return;
            }
            if (!IsCompatible(expected, part) || part is TypeInfo.Array or TypeInfo.Tuple ||
                !ValidImportAttributes(part, "with", "ImportAttributes") ||
                !ValidImportAttributes(part, "assert", "ImportAssertions"))
            {
                RecordTypeError(CreateAssignmentMismatch(expected, part, line));
                return;
            }
        }
    }

    private bool ValidImportAttributes(TypeInfo options, string property, string interfaceName)
    {
        // Attribute bags use a string index signature. Comparing named interface
        // members alone would accept { with: { type: 42 } } vacuously.
        if (GetMemberType(options, property) is not { } bag ||
            _globalDeclarationEnvironment?.GetTypeBinding(interfaceName) is not TypeInfo.Interface { StringIndexType: { } value })
            return true;

        bool Valid(TypeInfo type) => type switch
        {
            TypeInfo.Any or TypeInfo.Never or TypeInfo.Undefined => true,
            TypeInfo.Null => !_strictNullChecks,
            TypeInfo.TypeParameter parameter => ApparentTypeOf(parameter) is { } constraint &&
                constraint is not TypeInfo.TypeParameter && Valid(constraint),
            TypeInfo.Union union => union.FlattenedTypes.All(Valid),
            TypeInfo.Record record => (record.StringIndexType is null || IsCompatible(value, record.StringIndexType)) &&
                record.Fields.Values.All(field => IsCompatible(value, field)),
            TypeInfo.Interface declared => declared.StringIndexType is { } index && IsCompatible(value, index),
            _ => false
        };
        return Valid(bag);
    }
}
