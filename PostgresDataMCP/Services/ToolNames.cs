using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PostgresDataMCP.Services;

public static partial class ToolNames
{
    [GeneratedRegex("[^A-Za-z0-9_-]", RegexOptions.CultureInvariant)]
    private static partial Regex InvalidCharacters();

    public static string Create(string prefix, string name)
    {
        var original = prefix + name;
        var safe = InvalidCharacters().Replace(original, "_");
        if (safe.Length == 0) throw new InvalidOperationException("A tool name must not be empty.");
        if (safe.Length <= 64) return safe;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(original)))[..8].ToLowerInvariant();
        return safe[..55] + "_" + hash;
    }
}
