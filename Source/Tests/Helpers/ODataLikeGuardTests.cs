using PortwayApi.Classes;
using PortwayApi.Services.Providers;
using Xunit;

namespace PortwayApi.Tests.Helpers;

public sealed class ODataLikeGuardTests
{
    private static readonly ODataToSqlConverter Converter = new([new MsSqlProvider(), new PostgreSqlProvider(), new MySqlProvider(), new SqliteProvider()]);

    [Theory]
    [InlineData(SqlProviderType.SqlServer, "a_b", "%a!_b%")]
    [InlineData(SqlProviderType.PostgreSql, "a_b", "%a!_b%")]
    [InlineData(SqlProviderType.MySql, "a_b", "%a!_b%")]
    [InlineData(SqlProviderType.Sqlite, "a_b", "%a!_b%")]
    [InlineData(SqlProviderType.Sqlite, "50%!", "%50!%!!%")]
    [InlineData(SqlProviderType.SqlServer, "x[1]", "%x![1]%")]
    [InlineData(SqlProviderType.Sqlite, "plain", "%plain%")]
    public void ContainsValueIsEscapedOnce(SqlProviderType provider, string value, string expected)
    {
        var (_, parameters) = Converter.ConvertToSQL("dbo.Items", new() { ["filter"] = $"contains(Name,'{value}')" }, provider);

        Assert.Contains(expected, parameters.Values);
    }

    [Theory]
    [InlineData("Id div 0 eq 1")]
    [InlineData("Id mod 0 eq 1")]
    [InlineData("Id div 0.0 eq 1")]
    [InlineData("not (Code eq 'A' and Id eq 4 div 0)")]
    [InlineData("Code add 1 eq 2")]
    [InlineData("1 mul Code eq 2")]
    [InlineData("-Code eq 1")]
    [InlineData("Id add 'x' eq 1")]
    [InlineData("round(Id div 0) eq 1")]
    public void InvalidCalculation_Refused(string filter) =>
        Assert.Throws<PortwayApi.Helpers.ODataFilterException>(() => PortwayApi.Helpers.ODataLikeGuard.Check(filter, column => column == "Code"));

    [Theory]
    [InlineData("Id div 2 eq 1")]
    [InlineData("Id add 0 eq 1")]
    [InlineData("length(Code) add 1 eq 2")]
    [InlineData("-Id eq 1")]
    [InlineData("Code eq '1'")]
    public void ValidCalculation_Accepted(string filter) =>
        PortwayApi.Helpers.ODataLikeGuard.Check(filter, column => column == "Code");

    [Fact]
    public void InLists_LimitAppliesToTheWholeFilter()
    {
        static string In(int count) => $"Id in ({string.Join(',', Enumerable.Range(1, count))})";

        PortwayApi.Helpers.ODataLikeGuard.Check(In(2000));
        Assert.Throws<PortwayApi.Helpers.ODataFilterException>(() => PortwayApi.Helpers.ODataLikeGuard.Check(In(2001)));
        Assert.Throws<PortwayApi.Helpers.ODataFilterException>(() => PortwayApi.Helpers.ODataLikeGuard.Check($"{In(1500)} or {In(501)}"));
    }
}
