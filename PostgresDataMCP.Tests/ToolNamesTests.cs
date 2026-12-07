using PostgresDataMCP.Services;

namespace PostgresDataMCP.Tests;

public class ToolNamesTests
{
    [Fact]
    public void SanitizesAndPreservesShortNames()
    {
        Assert.Equal("sales_order_details_query", ToolNames.Create("sales_", "order details_query"));
        Assert.Throws<InvalidOperationException>(() => ToolNames.Create("", ""));
    }

    [Fact]
    public void TruncationIsDeterministicAndDistinguishesNames()
    {
        var first = ToolNames.Create("", new string('a', 70));
        var second = ToolNames.Create("", new string('a', 69) + "b");
        Assert.Equal(64, first.Length);
        Assert.Equal(first, ToolNames.Create("", new string('a', 70)));
        Assert.NotEqual(first, second);
    }
}
