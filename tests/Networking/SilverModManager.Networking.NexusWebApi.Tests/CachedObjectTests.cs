using FluentAssertions;
using SilverModManager.Networking.NexusWebApi.Auth;

namespace SilverModManager.Networking.NexusWebApi.Tests;

public class CachedObjectTests
{
    [Fact]
    public void ACopyOfTheHandleSeesWhatTheOriginalStored()
    {
        // The cache is shared between threads through one handle; a value-type handle would hand each reader its own copy.
        var cache = new CachedObject<string>(TimeSpan.FromMinutes(1));
        var other = cache;

        cache.Store("value");

        other.Get().Should().Be("value");
    }

    [Fact]
    public void EvictingEmptiesTheCache()
    {
        var cache = new CachedObject<string>(TimeSpan.FromMinutes(1));
        cache.Store("value");

        cache.Evict();

        cache.Get().Should().BeNull();
    }

    [Fact]
    public void AnExpiredValueIsNotReturned()
    {
        var cache = new CachedObject<string>(TimeSpan.FromSeconds(-5));
        cache.Store("value");

        cache.Get().Should().BeNull();
    }
}
