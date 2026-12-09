using System.Diagnostics;
using JetBrains.Annotations;

namespace SilverModManager.Networking.NexusWebApi.Auth;

/// <summary>
/// Simple reference value object cache with a lifetime.
/// </summary>
/// <remarks>
/// Value and expiry live in one immutable entry that is swapped as a whole, so a reader on another thread never
/// sees a new value with the old expiry. It is a class so every holder shares the same entry.
/// </remarks>
[PublicAPI]
public sealed class CachedObject<T> where T : class
{
    private sealed record Entry(T? Value, DateTimeOffset ExpiredAt);

    private readonly TimeSpan _lifetime;
    private Entry _entry = new(Value: null, DateTimeOffset.MinValue);

    /// <summary>
    /// Constructor
    /// </summary>
    public CachedObject(TimeSpan lifetime)
    {
        _lifetime = lifetime;
    }

    /// <summary>
    /// Constructor.
    /// </summary>
    public CachedObject(T? initialValue, TimeSpan lifetime)
    {
        _lifetime = lifetime;
        Store(initialValue);
    }

    private static bool HasExpired(Entry entry) => entry.ExpiredAt - TimeSpan.FromSeconds(1) < DateTimeOffset.UtcNow;

    /// <summary>
    /// Returns <c>true</c> if the cache has expired.
    /// </summary>
    public bool HasExpired() => HasExpired(Volatile.Read(ref _entry));

    /// <summary>
    /// Returns the stored object or <c>null</c> if the cache has expired.
    /// </summary>
    public T? Get()
    {
        var entry = Volatile.Read(ref _entry);
        return entry.Value is null || HasExpired(entry) ? null : entry.Value;
    }

    /// <summary>
    /// Stores an object in the cache and updates the expiration date.
    /// </summary>
    public void Store(T? obj)
    {
        Debug.Assert(obj is not IDisposable and not IAsyncDisposable, "Disposable objects can't be stored in the cache.");
        Volatile.Write(ref _entry, new Entry(obj, DateTimeOffset.UtcNow + _lifetime));
    }

    /// <summary>
    /// Immediately expires the current cache.
    /// </summary>
    public void Evict() => Volatile.Write(ref _entry, new Entry(Value: null, DateTimeOffset.UtcNow));
}
