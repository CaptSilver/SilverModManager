using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using SilverModManager.Sdk.Hashes;

namespace SilverModManager.Sdk.Tests.Hashes;

public class Sha256Tests
{
    private static readonly string KnownHex = Convert.ToHexString(SHA256.HashData("abc"u8)).ToLowerInvariant();

    [Fact]
    public void FromHex_ValidInput_MatchesBytes()
    {
        var expectedBytes = Convert.FromHexString(KnownHex);
        var lower = Sha256Value.FromHex(KnownHex);
        var upper = Sha256Value.FromHex(KnownHex.ToUpperInvariant());

        lower.AsSpan().ToArray().Should().Equal(expectedBytes);
        upper.Should().Be(lower);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ba7816bf")]
    [InlineData("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015a")]
    [InlineData("zz7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")]
    [InlineData("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad00")]
    [InlineData("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015adzz")]
    public void FromHex_InvalidInput_ThrowsArgumentException(string input)
    {
        FluentActions.Invoking(() => Sha256Value.FromHex(input))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Json_RoundTrip()
    {
        var value = Sha256Value.FromHex(KnownHex);

        var json = JsonSerializer.Serialize(value);
        var deserialized = JsonSerializer.Deserialize<Sha256Value>(json);

        deserialized.Should().Be(value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ba7816bf")]
    [InlineData("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015a")]
    [InlineData("zz7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")]
    [InlineData("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad00")]
    [InlineData("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015adzz")]
    public void Json_InvalidHex_ThrowsJsonException(string input)
    {
        var json = JsonSerializer.Serialize(input);
        FluentActions.Invoking(() => JsonSerializer.Deserialize<Sha256Value>(json))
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
        FluentActions.Invoking(() => JsonSerializer.Deserialize<Sha256Value>(json))
            .Should().Throw<JsonException>();
    }

    [Fact]
    public void UppercaseHexParsesToTheSameValue()
    {
        Sha256Value.TryParse(KnownHex, out var lower).Should().BeTrue();
        Sha256Value.TryParse(KnownHex.ToUpperInvariant(), out var upper).Should().BeTrue();
        upper.Should().Be(lower);
        lower.ToString().Should().Be(KnownHex);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("zz7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")]
    [InlineData("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad00")]
    public void TryParseRejectsAnythingButSixtyFourHexChars(string input)
    {
        Sha256Value.TryParse(input, out _).Should().BeFalse();
    }

    [Fact]
    public async Task HasherMatchesTheFrameworkDigest()
    {
        var bytes = "hello world"u8.ToArray();
        var actual = await Sha256Hasher.HashAsync(new MemoryStream(bytes), cancellationToken: TestContext.Current.CancellationToken);
        actual.AsSpan().ToArray().Should().Equal(SHA256.HashData(bytes));
    }

    [Fact]
    public void EmptyExpectedNeverMatches()
    {
        Sha256Match.Matches(Sha256Value.From(SHA256.HashData("abc"u8)), "").Should().BeFalse();
        Sha256Match.Matches(Sha256Value.From(SHA256.HashData("abc"u8)), null).Should().BeFalse();
        Sha256Match.Matches(Sha256Value.From(SHA256.HashData("abc"u8)), "not hex").Should().BeFalse();
    }

    [Fact]
    public void MissingActualNeverMatches()
    {
        Sha256Match.Matches(null, KnownHex).Should().BeFalse();
        Sha256Match.Matches(null, "").Should().BeFalse();
        Sha256Match.Matches(null, null).Should().BeFalse();
    }

    [Fact]
    public void EqualDigestsMatchInEitherCase()
    {
        var actual = Sha256Value.From(SHA256.HashData("abc"u8));
        Sha256Match.Matches(actual, KnownHex).Should().BeTrue();
        Sha256Match.Matches(actual, KnownHex.ToUpperInvariant()).Should().BeTrue();
        Sha256Match.Matches(Sha256Value.From(SHA256.HashData("abd"u8)), KnownHex).Should().BeFalse();
    }
}
