using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using SharpTS.Runtime.Types;

namespace SharpTS.Runtime;

/// <summary>
/// One-pass JSON parser for interpreter runtime values. The parser writes
/// directly into <see cref="SharpTSArray"/> and <see cref="SharpTSObject"/>
/// nodes instead of materializing a <see cref="JsonDocument"/> DOM first.
/// </summary>
internal static class RuntimeJson
{
    private const int MaxCachedPropertyNames = 64;

    /// <summary>
    /// Optional per-parse records for InternalizeJSONProperty. These remain
    /// separate from the mutable guest objects visited by the reviver.
    /// </summary>
    internal sealed class ParseRecord
    {
        private Dictionary<string, ParseRecord>? _children;
        public object? Value { get; set; }
        public string? Source { get; set; }

        public ParseRecord AddChild(string key) =>
            (_children ??= [])[key] = new ParseRecord();

        public ParseRecord? GetChild(string key) => _children?.GetValueOrDefault(key);
    }

    /// <summary>
    /// Parses JSON text into SharpTS runtime values. Throws
    /// <see cref="JsonException"/> on invalid input.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static object? Parse(string text, ParseRecord? record = null)
    {
        int byteCount = Encoding.UTF8.GetByteCount(text);
        byte[] rented = ArrayPool<byte>.Shared.Rent(Math.Max(byteCount, 1));
        try
        {
            int written = Encoding.UTF8.GetBytes(
                text.AsSpan(), rented.AsSpan(0, byteCount));
            var reader = new Utf8JsonReader(
                rented.AsSpan(0, written),
                isFinalBlock: true,
                state: default);
            if (!reader.Read())
                throw new JsonException("Expected a JSON value.");

            var propertyNames = new List<string>(8);
            object? result = ParseValue(ref reader, propertyNames, record);
            if (reader.Read())
                throw new JsonException("Additional text follows the JSON value.");
            return result;
        }
        finally
        {
            // ArrayPool.Shared has bounded buckets and rejects oversized arrays;
            // the parse never retains workload-sized buffers itself.
            ArrayPool<byte>.Shared.Return(rented, clearArray: false);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static object? ParseValue(
        ref Utf8JsonReader reader,
        List<string> propertyNames,
        ParseRecord? record)
    {
        object? value = reader.TokenType switch
        {
            JsonTokenType.StartObject => ParseObject(ref reader, propertyNames, record),
            JsonTokenType.StartArray => ParseArray(ref reader, propertyNames, record),
            JsonTokenType.String => reader.GetString(),
            JsonTokenType.Number => reader.GetDouble(),
            JsonTokenType.True => true,
            JsonTokenType.False => false,
            JsonTokenType.Null => null,
            _ => throw new JsonException(
                $"Unexpected JSON token {reader.TokenType}.")
        };
        if (record != null)
        {
            record.Value = value;
            // ValueSpan retains escapes and number spelling, but omits quotes.
            record.Source = reader.TokenType switch
            {
                JsonTokenType.String => "\"" + Encoding.UTF8.GetString(reader.ValueSpan) + "\"",
                JsonTokenType.Number => Encoding.UTF8.GetString(reader.ValueSpan),
                JsonTokenType.True => "true",
                JsonTokenType.False => "false",
                JsonTokenType.Null => "null",
                _ => null
            };
        }
        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static SharpTSObject ParseObject(
        ref Utf8JsonReader reader,
        List<string> propertyNames,
        ParseRecord? record)
    {
        var fields = new Dictionary<string, object?>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("Expected a JSON property name.");

            string propertyName = GetCachedPropertyName(
                ref reader, propertyNames);
            if (!reader.Read())
                throw new JsonException("Expected a JSON property value.");

            // Duplicate names overwrite the value but retain the first
            // insertion position, matching JSON.parse and the previous DOM
            // conversion path. "__proto__" remains an ordinary data property.
            fields[propertyName] = ParseValue(ref reader, propertyNames, record?.AddChild(propertyName));
        }

        if (reader.TokenType != JsonTokenType.EndObject)
            throw new JsonException("Unexpected end of JSON object.");
        return new SharpTSObject(fields);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static SharpTSArray ParseArray(
        ref Utf8JsonReader reader,
        List<string> propertyNames,
        ParseRecord? record)
    {
        var result = new SharpTSArray();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            result.Add(ParseValue(ref reader, propertyNames,
                record?.AddChild(result.Length.ToString(System.Globalization.CultureInfo.InvariantCulture))));

        if (reader.TokenType != JsonTokenType.EndArray)
            throw new JsonException("Unexpected end of JSON array.");
        return result;
    }

    private static string GetCachedPropertyName(
        ref Utf8JsonReader reader,
        List<string> propertyNames)
    {
        foreach (string candidate in propertyNames)
        {
            if (reader.ValueTextEquals(candidate))
                return candidate;
        }

        string propertyName = reader.GetString()
            ?? throw new JsonException("A JSON property name was null.");
        if (propertyNames.Count < MaxCachedPropertyNames)
            propertyNames.Add(propertyName);
        return propertyName;
    }
}
