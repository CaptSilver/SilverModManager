using FluentAssertions;
using Xunit;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Abstractions.IndexSegments;
using SilverModManager.MnemonicDB.Abstractions.Query.SliceDescriptors;
using SilverModManager.MnemonicDB.Storage.RocksDbBackend;
using static SilverModManager.MnemonicDB.Tests.ScriptedDatomEnumerator;

namespace SilverModManager.MnemonicDB.Tests;

public class TimeFilteredRetractionEnumeratorTests
{
    private static readonly EntityIdSlice Slice = new(EntityId.From(0));

    private static List<byte[]> ReadAll(ref TimeFilteredRetractionEnumerator<ScriptedDatomEnumerator> enumerator)
    {
        var seen = new List<byte[]>();
        while (enumerator.MoveNext(Slice))
            seen.Add(enumerator.Current.Span.ToArray());
        return seen;
    }

    [Fact]
    public void ConsecutiveAssertionsAreReturnedIntact()
    {
        // Each value is shorter than the one before it, so a cache that is shared with the
        // peeked datom gets overwritten in place instead of reallocated.
        var first = Datom(1, 1, false, 1, 1, 1, 1, 1, 1, 1, 1);
        var second = Datom(2, 2, false, 2, 2, 2, 2);
        var third = Datom(3, 3, false, 3);

        var enumerator = new TimeFilteredRetractionEnumerator<ScriptedDatomEnumerator>(
            new ScriptedDatomEnumerator(first, second, third), Tx(10));

        try
        {
            ReadAll(ref enumerator).Should().Equal([first, second, third], (a, b) => a.SequenceEqual(b));
        }
        finally
        {
            enumerator.Dispose();
        }
    }

    [Fact]
    public void AssertionFollowedByItsRetractionIsDropped()
    {
        var kept = Datom(3, 3, false, 9);
        var enumerator = new TimeFilteredRetractionEnumerator<ScriptedDatomEnumerator>(
            new ScriptedDatomEnumerator(
                Datom(1, 1, false, 5, 5),
                Datom(1, 2, true, 5, 5),
                kept),
            Tx(10));

        try
        {
            ReadAll(ref enumerator).Should().Equal([kept], (a, b) => a.SequenceEqual(b));
        }
        finally
        {
            enumerator.Dispose();
        }
    }

    [Fact]
    public void DatomsAfterTheTransactionAreSkipped()
    {
        var visible = Datom(1, 1, false, 1);
        var enumerator = new TimeFilteredRetractionEnumerator<ScriptedDatomEnumerator>(
            new ScriptedDatomEnumerator(visible, Datom(2, 5, false, 2)), Tx(2));

        try
        {
            ReadAll(ref enumerator).Should().Equal([visible], (a, b) => a.SequenceEqual(b));
        }
        finally
        {
            enumerator.Dispose();
        }
    }

    [Fact]
    public unsafe void DisposeReleasesTheCaches()
    {
        var enumerator = new TimeFilteredRetractionEnumerator<ScriptedDatomEnumerator>(
            new ScriptedDatomEnumerator(Datom(1, 1, false, 1), Datom(2, 2, false, 2)), Tx(10));

        enumerator.MoveNext(Slice).Should().BeTrue();
        ((nint)enumerator.Current.Base).Should().NotBe(0);

        enumerator.Dispose();

        // A disposed PtrCache drops its pointer, so a leaked block would still be visible here.
        ((nint)enumerator.Current.Base).Should().Be(0);
    }

    [Fact]
    public unsafe void AddRangeLeavesTheCachesWithTheCallersEnumerator()
    {
        var enumerator = new TimeFilteredRetractionEnumerator<ScriptedDatomEnumerator>(
            new ScriptedDatomEnumerator(Datom(1, 1, false, 1), Datom(2, 2, false, 2)), Tx(10));
        using var builder = new IndexSegmentBuilder(new AttributeCache());

        try
        {
            builder.AddRange(ref enumerator, Slice);

            // The allocations must sit in the caller's variable, or nobody can free them.
            ((nint)enumerator.Current.Base).Should().NotBe(0);
        }
        finally
        {
            enumerator.Dispose();
        }

        ((nint)enumerator.Current.Base).Should().Be(0);
    }
}
