using System.Text.Json;
using OpenClaw.Core.Observability;
using Xunit;

namespace OpenClaw.Tests;

public sealed class HarnessCanonicalJsonTests
{
    [Fact]
    public void Canonicalize_WhenPropertyOrderDiffers_ShouldProduceIdenticalText()
    {
        const string expected = """{"a":{"x":true,"y":[3,1,2]},"b":1}""";

        Assert.Equal(expected, HarnessCanonicalJson.Canonicalize("""{ "b": 1, "a": { "y": [3, 1, 2], "x": true } }"""));
        Assert.Equal(expected, HarnessCanonicalJson.Canonicalize(expected));
    }

    [Fact]
    public void Canonicalize_WhenArrayOrderDiffers_ShouldProduceDifferentText()
        => Assert.NotEqual(HarnessCanonicalJson.Canonicalize("[1,2]"), HarnessCanonicalJson.Canonicalize("[2,1]"));

    [Fact]
    public void Canonicalize_WhenNumbersAndStringsHaveSpecialForms_ShouldPreserveNumberSpellingAndStringValue()
        => Assert.Equal("""{"n":1.50,"s":"a\"b","z":null}""",
            HarnessCanonicalJson.Canonicalize("""{"z":null,"s":"a\"b","n":1.50}"""));

    [Theory]
    [InlineData("{")]
    [InlineData("""{"a":1,"a":2}""")]
    [InlineData("""{"x":{"a":1,"\u0061":2}}""")]
    public void Canonicalize_WhenJsonIsInvalidOrAmbiguous_ShouldThrowJsonException(string json)
        => Assert.ThrowsAny<JsonException>(() => HarnessCanonicalJson.Canonicalize(json));
}
