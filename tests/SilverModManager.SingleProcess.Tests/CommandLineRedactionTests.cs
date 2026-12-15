using FluentAssertions;

namespace SilverModManager.SingleProcess.Tests;

public class CommandLineRedactionTests
{
    [Fact]
    public void KeepsTheVerbNameAndOptionNamesAndReplacesValues()
    {
        CommandLineConfigurator.Redact(["nexus-api-key", "--game", "stardewvalley"])
            .Should().Be("nexus-api-key --game …");
    }

    [Fact]
    public void ReplacesPositionalArguments()
    {
        CommandLineConfigurator.Redact(["run", "my-loadout", "--dry-run"])
            .Should().Be("run … --dry-run");
    }

    [Fact]
    public void KeepsTheOptionNameOfAnEqualsForm()
    {
        CommandLineConfigurator.Redact(["run", "--secrets-file=/home/me/secrets.env"])
            .Should().Be("run --secrets-file=…");
    }

    [Fact]
    public void ReplacesEverythingAfterTheSeparator()
    {
        CommandLineConfigurator.Redact(["run", "loadout", "--", "game.exe", "--token", "abc"])
            .Should().Be("run … -- … … …");
    }

    [Fact]
    public void NeverContainsAValue()
    {
        var line = CommandLineConfigurator.Redact(["nexus-api-key", "--apikey", "hunter2", "hunter3"]);
        line.Should().NotContain("hunter");
    }

    [Theory]
    [InlineData("as-main", "nxm://skyrim/mods/1/files/2?key=secret")]
    [InlineData("nxm://skyrim/mods/1/files/2?key=secret", null)]
    public void ALinkInTheStartupArgumentsLeavesNoQueryInTheLine(string first, string? second)
    {
        var args = second is null ? new[] { first } : [first, second];
        var line = CommandLineConfigurator.Redact(args);
        line.Should().NotContain("secret").And.NotContain("key=");
    }

    [Fact]
    public void NoArgumentsGiveAnEmptyLine()
    {
        CommandLineConfigurator.Redact([]).Should().BeEmpty();
    }

    [Theory]
    [InlineData("nxm://skyrim/mods/1/files/2?key=secret&expires=3&user_id=4", "nxm://skyrim/mods/1/files/2")]
    [InlineData("nxm://oauth/callback?code=secret&state=secret", "nxm://oauth/callback")]
    [InlineData("nxm://skyrim/mods/1/files/2?key=secret#secret", "nxm://skyrim/mods/1/files/2")]
    public void ALinkKeepsItsSchemeHostAndPathButNoQueryOrFragment(string link, string expected)
    {
        CommandLineConfigurator.Redact(new Uri(link)).Should().Be(expected);
    }
}
