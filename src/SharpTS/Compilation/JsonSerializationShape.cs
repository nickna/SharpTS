using System.Globalization;
using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

/// <summary>
/// Closed, immutable description of the statically known JSON portion of a
/// value. Unknown leaves remain generic; record keys and array element shapes
/// let the emitted runtime bypass dynamic object traversal after a complete
/// side-effect-free guard succeeds.
/// </summary>
internal abstract record JsonSerializationShape
{
    internal sealed record Generic : JsonSerializationShape;
    internal sealed record Number : JsonSerializationShape;
    internal sealed record String : JsonSerializationShape;
    internal sealed record Boolean : JsonSerializationShape;
    internal sealed record Array(JsonSerializationShape Element) : JsonSerializationShape;
    internal sealed record Record(IReadOnlyList<(string Key, JsonSerializationShape Value)> Fields)
        : JsonSerializationShape;
}

internal static class JsonSerializationShapeAnalyzer
{
    private const int MaxStaticDepth = 32;

    // This projection is used only behind exact-carrier read guards. It must not
    // teach JSON serialization that an interface describes all runtime own keys.
    internal static bool TryMatchCompactInterface(
        TypeInfo.Interface type,
        IEnumerable<JsonSerializationShape.Record> candidates,
        out JsonSerializationShape.Record shape)
    {
        shape = null!;
        var members = new Dictionary<string, TypeInfo>(StringComparer.Ordinal);
        var active = new HashSet<TypeInfo>(ReferenceEqualityComparer.Instance);
        if (!Collect(type, 0) || members.Count is < 1 or > 4) return false;
        foreach (var candidate in candidates)
        {
            if (candidate.Fields.Count != members.Count) continue;
            bool match = true;
            foreach (var (key, value) in candidate.Fields)
            {
                if (!members.TryGetValue(key, out var member)) { match = false; break; }
                var analyzed = Analyze(member, active, 0);
                // A literal's open reference slot still returns its original value;
                // the exact carrier guard does not assert the interface's array type.
                if (!IsClosed(analyzed) || (value is not JsonSerializationShape.Generic &&
                    !(value is JsonSerializationShape.Array && analyzed is JsonSerializationShape.Array) &&
                    Fingerprint(analyzed) != Fingerprint(value)))
                { match = false; break; }
            }
            if (match) { shape = candidate; return true; }
        }
        return false;

        bool Collect(TypeInfo.Interface current, int depth)
        {
            if (depth >= MaxStaticDepth || !active.Add(current) ||
                current.HasIndexSignature || current.IsCallable || current.IsConstructable ||
                current.OptionalMembers.Count != 0 || current.MethodMembers is { Count: > 0 })
                return false;
            foreach (var (name, member) in current.Members)
            {
                if (members.TryGetValue(name, out var prior) && !Equals(prior, member)) return false;
                members[name] = member;
            }
            if (members.Count > 4) return false;
            if (current.Extends != null)
                foreach (var parent in current.Extends)
                    if (!Collect(parent, depth + 1)) return false;
            active.Remove(current);
            return true;
        }
    }

    public static bool TryAnalyze(TypeInfo? type, out JsonSerializationShape shape)
    {
        var active = new HashSet<TypeInfo>(ReferenceEqualityComparer.Instance);
        shape = Analyze(type, active, 0);
        return shape is JsonSerializationShape.Record or JsonSerializationShape.Array;
    }

    public static bool TryAnalyzeObjectLiteral(
        Expr.ObjectLiteral literal,
        TypeMap? typeMap,
        out JsonSerializationShape.Record shape)
    {
        var fields = new List<(string Key, JsonSerializationShape Value)>(literal.Properties.Count);
        var active = new HashSet<TypeInfo>(ReferenceEqualityComparer.Instance);
        foreach (var property in literal.Properties)
        {
            if (typeMap?.IsUndefinedReachableReturn(property.Value) == true ||
                property.IsSpread || property.IsPrototypeSetter || property.Kind is not Expr.ObjectPropertyKind.Value ||
                property.Key is Expr.ComputedKey)
            {
                shape = null!;
                return false;
            }

            string key = property.Key switch
            {
                Expr.IdentifierKey identifier => identifier.Name.Lexeme,
                Expr.LiteralKey literalKey when literalKey.Literal.Type == TokenType.STRING
                    => (string)literalKey.Literal.Literal!,
                Expr.LiteralKey literalKey when literalKey.Literal.Type == TokenType.NUMBER
                    => Convert.ToString(literalKey.Literal.Literal, CultureInfo.InvariantCulture)!,
                _ => ""
            };
            if (key.Length == 0 || key == "toJSON" || IsArrayIndex(key))
            {
                shape = null!;
                return false;
            }

            fields.Add((key, Analyze(typeMap?.Get(property.Value), active, 1)));
        }

        shape = new JsonSerializationShape.Record(fields);
        return true;
    }

