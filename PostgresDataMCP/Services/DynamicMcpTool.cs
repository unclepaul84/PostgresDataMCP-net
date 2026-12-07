using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Npgsql;

namespace PostgresDataMCP.Services;

internal sealed class DynamicMcpTool(GeneratedTool definition, IServiceScopeFactory scopes, ILogger logger) : McpServerTool
{
    public override Tool ProtocolTool => definition.Tool;
    public override IReadOnlyList<object> Metadata => [];

    public override async ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var args = request.Params?.Arguments is { } arguments
                ? new Dictionary<string, JsonElement>(arguments, StringComparer.Ordinal) : new Dictionary<string, JsonElement>();
            var principal = request.JsonRpcRequest.Context?.User ?? new ClaimsPrincipal();
            await using var scope = scopes.CreateAsyncScope();
            var operations = scope.ServiceProvider.GetRequiredService<DataOperations>();
            var result = definition.Table is not null
                ? await operations.TableAsync(definition.Table, definition.Action, args, principal, cancellationToken)
                : await operations.RoutineAsync(definition.Routine!, args, principal, cancellationToken);
            var json = JsonSerializer.SerializeToElement(result);
            return new CallToolResult { Content = [new TextContentBlock { Text = json.GetRawText() }], StructuredContent = json };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is ArgumentException or JsonException or UnauthorizedAccessException)
        {
            logger.LogWarning("MCP tool {Tool} rejected input or access: {Error}", definition.Tool.Name, ex.Message);
            return Error(ex.Message);
        }
        catch (PostgresException ex)
        {
            logger.LogWarning(ex, "PostgreSQL request for {Tool} failed with SQLSTATE {SqlState}", definition.Tool.Name, ex.SqlState);
            return Error($"PostgreSQL request failed (SQLSTATE {ex.SqlState}).");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected failure invoking MCP tool {Tool}", definition.Tool.Name);
            return Error("An unexpected server error occurred.");
        }
    }

    private static CallToolResult Error(string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = message }]
    };
}
