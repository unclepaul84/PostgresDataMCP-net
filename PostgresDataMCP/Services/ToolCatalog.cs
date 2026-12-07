using System.Text.Json;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using PostgresDataMCP.Helpers;
using PostgresDataMCP.Models;

namespace PostgresDataMCP.Services;

internal sealed record GeneratedTool(Tool Tool, TableSchema? Table, RoutineSchema? Routine, string Action);

internal sealed class ToolCatalog
{
    public string Instructions { get; }
    public IReadOnlyList<GeneratedTool> Tools { get; }

    public ToolCatalog(SchemaSnapshot snapshot, PostgresDataMcpOptions options, ILogger logger)
    {
        CommentAnnotations Parse(string comment, CommentObject target, string subject)
        {
            var result = CommentDsl.Parse(comment, target, options.StrictComments, options.MaxCommentLength);
            foreach (var warning in result.Warnings) logger.LogWarning("Comment on {Object}: {Warning}", subject, warning);
            return result;
        }
        var schemaComment = Parse(snapshot.Comment, CommentObject.Schema, options.Schema);
        Instructions = schemaComment.Get("instructions") ?? schemaComment.Description;
        var tools = new List<GeneratedTool>();
        var candidates = new HashSet<string>(StringComparer.Ordinal);
        bool Include(string name, string objectName, string action, bool isRoutine, string? signatureId, bool write)
        {
            if (!candidates.Add(name))
                throw new InvalidOperationException($"Duplicate MCP tool name '{name}'.");
            var reason = options.Policy.ExclusionReason(name, objectName, action, isRoutine, signatureId, write, options.EnableWrites);
            if (reason is null)
            {
                logger.LogInformation("Registered MCP tool {Tool}", name);
                return true;
            }
            logger.LogInformation("Excluded MCP tool {Tool}: {Reason}", name, reason);
            return false;
        }
        foreach (var table in snapshot.Tables)
        {
            var annotations = Parse(table.Comment, CommentObject.Table, table.Name);
            var columns = table.Columns.ToDictionary(c => c.Name,
                c => Parse(c.Comment, CommentObject.Column, table.Name + "." + c.Name), StringComparer.Ordinal);
            foreach (var action in new[] { "query", "get", "insert", "update", "delete" })
            {
                var name = ToolNames.Create(options.ToolPrefix, (annotations.Get("name") ?? table.Name) + "_" + action);
                var isRead = action is "query" or "get";
                if (!Include(name, table.Name, action, false, null, !isRead)) continue;
                var properties = new Dictionary<string, object>(StringComparer.Ordinal);
                var required = new List<string>();
                foreach (var column in table.Columns)
                {
                    var include = action switch
                    {
                        "query" => true,
                        "get" or "delete" => column.PrimaryKeyOrder > 0,
                        "insert" => !column.IsGenerated && !column.IsIdentityAlways,
                        "update" => column.PrimaryKeyOrder > 0 || !column.IsGenerated && !column.IsIdentityAlways,
                        _ => false
                    };
                    if (!include) continue;
                    if (action == "query" && new[] { "filters", "order_by", "order_dir", "limit", "offset" }.Contains(column.Name))
                        throw new InvalidOperationException($"Column '{table.Name}.{column.Name}' conflicts with a query input name.");
                    properties.Add(column.Name, TypeSchema(column.DataType, column.IsNullable == "YES", columns[column.Name]));
                    if ((action is "get" or "delete" or "update" && column.PrimaryKeyOrder > 0)
                        || action == "insert" && column.IsNullable == "NO" && !column.HasDefault && !column.IsIdentity)
                        required.Add(column.Name);
                }
                if (action == "query")
                {
                    properties.Add("filters", new { type = "array", items = new
                    {
                        type = "object",
                        properties = new Dictionary<string, object>
                        {
                            ["field"] = new { type = "string", @enum = table.Columns.Select(c => c.Name).ToArray() },
                            ["operator"] = new { type = "string", @enum = new[] { "=", ">", "<", ">=", "<=", "<>", "LIKE" } },
                            ["value"] = new { }
                        },
                        required = new[] { "field", "operator", "value" },
                        additionalProperties = false
                    } });
                    properties.Add("order_by", new { type = "string", @enum = table.Columns.Select(c => c.Name).ToArray() });
                    properties.Add("order_dir", new { type = "string", @enum = new[] { "ASC", "DESC" } });
                    properties.Add("limit", new { type = "integer", minimum = 0, maximum = options.MaxRows });
                    properties.Add("offset", new { type = "integer", minimum = 0 });
                }
                var description = annotations.Get(action + ".description") ?? annotations.Get("description")
                    ?? (annotations.Description.Length != 0 ? annotations.Description : $"{action} rows of table {table.Name}.");
                var examples = annotations.GetAll(action + ".example");
                if (examples.Count != 0) description += " Examples: " + string.Join("; ", examples);
                description = CommentDsl.Sanitize(description, options.MaxCommentLength);
                tools.Add(new GeneratedTool(new Tool
                {
                    Name = name,
                    Title = annotations.Get(action + ".title"),
                    Description = description,
                    InputSchema = ObjectSchema(properties, required, action == "update"
                        ? table.Columns.Where(c => c.PrimaryKeyOrder == 0 && !c.IsGenerated && !c.IsIdentityAlways).Select(c => c.Name).ToArray()
                        : null),
                    Annotations = new ToolAnnotations
                    {
                        ReadOnlyHint = isRead,
                        DestructiveHint = action is "update" or "delete",
                        IdempotentHint = action is "query" or "get" or "update" or "delete"
                    }
                }, table, null, action));
            }
        }
        foreach (var routine in snapshot.Routines)
        {
            var annotations = Parse(routine.Comment, CommentObject.Routine, routine.Name);
            var overloaded = snapshot.Routines.Count(r => r.Name == routine.Name && r.Kind == routine.Kind) > 1;
            var defaultName = (routine.Kind == "p" ? "sp_" : "fn_") + routine.Name;
            var name = ToolNames.Create(options.ToolPrefix, (annotations.Get("name") ?? defaultName)
                + (overloaded ? "_" + routine.SignatureId[..8] : ""));
            var writes = routine.Kind == "p" || annotations.Get("writes") is not null;
            if (!Include(name, routine.Name, "call", true, routine.SignatureId, writes)) continue;
            var properties = new Dictionary<string, object>(StringComparer.Ordinal);
            var required = new List<string>();
            foreach (var arg in routine.Arguments.Where(a => a.Mode is "i" or "b"))
            {
                var description = annotations.Get("param." + arg.Name);
                properties.Add(arg.Name, TypeSchema(arg.DataType, true, null, description));
                if (!arg.HasDefault) required.Add(arg.Name);
            }
            var descriptionText = annotations.Get("description") ?? (annotations.Description.Length != 0
                ? annotations.Description : $"Call {routine.Name}.");
            var examples = annotations.GetAll("example");
            if (examples.Count != 0) descriptionText += " Examples: " + string.Join("; ", examples);
            descriptionText = CommentDsl.Sanitize(descriptionText, options.MaxCommentLength);
            tools.Add(new GeneratedTool(new Tool
            {
                Name = name,
                Title = annotations.Get("title"),
                Description = descriptionText,
                InputSchema = ObjectSchema(properties, required),
                Annotations = new ToolAnnotations
                {
                    ReadOnlyHint = annotations.Get("readonly") is not null || !writes && routine.Volatility is "s" or "i",
                    DestructiveHint = writes
                },
                Meta = new System.Text.Json.Nodes.JsonObject { ["signatureId"] = routine.SignatureId }
            }, null, routine, "call"));
        }
        foreach (var pattern in options.Policy.ExcludedTools)
            if (!candidates.Any(name => ToolPolicy.MatchesTool(pattern, name)))
                logger.LogWarning("Policy tool pattern {Pattern} matched no candidate tool.", pattern);
        Tools = tools.AsReadOnly();
    }

