using Dapper;
using Microsoft.Extensions.Logging;
using Npgsql;
using PostgresDataMCP.Helpers;
using PostgresDataMCP.Models;
using System.Security.Cryptography;
using System.Text;

namespace PostgresDataMCP.Services;

public sealed class PostgresSchemaExplorer
{
    private readonly NpgsqlDataSource source;
    private readonly PostgresDataMcpOptions options;
    private readonly ILogger<PostgresSchemaExplorer> logger;
    private readonly Lazy<Task<SchemaSnapshot>> snapshot;

    public PostgresSchemaExplorer(NpgsqlDataSource source, PostgresDataMcpOptions options,
        ILogger<PostgresSchemaExplorer> logger)
    {
        this.source = source;
        this.options = options;
        this.logger = logger;
        snapshot = new Lazy<Task<SchemaSnapshot>>(DiscoverAsync);
    }

    public Task<SchemaSnapshot> GetSnapshotAsync() => snapshot.Value;

    private async Task<SchemaSnapshot> DiscoverAsync()
    {
        await using var conn = await source.OpenConnectionAsync();
        if (!await conn.ExecuteScalarAsync<bool>(
            "SELECT EXISTS(SELECT 1 FROM pg_catalog.pg_namespace WHERE nspname = @Schema)", options))
            throw new InvalidOperationException($"PostgreSQL schema '{options.Schema}' does not exist.");
        var schemaComment = await conn.ExecuteScalarAsync<string>("""
            SELECT coalesce(obj_description(oid, 'pg_namespace'), '')
            FROM pg_catalog.pg_namespace WHERE nspname = @Schema
            """, options);

        var tables = new List<TableSchema>();
        var tableRows = await conn.QueryAsync<TableRow>("""
            SELECT c.oid::bigint AS "Oid", c.relname AS "Name",
                   coalesce(obj_description(c.oid, 'pg_class'), '') AS "Comment"
            FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = @Schema AND c.relkind IN ('r', 'p') AND NOT c.relispartition
            ORDER BY c.relname
            """, options);
        foreach (var excluded in options.Policy.ExcludedTables)
            if (!tableRows.Any(t => string.Equals(t.Name, excluded, StringComparison.OrdinalIgnoreCase)))
                logger.LogWarning("Policy table {Table} matched no table.", excluded);
        foreach (var table in options.Policy.ExcludedActions.Keys.Concat(options.Policy.AllowedActions.Keys))
            if (table != "*" && !tableRows.Any(t => string.Equals(t.Name, table, StringComparison.OrdinalIgnoreCase)))
                logger.LogWarning("Policy action table {Table} matched no table.", table);
        foreach (var table in tableRows)
        {
            if (options.Policy.ExcludedTables.Contains(table.Name, StringComparer.OrdinalIgnoreCase))
            {
                logger.LogInformation("Not exposing excluded table {Table}.", table.Name);
                continue;
            }
            var columns = (await conn.QueryAsync<ColumnInfo>("""
                SELECT a.attname AS "Name", coalesce(bt.typname, t.typname) AS "DataType",
                       quote_ident(tn.nspname) || '.' || quote_ident(t.typname) AS "DatabaseType",
                       CASE WHEN a.attnotnull THEN 'NO' ELSE 'YES' END AS "IsNullable",
                       coalesce(array_position(pk.indkey::smallint[], a.attnum) + 1, 0) AS "PrimaryKeyOrder",
                       CASE WHEN a.attnum = ANY(pk.indkey) THEN 'PRI' ELSE '' END AS "ColumnKey",
                       a.atthasdef AS "HasDefault", a.attidentity <> '' AS "IsIdentity",
                       a.attidentity = 'a' AS "IsIdentityAlways",
                       a.attgenerated <> '' AS "IsGenerated",
                       a.attndims AS "ArrayDimensions",
                       coalesce(col_description(a.attrelid, a.attnum), '') AS "Comment"
                FROM pg_catalog.pg_attribute a
                JOIN pg_catalog.pg_type t ON t.oid = a.atttypid
                JOIN pg_catalog.pg_namespace tn ON tn.oid = t.typnamespace
                LEFT JOIN pg_catalog.pg_type bt ON t.typtype = 'd' AND bt.oid = t.typbasetype
                LEFT JOIN pg_catalog.pg_index pk ON pk.indrelid = a.attrelid AND pk.indisprimary
                WHERE a.attrelid = @Oid::oid AND a.attnum > 0 AND NOT a.attisdropped
                ORDER BY a.attnum
                """, table)).ToList();
            if (!columns.Any(c => c.PrimaryKeyOrder > 0))
            {
                logger.LogInformation("Not exposing table {Table}: no primary key.", table.Name);
                continue;
            }
            foreach (var column in columns)
            {
                PostgresTypes.Validate(column.DataType, $"{table.Name}.{column.Name}");
                if (column.ArrayDimensions > 1)
                    throw new InvalidOperationException($"Multidimensional arrays are unsupported on '{table.Name}.{column.Name}'.");
            }
            tables.Add(new TableSchema(table.Name, table.Comment, columns));
        }

        var routines = new List<RoutineSchema>();
        var routineRows = (await conn.QueryAsync<RoutineRow>("""
            SELECT p.oid::bigint AS "Oid", p.proname AS "Name", p.prokind::text AS "Kind",
                   pg_get_function_identity_arguments(p.oid) AS "IdentityArguments",
                   CASE WHEN rt.typtype = 'c' THEN 'record' ELSE rt.typname END AS "ReturnType", p.proretset AS "ReturnsSet",
                   coalesce(obj_description(p.oid, 'pg_proc'), '') AS "Comment",
                   p.pronargs - p.pronargdefaults AS "RequiredInputs", p.provolatile::text AS "Volatility"
            FROM pg_catalog.pg_proc p
            JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace
            JOIN pg_catalog.pg_type rt ON rt.oid = p.prorettype
            WHERE n.nspname = @Schema AND p.prokind IN ('f', 'p')
            ORDER BY p.proname, p.oid
            """, options)).ToList();
        foreach (var excluded in options.Policy.ExcludedProcs)
            if (!routineRows.Any(r => string.Equals(r.Name, excluded, StringComparison.OrdinalIgnoreCase)
                || string.Equals(r.Name + "/" + Signature(r), excluded, StringComparison.OrdinalIgnoreCase)))
                logger.LogWarning("Policy routine {Routine} matched no routine.", excluded);
        foreach (var row in routineRows)
        {
            var id = Signature(row);
            var args = (await conn.QueryAsync<ArgumentRow>("""
                SELECT coalesce(nullif(p.proargnames[a.pos], ''), 'arg' || a.pos) AS "Name",
                       coalesce(bt.typname, t.typname) AS "DataType",
                       quote_ident(n.nspname) || '.' || quote_ident(t.typname) AS "DatabaseType",
                       coalesce(p.proargmodes[a.pos]::text, 'i') AS "Mode",
                       a.pos::integer AS "Position", coalesce(p.proargnames[a.pos], '') <> '' AS "IsNamed"
                FROM pg_catalog.pg_proc p
                CROSS JOIN LATERAL unnest(coalesce(p.proallargtypes, p.proargtypes::oid[]))
                     WITH ORDINALITY a(type_oid, pos)
                JOIN pg_catalog.pg_type t ON t.oid = a.type_oid
                JOIN pg_catalog.pg_namespace n ON n.oid = t.typnamespace
                LEFT JOIN pg_catalog.pg_type bt ON t.typtype = 'd' AND bt.oid = t.typbasetype
                WHERE p.oid = @Oid::oid ORDER BY a.pos
                """, row)).ToList();
            if (args.Any(a => a.Mode == "v" || !PostgresTypes.IsSupported(a.DataType))
                || row.Kind == "f" && row.ReturnType is not ("record" or "void") && !PostgresTypes.IsSupported(row.ReturnType))
            {
                logger.LogWarning("Not exposing unsupported routine {Routine}({Signature}): variadic, refcursor, or unsupported argument type.",
                    row.Name, row.IdentityArguments);
                continue;
            }

            var inputPosition = 0;
            var arguments = args.Select(a =>
            {
                var input = a.Mode is "i" or "b";
                return new RoutineArgument(a.Name, a.DataType, a.DatabaseType, a.Mode,
                    a.Position, input && ++inputPosition > row.RequiredInputs) { IsNamed = a.IsNamed };
            }).ToList();
            routines.Add(new RoutineSchema(row.Name, row.Kind, id, row.IdentityArguments,
                row.ReturnType, row.ReturnsSet, row.Comment, arguments) { Volatility = row.Volatility });
        }
        return new SchemaSnapshot(tables, routines, schemaComment ?? "");
    }

    private static string Signature(RoutineRow row) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(row.Kind + ":" + row.IdentityArguments))).ToLowerInvariant();

    private sealed class TableRow
    {
        public long Oid { get; set; }
        public string Name { get; set; } = "";
        public string Comment { get; set; } = "";
    }
    private sealed class RoutineRow
    {
        public long Oid { get; set; }
        public string Name { get; set; } = "";
        public string Kind { get; set; } = "";
        public string IdentityArguments { get; set; } = "";
        public string ReturnType { get; set; } = "";
        public bool ReturnsSet { get; set; }
        public string Comment { get; set; } = "";
        public int RequiredInputs { get; set; }
        public string Volatility { get; set; } = "v";
    }
    private sealed class ArgumentRow
    {
        public string Name { get; set; } = "";
        public string DataType { get; set; } = "";
        public string DatabaseType { get; set; } = "";
        public string Mode { get; set; } = "";
        public int Position { get; set; }
        public bool IsNamed { get; set; }
    }
}
