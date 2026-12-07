using System.Text;
using System.Text.RegularExpressions;

namespace PostgresDataMCP.Services;

public enum CommentObject { Schema, Table, Column, Routine }

public sealed record CommentAnnotations(
    string Description,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Values,
    IReadOnlyList<string> Warnings)
{
    public string? Get(string key) => Values.TryGetValue(key, out var values) ? values[^1] : null;
    public IReadOnlyList<string> GetAll(string key) => Values.TryGetValue(key, out var values) ? values : [];
}

public static partial class CommentDsl
{
    [GeneratedRegex(@"^@mcp\.([a-z][A-Za-z0-9_.-]*)(?:\s+(.*))?$", RegexOptions.CultureInvariant)]
    private static partial Regex AnnotationPattern();

    public static CommentAnnotations Parse(string? comment, CommentObject target, bool strict = false, int maxLength = 1024)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLength);
        var values = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var warnings = new List<string>();
        var description = new List<string>();
        var lines = (comment ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (!line.StartsWith("@mcp.", StringComparison.Ordinal))
            {
                description.Add(line);
                continue;
            }

            var combined = new StringBuilder(line);
            while (combined.Length > 0 && combined[^1] == '\\' && i + 1 < lines.Length)
            {
                combined.Length--;
                combined.Append(' ').Append(lines[++i].Trim());
            }
            if (combined.Length > 0 && combined[^1] == '\\')
            {
                warnings.Add("Unterminated annotation continuation.");
                continue;
            }
            var match = AnnotationPattern().Match(combined.ToString());
            if (!match.Success)
            {
                warnings.Add($"Malformed annotation: {Sanitize(line, maxLength)}");
                continue;
            }
            var key = match.Groups[1].Value;
            var isFlag = target == CommentObject.Routine && key is "readonly" or "writes";
            if (!Known(target, key) || (!isFlag && string.IsNullOrWhiteSpace(match.Groups[2].Value))
                || (isFlag && match.Groups[2].Success))
            {
                warnings.Add($"Unknown or malformed annotation: {Sanitize(combined.ToString(), maxLength)}");
                continue;
            }
            if (!values.TryGetValue(key, out var list)) values[key] = list = [];
            list.Add(Sanitize(match.Groups[2].Value, maxLength));
        }
        if (strict && warnings.Count != 0)
            throw new InvalidOperationException(string.Join(" ", warnings));
        return new CommentAnnotations(Sanitize(string.Join(" ", description), maxLength),
            values.ToDictionary(k => k.Key, k => (IReadOnlyList<string>)k.Value.AsReadOnly(), StringComparer.Ordinal),
            warnings.AsReadOnly());
    }

    private static bool Known(CommentObject target, string key) => target switch
    {
        CommentObject.Schema => key == "instructions",
        CommentObject.Column => key is "description" or "enum" or "example" or "format",
        CommentObject.Routine => key is "description" or "name" or "title" or "example" or "readonly" or "writes"
            || key.StartsWith("param.", StringComparison.Ordinal) && key.Length > 6,
        CommentObject.Table => key is "description" or "name"
            || key.Split('.') is [var action, var property]
            && action is "query" or "get" or "insert" or "update" or "delete"
            && property is "description" or "title" or "example",
        _ => false
    };

    internal static string Sanitize(string value, int maxLength)
    {
        var result = new StringBuilder();
        var space = false;
        foreach (var character in value)
        {
            if (char.IsWhiteSpace(character)) { space = result.Length > 0; continue; }
            if (char.IsControl(character)) continue;
            if (space && result.Length < maxLength) result.Append(' ');
            space = false;
            if (result.Length >= maxLength) break;
            result.Append(character);
        }
        return result.ToString().TrimEnd();
    }
}
