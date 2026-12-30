using System.Text;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Svg.Skia;
using Avalonia.Threading;
using FluentAssertions;
using SilverModManager.Sdk.Resources;
using SilverModManager.UI.Sdk.Resources;
using SkiaSharp;

namespace SilverModManager.UI.Tests;

public class SvgLoaderTests : AUiTest
{
    private const string SimpleSvg = """<svg xmlns="http://www.w3.org/2000/svg" width="16" height="16"><rect width="16" height="16" fill="#ffffff"/></svg>""";

    public SvgLoaderTests(IServiceProvider provider) : base(provider) { }

    [Fact]
    public async Task ConcurrentNonSvgLoadsForSameIdentifier_SucceedWhenFirstCompletesBeforeSecondReadsInner()
    {
        var pngBytes = CreatePngBytes(8, 8);
        var callCount = 0;
        var firstEnteredNext = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEnteredNext = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstFinishedOuter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var inner = ResourceLoader.Create<string, byte[]>((_, _) =>
            ValueTask.FromResult(new Resource<byte[]> { Data = pngBytes }));

        var pipeline = inner.EnableSvgSupport(nextInner =>
        {
            var decoder = nextInner
                .Decode(DecoderType.Skia)
                .ToAvaloniaBitmap();

            return ResourceLoader.Create<string, Bitmap>(async (id, ct) =>
            {
                var callIndex = Interlocked.Increment(ref callCount);
                if (callIndex == 1)
                {
                    firstEnteredNext.TrySetResult();
                    await secondEnteredNext.Task;
                    return await decoder.LoadResourceAsync(id, ct);
                }

                secondEnteredNext.TrySetResult();
                await firstFinishedOuter.Task;
                return await decoder.LoadResourceAsync(id, ct);
            });
        });

        var firstTask = Task.Run(async () =>
        {
            try
            {
                return await pipeline.LoadResourceAsync("shared-id", CancellationToken.None);
            }
            finally
            {
                firstFinishedOuter.TrySetResult();
            }
        });

        await firstEnteredNext.Task;

        var secondTask = Task.Run(async () =>
            await pipeline.LoadResourceAsync("shared-id", CancellationToken.None));

        var results = await Task.WhenAll(firstTask, secondTask);
        results[0].Data.Should().BeOfType<Bitmap>();
        results[1].Data.Should().BeOfType<Bitmap>();
        ((Bitmap)results[0].Data).Dispose();
        ((Bitmap)results[1].Data).Dispose();
    }

    [Fact]
    public async Task SvgWithUtf8Bom_DecodesAsSvgImage()
    {
        var payload = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(SimpleSvg)).ToArray();
        var fallbackCalled = false;

        var pipeline = ResourceLoader
            .Create<string, byte[]>((_, _) => ValueTask.FromResult(new Resource<byte[]> { Data = payload }))
            .EnableSvgSupport(inner => ResourceLoader.Create<string, Bitmap>((_, _) =>
            {
                fallbackCalled = true;
                throw new InvalidOperationException("Fallback loader should not run for SVG input");
            }));

        var resource = await Dispatcher.UIThread.InvokeAsync(async () =>
            await pipeline.LoadResourceAsync("bom.svg", CancellationToken.None));
        fallbackCalled.Should().BeFalse();
        resource.Data.Should().BeOfType<SvgImage>();
    }

    [Fact]
    public async Task SvgWithLeadingWhitespace_DecodesAsSvgImage()
    {
        var payload = Encoding.UTF8.GetBytes("  \r\n\t " + SimpleSvg);
        var fallbackCalled = false;

        var pipeline = ResourceLoader
            .Create<string, byte[]>((_, _) => ValueTask.FromResult(new Resource<byte[]> { Data = payload }))
            .EnableSvgSupport(inner => ResourceLoader.Create<string, Bitmap>((_, _) =>
            {
                fallbackCalled = true;
                throw new InvalidOperationException("Fallback loader should not run for SVG input");
            }));

        var resource = await Dispatcher.UIThread.InvokeAsync(async () =>
            await pipeline.LoadResourceAsync("whitespace.svg", CancellationToken.None));
        fallbackCalled.Should().BeFalse();
        resource.Data.Should().BeOfType<SvgImage>();
    }

    [Fact]
    public async Task SvgWithUtf8BomAndXmlDeclaration_DecodesAsSvgImage()
    {
        const string svgWithDeclaration = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" + SimpleSvg;
        var payload = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(svgWithDeclaration)).ToArray();

        var pipeline = ResourceLoader
            .Create<string, byte[]>((_, _) => ValueTask.FromResult(new Resource<byte[]> { Data = payload }))
            .EnableSvgSupport(inner => ResourceLoader.Create<string, Bitmap>((_, _) =>
                throw new InvalidOperationException("Fallback loader should not run for SVG input")));

        var resource = await Dispatcher.UIThread.InvokeAsync(async () =>
            await pipeline.LoadResourceAsync("bom-decl.svg", CancellationToken.None));
        resource.Data.Should().BeOfType<SvgImage>();
    }

    [Fact]
    public async Task SvgWithDtd_IsRejectedAndSentToFallbackLoader()
    {
        const string dtdSvg = """<!DOCTYPE svg [<!ENTITY xxe "test">]><svg xmlns="http://www.w3.org/2000/svg" width="16" height="16"></svg>""";
        var payload = Encoding.UTF8.GetBytes(dtdSvg);
        var fallbackCalled = false;
        var fallbackBitmap = new RenderTargetBitmap(new Avalonia.PixelSize(4, 4));

        var pipeline = ResourceLoader
            .Create<string, byte[]>((_, _) => ValueTask.FromResult(new Resource<byte[]> { Data = payload }))
            .EnableSvgSupport(inner => ResourceLoader.Create<string, Bitmap>((_, _) =>
            {
                fallbackCalled = true;
                return ValueTask.FromResult(new Resource<Bitmap> { Data = fallbackBitmap });
            }));

        var resource = await pipeline.LoadResourceAsync("dtd.svg", CancellationToken.None);
        fallbackCalled.Should().BeTrue("DTD processing must remain disabled in IsSvg");
        resource.Data.Should().BeSameAs(fallbackBitmap);
        fallbackBitmap.Dispose();
    }

    private static byte[] CreatePngBytes(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        bitmap.Erase(SKColors.DodgerBlue);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
