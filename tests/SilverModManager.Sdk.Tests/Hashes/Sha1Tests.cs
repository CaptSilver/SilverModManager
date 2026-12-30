using System.Text.Json;
using FluentAssertions;
using SilverModManager.Sdk.Hashes;

namespace SilverModManager.Sdk.Tests.Hashes;

public class Sha1Tests : HasherTestBase<Sha1Value, Sha1Hasher, Sha1Tests>, IHasherTestData<Sha1Value>
{
    [Theory]
    [InlineData("40C47F6AE2760000140000000000000030C67F6A")]
    public void Test_Hex(string input)
    {
        var expectedBytes = Convert.FromHexString(input);

        var value = Sha1Value.FromHex(input);
        var actualBytes = value.AsSpan().ToArray();

        actualBytes.SequenceEqual(expectedBytes).Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("40C47F6A")]
    [InlineData("40C47F6AE2760000140000000000000030C67F6")]
    [InlineData("ZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZ")]
    [InlineData("40C47F6AE2760000140000000000000030C67F6G")]
    [InlineData("40C47F6AE2760000140000000000000030C67F6A00")]
    [InlineData("40C47F6AE2760000140000000000000030C67F6Azz")]
    public void FromHex_InvalidInput_ThrowsArgumentException(string input)
    {
        FluentActions.Invoking(() => Sha1Value.FromHex(input))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Json_RoundTrip()
    {
        var value = Sha1Value.FromHex("40C47F6AE2760000140000000000000030C67F6A");

        var json = JsonSerializer.Serialize(value);
        var deserialized = JsonSerializer.Deserialize<Sha1Value>(json);

        deserialized.Should().Be(value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("40C47F6A")]
    [InlineData("40C47F6AE2760000140000000000000030C67F6")]
    [InlineData("ZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZ")]
    [InlineData("40C47F6AE2760000140000000000000030C67F6G")]
    [InlineData("40C47F6AE2760000140000000000000030C67F6A00")]
    [InlineData("40C47F6AE2760000140000000000000030C67F6Azz")]
    public void Json_InvalidHex_ThrowsJsonException(string input)
    {
        var json = JsonSerializer.Serialize(input);
        FluentActions.Invoking(() => JsonSerializer.Deserialize<Sha1Value>(json))
            .Should().Throw<JsonException>();
    }

    [Theory]
    [InlineData("null")]
    [InlineData("12345")]
    [InlineData("true")]
    [InlineData("{}")]
    [InlineData("[]")]
    public void Json_NonStringToken_ThrowsJsonException(string json)
    {
        FluentActions.Invoking(() => JsonSerializer.Deserialize<Sha1Value>(json))
            .Should().Throw<JsonException>();
    }

    public static IEnumerable<(string input, Sha1Value expected)> GetTestData()
    {
        yield return ("foo bar baz", Sha1Value.FromHex("c7567e8b39e2428e38bf9c9226ac68de4c67dc39"));
    }
}
