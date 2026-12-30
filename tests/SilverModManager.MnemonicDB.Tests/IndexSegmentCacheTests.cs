using FluentAssertions;
using NexusMods.Paths;
using NSubstitute;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Abstractions.IndexSegments;
using SilverModManager.MnemonicDB.Caching;
using Xunit;

namespace SilverModManager.MnemonicDB.Tests;

public class IndexSegmentCacheTests
{
    private static void SpinUntilTimestampAdvances(long previous)
    {
        var spins = 0;
        while (TimeProvider.System.GetTimestamp() <= previous && spins++ < 10_000_000)
        {
            Thread.SpinWait(10);
        }

        TimeProvider.System.GetTimestamp().Should().BeGreaterThan(previous);
    }

    private sealed class TestCacheStrategy : CacheStrategy<int, byte[]>
    {
        private readonly int _entrySize;

        public TestCacheStrategy(int entrySize = 10)
        {
            _entrySize = entrySize;
        }

        public Dictionary<int, int> GetBytesCalls { get; } = new();

        public override Memory<byte> GetBytes(int key)
        {
            GetBytesCalls[key] = GetBytesCalls.GetValueOrDefault(key) + 1;
            var data = new byte[_entrySize];
            Array.Fill(data, (byte)(key & 0xFF));
            return data;
        }

        public override byte[] GetValue(int key, IDb db, Memory<byte> bytes)
        {
            return bytes.ToArray();
        }

        public override IEnumerable<int> GetKeysFromRecentlyAdded(IndexSegment segment)
        {
            yield break;
        }
    }

    private static CacheRoot<int> CreateRootWithTimestamps(params (int Key, long LastAccessed, int ByteLength)[] entries)
    {
        var root = CacheRoot<int>.Create();
        var builder = root.Cache.ToBuilder();
        var totalSize = Size.Zero;

        foreach (var (key, lastAccessed, byteLength) in entries)
        {
            var data = new byte[byteLength];
            Array.Fill(data, (byte)(key & 0xFF));
            var value = new CacheValue(data) { LastAccessed = lastAccessed };
            builder[key] = value;
            totalSize += Size.FromLong(byteLength);
        }

        return new CacheRoot<int>(totalSize, builder.ToImmutable());
    }

    [Fact]
    public void CacheRoot_Evict_PastMaxEntries_EvictsOldestAndRetainsNewest()
    {
        var root = CreateRootWithTimestamps(
            (1, 100, 10),
            (2, 200, 10),
            (3, 300, 10));

        var evictedOne = root.Evict(maxSize: Size.FromLong(1000), maxEntries: 2, evictPercentage: 1.0);
        evictedOne.Cache.Keys.Should().BeEquivalentTo([2, 3]);
        evictedOne.Size.Should().Be(Size.FromLong(20));

        var evictedTwo = root.Evict(maxSize: Size.FromLong(1000), maxEntries: 2, evictPercentage: 0.5);
        evictedTwo.Cache.Keys.Should().BeEquivalentTo([3]);
        evictedTwo.Size.Should().Be(Size.FromLong(10));
    }

    [Fact]
    public void CacheRoot_Evict_PastMaxBytes_EvictsOldestAndRetainsNewest()
    {
        var root = CreateRootWithTimestamps(
            (1, 100, 10),
            (2, 200, 10),
            (3, 300, 10));

        var evicted = root.Evict(maxSize: Size.FromLong(20), maxEntries: 100, evictPercentage: 0.5);

        evicted.Cache.Keys.Should().BeEquivalentTo([3]);
        evicted.Size.Should().Be(Size.FromLong(10));
    }

    [Fact]
    public void CacheRoot_Evict_WithinLimits_ReturnsSameInstance()
    {
        var root = CreateRootWithTimestamps(
            (1, 100, 10),
            (2, 200, 10));

        var result = root.Evict(maxSize: Size.FromLong(20), maxEntries: 2, evictPercentage: 0.5);

        result.Should().BeSameAs(root);
        result.Cache.Count.Should().Be(2);
    }

    [Fact]
    public void CacheValue_Hit_UpdatesStoredLastAccessedInPlace()
    {
        var root = CacheRoot<int>.Create().With(1, new byte[8]);
        if (!root.Cache.TryGetValue(1, out var entry))
        {
            Assert.Fail("Expected key 1 to exist in cache.");
            return;
        }

        var before = entry.LastAccessed;
        SpinUntilTimestampAdvances(before);

        entry.Hit();

        root.Cache[1].LastAccessed.Should().BeGreaterThan(before);
    }

    [Fact]
    public void CacheRoot_With_OverwritingKey_TracksReplacedByteSize()
    {
        var root = CacheRoot<int>.Create()
            .With(1, new byte[10])
            .With(1, new byte[25]);

        root.Cache.Count.Should().Be(1);
        root.Size.Should().Be(Size.FromLong(25));
    }

