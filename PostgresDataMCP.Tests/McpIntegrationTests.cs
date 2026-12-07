using System.Text.Json;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using Npgsql;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Tokens;
using PostgresDataMCP.Services;
using PostgresDataMCP.Contracts;
using Testcontainers.PostgreSql;

namespace PostgresDataMCP.Tests;

public sealed class McpIntegrationTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer container = new PostgreSqlBuilder("postgres:17.6-alpine")
        .WithDatabase("postgres").WithUsername("postgres").WithPassword("integration-only-password").Build();

    public Task InitializeAsync() => container.StartAsync();
    public Task DisposeAsync() => container.DisposeAsync().AsTask();

    [Fact]
    public async Task TypedValuesAndStatementTimeoutAreEnforced()
    {
        await using var connection = new NpgsqlConnection(container.GetConnectionString());
        await connection.OpenAsync();
        await using var setup = new NpgsqlCommand("""
            CREATE TABLE records (id uuid PRIMARY KEY, tags text[], body jsonb, created date);
            CREATE FUNCTION slow() RETURNS integer LANGUAGE sql AS $$ SELECT 1 FROM pg_sleep(1) $$;
            """, connection);
        await setup.ExecuteNonQueryAsync();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddPostgresDataMCP(options =>
        {
            options.ConnectionString = container.GetConnectionString();
            options.EnableWrites = true;
            options.StatementTimeoutMilliseconds = 100;
        });
        await using var app = builder.Build();
        await app.MapPostgresDataMCPAsync();
        await app.StartAsync();
        using var http = app.GetTestClient();
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/mcp"), EnableStandaloneGetStream = false }, http));
        var id = Guid.NewGuid().ToString();
        var inserted = await client.CallToolAsync("records_insert", new Dictionary<string, object?>
        {
            ["id"] = id, ["tags"] = new[] { "red", "blue" },
            ["body"] = new { enabled = true }, ["created"] = "2026-01-02"
        });
        Assert.NotEqual(true, inserted.IsError);
        var row = inserted.StructuredContent!.Value.GetProperty("row");
        Assert.True(row.GetProperty("body").GetProperty("enabled").GetBoolean());
        Assert.Equal("blue", row.GetProperty("tags")[1].GetString());
        Assert.Equal("2026-01-02", row.GetProperty("created").GetString());
        var filtered = await client.CallToolAsync("records_query", new Dictionary<string, object?> { ["id"] = id });
        Assert.Equal(1, filtered.StructuredContent!.Value.GetProperty("total_count").GetInt32());
        var timedOut = await client.CallToolAsync("fn_slow", new Dictionary<string, object?>());
        Assert.True(timedOut.IsError);
    }

    [Fact]
    public async Task PolicyAndScopedValidatorBothRestrictAccess()
    {
        await using var connection = new NpgsqlConnection(container.GetConnectionString());
        await connection.OpenAsync();
        await using var setup = new NpgsqlCommand("""
            CREATE TABLE orders (id integer PRIMARY KEY, value text);
            CREATE TABLE hidden (id integer PRIMARY KEY, location point);
            INSERT INTO orders VALUES (1, 'secret');
            """, connection);
        await setup.ExecuteNonQueryAsync();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddScoped<IAccessValidator, DenyGetValidator>();
        builder.Services.AddPostgresDataMCP(options =>
        {
            options.ConnectionString = container.GetConnectionString();
            options.EnableWrites = true;
            options.Policy = new ToolPolicy
            {
                ExcludedTables = ["hidden"],
                ExcludedActions = new() { ["*"] = ["delete"] },
                ExcludedTools = ["orders_update"]
            };
        });
        await using var app = builder.Build();
        await app.MapPostgresDataMCPAsync();
        await app.StartAsync();
        using var http = app.GetTestClient();
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/mcp"), EnableStandaloneGetStream = false }, http));
        var tools = await client.ListToolsAsync();
        Assert.DoesNotContain(tools, t => t.Name.StartsWith("hidden_") || t.Name is "orders_delete" or "orders_update");
        Assert.Contains(tools, t => t.Name == "orders_get");
        var denied = await client.CallToolAsync("orders_get", new Dictionary<string, object?> { ["id"] = 1 });
        Assert.True(denied.IsError);
        Assert.Contains("not allowed", denied.Content[0].ToString()!, StringComparison.OrdinalIgnoreCase);
        var permitted = await client.CallToolAsync("orders_query", new Dictionary<string, object?>());
        Assert.NotEqual(true, permitted.IsError);
    }

    private sealed class DenyGetValidator : IAccessValidator
    {
        public ValueTask ValidateAsync(DataAccessContext context)
        {
            if (context.Action == "get") throw new UnauthorizedAccessException("Get is not allowed.");
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task ProcedureContextIsResetEvenWhenExecutionFails()
    {
        await using var admin = new NpgsqlConnection(container.GetConnectionString());
        await admin.OpenAsync();
        await using var createRole = new NpgsqlCommand("CREATE ROLE limited NOLOGIN", admin);
        await createRole.ExecuteNonQueryAsync();
        var connectionString = new NpgsqlConnectionStringBuilder(container.GetConnectionString())
        {
            NoResetOnClose = true,
            MaxPoolSize = 1
        }.ConnectionString;
        await using var source = NpgsqlDataSource.Create(connectionString);
        var options = new PostgresDataMcpOptions
        {
            EnableWrites = true,
            DatabaseRoleMapping = new DatabaseRoleMapping
            {
                ClaimType = "role",
                Roles = new() { ["limited"] = "limited" },
                ExposedClaims = ["tenant"]
            }
        };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("role", "limited"), new Claim("tenant", "one")], "test"));
        var db = new RequestDatabaseContext(source, options);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await db.ExecuteAsync<object>(principal, true, async (conn, ct) =>
            {
                await using var command = new NpgsqlCommand("SELECT current_user, current_setting('request.jwt.claims')", conn);
                await using var reader = await command.ExecuteReaderAsync(ct);
                Assert.True(await reader.ReadAsync(ct));
                Assert.Equal("limited", reader.GetString(0));
                Assert.Contains("one", reader.GetString(1));
                throw new InvalidOperationException("test failure");
            }, CancellationToken.None));
        await using var pooled = await source.OpenConnectionAsync();
        await using var check = new NpgsqlCommand("SELECT current_user, current_setting('request.jwt.claims', true), current_setting('statement_timeout')", pooled);
        await using var result = await check.ExecuteReaderAsync();
        Assert.True(await result.ReadAsync());
        Assert.Equal("postgres", result.GetString(0));
        Assert.Equal("", result.GetString(1));
        Assert.Equal("0", result.GetString(2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExposesSchemaDrivenToolsAndEnforcesReadOnly(bool writes)
    {
        await using var connection = new NpgsqlConnection(container.GetConnectionString());
        await connection.OpenAsync();
        await using var setup = new NpgsqlCommand("""
            CREATE TABLE orders (tenant integer NOT NULL, id integer NOT NULL, status text NOT NULL,
                summary text GENERATED ALWAYS AS (status || '!') STORED,
                PRIMARY KEY (tenant,id));
            INSERT INTO orders(tenant,id,status) VALUES (1, 1, 'open'), (1, 2, 'closed'), (2, 1, 'open');
            COMMENT ON SCHEMA public IS '@mcp.instructions Use these tools carefully.';
            COMMENT ON TABLE orders IS 'Orders table
            @mcp.query.description Search orders.';
            COMMENT ON COLUMN orders.status IS 'Order status
            @mcp.enum open, closed';
            CREATE FUNCTION change_order() RETURNS integer LANGUAGE plpgsql AS $$
            BEGIN UPDATE orders SET status='changed'; RETURN 1; END $$;
            COMMENT ON FUNCTION change_order() IS 'Writes to orders.';
            CREATE FUNCTION marked_write() RETURNS integer LANGUAGE sql AS $$ SELECT 1 $$;
            COMMENT ON FUNCTION marked_write() IS '@mcp.writes';
            CREATE FUNCTION add_numbers(a integer, b integer DEFAULT 1) RETURNS integer
                LANGUAGE sql IMMUTABLE AS $$ SELECT a + b $$;
            CREATE FUNCTION overloaded(a integer) RETURNS integer LANGUAGE sql IMMUTABLE AS $$ SELECT a + 1 $$;
            CREATE FUNCTION overloaded(a text) RETURNS text LANGUAGE sql IMMUTABLE AS $$ SELECT a || '!' $$;
            CREATE FUNCTION default_middle(a integer DEFAULT 1, b integer DEFAULT 2) RETURNS integer
                LANGUAGE sql IMMUTABLE AS $$ SELECT a + b $$;
            CREATE FUNCTION with_out(a integer, OUT doubled integer) LANGUAGE sql IMMUTABLE AS $$ SELECT a * 2 $$;
            CREATE FUNCTION list_numbers() RETURNS SETOF integer LANGUAGE sql IMMUTABLE AS $$ SELECT generate_series(1, 5) $$;
            CREATE FUNCTION do_nothing() RETURNS void LANGUAGE sql IMMUTABLE AS $$ SELECT $$;
            CREATE PROCEDURE increment(INOUT value integer) LANGUAGE plpgsql AS $$ BEGIN value := value + 1; END $$;
            """, connection);
        await setup.ExecuteNonQueryAsync();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddPostgresDataMCP(options =>
        {
            options.ConnectionString = container.GetConnectionString();
            options.EnableWrites = writes;
            options.MaxRows = 2;
        });
        await using var app = builder.Build();
        await app.MapPostgresDataMCPAsync();
        await app.StartAsync();
        using var http = app.GetTestClient();
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/mcp"),
            EnableStandaloneGetStream = false
        }, http);
        await using var client = await McpClient.CreateAsync(transport);
        Assert.Equal("Use these tools carefully.", client.ServerInstructions);
        var tools = await client.ListToolsAsync();
        Assert.Contains(tools, t => t.Name == "orders_query" && t.Description == "Search orders.");
        Assert.Equal(writes, tools.Any(t => t.Name == "orders_delete"));
        Assert.Contains(tools, t => t.Name == "fn_add_numbers");
        Assert.Equal(2, tools.Count(t => t.Name.StartsWith("fn_overloaded_")));
        Assert.Equal(writes, tools.Any(t => t.Name == "sp_increment"));
        Assert.Equal(writes, tools.Any(t => t.Name == "fn_marked_write"));
        var queried = await client.CallToolAsync("orders_query", new Dictionary<string, object?>
            { ["status"] = "open", ["limit"] = 1, ["order_by"] = "tenant" });
        Assert.NotEqual(true, queried.IsError);
        var query = queried.StructuredContent!.Value;
        Assert.Equal(2, query.GetProperty("total_count").GetInt32());
        Assert.True(query.GetProperty("has_more").GetBoolean());
        Assert.Single(query.GetProperty("rows").EnumerateArray());
        var filtered = await client.CallToolAsync("orders_query", new Dictionary<string, object?>
        {
            ["filters"] = new[] { new { field = "tenant", @operator = ">", value = 1 } }
        });
        Assert.Single(filtered.StructuredContent!.Value.GetProperty("rows").EnumerateArray());
        var get = await client.CallToolAsync("orders_get", new Dictionary<string, object?> { ["tenant"] = 1, ["id"] = 2 });
        Assert.Equal("closed", get.StructuredContent!.Value.GetProperty("row").GetProperty("status").GetString());
        var sum = await client.CallToolAsync("fn_add_numbers", new Dictionary<string, object?> { ["a"] = 4 });
        Assert.Equal(5, sum.StructuredContent!.Value.GetProperty("result").GetInt32());
        var defaults = await client.CallToolAsync("fn_default_middle", new Dictionary<string, object?> { ["b"] = 4 });
        Assert.Equal(5, defaults.StructuredContent!.Value.GetProperty("result").GetInt32());
        var output = await client.CallToolAsync("fn_with_out", new Dictionary<string, object?> { ["a"] = 4 });
        Assert.Equal(8, output.StructuredContent!.Value.GetProperty("rows")[0].GetProperty("doubled").GetInt32());
        var overloadedResults = new List<ModelContextProtocol.Protocol.CallToolResult>();
        foreach (var tool in tools.Where(t => t.Name.StartsWith("fn_overloaded_")))
            overloadedResults.Add(await client.CallToolAsync(tool.Name, new Dictionary<string, object?> { ["a"] = 4 }));
        Assert.Single(overloadedResults, r => r.IsError != true);
        Assert.Equal(5, overloadedResults.Single(r => r.IsError != true).StructuredContent!.Value.GetProperty("result").GetInt32());
        var change = await client.CallToolAsync("fn_change_order", new Dictionary<string, object?>());
        Assert.Equal(!writes, change.IsError == true);
        await using var verify = new NpgsqlCommand("SELECT count(*) FROM orders WHERE status = 'changed'", connection);
        Assert.Equal(writes ? 3L : 0L, (long)(await verify.ExecuteScalarAsync())!);
        var set = await client.CallToolAsync("fn_list_numbers", new Dictionary<string, object?>());
        Assert.Equal(2, set.StructuredContent!.Value.GetProperty("rows").GetArrayLength());
        var empty = await client.CallToolAsync("fn_do_nothing", new Dictionary<string, object?>());
        Assert.NotEqual(true, empty.IsError);
        var badKey = await client.CallToolAsync("orders_get", new Dictionary<string, object?> { ["id"] = 1 });
        Assert.True(badKey.IsError);
        var tooMany = await client.CallToolAsync("orders_query", new Dictionary<string, object?> { ["limit"] = 3 });
        Assert.True(tooMany.IsError);
        if (writes)
        {
            var inserted = await client.CallToolAsync("orders_insert", new Dictionary<string, object?>
                { ["tenant"] = 3, ["id"] = 1, ["status"] = "open" });
            Assert.NotEqual(true, inserted.IsError);
            var generated = await client.CallToolAsync("orders_update", new Dictionary<string, object?>
                { ["tenant"] = 3, ["id"] = 1, ["summary"] = "illegal" });
            Assert.True(generated.IsError);
            var updated = await client.CallToolAsync("orders_update", new Dictionary<string, object?>
                { ["tenant"] = 3, ["id"] = 1, ["status"] = "closed" });
            Assert.Equal(1, updated.StructuredContent!.Value.GetProperty("affected").GetInt32());
            var deleted = await client.CallToolAsync("orders_delete", new Dictionary<string, object?> { ["tenant"] = 3, ["id"] = 1 });
            Assert.Equal(1, deleted.StructuredContent!.Value.GetProperty("affected").GetInt32());
            var procedure = await client.CallToolAsync("sp_increment", new Dictionary<string, object?> { ["value"] = 4 });
            Assert.Equal(5, procedure.StructuredContent!.Value.GetProperty("outputParameters").GetProperty("value").GetInt32());
        }
    }

    [Fact]
        public async Task AuthenticationMapsRolesAndClaimsForRowLevelSecurity()
        {
            await using var connection = new NpgsqlConnection(container.GetConnectionString());
            await connection.OpenAsync();
            await using var setup = new NpgsqlCommand("""
                CREATE ROLE tenant_reader NOLOGIN;
                CREATE TABLE orders (id integer PRIMARY KEY, tenant text NOT NULL);
                INSERT INTO orders VALUES (1, 'one'), (2, 'two');
                ALTER TABLE orders ENABLE ROW LEVEL SECURITY;
                CREATE POLICY tenant_only ON orders USING
                  (tenant = (current_setting('request.jwt.claims', true)::jsonb->'tenant'->>0));
                GRANT USAGE ON SCHEMA public TO tenant_reader;
                GRANT SELECT ON orders TO tenant_reader;
                """, connection);
            await setup.ExecuteNonQueryAsync();
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes("integration-key-32-bytes-minimum-length"));
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddPostgresDataMCP(options =>
            {
                options.ConnectionString = container.GetConnectionString();
                options.OpenIdAuthority = "https://issuer.example";
                options.Audience = "test-audience";
                options.DatabaseRoleMapping = new DatabaseRoleMapping
                {
                    ClaimType = "role",
                    Roles = new() { ["reader"] = "tenant_reader" },
                    ExposedClaims = ["tenant"]
                };
            });
            builder.Services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, jwt =>
            {
                var configuration = new OpenIdConnectConfiguration { Issuer = "https://issuer.example", SigningKeys = { key } };
                jwt.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
            });
            await using var app = builder.Build();
            await app.MapPostgresDataMCPAsync();
            await app.StartAsync();
            using var http = app.GetTestClient();
            var challenge = await http.PostAsync("/mcp", new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, challenge.StatusCode);
            Assert.Contains("oauth-protected-resource/mcp", challenge.Headers.WwwAuthenticate.ToString());
            var metadata = JsonDocument.Parse(await http.GetStringAsync("/.well-known/oauth-protected-resource/mcp")).RootElement;
            Assert.Equal("https://issuer.example", metadata.GetProperty("authorization_servers")[0].GetString());
            var token = new JwtSecurityToken("https://issuer.example", "test-audience",
                [new Claim("role", "reader"), new Claim("tenant", "one")],
                expires: DateTime.UtcNow.AddMinutes(5), signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
            http.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
            var authorized = await http.PostAsync("/mcp", new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.NotEqual(System.Net.HttpStatusCode.Unauthorized, authorized.StatusCode);
            var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri(http.BaseAddress!, "/mcp"), EnableStandaloneGetStream = false
            }, http);
            await using var client = await McpClient.CreateAsync(transport);
            var result = await client.CallToolAsync("orders_query", new Dictionary<string, object?>());
            Assert.NotEqual(true, result.IsError);
            var rows = result.StructuredContent!.Value.GetProperty("rows");
            Assert.Single(rows.EnumerateArray());
            Assert.Equal("one", rows[0].GetProperty("tenant").GetString());
            var secondToken = new JwtSecurityToken("https://issuer.example", "test-audience",
                [new Claim("role", "reader"), new Claim("tenant", "two")],
                expires: DateTime.UtcNow.AddMinutes(5), signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
            http.DefaultRequestHeaders.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(secondToken));
            var second = await client.CallToolAsync("orders_query", new Dictionary<string, object?>());
            Assert.Equal("two", second.StructuredContent!.Value.GetProperty("rows")[0].GetProperty("tenant").GetString());
    }
}
