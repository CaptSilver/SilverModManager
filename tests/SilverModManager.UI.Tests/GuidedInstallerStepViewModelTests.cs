using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ReactiveUI;
using SilverModManager.Abstractions.GuidedInstallers;
using SilverModManager.Abstractions.GuidedInstallers.ValueObjects;
using SilverModManager.Games.FOMOD.UI;
using SilverModManager.Sdk.Hashes;
using SilverModManager.Sdk.Resources;

namespace SilverModManager.UI.Tests;

public class GuidedInstallerStepViewModelTests
{
    [Fact]
    public async Task GoToNext_WithoutAnInstallationStep_DoesNothing()
    {
        var thrown = new List<Exception>();
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var viewModel = new GuidedInstallerStepViewModel(
                NullLogger<GuidedInstallerStepViewModel>.Instance,
                new NoImages<Uri>(),
                new NoImages<FileIdentity>());
            using var activation = viewModel.Activator.Activate();
            viewModel.InstallationStep.Should().BeNull();

            // Watching this command's own errors keeps the check clear of the process-wide Rx handler.
            using var errors = viewModel.FooterStepperViewModel.GoToNextCommand.ThrownExceptions.Subscribe(thrown.Add);

            // Executing the command directly skips the CanGoNext gate the footer normally applies.
            viewModel.FooterStepperViewModel.GoToNextCommand.Execute().Subscribe(_ => { }, _ => { });

            thrown.Should().BeEmpty();
            viewModel.ShowInstallationCompleteScreen.Should().BeFalse();
        });
    }

    [Fact]
    public async Task HighlightingANewOptionBeforeThePreviousImageLoads_ShowsTheNewOptionsImageAndDisposesTheStaleOne()
    {
        var uriA = new Uri("https://example.invalid/option-a.png");
        var uriB = new Uri("https://example.invalid/option-b.png");
        var loadAStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loadAGate = new TaskCompletionSource<Resource<Bitmap>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loadACompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var (bitmapA, bitmapB) = await Dispatcher.UIThread.InvokeAsync(() => (CreateBitmap(), CreateBitmap()));
        var loader = new ControlledUriLoader((uri, ct) =>
        {
            if (uri == uriA)
            {
                loadAStarted.TrySetResult(ct);
                return WaitAAsync();
            }

            if (uri == uriB) return ValueTask.FromResult(new Resource<Bitmap> { Data = bitmapB });
            throw new NotSupportedException($"Unexpected URI {uri}");

            async ValueTask<Resource<Bitmap>> WaitAAsync()
            {
                try
                {
                    return await loadAGate.Task;
                }
                finally
                {
                    loadACompleted.TrySetResult();
                }
            }
        });

        var group = new OptionGroup
        {
            Id = GroupId.From(Guid.NewGuid()),
            Name = "Group",
            Type = OptionGroupType.ExactlyOne,
            Options = [],
        };
        var optionA = new GuidedInstallerOptionViewModel(new Option
        {
            Id = OptionId.From(Guid.NewGuid()),
            Name = "Option A",
            Type = OptionType.Available,
            Image = new OptionImage(uriA),
        }, group);
        var optionB = new GuidedInstallerOptionViewModel(new Option
        {
            Id = OptionId.From(Guid.NewGuid()),
            Name = "Option B",
            Type = OptionType.Available,
            Image = new OptionImage(uriB),
        }, group);

        var viewModel = await Dispatcher.UIThread.InvokeAsync(() => new GuidedInstallerStepViewModel(
            NullLogger<GuidedInstallerStepViewModel>.Instance,
            loader,
            new NoImages<FileIdentity>()));
        using var activation = await Dispatcher.UIThread.InvokeAsync(() => viewModel.Activator.Activate());

        await Dispatcher.UIThread.InvokeAsync(() => viewModel.HighlightedOptionViewModel = optionA);
        var ctA = await loadAStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await Dispatcher.UIThread.InvokeAsync(() => viewModel.HighlightedOptionViewModel = optionB);
        await WaitUntilAsync(async () => ReferenceEquals(
            await Dispatcher.UIThread.InvokeAsync(() => viewModel.HighlightedOptionImage),
            bitmapB));

        // Even if the superseded load ignores cancellation and finishes later with a bitmap,
        // it must not overwrite option B's preview and must dispose the stale bitmap.
        loadAGate.SetResult(new Resource<Bitmap> { Data = bitmapA });
        await loadACompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(150);
        await Dispatcher.UIThread.InvokeAsync(() => { });

        ctA.IsCancellationRequested.Should().BeTrue("switching to another option must cancel the superseded preview load");
        var current = await Dispatcher.UIThread.InvokeAsync(() => viewModel.HighlightedOptionImage);
        current.Should().BeSameAs(bitmapB, "a slow superseded load must not replace the currently highlighted option's preview");
        await WaitUntilAsync(() => Task.FromResult(IsDisposed(bitmapA)));
        IsDisposed(bitmapA).Should().BeTrue("a bitmap that finishes after cancellation must be disposed rather than leaked");
    }

    [Fact]
    public async Task HighlightingAnOptionWithoutAnImageBeforeThePreviousImageLoads_KeepsPreviewNullAndDisposesTheStaleOne()
    {
        var uriA = new Uri("https://example.invalid/option-a-only.png");
        var loadAStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loadAGate = new TaskCompletionSource<Resource<Bitmap>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loadACompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var bitmapA = await Dispatcher.UIThread.InvokeAsync(CreateBitmap);
        var loader = new ControlledUriLoader((uri, ct) =>
        {
            if (uri != uriA) throw new NotSupportedException($"Unexpected URI {uri}");
            loadAStarted.TrySetResult(ct);
            return WaitAAsync();

            async ValueTask<Resource<Bitmap>> WaitAAsync()
            {
                try
                {
                    return await loadAGate.Task;
                }
                finally
                {
                    loadACompleted.TrySetResult();
                }
            }
        });

        var group = new OptionGroup
        {
            Id = GroupId.From(Guid.NewGuid()),
            Name = "Group",
            Type = OptionGroupType.ExactlyOne,
            Options = [],
        };
        var optionA = new GuidedInstallerOptionViewModel(new Option
        {
            Id = OptionId.From(Guid.NewGuid()),
            Name = "Option A",
            Type = OptionType.Available,
            Image = new OptionImage(uriA),
        }, group);
        var optionWithoutImage = new GuidedInstallerOptionViewModel(new Option
        {
            Id = OptionId.From(Guid.NewGuid()),
            Name = "Option B",
            Type = OptionType.Available,
            Image = null,
        }, group);

        var viewModel = await Dispatcher.UIThread.InvokeAsync(() => new GuidedInstallerStepViewModel(
            NullLogger<GuidedInstallerStepViewModel>.Instance,
            loader,
            new NoImages<FileIdentity>()));
        using var activation = await Dispatcher.UIThread.InvokeAsync(() => viewModel.Activator.Activate());

        await Dispatcher.UIThread.InvokeAsync(() => viewModel.HighlightedOptionViewModel = optionA);
        var ctA = await loadAStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await Dispatcher.UIThread.InvokeAsync(() => viewModel.HighlightedOptionViewModel = optionWithoutImage);

        loadAGate.SetResult(new Resource<Bitmap> { Data = bitmapA });
        await loadACompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(150);
        await Dispatcher.UIThread.InvokeAsync(() => { });

        ctA.IsCancellationRequested.Should().BeTrue("switching to an option without an image must cancel the in-flight load");
        var current = await Dispatcher.UIThread.InvokeAsync(() => viewModel.HighlightedOptionImage);
        current.Should().BeNull("an option with no image must not display the previous option's late-arriving image");
        await WaitUntilAsync(() => Task.FromResult(IsDisposed(bitmapA)));
        IsDisposed(bitmapA).Should().BeTrue("a bitmap that finishes after cancellation must be disposed rather than leaked");
    }

    private static WriteableBitmap CreateBitmap()
        => new(new PixelSize(4, 4), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);

    private static bool IsDisposed(WriteableBitmap bitmap)
    {
        try
        {
            using var _ = bitmap.Lock();
            return false;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
        catch (NullReferenceException)
        {
            return true;
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(25);
        }
    }

    private sealed class ControlledUriLoader(Func<Uri, CancellationToken, ValueTask<Resource<Bitmap>>> load)
        : IResourceLoader<Uri, Bitmap>
    {
        public ValueTask<Resource<Bitmap>> LoadResourceAsync(Uri resourceIdentifier, CancellationToken cancellationToken)
            => load(resourceIdentifier, cancellationToken);
    }

    private sealed class NoImages<TIdentifier> : IResourceLoader<TIdentifier, Bitmap> where TIdentifier : notnull
    {
        public ValueTask<Resource<Bitmap>> LoadResourceAsync(TIdentifier resourceIdentifier, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
