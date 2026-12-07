using System.Text.Json;
using System.Text.Json.Serialization;
using PostgresDataMCP;
using PostgresDataMCP.Services;

var builder = WebApplication.CreateBuilder(args);
var policyFile = Environment.GetEnvironmentVariable("POSTGRES_MCP_POLICY_FILE");
var policy = string.IsNullOrWhiteSpace(policyFile) ? new ToolPolicy()
    : ToolPolicyDocument.Parse(await File.ReadAllTextAsync(policyFile)).Policy;
var roleFile = Environment.GetEnvironmentVariable("POSTGRES_MCP_ROLE_MAPPING_FILE");
DatabaseRoleMapping? mapping = null;
if (!string.IsNullOrWhiteSpace(roleFile))
    mapping = JsonSerializer.Deserialize<DatabaseRoleMapping>(await File.ReadAllTextAsync(roleFile),
        new JsonSerializerOptions { PropertyNameCaseInsensitive = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow })
        ?? throw new InvalidOperationException("The database role mapping file must contain an object.");

builder.Services.AddPostgresDataMCP(options =>
{
    options.ConnectionString = Environment.GetEnvironmentVariable("POSTGRES_MCP_DB_CONNECTION")
        ?? throw new InvalidOperationException("POSTGRES_MCP_DB_CONNECTION must be set.");
    options.Schema = Environment.GetEnvironmentVariable("POSTGRES_MCP_SCHEMA") ?? "public";
    options.OpenIdAuthority = Environment.GetEnvironmentVariable("POSTGRES_MCP_OPEN_ID_SERVER");
    options.Audience = Environment.GetEnvironmentVariable("POSTGRES_MCP_AUDIENCE");
    options.DatabaseRoleMapping = mapping;
    options.Policy = policy;
    options.EnableWrites = ReadBool("POSTGRES_MCP_ENABLE_WRITES", false);
    options.StrictComments = ReadBool("POSTGRES_MCP_STRICT_COMMENTS", false);
    options.MaxRows = ReadInt("POSTGRES_MCP_MAX_ROWS", 100);
    options.StatementTimeoutMilliseconds = ReadInt("POSTGRES_MCP_STATEMENT_TIMEOUT", 30000);
    options.ToolPrefix = Environment.GetEnvironmentVariable("POSTGRES_MCP_TOOL_PREFIX") ?? "";
});
var app = builder.Build();
await app.MapPostgresDataMCPAsync();
await app.RunAsync();

static bool ReadBool(string name, bool fallback)
{
    var value = Environment.GetEnvironmentVariable(name);
    return value is null ? fallback : bool.TryParse(value, out var result)
        ? result : throw new InvalidOperationException($"{name} must be true or false.");
}

static int ReadInt(string name, int fallback)
{
    var value = Environment.GetEnvironmentVariable(name);
    return value is null ? fallback : int.TryParse(value, out var result)
        ? result : throw new InvalidOperationException($"{name} must be an integer.");
}
