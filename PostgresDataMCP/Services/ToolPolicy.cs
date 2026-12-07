using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PostgresDataMCP.Services;

public sealed class ToolPolicyDocument
{
    public string Version { get; set; } = "";
    public required ToolPolicy Policy { get; set; }

    public static ToolPolicyDocument Parse(string json)
    {
        var result = JsonSerializer.Deserialize<ToolPolicyDocument>(json, new JsonSerializerOptions
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        }) ?? throw new JsonException("Policy document is null.");
        if (result.Version != "1.0" || result.Policy is null)
            throw new JsonException("Policy version must be 1.0 and Policy must be an object.");
        result.Policy.Validate();
        return result;
    }
}

public sealed class ToolPolicy
{
    private static readonly HashSet<string> Actions = new(StringComparer.Ordinal)
        { "query", "get", "insert", "update", "delete" };

    [JsonPropertyName("Excluded_Tables")]
    public List<string> ExcludedTables { get; set; } = [];
    [JsonPropertyName("Excluded_Procs")]
    public List<string> ExcludedProcs { get; set; } = [];
    [JsonPropertyName("Excluded_Tools")]
    public List<string> ExcludedTools { get; set; } = [];
    [JsonPropertyName("Excluded_Actions")]
    public Dictionary<string, List<string>> ExcludedActions { get; set; } = new(StringComparer.Ordinal);
    [JsonPropertyName("Allowed_Actions")]
    public Dictionary<string, List<string>> AllowedActions { get; set; } = new(StringComparer.Ordinal);

    internal void Validate()
    {
        if (ExcludedTables is null || ExcludedProcs is null || ExcludedTools is null
            || ExcludedActions is null || AllowedActions is null)
            throw new JsonException("Policy members cannot be null.");
        if (ExcludedTables.Concat(ExcludedProcs).Concat(ExcludedTools).Any(string.IsNullOrWhiteSpace))
            throw new JsonException("Policy names cannot be empty.");
        foreach (var (table, actions) in ExcludedActions.Concat(AllowedActions))
            if (string.IsNullOrWhiteSpace(table) || actions is null || actions.Any(action => !Actions.Contains(action)))
                throw new JsonException($"Invalid table or action in policy entry '{table}'.");
    }

    public string? ExclusionReason(string tool, string objectName, string action, bool isRoutine,
        string? signatureId, bool writes, bool writesEnabled)
    {
        if (writes && !writesEnabled) return "writes disabled";
        if (isRoutine)
        {
            if (ExcludedProcs.Contains(objectName, StringComparer.OrdinalIgnoreCase)
                || ExcludedProcs.Contains(objectName + "/" + signatureId, StringComparer.OrdinalIgnoreCase))
                return "excluded routine";
        }
        else
        {
            if (ExcludedTables.Contains(objectName, StringComparer.OrdinalIgnoreCase)) return "excluded table";
            if (MatchesAction(ExcludedActions, "*", action) || MatchesAction(ExcludedActions, objectName, action))
                return "excluded action";
            var allowed = AllowedActions.FirstOrDefault(x => string.Equals(x.Key, objectName, StringComparison.OrdinalIgnoreCase));
            if (allowed.Value is not null && !allowed.Value.Contains(action, StringComparer.Ordinal)) return "action not allowed";
        }
        if (ExcludedTools.Any(pattern => MatchesTool(pattern, tool)))
            return "excluded tool";
        return null;
    }

    internal static bool MatchesTool(string pattern, string tool) =>
        Regex.IsMatch(tool, "^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private static bool MatchesAction(Dictionary<string, List<string>> entries, string table, string action) =>
        entries.Any(entry => string.Equals(entry.Key, table, StringComparison.OrdinalIgnoreCase)
            && entry.Value.Contains(action, StringComparer.Ordinal));
}
