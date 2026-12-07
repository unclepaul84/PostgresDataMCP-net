using System.Security.Claims;
using System.Text.Json;
using Npgsql;
using PostgresDataMCP.Contracts;
using PostgresDataMCP.Helpers;
using PostgresDataMCP.Models;

namespace PostgresDataMCP.Services;

internal sealed class DataOperations(RequestDatabaseContext database, PostgresDataMcpOptions options,
    IAccessValidator? validator = null)
{
    private static readonly string[] QueryFields = ["filters", "order_by", "order_dir", "limit", "offset"];
    private static readonly string[] Operators = ["=", ">", "<", ">=", "<=", "<>", "LIKE"];

    public async Task<object> TableAsync(TableSchema table, string action, IReadOnlyDictionary<string, JsonElement> args,
        ClaimsPrincipal principal, CancellationToken token)
    {
        if (action is "insert" or "update" or "delete" && !options.EnableWrites)
            throw new UnauthorizedAccessException("Writes are disabled.");
        if (validator is not null)
            await validator.ValidateAsync(new(principal, table.Name, action, table, null, args, token));
        return action switch
        {
            "query" => await QueryAsync(table, args, principal, token),
            "get" => await GetAsync(table, args, principal, token),
            "insert" or "update" or "delete" => await WriteAsync(table, action, args, principal, token),
            _ => throw new ArgumentException("Unknown table action.")
        };
    }

    private async Task<object> QueryAsync(TableSchema table, IReadOnlyDictionary<string, JsonElement> args,
        ClaimsPrincipal principal, CancellationToken token)
    {
        var filters = new List<string>();
        var parameters = new List<NpgsqlParameter>();
        foreach (var (key, value) in args.Where(pair => !QueryFields.Contains(pair.Key, StringComparer.Ordinal)))
            AddFilter(Column(table, key), "=", value, filters, parameters);
        if (args.TryGetValue("filters", out var extra))
        {
            if (extra.ValueKind != JsonValueKind.Array) throw new ArgumentException("filters must be an array.");
            foreach (var item in extra.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("field", out var field)
                    || field.ValueKind != JsonValueKind.String || !item.TryGetProperty("operator", out var op)
                    || op.ValueKind != JsonValueKind.String || !item.TryGetProperty("value", out var value))
                    throw new ArgumentException("Each filter requires field, operator, and value.");
                var operation = op.GetString()!;
                if (!Operators.Contains(operation, StringComparer.Ordinal)) throw new ArgumentException("Invalid filter operator.");
                AddFilter(Column(table, field.GetString()!), operation, value, filters, parameters);
            }
        }
        var limit = Page(args, "limit", options.MaxRows);
        if (limit > options.MaxRows) throw new ArgumentException($"limit must not exceed {options.MaxRows}.");
        var offset = Page(args, "offset", 0);
        var direction = args.TryGetValue("order_dir", out var dir) && dir.ValueKind == JsonValueKind.String
            ? dir.GetString()!.ToUpperInvariant() : args.ContainsKey("order_dir") ? throw new ArgumentException("Invalid order_dir.") : "ASC";
        if (direction is not ("ASC" or "DESC")) throw new ArgumentException("Invalid order_dir.");
        var order = "";
        if (args.TryGetValue("order_by", out var sort))
        {
            if (sort.ValueKind != JsonValueKind.String) throw new ArgumentException("Invalid order_by.");
            order = " ORDER BY " + Sql.Quote(Column(table, sort.GetString()!).Name) + " " + direction;
        }
        var where = Where(filters);
        var name = Sql.Qualified(options.Schema, table.Name);
        return await database.ExecuteAsync(principal, false, async (conn, ct) =>
        {
            await using var count = new NpgsqlCommand("SELECT count(*) FROM " + name + where, conn);
            AddParameters(count, parameters);
            var total = (long)(await count.ExecuteScalarAsync(ct))!;
            await using var command = new NpgsqlCommand("SELECT * FROM " + name + where + order + " LIMIT @limit OFFSET @offset", conn);
            AddParameters(command, parameters);
            command.Parameters.AddWithValue("limit", limit);
            command.Parameters.AddWithValue("offset", offset);
            var rows = await Sql.ReadAsync(command, ct);
            return (object)new { rows, total_count = total, limit, offset, has_more = (long)offset + rows.Count < total };
        }, token);
    }

    private async Task<object> GetAsync(TableSchema table, IReadOnlyDictionary<string, JsonElement> args,
        ClaimsPrincipal principal, CancellationToken token)
    {
        EnsureKeys(args, table.PrimaryKeys.Select(c => c.Name));
        var filters = new List<string>();
        var parameters = new List<NpgsqlParameter>();
        AddKeys(table, args, filters, parameters);
        return await database.ExecuteAsync(principal, false, async (conn, ct) =>
        {
            await using var command = new NpgsqlCommand("SELECT * FROM " + Sql.Qualified(options.Schema, table.Name) + Where(filters), conn);
            AddParameters(command, parameters);
            var rows = await Sql.ReadAsync(command, ct);
            return (object)new { row = rows.SingleOrDefault() };
        }, token);
    }

    private async Task<object> WriteAsync(TableSchema table, string action, IReadOnlyDictionary<string, JsonElement> args,
        ClaimsPrincipal principal, CancellationToken token)
    {
        var keys = table.PrimaryKeys.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        var columns = table.Columns.Where(c => !c.IsGenerated && !c.IsIdentityAlways &&
            (action != "update" || !keys.Contains(c.Name))).ToDictionary(c => c.Name, StringComparer.Ordinal);
        var allowed = action == "delete" ? keys : columns.Keys.Concat(action == "update" ? keys : []).ToHashSet(StringComparer.Ordinal);
        EnsureKeys(args, allowed);
        var values = args.Where(pair => action == "insert" || !keys.Contains(pair.Key)).ToArray();
        if (action == "update" && values.Length == 0) throw new ArgumentException("An update requires at least one writable column.");
        if (action == "insert")
            foreach (var column in columns.Values.Where(c => c.IsNullable == "NO" && !c.HasDefault && !c.IsIdentity))
                if (!args.ContainsKey(column.Name)) throw new ArgumentException($"Missing required column '{column.Name}'.");
        var parameters = new List<NpgsqlParameter>();
        foreach (var (name, value) in values)
        {
            var column = columns[name];
            parameters.Add(PostgresTypes.Parameter("p" + parameters.Count, column.DataType, PostgresTypes.ConvertValue(value, column.DataType)));
        }
        var tableName = Sql.Qualified(options.Schema, table.Name);
        string sql;
        if (action == "insert")
            sql = "INSERT INTO " + tableName + (values.Length == 0 ? " DEFAULT VALUES" :
                " (" + string.Join(", ", values.Select(v => Sql.Quote(v.Key))) + ") VALUES (" +
                string.Join(", ", parameters.Select(p => "@" + p.ParameterName)) + ")") + " RETURNING *";
        else
        {
            var filter = new List<string>();
            AddKeys(table, args, filter, parameters);
            sql = action == "update" ? "UPDATE " + tableName + " SET " +
                string.Join(", ", values.Select((v, i) => Sql.Quote(v.Key) + " = @p" + i)) + Where(filter)
                : "DELETE FROM " + tableName + Where(filter);
        }
        return await database.ExecuteAsync(principal, false, async (conn, ct) =>
        {
            await using var command = new NpgsqlCommand(sql, conn);
            AddParameters(command, parameters);
            if (action == "insert") return (object)new { row = (await Sql.ReadAsync(command, ct)).Single() };
            return new { affected = await command.ExecuteNonQueryAsync(ct) };
        }, token);
    }

    public async Task<object> RoutineAsync(RoutineSchema routine, IReadOnlyDictionary<string, JsonElement> args,
        ClaimsPrincipal principal, CancellationToken token)
    {
        if (routine.Kind == "p" && !options.EnableWrites) throw new UnauthorizedAccessException("Writes are disabled.");
        if (validator is not null)
            await validator.ValidateAsync(new(principal, routine.Name, "call", null, routine, args, token));
        var inputs = routine.Arguments.Where(a => a.Mode is "i" or "b").ToArray();
        EnsureKeys(args, inputs.Select(a => a.Name));
        var parameters = new List<NpgsqlParameter>();
        var parts = new List<string>();
        var omitted = false;
        var named = routine.Arguments.Where(a => a.Mode is "i" or "b" || routine.Kind == "p" && a.Mode == "o").All(a => a.IsNamed);
        foreach (var arg in routine.Arguments.Where(a => a.Mode != "t"))
        {
            if (arg.Mode == "o")
            {
                if (routine.Kind == "p") parts.Add((named ? Sql.Quote(arg.Name) + " => " : "") + "NULL::" + arg.DatabaseType);
                continue;
            }
            if (!args.TryGetValue(arg.Name, out var value))
            {
                if (!arg.HasDefault) throw new ArgumentException($"Missing required routine input '{arg.Name}'.");
                omitted = true;
                continue;
            }
            if (omitted && !named) throw new ArgumentException("Omitted arguments of unnamed routines must be trailing.");
            var parameter = "p" + parameters.Count;
            parameters.Add(PostgresTypes.Parameter(parameter, arg.DataType, PostgresTypes.ConvertValue(value, arg.DataType)));
            parts.Add((named ? Sql.Quote(arg.Name) + " => " : "") + "@" + parameter + "::" + arg.DatabaseType);
        }
        var invocation = Sql.Qualified(options.Schema, routine.Name) + "(" + string.Join(", ", parts) + ")";
        var hasOutput = routine.Arguments.Any(a => a.Mode is "o" or "b" or "t");
        var sql = routine.Kind == "p" ? "CALL " + invocation :
            routine.ReturnsSet || routine.ReturnType == "record" || hasOutput
                ? "SELECT * FROM " + invocation + " LIMIT " + options.MaxRows
                : "SELECT " + invocation + " AS result";
        return await database.ExecuteAsync(principal, routine.Kind == "p", async (conn, ct) =>
        {
            await using var command = new NpgsqlCommand(sql, conn);
            AddParameters(command, parameters);
            if (routine.Kind == "f" && routine.ReturnType == "void")
            {
                await command.ExecuteNonQueryAsync(ct);
                return (object)new { result = (object?)null };
            }
            var rows = await Sql.ReadAsync(command, ct);
            if (routine.Kind == "p") return new { outputParameters = rows.SingleOrDefault() };
            if (!routine.ReturnsSet && routine.ReturnType != "record" && !hasOutput)
                return new { result = rows.Single()["result"] };
            return new { rows };
        }, token);
    }

    private static int Page(IReadOnlyDictionary<string, JsonElement> args, string name, int fallback)
    {
        if (!args.TryGetValue(name, out var value)) return fallback;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number) || number < 0)
            throw new ArgumentException($"{name} must be a nonnegative integer.");
        return number;
    }

    private static ColumnInfo Column(TableSchema table, string name) =>
        table.Columns.FirstOrDefault(c => c.Name == name) ?? throw new ArgumentException($"Unknown column '{name}'.");

    private static void EnsureKeys(IReadOnlyDictionary<string, JsonElement> args, IEnumerable<string> allowed)
    {
        var names = allowed.ToHashSet(StringComparer.Ordinal);
        foreach (var name in args.Keys)
            if (!names.Contains(name)) throw new ArgumentException($"Unknown input '{name}'.");
    }

    private static void AddKeys(TableSchema table, IReadOnlyDictionary<string, JsonElement> args,
        List<string> filters, List<NpgsqlParameter> parameters)
    {
        foreach (var key in table.PrimaryKeys)
        {
            if (!args.TryGetValue(key.Name, out var value) || value.ValueKind == JsonValueKind.Null)
                throw new ArgumentException($"Missing primary key '{key.Name}'.");
            AddFilter(key, "=", value, filters, parameters);
        }
    }

    private static void AddFilter(ColumnInfo column, string op, JsonElement value,
        List<string> filters, List<NpgsqlParameter> parameters)
    {
        var converted = PostgresTypes.ConvertValue(value, column.DataType);
        if (converted is null)
        {
            if (op is not ("=" or "<>")) throw new ArgumentException("NULL filters support only = and <>.");
            filters.Add(Sql.Quote(column.Name) + (op == "=" ? " IS NULL" : " IS NOT NULL"));
            return;
        }
        if (op == "LIKE")
        {
            if (converted is not string text || column.DataType is not ("text" or "varchar" or "bpchar" or "name"))
                throw new ArgumentException("LIKE requires a text column.");
            converted = "%" + text + "%";
        }
        var name = "p" + parameters.Count;
        filters.Add(Sql.Quote(column.Name) + " " + op + " @" + name);
        parameters.Add(PostgresTypes.Parameter(name, column.DataType, converted));
    }

    private static string Where(List<string> filters) => filters.Count == 0 ? "" : " WHERE " + string.Join(" AND ", filters);
    private static void AddParameters(NpgsqlCommand command, IEnumerable<NpgsqlParameter> parameters)
    {
        foreach (var parameter in parameters) command.Parameters.Add(parameter.Clone());
    }
}
