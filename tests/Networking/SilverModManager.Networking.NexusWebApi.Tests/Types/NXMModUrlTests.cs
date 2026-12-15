using FluentAssertions;
using SilverModManager.Abstractions.NexusWebApi.Types;

namespace SilverModManager.Networking.NexusWebApi.Tests.Types;

// ReSharper disable once InconsistentNaming
public class NXMModUrlTests
{
    [Fact]
    public void CanParseBasicModUrls()
    {
        var parsed = NXMUrl.Parse("nxm://skyrim/mods/123/files/456");
        parsed.UrlType.Should().Be(NXMUrlType.Mod);
        parsed.Mod.Game.Should().Be("skyrim");
        parsed.Mod.ModId.Value.Should().Be(123u);
        parsed.Mod.FileId.Value.Should().Be(456u);
        parsed.Key.Should().BeNull();
        parsed.ExpireTime.Should().BeNull();
        parsed.User.Should().BeNull();
    }

    [Fact]
    public void CanParsePersonalizedModUrls()
    {
        var parsed = NXMUrl.Parse("nxm://skyrim/mods/123/files/456?key=key&expires=1676541088&user_id=12345");
        parsed.Key!.Value.Value.Should().Be("key");
        parsed.ExpireTime.Should().NotBeNull();
        parsed.ExpireTime!.Value.Should().Be(DateTime.UnixEpoch.AddSeconds(1676541088));
        parsed.User.Should().NotBeNull();
        parsed.User!.Value.Value.Should().Be(12345);
    }

    [Fact]
    public void CanParseCollectionUrls()
    {
        var parsed = NXMUrl.Parse("nxm://skyrim/collections/slug/revisions/42");
        parsed.UrlType.Should().Be(NXMUrlType.Collection);
        parsed.Collection.Game.Should().Be("skyrim");
        parsed.Collection.Slug.Value.Should().Be("slug");
        parsed.Collection.Revision.Value.Should().Be(42u);
    }

    [Fact]
    public void CanParseOAuthUrls()
    {
        var parsed = NXMUrl.Parse("nxm://oauth/callback?code=code&state=state");
        parsed.UrlType.Should().Be(NXMUrlType.OAuth);
        parsed.OAuth.Code.Should().Be("code");
        parsed.OAuth.State.Should().Be("state");
    }

    [Fact]
    public void ToleratesUnknownParameters()
    {
        var parsed = NXMUrl.Parse("nxm://skyrim/mods/123/files/456?whatdis=value");
        parsed.Should().NotBeNull();
    }

    [Theory]
    [InlineData("notnxm://skyrim/mods/123/files/456")]
    [InlineData("nxm://skyrim/invalid/123/files/456")]
    [InlineData("nxm://skyrim/mods/notanumber/files/456")]
    [InlineData("nxm://skyrim/mods/123/invalid/456")]
    [InlineData("nxm://skyrim/mods/123/files/notanumber")]
    [InlineData("nxm://skyrim/mods/123/files")]
    [InlineData("nxm://skyrim/mods/123/files/456/toomuch")]
    public void RejectsInvalidUrls(string url)
    {
        url.Invoking(NXMUrl.Parse).Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("nxm://skyrim/mods/99999999999/files/1")]
    [InlineData("nxm://skyrim/mods/1/files/99999999999")]
    [InlineData("nxm://skyrim/collections/slug/revisions/99999999999999999999999")]
    public void RejectsIdsTooLargeForTheirType(string url)
    {
        url.Invoking(NXMUrl.Parse).Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("notnxm://skyrim/mods/123/files/456?key=secret")]
    [InlineData("nxm://skyrim/mods/notanumber/files/456?key=secret&expires=1")]
    [InlineData("nxm://skyrim/collections/slug/revisions/x?key=secret")]
    [InlineData("nxm://skyrim/invalid/123/files/456?key=secret")]
    [InlineData("nxm://oauth/other?code=secret")]
    public void RejectionMessagesLeaveTheQueryOut(string url)
    {
        url.Invoking(NXMUrl.Parse).Should().Throw<ArgumentException>().Which.Message.Should().NotContain("secret");
    }

    [Theory]
    [InlineData("nxm://skyrim/mods/123/files/456?key=secret&expires=1676541088&user_id=12345", "nxm://skyrim/mods/123/files/456")]
    [InlineData("nxm://skyrim/collections/slug/revisions/42?key=secret", "nxm://skyrim/collections/slug/revisions/42")]
    [InlineData("nxm://oauth/callback?code=secret&state=secret", "nxm://oauth/callback")]
    [InlineData("nxm://skyrim/mods/123/files/456", "nxm://skyrim/mods/123/files/456")]
    public void TheLogFormHasNoQuery(string url, string expected)
    {
        NXMUrl.Parse(url).ForLog.Should().Be(expected);
    }
}
