using System.Text;
using HyperVolume.Agent.Configuration;

namespace HyperVolume.Agent.Tests;

public sealed class RepeatedJsonKeysTests
{
    [Theory]
    [InlineData("""{ "schemaVersion": 1, "schemaVersion": 1 }""", "schemaVersion")]
    [InlineData("""{ "Pools": { "AllowImplicit": true, "AllowImplicit": false } }""", "Pools.AllowImplicit")]
    [InlineData("""{ "Pools": { "Overrides": [ { "Name": "a" }, { "Name": "b", "QuotaGB": 1, "Name": "c" } ] } }""", "Pools.Overrides[1].Name")]
    [InlineData("""{ "a": [ 1, [ 2, { "x": 1, "x": 2 } ] ] }""", "a[1][1].x")]
    [InlineData("{ // comment\n \"Capacity\": {}, \"Capacity\": {}, }", "Capacity")]
    public void FindFirst_NamesTheRepeatedPropertyAndWhere(string json, string expected) =>
        Assert.Equal(expected, RepeatedJsonKeys.FindFirst(Encoding.UTF8.GetBytes(json)));

    [Theory]
    [InlineData("""{ "Pools": { "Name": 1 }, "Leases": { "Name": 1 } }""")]
    [InlineData("""{ "a": [ { "x": 1 }, { "x": 2 } ] }""")]
    [InlineData("""{ "Pools": 1, "pools": 2 }""")] // case-variant keys aren't repeats for JsonObject either
    [InlineData("""{ "broken": """)]
    public void FindFirst_IsNull_WhenNothingRepeats_OrTheJsonIsBroken(string json) =>
        Assert.Null(RepeatedJsonKeys.FindFirst(Encoding.UTF8.GetBytes(json)));

    [Fact]
    public void Describe_NeverPassesDotNetsText()
    {
        var message = RepeatedJsonKeys.Describe(Encoding.UTF8.GetBytes("""{ "schemaVersion": 1, "schemaVersion": 1 }"""));

        Assert.Equal("The file repeats the property 'schemaVersion' (each key may appear once per object).", message);
        Assert.DoesNotContain("Parameter", message, StringComparison.Ordinal);
    }
}