    private static JsonElement ObjectSchema(Dictionary<string, object> properties, List<string> required, string[]? atLeastOne = null)
    {
        var schema = new Dictionary<string, object>
        {
            ["type"] = "object", ["properties"] = properties, ["required"] = required, ["additionalProperties"] = false
        };
        if (atLeastOne is { Length: 0 })
            schema["not"] = new { };
        else if (atLeastOne is not null)
            schema["anyOf"] = atLeastOne.Select(name => new { required = new[] { name } }).ToArray();
        return JsonSerializer.SerializeToElement(schema);
    }

    private static object TypeSchema(string type, bool nullable, CommentAnnotations? annotation, string? description = null)
    {
        var schema = new Dictionary<string, object>();
        var jsonType = type switch
        {
            var array when array.StartsWith('_') => "array",
            "int2" or "int4" or "int8" => "integer",
            "numeric" or "float4" or "float8" => "number",
            "bool" => "boolean",
            "json" or "jsonb" => null,
            _ => "string"
        };
        if (jsonType is not null) schema["type"] = nullable ? new[] { jsonType, "null" } : jsonType;
        if (type.StartsWith('_')) schema["items"] = TypeSchema(type[1..], true, null);
        var format = annotation?.Get("format") ?? type switch
        {
            "uuid" => "uuid", "date" => "date", "time" => "time",
            "timestamp" or "timestamptz" => "date-time", "bytea" => "byte", _ => null
        };
        if (format is not null) schema["format"] = format;
        var text = description ?? annotation?.Get("description") ?? annotation?.Description;
        if (!string.IsNullOrEmpty(text)) schema["description"] = text;
        if (annotation?.Get("enum") is { } choices)
        {
            var values = choices.Split(',').Select(v => MetadataValue(v.Trim(), type)).ToList();
            if (nullable) values.Add(null);
            schema["enum"] = values;
        }
        if (annotation?.GetAll("example") is { Count: > 0 } examples)
            schema["examples"] = examples.Select(v => MetadataValue(v, type)).ToArray();
        return schema;
    }

    private static object? MetadataValue(string value, string type)
    {
        if (type is not ("json" or "jsonb")) return PostgresTypes.ConvertText(value, type);
        using var document = JsonDocument.Parse(value);
        return document.RootElement.Clone();
    }
}
