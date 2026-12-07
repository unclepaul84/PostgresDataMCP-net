using System.Security.Claims;
using System.Text.Json;
using PostgresDataMCP.Models;

namespace PostgresDataMCP.Contracts;

public sealed record DataAccessContext(
    ClaimsPrincipal Principal,
    string ObjectName,
    string Action,
    TableSchema? Table,
    RoutineSchema? Routine,
    IReadOnlyDictionary<string, JsonElement> Arguments,
    CancellationToken CancellationToken);

public interface IAccessValidator
{
    ValueTask ValidateAsync(DataAccessContext context);
}
