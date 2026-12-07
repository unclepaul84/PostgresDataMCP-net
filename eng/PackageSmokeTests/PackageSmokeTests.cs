using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using Npgsql;
using PostgresDataMCP;
using Testcontainers.PostgreSql;
using Xunit;

public class PackageSmokeTests
{
    [Fact]
    public async Task PackedLibrariesHostRealMcpTools()
    {
        await using var container = new PostgreSqlBuilder("postgres:17.6-alpine")
            .WithDatabase("postgres").WithUsername("postgres").WithPassword("integration-only-password").Build();
        await container.StartAsync();
        await using (var connection = new NpgsqlConnection(container.GetConnectionString()))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("CREATE TABLE items (id integer PRIMARY KEY); INSERT INTO items VALUES (7)", connection);
            await command.ExecuteNonQueryAsync();
        }
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddPostgresDataMCP(o => o.ConnectionString = container.GetConnectionString());
        await using var app = builder.Build();
        await app.MapPostgresDataMCPAsync();
        await app.StartAsync();
        using var http = app.GetTestClient();
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/mcp"), EnableStandaloneGetStream = false }, http));
        Assert.Contains(await client.ListToolsAsync(), tool => tool.Name == "items_get");
        var result = await client.CallToolAsync("items_get", new Dictionary<string, object?> { ["id"] = 7 });
        Assert.Equal(7, result.StructuredContent!.Value.GetProperty("row").GetProperty("id").GetInt32());
    }
}
