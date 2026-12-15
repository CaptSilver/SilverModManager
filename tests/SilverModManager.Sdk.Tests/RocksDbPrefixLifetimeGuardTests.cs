using FluentAssertions;

namespace SilverModManager.Sdk.Tests;

/// <summary>
/// The native prefix extractor hands RocksDB a pointer into a small per-thread ring of slots and
/// never frees it, which is safe only while RocksDB uses each result before the next few calls.
/// These options make RocksDB keep one result for a whole scan or build a different filter layout,
/// so setting any of them needs the extractor reworked first.
/// </summary>
public class RocksDbPrefixLifetimeGuardTests
{
    private const string ExtractorFile = "src/SilverModManager.MnemonicDB/Storage/RocksDbBackend/NativePrefixExtractor.cs";

    internal static readonly string[] ForbiddenOptions =
    [
        "PrefixSameAsStart",
        "prefix_same_as_start",
        "insert_with_hint",
        "PartitionFilters",
        "partition_filters",
        "SetIndexType",
        "PlainTable",
        "MemtablePrefixBloom",
        "memtable_prefix_bloom",
    ];

    internal static bool UsesForbiddenOption(string line)
        => ForbiddenOptions.Any(option => line.Contains(option, StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void Test_UsesForbiddenOption_IsCaseInsensitive()
    {
        UsesForbiddenOption("options.SetPrefixSameAsStart(true);").Should().BeTrue();
        UsesForbiddenOption("rocksdb_readoptions_set_prefix_same_as_start(o, 1);").Should().BeTrue();
        UsesForbiddenOption("options.SetTotalOrderSeek(false);").Should().BeFalse();
    }

    [Fact]
    public void Test_NoRocksDbOptionKeepsAPrefixResultAliveLongerThanTheRingAllows()
    {
        var root = RepoScanGuard.FindRepoRoot();
        var files = RepoScanGuard.EnumerateFiles(root, "src", includeVendored: true, "*.cs")
            .Where(file => file != ExtractorFile);

        var hits = RepoScanGuard.FindLines(root, files, UsesForbiddenOption);

        hits.Should().BeEmpty(
            "these options make RocksDB hold a prefix-extractor result longer than the per-thread ring keeps it; see NativePrefixExtractor");
    }
}
