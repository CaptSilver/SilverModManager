using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using BitFaster.Caching;
using BitFaster.Caching.Lru;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SilverModManager.Abstractions.NexusModsLibrary;
using SilverModManager.Sdk.Resources;
using NexusMods.Hashing.xxHash3;
using SilverModManager.UI.Sdk.Resources;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Networking.NexusWebApi;
using SilverModManager.Sdk.NexusModsApi;
using SkiaSharp;

namespace SilverModManager.UI.Tests;

public class ImageLoaderTests : AUiTest
{
    public ImageLoaderTests(IServiceProvider provider) : base(provider) { }

    [Fact]
    public async Task Decode_Skia_CorruptBytes_ThrowsInvalidDataException()
    {
        var loader = ResourceLoader
            .Create<string, byte[]>(static (_, _) => ValueTask.FromResult(new Resource<byte[]> { Data = [0x01, 0x02, 0x03, 0x04] }))
            .Decode(DecoderType.Skia);

        var act = async () => await loader.LoadResourceAsync("corrupt", CancellationToken.None);
        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [Theory]
    [InlineData(1000, 5, 120, 80, 120, 1)]
    [InlineData(5, 1000, 120, 80, 1, 80)]
    public async Task Resize_ExtremeAspectRatios_ClampsDimensionsToAtLeastOne(
        int srcWidth,
        int srcHeight,
        int targetWidth,
        int targetHeight,
        int expectedWidth,
        int expectedHeight)
    {
        var loader = ResourceLoader
            .Create<string, SKBitmap>((_, _) => ValueTask.FromResult(new Resource<SKBitmap> { Data = CreateSolidBitmap(srcWidth, srcHeight, SKColors.CornflowerBlue) }))
            .Resize(new SKSizeI(targetWidth, targetHeight), maintainAspectRatio: true);

        var resource = await loader.LoadResourceAsync("extreme", CancellationToken.None);
        using var resized = resource.Data;

        resized.Should().NotBeNull();
        resized.Width.Should().Be(expectedWidth);
        resized.Height.Should().Be(expectedHeight);
    }

    [Fact]
    public async Task Resize_EmptyBitmap_ThrowsInvalidDataException_AndDisposesOriginal()
    {
        var original = new SKBitmap();
        var loader = ResourceLoader
            .Create<string, SKBitmap>((_, _) => ValueTask.FromResult(new Resource<SKBitmap> { Data = original }))
            .Resize(new SKSizeI(64, 64));

        var act = async () => await loader.LoadResourceAsync("empty", CancellationToken.None);
        await act.Should().ThrowAsync<InvalidDataException>();
        original.Handle.Should().Be(IntPtr.Zero, "failed resize must not leak the input SKBitmap");
    }

    [Fact]
    public async Task Resize_DisposesOriginalBitmap_AndKeepsResizedBitmapAlive()
    {
        var original = CreateSolidBitmap(64, 64, SKColors.ForestGreen);
        var loader = ResourceLoader
            .Create<string, SKBitmap>((_, _) => ValueTask.FromResult(new Resource<SKBitmap> { Data = original }))
            .Resize(new SKSizeI(32, 32));

        var resource = await loader.LoadResourceAsync("resize", CancellationToken.None);
        using var resized = resource.Data;

        original.Handle.Should().Be(IntPtr.Zero, "ImageResizer must dispose the intermediate input SKBitmap");
        resized.Handle.Should().NotBe(IntPtr.Zero, "the returned resized SKBitmap must stay alive");
        resized.Width.Should().Be(32);
        resized.Height.Should().Be(32);
    }

    [Theory]
    [InlineData(EncoderType.Qoi)]
    [InlineData(EncoderType.SkiaWebp)]
    public async Task Encode_DisposesIntermediateBitmap(EncoderType encoderType)
    {
        var original = CreateSolidBitmap(16, 16, SKColors.Coral);
        var loader = ResourceLoader
            .Create<string, SKBitmap>((_, _) => ValueTask.FromResult(new Resource<SKBitmap> { Data = original }))
            .Encode(encoderType);

        var resource = await loader.LoadResourceAsync("encode", CancellationToken.None);

        resource.Data.Should().NotBeEmpty();
        original.Handle.Should().Be(IntPtr.Zero, "ImageEncoder must dispose the intermediate SKBitmap");
    }

    [Fact]
    public async Task ToAvaloniaBitmap_DisposesIntermediateBitmap_AndResultRemainsReadable()
    {
        var original = CreateSolidBitmap(16, 16, new SKColor(0x12, 0x34, 0x56, 0xFF));
        var loader = ResourceLoader
            .Create<string, SKBitmap>((_, _) => ValueTask.FromResult(new Resource<SKBitmap> { Data = original }))
            .ToAvaloniaBitmap();

        var resource = await loader.LoadResourceAsync("avalonia", CancellationToken.None);
        using var bitmap = resource.Data;

        original.Handle.Should().Be(IntPtr.Zero, "AvaloniaImageLoader must dispose the intermediate SKBitmap");
        bitmap.PixelSize.Should().Be(new PixelSize(16, 16));

        var pixel = new byte[4];
        var handle = GCHandle.Alloc(pixel, GCHandleType.Pinned);
        try
        {
            bitmap.CopyPixels(new PixelRect(0, 0, 1, 1), handle.AddrOfPinnedObject(), pixel.Length, 4);
        }
        finally
        {
            handle.Free();
        }

        // BGRA or RGBA depending on Skia platform default; alpha is opaque and channels are non-zero.
        pixel[3].Should().Be(0xFF);
        (pixel[0] | pixel[1] | pixel[2]).Should().NotBe(0);
    }

    private static SKBitmap CreateSolidBitmap(int width, int height, SKColor color)
    {
        var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        bitmap.Erase(color);
        return bitmap;
    }

    [Fact]
    [Trait("RequiresNetworking", "True")]
    public async Task Test()
    {
        var library = Provider.GetRequiredService<NexusModsLibrary>();
        var modPage = await library.GetOrAddModPage(ModId.From(6072), NexusModsGameId.From(3333));

        {
            var pipeline = CreatePipeline();

            using var lifetime1 = (await pipeline.LoadResourceAsync(modPage, CancellationToken.None)).Data;
            using var lifetime2 = (await pipeline.LoadResourceAsync(modPage, CancellationToken.None)).Data;
            lifetime1.Value.Should().BeSameAs(lifetime2.Value);
            lifetime1.ReferenceCount.Should().Be(1);
            lifetime2.ReferenceCount.Should().Be(2);

            lifetime1.Value.Size.Width.Should().BeLessOrEqualTo(120);
            lifetime1.Value.Size.Height.Should().BeLessOrEqualTo(80);
        }

        {
            var pipeline = CreatePipeline();

            using var lifetime = (await pipeline.LoadResourceAsync(modPage, CancellationToken.None)).Data;
            
            lifetime.Value.Size.Width.Should().BeLessOrEqualTo(120);
            lifetime.Value.Size.Height.Should().BeLessOrEqualTo(80);
        }
    }

    private IResourceLoader<EntityId, Lifetime<Bitmap>> CreatePipeline()
    {
        const byte partitionId = 123;

        var pipeline = new HttpLoader(new HttpClient())
            .ChangeIdentifier<ValueTuple<EntityId, Uri>, Uri, byte[]>(static tuple => tuple.Item2)
            .Decode(decoderType: DecoderType.Skia)
            .Resize(newSize: new SKSizeI(
                width: 120,
                height: 80
            ))
            .Encode(encoderType: EncoderType.Qoi)
            .PersistInDb(
                connection: Connection,
                referenceAttribute: NexusModsModPageMetadata.ThumbnailResource,
                identifierToHash: static uri => uri.ToString().xxHash3AsUtf8(),
                partitionId: PartitionId.User(partitionId)
            )
            .Decode(decoderType: DecoderType.Qoi)
            .ToAvaloniaBitmap()
            .UseScopedCache(
                keyGenerator: static tuple => tuple.Item1,
                keyComparer: EqualityComparer<EntityId>.Default,
                capacityPartition: new FavorWarmPartition(totalCapacity: 10, warmRatio: FavorWarmPartition.DefaultWarmRatio)
            )
            .EntityIdToIdentifier(
                connection: Connection,
                attribute: NexusModsModPageMetadata.FullSizedPictureUri
            );

        return pipeline;
    }
}
