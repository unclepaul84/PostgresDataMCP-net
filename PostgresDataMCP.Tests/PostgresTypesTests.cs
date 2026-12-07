using System.Text.Json;
using NpgsqlTypes;
using PostgresDataMCP.Helpers;

namespace PostgresDataMCP.Tests;

public sealed class PostgresTypesTests
{
    [Fact]
    public void NumericBooleanUuidAndJsonValuesPreserveTheirTypes()
    {
        Assert.Equal(12345678901234567890.12345678m,
            PostgresTypes.ConvertValue(JsonSerializer.SerializeToElement(12345678901234567890.12345678m), "numeric"));
        Assert.Equal(false, PostgresTypes.ConvertValue(JsonSerializer.SerializeToElement(false), "bool"));
        var id = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        Assert.Equal(id, PostgresTypes.ConvertValue(JsonSerializer.SerializeToElement(id), "uuid"));
        Assert.Equal("""{"value":[1,true]}""",
            PostgresTypes.ConvertValue(JsonSerializer.SerializeToElement(new { value = new object[] { 1, true } }), "jsonb"));
    }

    [Fact]
    public void ArraysAndNullParametersRetainPostgresElementTypes()
    {
        var array = Assert.IsType<int?[]>(PostgresTypes.ConvertValue(
            JsonSerializer.SerializeToElement(new int?[] { 1, null, 3 }), "_int4"));
        Assert.Equal(new int?[] { 1, null, 3 }, array);
        var parameter = PostgresTypes.Parameter("value", "_int4", null);
        Assert.Equal(NpgsqlDbType.Array | NpgsqlDbType.Integer, parameter.NpgsqlDbType);
        Assert.Equal(DBNull.Value, parameter.Value);
    }

    [Theory]
    [InlineData("2025-06-01T12:34:56+02:00", "2025-06-01T10:34:56Z")]
    [InlineData("2025-06-01T10:34:56Z", "2025-06-01T10:34:56Z")]
    [InlineData("2025-06-01 10:34:56.123456Z", "2025-06-01T10:34:56.123456Z")]
    public void ZonedTimestampsAreNormalizedToUtc(string input, string expected)
    {
        var result = Assert.IsType<DateTime>(
            PostgresTypes.ConvertValue(JsonSerializer.SerializeToElement(input), "timestamptz"));
        Assert.Equal(DateTime.Parse(expected, null, System.Globalization.DateTimeStyles.RoundtripKind), result);
        Assert.Equal(DateTimeKind.Utc, result.Kind);
    }

    [Theory]
    [InlineData("2025-06-01T12:34:56", "timestamp")]
    [InlineData("2025-06-01 12:34:56.123456", "timestamp")]
    public void UnzonedTimestampsRemainUnspecified(string input, string type)
    {
        var result = Assert.IsType<DateTime>(
            PostgresTypes.ConvertValue(JsonSerializer.SerializeToElement(input), type));
        Assert.Equal(DateTimeKind.Unspecified, result.Kind);
    }

    [Theory]
    [InlineData("06/01/2025 12:34:56", "timestamp")]
    [InlineData("2025-06-01T12:34:56Z", "timestamp")]
    [InlineData("2025-06-01T12:34:56", "timestamptz")]
    [InlineData("06/01/2025 12:34:56Z", "timestamptz")]
    public void InvalidOrAmbiguousTimestampsAreRejected(string input, string type)
    {
        Assert.Throws<ArgumentException>(() =>
            PostgresTypes.ConvertValue(JsonSerializer.SerializeToElement(input), type));
    }
}
