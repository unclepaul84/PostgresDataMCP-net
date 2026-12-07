using Microsoft.Extensions.Logging.Abstractions;
using PostgresDataMCP.Models;
using PostgresDataMCP.Services;

namespace PostgresDataMCP.Tests;

public class ToolCatalogTests
{
    [Fact]
    public void GeneratesTypedSchemasAndHidesWritesByDefault()
    {
        var table = new TableSchema("orders", "@mcp.query.description Search orders", [
            new() { Name = "tenant", DataType = "int4", PrimaryKeyOrder = 1, IsNullable = "NO" },
            new() { Name = "id", DataType = "uuid", PrimaryKeyOrder = 2, IsNullable = "NO" },
            new() { Name = "status", DataType = "text", IsNullable = "YES", Comment = "State\n@mcp.enum open, closed" },
            new() { Name = "created", DataType = "timestamptz", IsNullable = "NO", HasDefault = true }
        ]);
        var catalog = new ToolCatalog(new SchemaSnapshot([table], [], "Instructions"), new PostgresDataMcpOptions(), NullLogger.Instance);
        Assert.Equal("Instructions", catalog.Instructions);
        Assert.Equal(2, catalog.Tools.Count);
        var query = catalog.Tools.Single(t => t.Action == "query").Tool;
        Assert.Equal("Search orders", query.Description);
        Assert.Equal("uuid", query.InputSchema.GetProperty("properties").GetProperty("id").GetProperty("format").GetString());
        Assert.Equal(3, query.InputSchema.GetProperty("properties").GetProperty("status").GetProperty("enum").GetArrayLength());
        var get = catalog.Tools.Single(t => t.Action == "get").Tool.InputSchema;
        Assert.Equal(new[] { "tenant", "id" }, get.GetProperty("required").EnumerateArray().Select(x => x.GetString()).ToArray());
    }

    [Fact]
    public void DetectsCollidingSanitizedNames()
    {
        var columns = new[] { new ColumnInfo { Name = "id", DataType = "int4", PrimaryKeyOrder = 1, IsNullable = "NO" } };
        var snapshot = new SchemaSnapshot([new("a b", "", columns), new("a_b", "", columns)], [], "");
        Assert.Throws<InvalidOperationException>(() => new ToolCatalog(snapshot, new PostgresDataMcpOptions(), NullLogger.Instance));
    }

    [Fact]
    public void ProcedureAndAnnotatedWritingFunctionsAreExcludedWhenReadonly()
    {
        var routine = new RoutineSchema("f", "f", new string('a', 64), "", "int4", false, "@mcp.writes", []);
        var proc = new RoutineSchema("p", "p", new string('b', 64), "", "void", false, "", []);
        var catalog = new ToolCatalog(new SchemaSnapshot([], [routine, proc], ""), new PostgresDataMcpOptions(), NullLogger.Instance);
        Assert.Empty(catalog.Tools);
    }

    [Fact]
    public void ExcludingQueryAllowsReservedColumnNames()
    {
        var table = new TableSchema("t", "", [
            new() { Name = "id", DataType = "int4", IsNullable = "NO", PrimaryKeyOrder = 1 },
            new() { Name = "limit", DataType = "_int4", IsNullable = "YES", Comment = "@mcp.example [1,null,3]" }
        ]);
        var options = new PostgresDataMcpOptions
        {
            EnableWrites = true,
            Policy = new ToolPolicy { ExcludedActions = new() { ["t"] = ["query"] } }
        };
        var catalog = new ToolCatalog(new SchemaSnapshot([table], [], ""), options, NullLogger.Instance);
        Assert.DoesNotContain(catalog.Tools, t => t.Action == "query");
        var input = catalog.Tools.Single(t => t.Action == "insert").Tool.InputSchema;
        var property = input.GetProperty("properties").GetProperty("limit");
        Assert.Equal("array", property.GetProperty("type")[0].GetString());
        Assert.Equal(3, property.GetProperty("examples")[0].GetArrayLength());
        Assert.Contains("null", property.GetProperty("items").GetProperty("type").EnumerateArray().Select(v => v.GetString()));
    }
}