    [Fact]
    public void IndexSegmentCache_GetValue_HitRefreshesLastAccessedSoOlderUnrefreshedEntriesEvictFirst()
    {
        var db = Substitute.For<IDb>();
        var strategy = new TestCacheStrategy(entrySize: 10)
        {
            MaxEntries = 3,
            MaxBytes = Size.MB,
            EvictPercentage = 0.7, // desiredEntries = (int)(3 * 0.7) = 2
        };
        var cache = new IndexSegmentCache<int, byte[]>(strategy);

        // Insert 1, 2, 3 in ascending timestamp order.
        cache.GetValue(1, db, out var hit).Should().Equal(Enumerable.Repeat((byte)1, 10));
        hit.Should().BeFalse();
        SpinUntilTimestampAdvances(TimeProvider.System.GetTimestamp());

        cache.GetValue(2, db, out hit).Should().Equal(Enumerable.Repeat((byte)2, 10));
        hit.Should().BeFalse();
        SpinUntilTimestampAdvances(TimeProvider.System.GetTimestamp());

        cache.GetValue(3, db, out hit).Should().Equal(Enumerable.Repeat((byte)3, 10));
        hit.Should().BeFalse();
        SpinUntilTimestampAdvances(TimeProvider.System.GetTimestamp());

        // Hit key 1 so it becomes newer than keys 2 and 3.
        cache.GetValue(1, db, out hit).Should().Equal(Enumerable.Repeat((byte)1, 10));
        hit.Should().BeTrue();
        SpinUntilTimestampAdvances(TimeProvider.System.GetTimestamp());

        // Inserting key 4 crosses MaxEntries (4 > 3) and evicts down to 2 entries:
        // keys 2 and 3 must be evicted, while refreshed key 1 and newly inserted key 4 remain.
        cache.GetValue(4, db, out hit).Should().Equal(Enumerable.Repeat((byte)4, 10));
        hit.Should().BeFalse();

        cache.GetValue(1, db, out var hit1After).Should().Equal(Enumerable.Repeat((byte)1, 10));
        hit1After.Should().BeTrue("key 1 was refreshed by Hit() before eviction");

        cache.GetValue(4, db, out var hit4After).Should().Equal(Enumerable.Repeat((byte)4, 10));
        hit4After.Should().BeTrue("key 4 was just inserted and must not be evicted immediately");

        cache.GetValue(2, db, out var hit2After).Should().Equal(Enumerable.Repeat((byte)2, 10));
        hit2After.Should().BeFalse("key 2 was the oldest entry and should have been evicted");

        cache.GetValue(3, db, out var hit3After).Should().Equal(Enumerable.Repeat((byte)3, 10));
        hit3After.Should().BeFalse("key 3 was older than refreshed key 1 and should have been evicted");
    }

    [Fact]
    public void IndexSegmentCache_GetValue_PastMaxBytes_EvictsOldestAndRetainsNewest()
    {
        var db = Substitute.For<IDb>();
        var strategy = new TestCacheStrategy(entrySize: 10)
        {
            MaxEntries = 100,
            MaxBytes = Size.FromLong(20),
            EvictPercentage = 0.5, // desiredSize = 10 bytes
        };
        var cache = new IndexSegmentCache<int, byte[]>(strategy);

        cache.GetValue(1, db, out _);
        SpinUntilTimestampAdvances(TimeProvider.System.GetTimestamp());

        cache.GetValue(2, db, out _);
        SpinUntilTimestampAdvances(TimeProvider.System.GetTimestamp());

        // Total 30 bytes > 20 bytes -> evicts down to 10 bytes (keys 1 and 2 evicted, key 3 retained).
        cache.GetValue(3, db, out var hit3OnInsert);
        hit3OnInsert.Should().BeFalse();

        cache.GetValue(3, db, out var hit3After).Should().Equal(Enumerable.Repeat((byte)3, 10));
        hit3After.Should().BeTrue("newest entry must survive MaxBytes eviction");

        cache.GetValue(1, db, out var hit1After);
        hit1After.Should().BeFalse("oldest entry must be evicted when MaxBytes is exceeded");
    }

    [Fact]
    public void IndexSegmentCache_AddValue_WhenKeyAlreadyPresent_ReturnsExistingSegment()
    {
        var strategy = new TestCacheStrategy(entrySize: 4);
        var cache = new IndexSegmentCache<int, byte[]>(strategy);

        Memory<byte> first = new byte[] { 1, 2, 3, 4 };
        Memory<byte> second = new byte[] { 9, 9, 9, 9 };

        cache.AddValue(7, first).ToArray().Should().Equal(1, 2, 3, 4);
        cache.AddValue(7, second).ToArray().Should().Equal(1, 2, 3, 4);
    }

    [Fact]
    public void IndexSegmentCache_Clear_RemovesCachedEntries()
    {
        var db = Substitute.For<IDb>();
        var strategy = new TestCacheStrategy(entrySize: 8);
        var cache = new IndexSegmentCache<int, byte[]>(strategy);

        cache.GetValue(1, db, out var hitBefore);
        hitBefore.Should().BeFalse();
        cache.GetValue(1, db, out var hitWhileCached);
        hitWhileCached.Should().BeTrue();

        cache.Clear();

        cache.GetValue(1, db, out var hitAfterClear);
        hitAfterClear.Should().BeFalse();
    }
}
