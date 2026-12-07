using System.Text.Json;
using Npgsql;

namespace PostgresDataMCP.Helpers;

internal static class Sql
{
    public static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";
    public static string Qualified(string schema, string name) => Quote(schema) + "." + Quote(name);

    public static async Task<List<Dictionary<string, object?>>> ReadAsync(NpgsqlCommand command, CancellationToken token)
    {
        var rows = new List<Dictionary<string, object?>>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            var row = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                object? value = await reader.IsDBNullAsync(i, token) ? null : reader.GetValue(i);
                if (value is string json && reader.GetDataTypeName(i) is "json" or "jsonb")
                {
                    value = ParseJson(json);
                }
                else if (value is string[] jsonArray && reader.GetDataTypeName(i) is "json[]" or "jsonb[]")
                    value = jsonArray.Select(json => json is null ? null : (object)ParseJson(json)).ToArray();
                row.Add(reader.GetName(i), value);
            }
            rows.Add(row);
        }
        return rows;
    }

    private static JsonElement ParseJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}
