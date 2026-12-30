using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace SilverModManager.MnemonicDB.Caching;

/// <summary>
/// The value of a cache entry.
/// </summary>
public sealed class CacheValue : IEquatable<CacheValue>
{
    private long _lastAccessed;

    /// <summary>
    /// The last time the cache entry was accessed.
    /// </summary>
    public long LastAccessed
    {
        get => Interlocked.Read(ref _lastAccessed);
        set => Interlocked.Exchange(ref _lastAccessed, value);
    }

    /// <summary>
    /// The cached index segment.
    /// </summary>
    public readonly Memory<byte> Segment;

    /// <summary>
    /// Create a new cache value.
    /// </summary>
    public CacheValue(Memory<byte> segment)
    {
        _lastAccessed = CreateLastAccessed();
        Segment = segment;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long CreateLastAccessed(TimeProvider? timeProvider = null)
    {
        timeProvider ??= TimeProvider.System;
        return timeProvider.GetTimestamp();
    }

    /// <summary>
    /// Update the last accessed time to now.
    /// </summary>
    public void Hit()
    {
        Interlocked.Exchange(ref _lastAccessed, CreateLastAccessed());
    }

    /// <inheritdoc />
    public bool Equals(CacheValue? other)
    {
        if (other is null)
            return false;
        if (ReferenceEquals(this, other))
            return true;

        return LastAccessed == other.LastAccessed && Segment.Equals(other.Segment);
    }

    /// <inheritdoc />
    public override bool Equals(object? obj)
    {
        return obj is CacheValue other && Equals(other);
    }

    /// <inheritdoc />
    public override int GetHashCode()
    {
        return HashCode.Combine(LastAccessed, Segment);
    }
}
