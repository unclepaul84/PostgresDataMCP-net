using PostgresDataMCP.Services;

namespace PostgresDataMCP.Tests;

public class CommentDslTests
{
    [Fact]
    public void ReadsDescriptionsAndRepeatedContinuedAnnotations()
    {
        var result = CommentDsl.Parse("Orders\n@mcp.query.example first \\\n next\n@mcp.query.example second", CommentObject.Table);
        Assert.Equal("Orders", result.Description);
        Assert.Equal(new[] { "first next", "second" }, result.GetAll("query.example"));
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void WarnsOrFailsForUnknownMalformedAndUnterminatedLines()
    {
        const string input = "@mcp.unknown value\n@mcp.name\n@mcp.description   \n@mcp.name ending\\";
        Assert.Equal(4, CommentDsl.Parse(input, CommentObject.Table).Warnings.Count);
        Assert.Throws<InvalidOperationException>(() => CommentDsl.Parse(input, CommentObject.Table, strict: true));
    }

    [Fact]
    public void SanitizesAndLimitsAgentVisibleText()
    {
        var result = CommentDsl.Parse(" hello\tworld\u0001!\n@mcp.description  long   text", CommentObject.Column, maxLength: 8);
        Assert.Equal("hello wo", result.Description);
        Assert.Equal("long tex", result.Get("description"));
    }

    [Fact]
    public void OnlyRoutineFlagsAllowEmptyValues()
    {
        var result = CommentDsl.Parse("@mcp.readonly\n@mcp.writes yes\n@mcp.param.id identifier", CommentObject.Routine);
        Assert.Equal("", result.Get("readonly"));
        Assert.Equal("identifier", result.Get("param.id"));
        Assert.Single(result.Warnings);
    }
}