    /// <summary>
    /// Uses a literal's contextual record type when available, preventing recursive
    /// initializers from producing a new fingerprint at every expansion depth.
    /// </summary>
    public static bool TryAnalyzeCompactObjectLiteral(
        Expr.ObjectLiteral literal,
        TypeMap? typeMap,
        out JsonSerializationShape.Record shape)
    {
        if (literal.Properties.Any(property => typeMap?.IsUndefinedReachableReturn(property.Value) == true))
        {
            shape = null!;
            return false;
        }
        if (typeMap?.Get(literal) is TypeInfo.Record contextualRecord &&
            TryAnalyze(contextualRecord, out var contextual) &&
            contextual is JsonSerializationShape.Record contextualShape &&
            KeysMatch(literal, contextualShape))
        {
            shape = contextualShape;
            return true;
        }

        return TryAnalyzeObjectLiteral(literal, typeMap, out shape);
    }

    public static bool TryAnalyzeCompactObjectLiteral(
        Expr.ObjectLiteral literal,
        TypeMap? typeMap,
        IEnumerable<JsonSerializationShape.Record> canonicalShapes,
        out JsonSerializationShape.Record shape,
        GuardedNumericLoopBounds? numericBounds = null)
    {
        if (!TryAnalyzeCompactObjectLiteral(literal, typeMap, out var inferred))
        {
            // A companion can prove stronger representations than the shared TypeMap.
            // Use an existing carrier only if every initializer fits its actual slot;
            // contextual field annotations alone cannot justify coercing a guest value.
            if (numericBounds != null)
            {
                foreach (var candidate in canonicalShapes)
                {
                    if (KeysMatch(literal, candidate) && candidate.Fields
                        .Select((field, i) => numericBounds.FitsRecordField(literal.Properties[i].Value, field.Value))
                        .All(fits => fits))
                    {
                        shape = candidate;
                        return true;
                    }
                }
            }
            shape = null!;
            return false;
        }

        foreach (var candidate in canonicalShapes)
        {
            if (MatchesRecursiveCanonicalShape(literal, typeMap, inferred, candidate))
            {
                shape = candidate;
                return true;
            }
        }
        shape = inferred;
        return true;
    }

    private static bool MatchesRecursiveCanonicalShape(
        Expr.ObjectLiteral literal,
        TypeMap? typeMap,
        JsonSerializationShape.Record inferred,
        JsonSerializationShape.Record candidate)
    {
        if (!KeysMatch(literal, candidate) || inferred.Fields.Count != candidate.Fields.Count)
            return false;
        string candidateFingerprint = Fingerprint(candidate);
        bool usedRecursiveEdge = false;
        for (int index = 0; index < candidate.Fields.Count; index++)
        {
            if (Fingerprint(inferred.Fields[index].Value) ==
                Fingerprint(candidate.Fields[index].Value))
                continue;
            if (candidate.Fields[index].Value is not JsonSerializationShape.Generic)
                return false;
            TypeInfo? valueType = typeMap?.Get(literal.Properties[index].Value);
            if (IsNullishOnly(valueType))
            {
                usedRecursiveEdge = true;
                continue;
            }
            if (!TryGetRecordShape(valueType, out var valueShape) ||
                Fingerprint(valueShape) != candidateFingerprint)
                return false;
            usedRecursiveEdge = true;
        }
        return usedRecursiveEdge || Fingerprint(inferred) == candidateFingerprint;
    }

    internal static bool IsNullishOnly(TypeInfo? type) => type switch
    {
        TypeInfo.Null or TypeInfo.Undefined => true,
        TypeInfo.Union union => union.FlattenedTypes.All(member =>
            member is TypeInfo.Null or TypeInfo.Undefined),
        _ => false
    };

    internal static bool TryGetRecordShape(
        TypeInfo? type, out JsonSerializationShape.Record shape)
    {
        TypeInfo.Record? record = type as TypeInfo.Record;
        if (type is TypeInfo.Union union)
        {
            var nonNullish = union.FlattenedTypes
                .Where(member => member is not TypeInfo.Null and not TypeInfo.Undefined)
                .ToArray();
            if (nonNullish.Length == 1 && nonNullish[0] is TypeInfo.Record unionRecord)
                record = unionRecord;
        }
        if (record is not null && TryAnalyze(record, out var analyzed) &&
            analyzed is JsonSerializationShape.Record recordShape)
        {
            shape = recordShape;
            return true;
        }
        shape = null!;
        return false;
    }

