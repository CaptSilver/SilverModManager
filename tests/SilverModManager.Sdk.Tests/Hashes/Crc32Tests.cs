using FluentAssertions;
using System.Text.Json;
using SilverModManager.Sdk.Hashes;

namespace SilverModManager.Sdk.Tests.Hashes;

public class Crc32Tests
{
    [Fact]
    public void Test_Json()
    {
        var value = Crc32Value.From(0xB0AB256A);

        var wrapper = JsonSerializer.Deserialize<Wrapper>("""{ "Value": "B0AB256A" }""");
        wrapper.Should().NotBeNull();
        wrapper!.Value.Should().Be(value);

        var json = JsonSerializer.Serialize(wrapper);
        var wrapper2 = JsonSerializer.Deserialize<Wrapper>(json);
        wrapper2.Should().NotBeNull();
        wrapper2!.Value.Should().Be(value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("B0AB")]
    [InlineData("B0AB256")]
    [InlineData("ZZZZZZZZ")]
    [InlineData("B0AB256G")]
    [InlineData("B0AB256A00")]
    [InlineData("B0AB256Azz")]
    public void Deserialize_InvalidHex_ThrowsJsonException(string input)
    {
        var json = $$"""{ "Value": {{JsonSerializer.Serialize(input)}} }""";
        FluentActions.Invoking(() => JsonSerializer.Deserialize<Wrapper>(json))
            .Should().Throw<JsonException>();
    }

    [Theory]
    [InlineData("""{ "Value": null }""")]
    [InlineData("""{ "Value": 12345 }""")]
    [InlineData("""{ "Value": true }""")]
    [InlineData("""{ "Value": {} }""")]
    [InlineData("""{ "Value": [] }""")]
    public void Deserialize_NonStringToken_ThrowsJsonException(string json)
    {
        FluentActions.Invoking(() => JsonSerializer.Deserialize<Wrapper>(json))
            .Should().Throw<JsonException>();
    }
}

file class Wrapper
{
    public Crc32Value Value { get; set; }
}
