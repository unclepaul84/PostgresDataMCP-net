using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using Npgsql;
using PostgresDataMCP.Services;

namespace PostgresDataMCP;

public static class PostgresDataMcpExtensions
{
    public static IServiceCollection AddPostgresDataMCP(this IServiceCollection services, Action<PostgresDataMcpOptions> configure)
    {
        var options = new PostgresDataMcpOptions();
        configure(options);
        if (string.IsNullOrWhiteSpace(options.ConnectionString) || string.IsNullOrWhiteSpace(options.Schema))
            throw new ArgumentException("A PostgreSQL connection string and schema are required.");
        if (options.MaxRows is < 1 or > 1000 || options.StatementTimeoutMilliseconds < 1 || options.MaxCommentLength < 1)
            throw new ArgumentException("Invalid maximum rows, statement timeout, or comment length.");
        if (options.DatabaseRoleMapping is { } mapping)
        {
            if (string.IsNullOrWhiteSpace(mapping.ClaimType) || mapping.Roles is null || mapping.Roles.Count == 0
                || mapping.Roles.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value))
                || mapping.DefaultRole is not null && string.IsNullOrWhiteSpace(mapping.DefaultRole)
                || mapping.ExposedClaims is null || mapping.ExposedClaims.Any(string.IsNullOrWhiteSpace)
                || mapping.ExposedClaims.Distinct(StringComparer.Ordinal).Count() != mapping.ExposedClaims.Count)
                throw new ArgumentException("Invalid database role mapping.");
            mapping.Roles = new Dictionary<string, string>(mapping.Roles, StringComparer.Ordinal);
            options.RequireAuthentication = true;
        }
        options.RequireAuthentication |= !string.IsNullOrWhiteSpace(options.OpenIdAuthority);
        if (options.RequireAuthentication && string.IsNullOrWhiteSpace(options.OpenIdAuthority))
            throw new ArgumentException("An OIDC authority is required for authentication.");
        ArgumentNullException.ThrowIfNull(options.Policy);
        options.Policy.Validate();
        services.AddSingleton(options);
        services.AddSingleton(_ => NpgsqlDataSource.Create(options.ConnectionString));
        services.AddSingleton<PostgresSchemaExplorer>();
        services.AddSingleton<RequestDatabaseContext>();
        services.AddScoped<DataOperations>();
        services.AddSingleton<CatalogState>();
        services.AddMcpServer().WithHttpTransport();
        services.AddOptions<McpServerOptions>().Configure<CatalogState, IServiceScopeFactory, ILoggerFactory>((mcp, state, scopes, logs) =>
        {
            var catalog = state.Catalog ?? throw new InvalidOperationException("The MCP tool catalog has not been initialized.");
            mcp.ServerInstructions = catalog.Instructions;
            mcp.ToolCollection = new McpServerPrimitiveCollection<McpServerTool>();
            foreach (var tool in catalog.Tools)
                mcp.ToolCollection.Add(new DynamicMcpTool(tool, scopes, logs.CreateLogger<DynamicMcpTool>()));
        });
        if (options.RequireAuthentication)
        {
            services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(jwt =>
            {
                jwt.Authority = options.OpenIdAuthority;
                jwt.Audience = options.Audience;
                jwt.MapInboundClaims = false;
                jwt.TokenValidationParameters.ValidateAudience = !string.IsNullOrWhiteSpace(options.Audience);
                jwt.Events = new JwtBearerEvents
                {
                    OnChallenge = context =>
                    {
                        context.HandleResponse();
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        var request = context.Request;
                        var metadata = $"{request.Scheme}://{request.Host}{request.PathBase}/.well-known/oauth-protected-resource{request.Path}";
                        context.Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{metadata}\"";
                        return Task.CompletedTask;
                    }
                };
            });
            services.AddAuthorization();
        }
        return services;
    }

    public static async Task<WebApplication> MapPostgresDataMCPAsync(this WebApplication app, string path = "/mcp")
    {
        if (!path.StartsWith('/') || path.Contains('?') || path.Contains('#'))
            throw new ArgumentException("The MCP endpoint path must be an absolute path.", nameof(path));
        var options = app.Services.GetRequiredService<PostgresDataMcpOptions>();
        var snapshot = await app.Services.GetRequiredService<PostgresSchemaExplorer>().GetSnapshotAsync();
        var state = app.Services.GetRequiredService<CatalogState>();
        state.Catalog = new ToolCatalog(snapshot, options, app.Services.GetRequiredService<ILoggerFactory>().CreateLogger<ToolCatalog>());
        if (options.RequireAuthentication)
        {
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapGet("/.well-known/oauth-protected-resource" + path, (HttpContext context) => Results.Json(new
            {
                resource = $"{context.Request.Scheme}://{context.Request.Host}{context.Request.PathBase}{path}",
                authorization_servers = new[] { options.OpenIdAuthority },
                bearer_methods_supported = new[] { "header" }
            })).AllowAnonymous();
        }
        var endpoint = app.MapMcp(path);
        if (options.RequireAuthentication) endpoint.RequireAuthorization();
        return app;
    }

    private sealed class CatalogState
    {
        public ToolCatalog? Catalog { get; set; }
    }
}
