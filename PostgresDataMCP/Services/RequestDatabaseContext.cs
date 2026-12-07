using System.Security.Claims;
using System.Text.Json;
using Npgsql;
using PostgresDataMCP.Helpers;

namespace PostgresDataMCP.Services;

internal sealed class RequestDatabaseContext(NpgsqlDataSource source, PostgresDataMcpOptions options)
{
    public async Task<T> ExecuteAsync<T>(ClaimsPrincipal principal, bool procedure,
        Func<NpgsqlConnection, CancellationToken, Task<T>> execute, CancellationToken token)
    {
        var (role, claims) = ResolveRole(principal);
        await using var connection = await source.OpenConnectionAsync(token);
        if (!procedure)
        {
            await using var transaction = await connection.BeginTransactionAsync(token);
            if (!options.EnableWrites)
            {
                await using var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection);
                await readOnly.ExecuteNonQueryAsync(token);
            }
            await SetContextAsync(connection, role, claims, true, token);
            var result = await execute(connection, token);
            await transaction.CommitAsync(token);
            return result;
        }

        try
        {
            await SetContextAsync(connection, role, claims, false, token);
            return await execute(connection, token);
        }
        finally
        {
            try
            {
                await using var reset = new NpgsqlCommand(
                    "RESET ROLE; RESET request.jwt.claims; RESET statement_timeout", connection);
                await reset.ExecuteNonQueryAsync(CancellationToken.None);
            }
            catch
            {
                NpgsqlConnection.ClearPool(connection);
                throw;
            }
        }
    }

    private (string? Role, string Claims) ResolveRole(ClaimsPrincipal principal)
    {
        var mapping = options.DatabaseRoleMapping;
        if (mapping is null) return (null, "{}");
        var identities = principal.Identities.Where(identity => identity.IsAuthenticated).ToArray();
        if (identities.Length == 0) throw new UnauthorizedAccessException("An authenticated identity is required for database role mapping.");
        var claims = identities.SelectMany(identity => identity.Claims).ToArray();
        var roles = claims.Where(claim => claim.Type == mapping.ClaimType)
            .Select(claim => mapping.Roles.TryGetValue(claim.Value, out var role) ? role : null)
            .Where(role => role is not null).Distinct(StringComparer.Ordinal).ToArray();
        if (roles.Length > 1 || roles.Length == 0 && mapping.DefaultRole is null)
            throw new UnauthorizedAccessException("No unique database role is mapped for this request.");
        var selected = mapping.ExposedClaims.Select(type => new
            { Type = type, Values = claims.Where(claim => claim.Type == type).Select(claim => claim.Value).ToArray() })
            .Where(claim => claim.Values.Length != 0)
            .ToDictionary(claim => claim.Type, claim => claim.Values, StringComparer.Ordinal);
        return (roles.Length == 1 ? roles[0] : mapping.DefaultRole, JsonSerializer.Serialize(selected));
    }

    private async Task SetContextAsync(NpgsqlConnection connection, string? role, string claims,
        bool local, CancellationToken token)
    {
        var setRole = role is null ? "" : (local ? "SET LOCAL ROLE " : "SET ROLE ") + Sql.Quote(role) + "; ";
        await using var command = new NpgsqlCommand(setRole +
            "SELECT current_user::text, set_config('request.jwt.claims', @claims, @local), " +
            "set_config('statement_timeout', @timeout, @local)", connection);
        command.Parameters.AddWithValue("claims", claims);
        command.Parameters.AddWithValue("timeout", options.StatementTimeoutMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("local", local);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token) || role is not null && reader.GetString(0) != role)
            throw new InvalidOperationException("The selected PostgreSQL role does not match the configured role.");
    }
}
