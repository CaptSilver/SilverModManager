using FluentAssertions;
using Xunit;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.MnemonicDB.Storage.RocksDbBackend;

namespace SilverModManager.MnemonicDB.Tests;

public unsafe class PtrCacheTests
{
    private static void Fill(ref PtrCache cache, byte[] bytes)
    {
        fixed (byte* p = bytes)
            cache.CopyFrom(new Ptr(p, bytes.Length));
    }

    [Fact]
    public void SwapExchangesTheContentsOfBothCaches()
    {
        var a = new PtrCache();
        var b = new PtrCache();
        try
        {
            Fill(ref a, [1, 2, 3]);
            Fill(ref b, [9]);

            a.Swap(ref b);

            a.Ptr.Span.ToArray().Should().Equal(9);
            b.Ptr.Span.ToArray().Should().Equal(1, 2, 3);
        }
        finally
        {
            a.Dispose();
            b.Dispose();
        }
    }
}
