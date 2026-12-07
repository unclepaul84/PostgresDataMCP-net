namespace PostgresDataMCP;

public sealed class PostgresDataMcpOptions
{
    public string ConnectionString { get; set; } = "";
    public string Schema { get; set; } = "public";
    public string? OpenIdAuthority { get; set; }
    public string? Audience { get; set; }
    public bool RequireAuthentication { get; set; }
    public DatabaseRoleMapping? DatabaseRoleMapping { get; set; }
    public bool EnableWrites { get; set; }
    public int MaxRows { get; set; } = 100;
    public int StatementTimeoutMilliseconds { get; set; } = 30000;
    public string ToolPrefix { get; set; } = "";
    public bool StrictComments { get; set; }
    public int MaxCommentLength { get; set; } = 1024;
    public Services.ToolPolicy Policy { get; set; } = new();
}

public sealed class DatabaseRoleMapping
{
    public string ClaimType { get; set; } = "";
    public Dictionary<string, string> Roles { get; set; } = new(StringComparer.Ordinal);
    public string? DefaultRole { get; set; }
    public List<string> ExposedClaims { get; set; } = [];
}
