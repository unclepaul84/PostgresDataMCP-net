using System.Text.Json;
using PostgresDataMCP.Services;

namespace PostgresDataMCP.Tests;

public class ToolPolicyTests
{
    [Fact]
    public void AppliesWriteGateThenActionAndToolRestrictions()
    {
        var policy = ToolPolicyDocument.Parse("""
            {"Version":"1.0","Policy":{"Excluded_Actions":{"*":["delete"]},
              "Allowed_Actions":{"orders":["query","get"]},"Excluded_Tools":["orders_q*"]}}
            """).Policy;
        Assert.Equal("writes disabled", policy.ExclusionReason("orders_delete", "orders", "delete", false, null, true, false));
        Assert.Equal("excluded action", policy.ExclusionReason("orders_delete", "orders", "delete", false, null, true, true));
        Assert.Equal("action not allowed", policy.ExclusionReason("orders_update", "orders", "update", false, null, true, true));
        Assert.Equal("excluded tool", policy.ExclusionReason("orders_query", "orders", "query", false, null, false, false));
        Assert.Null(policy.ExclusionReason("orders_get", "orders", "get", false, null, false, false));
    }

    [Fact]
    public void RejectsUnknownAndInvalidPolicyMembers()
    {
        Assert.Throws<JsonException>(() => ToolPolicyDocument.Parse("""{"Version":"1.0","Policy":{"Other":[]}}"""));
        Assert.Throws<JsonException>(() => ToolPolicyDocument.Parse("""{"Version":"1.0","Policy":{"Excluded_Actions":{"*":["read"]}}}"""));
        Assert.Throws<JsonException>(() => ToolPolicyDocument.Parse("""{"Version":"1.0","Policy":null}"""));
        Assert.Throws<JsonException>(() => ToolPolicyDocument.Parse("""{"Version":"1.0"}"""));
    }
}
