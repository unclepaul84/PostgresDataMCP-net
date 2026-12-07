using System.Globalization;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace PostgresDataMCP.Helpers;

public static class PostgresTypes
{
    private static readonly Dictionary<string, NpgsqlDbType> Types = new(StringComparer.Ordinal)
    {
        ["int2"] = NpgsqlDbType.Smallint, ["int4"] = NpgsqlDbType.Integer, ["int8"] = NpgsqlDbType.Bigint,
        ["numeric"] = NpgsqlDbType.Numeric, ["float4"] = NpgsqlDbType.Real, ["float8"] = NpgsqlDbType.Double,
        ["bool"] = NpgsqlDbType.Boolean, ["text"] = NpgsqlDbType.Text, ["varchar"] = NpgsqlDbType.Varchar,
        ["bpchar"] = NpgsqlDbType.Char, ["name"] = NpgsqlDbType.Name, ["uuid"] = NpgsqlDbType.Uuid,
        ["date"] = NpgsqlDbType.Date, ["time"] = NpgsqlDbType.Time, ["timestamp"] = NpgsqlDbType.Timestamp,
        ["timestamptz"] = NpgsqlDbType.TimestampTz, ["interval"] = NpgsqlDbType.Interval,
        ["json"] = NpgsqlDbType.Json, ["jsonb"] = NpgsqlDbType.Jsonb, ["bytea"] = NpgsqlDbType.Bytea
    };

    public static bool IsSupported(string type) => Types.ContainsKey(type)
        || type.StartsWith('_') && Types.ContainsKey(type[1..]);

    public static void Validate(string type, string field)
    {
        if (!IsSupported(type)) throw new InvalidOperationException($"Unsupported PostgreSQL type '{type}' on '{field}'.");
    }

    public static NpgsqlParameter Parameter(string name, string type, object? value)
    {
        var dbType = type.StartsWith('_') ? NpgsqlDbType.Array | Types[type[1..]] : Types[type];
        return new NpgsqlParameter(name, dbType) { Value = value ?? DBNull.Value };
    }

    public static object? ConvertValue(JsonElement value, string type)
    {
        if (value.ValueKind == JsonValueKind.Null) return null;
        try
        {
            if (type.StartsWith('_'))
            {
                if (value.ValueKind != JsonValueKind.Array) throw new FormatException("Expected a JSON array.");
                var elements = value.EnumerateArray().Select(v => ConvertValue(v, type[1..])).ToArray();
                var elementType = ClrType(type[1..]);
                if (elementType.IsValueType && elements.Any(v => v is null))
                    elementType = typeof(Nullable<>).MakeGenericType(elementType);
                var array = Array.CreateInstance(elementType, elements.Length);
                for (var i = 0; i < elements.Length; i++) array.SetValue(elements[i], i);
                return array;
            }
            var text = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
            return type switch
            {
                "int2" => short.Parse(text, CultureInfo.InvariantCulture),
                "int4" => int.Parse(text, CultureInfo.InvariantCulture),
                "int8" => long.Parse(text, CultureInfo.InvariantCulture),
                "numeric" => decimal.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture),
                "float4" => float.Parse(text, CultureInfo.InvariantCulture),
                "float8" => double.Parse(text, CultureInfo.InvariantCulture),
                "bool" => bool.Parse(text),
                "uuid" => Guid.Parse(text),
                "date" => DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                "time" => TimeOnly.Parse(text, CultureInfo.InvariantCulture),
                "timestamp" => ParseTimestamp(text, false),
                "timestamptz" => ParseTimestamp(text, true),
                "interval" => TimeSpan.Parse(text, CultureInfo.InvariantCulture),
                "bytea" => System.Convert.FromBase64String(text),
                "json" or "jsonb" => value.GetRawText(),
                "text" or "varchar" or "bpchar" or "name" when value.ValueKind == JsonValueKind.String => text,
                _ => throw new FormatException($"Invalid JSON value for PostgreSQL {type}.")
            };
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or JsonException or InvalidOperationException)
        {
            throw new ArgumentException($"Invalid value for PostgreSQL {type}: {ex.Message}", ex);
        }
    }

    public static object? ConvertText(string value, string type)
    {
        if (type.StartsWith('_') || type is "json" or "jsonb")
        {
            using var json = JsonDocument.Parse(value);
            return ConvertValue(json.RootElement, type);
        }
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(value));
        return ConvertValue(doc.RootElement, type);
    }

    private static DateTime ParseTimestamp(string value, bool withTimezone)
    {
        if (withTimezone)
        {
            string[] formats =
            [
                "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", "yyyy-MM-dd'T'HH:mm:sszzz",
                "yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", "yyyy-MM-dd HH:mm:sszzz",
                "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", "yyyy-MM-dd'T'HH:mm:ss'Z'",
                "yyyy-MM-dd HH:mm:ss.FFFFFFF'Z'", "yyyy-MM-dd HH:mm:ss'Z'"
            ];
            if (DateTimeOffset.TryParseExact(value, formats, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var timestamp))
                return timestamp.UtcDateTime;
            throw new FormatException("Expected an ISO 8601 timestamp with a timezone offset.");
        }

        string[] localFormats =
        [
            "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", "yyyy-MM-dd'T'HH:mm:ss",
            "yyyy-MM-dd HH:mm:ss.FFFFFFF", "yyyy-MM-dd HH:mm:ss"
        ];
        if (DateTime.TryParseExact(value, localFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var localTimestamp))
            return DateTime.SpecifyKind(localTimestamp, DateTimeKind.Unspecified);
        throw new FormatException("Expected an ISO 8601 timestamp without a timezone offset.");
    }

    private static Type ClrType(string type) => type switch
    {
        "int2" => typeof(short), "int4" => typeof(int), "int8" => typeof(long),
        "numeric" => typeof(decimal), "float4" => typeof(float), "float8" => typeof(double),
        "bool" => typeof(bool), "uuid" => typeof(Guid), "date" => typeof(DateOnly),
        "time" => typeof(TimeOnly), "timestamp" or "timestamptz" => typeof(DateTime),
        "interval" => typeof(TimeSpan), "bytea" => typeof(byte[]), _ => typeof(string)
    };
}