    private static bool KeysMatch(
        Expr.ObjectLiteral literal, JsonSerializationShape.Record shape)
    {
        if (literal.Properties.Count != shape.Fields.Count)
            return false;
        for (int index = 0; index < literal.Properties.Count; index++)
        {
            var property = literal.Properties[index];
            if (property.IsSpread || property.IsPrototypeSetter || property.Kind is not Expr.ObjectPropertyKind.Value ||
                property.Key is Expr.ComputedKey)
                return false;
            string key = property.Key switch
            {
                Expr.IdentifierKey identifier => identifier.Name.Lexeme,
                Expr.LiteralKey literalKey when literalKey.Literal.Type == TokenType.STRING
                    => (string)literalKey.Literal.Literal!,
                Expr.LiteralKey literalKey when literalKey.Literal.Type == TokenType.NUMBER
                    => Convert.ToString(literalKey.Literal.Literal, CultureInfo.InvariantCulture)!,
                _ => ""
            };
            if (key != shape.Fields[index].Key)
                return false;
        }
        return true;
    }

    public static string Fingerprint(JsonSerializationShape shape)
    {
        var builder = new System.Text.StringBuilder();
        AppendFingerprint(builder, shape);
        return builder.ToString();
    }

    public static bool IsClosed(JsonSerializationShape shape) => shape switch
    {
        JsonSerializationShape.Generic => false,
        JsonSerializationShape.Array array => IsClosed(array.Element),
        JsonSerializationShape.Record record => record.Fields.All(field => IsClosed(field.Value)),
        _ => true
    };

    private static JsonSerializationShape Analyze(
        TypeInfo? type,
        HashSet<TypeInfo> active,
        int depth)
    {
        if (type is null || depth >= MaxStaticDepth)
            return new JsonSerializationShape.Generic();

        return type switch
        {
            TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER } or TypeInfo.NumberLiteral
                => new JsonSerializationShape.Number(),
            TypeInfo.String or TypeInfo.StringLiteral
                => new JsonSerializationShape.String(),
            TypeInfo.Primitive { Type: TokenType.TYPE_BOOLEAN } or TypeInfo.BooleanLiteral
                => new JsonSerializationShape.Boolean(),
            TypeInfo.Array array => AnalyzeArray(array, active, depth),
            TypeInfo.Record record => AnalyzeRecord(record, active, depth),
            _ => new JsonSerializationShape.Generic()
        };
    }

    private static JsonSerializationShape AnalyzeArray(
        TypeInfo.Array array,
        HashSet<TypeInfo> active,
        int depth)
    {
        if (!active.Add(array)) return new JsonSerializationShape.Generic();
        try
        {
            return new JsonSerializationShape.Array(
                Analyze(array.ElementType, active, depth + 1));
        }
        finally
        {
            active.Remove(array);
        }
    }

    private static JsonSerializationShape AnalyzeRecord(
        TypeInfo.Record record,
        HashSet<TypeInfo> active,
        int depth)
    {
        if (record.HasIndexSignature || record.IsCallable || record.IsConstructable ||
            !active.Add(record))
            return new JsonSerializationShape.Generic();

        try
        {
            var fields = new List<(string Key, JsonSerializationShape Value)>(record.Fields.Count);
            foreach (var field in record.Fields)
            {
                // An own hook must run through the generic serializer. Canonical
                // array-index keys have spec-defined numeric ordering rather than
                // declaration/insertion ordering, so they are conservatively left
                // out of the constant-order path as well.
                if (field.Key == "toJSON" || IsArrayIndex(field.Key))
                    return new JsonSerializationShape.Generic();

                fields.Add((field.Key, Analyze(field.Value, active, depth + 1)));
            }

            return new JsonSerializationShape.Record(fields);
        }
        finally
        {
            active.Remove(record);
        }
    }

    private static bool IsArrayIndex(string key) =>
        uint.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out uint value) &&
        value != uint.MaxValue &&
        value.ToString(CultureInfo.InvariantCulture) == key;

    private static void AppendFingerprint(
        System.Text.StringBuilder builder,
        JsonSerializationShape shape)
    {
        switch (shape)
        {
            case JsonSerializationShape.Generic:
                builder.Append('g');
                break;
            case JsonSerializationShape.Number:
                builder.Append('n');
                break;
            case JsonSerializationShape.String:
                builder.Append('s');
                break;
            case JsonSerializationShape.Boolean:
                builder.Append('b');
                break;
            case JsonSerializationShape.Array array:
                builder.Append('[');
                AppendFingerprint(builder, array.Element);
                builder.Append(']');
                break;
            case JsonSerializationShape.Record record:
                builder.Append('{');
                foreach (var (key, value) in record.Fields)
                {
                    builder.Append(key.Length).Append(':').Append(key).Append('=');
                    AppendFingerprint(builder, value);
                    builder.Append(';');
                }
                builder.Append('}');
                break;
        }
    }
}
