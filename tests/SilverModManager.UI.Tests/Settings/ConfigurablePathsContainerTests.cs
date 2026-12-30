using FluentAssertions;
using NexusMods.Paths;
using SilverModManager.Sdk;
using SilverModManager.Sdk.Settings;
using SilverModManager.UI.Sdk.Settings;

namespace SilverModManager.UI.Tests.Settings;

/// <summary>
/// <see cref="ConfigurablePathsContainer"/> compares path arrays by element path value rather than array reference,
/// so re-picking the same Storage Location does not mark the setting dirty or lose default status.
/// </summary>
public class ConfigurablePathsContainerTests
{
    private static PropertyConfig MakeConfig() => new(
        Name: "ArchiveLocations",
        PropertyType: typeof(ConfigurablePath[]),
        Options: new PropertyOptionsWrapper
        {
            Section = SectionId.DefaultValue,
            DisplayName = "Storage Location",
            DescriptionFactory = static _ => "Archive storage location",
        },
        ContainerOptions: new ConfigurablePathsContainerOption(),
        GetValue: static _ => Array.Empty<ConfigurablePath>(),
        GetDefaultValue: static _ => Array.Empty<ConfigurablePath>(),
        Update: static (_, _) => { });

    [Fact]
    public void DistinctArraysWithEqualPaths_AreDefaultAndUnchanged()
    {
        ConfigurablePath[] value = [new(KnownPath.LocalApplicationDataDirectory, "SilverModManager/DataModel/Archives")];
        ConfigurablePath[] defaultValue = [new(KnownPath.LocalApplicationDataDirectory, "SilverModManager/DataModel/Archives")];

        var container = new ConfigurablePathsContainer(value, defaultValue, MakeConfig());

        container.IsDefault.Should().BeTrue("two distinct arrays with equal ConfigurablePath elements represent the same setting value");
        container.HasChanged.Should().BeFalse();
    }

    [Fact]
    public void ReassigningNewArrayWithSameExplicitPath_KeepsHasChangedFalse()
    {
        var explicitPath = FileSystem.Shared.GetKnownPath(KnownPath.LocalApplicationDataDirectory)
            .Combine("SilverModManager/DataModel/Archives")
            .ToString();
        ConfigurablePath[] initial = [new(null, explicitPath)];
        ConfigurablePath[] defaultValue = [new(null, explicitPath)];
        var container = new ConfigurablePathsContainer(initial, defaultValue, MakeConfig());

        container.CurrentValue = [new ConfigurablePath(null, explicitPath)];

        container.HasChanged.Should().BeFalse("re-picking the already-configured path must not mark the setting dirty");
        container.IsDefault.Should().BeTrue();
    }

    [Fact]
    public void AssigningExplicitPathMatchingKnownPathDefault_KeepsHasChangedFalseAndIsDefaultTrue()
    {
        var knownDefault = new ConfigurablePath(KnownPath.LocalApplicationDataDirectory, "SilverModManager/DataModel/Archives");
        var resolvedPath = knownDefault.ToPath(FileSystem.Shared).ToString();

        var container = new ConfigurablePathsContainer([knownDefault], [knownDefault], MakeConfig());

        container.CurrentValue = [new ConfigurablePath(null, resolvedPath)];

        container.HasChanged.Should().BeFalse("an explicit path resolving to the same location as the KnownPath default is a no-op pick");
        container.IsDefault.Should().BeTrue("an explicit path resolving to the same location as the default is still the default");
    }

    [Fact]
    public void AssigningDifferentPath_SetsHasChangedTrueAndIsDefaultFalse()
    {
        var knownDefault = new ConfigurablePath(KnownPath.LocalApplicationDataDirectory, "SilverModManager/DataModel/Archives");
        var otherPath = FileSystem.Shared.GetKnownPath(KnownPath.LocalApplicationDataDirectory)
            .Combine("SilverModManager/DataModel/OtherArchives")
            .ToString();

        var container = new ConfigurablePathsContainer([knownDefault], [knownDefault], MakeConfig());

        container.CurrentValue = [new ConfigurablePath(null, otherPath)];

        container.HasChanged.Should().BeTrue();
        container.IsDefault.Should().BeFalse();
    }
}
