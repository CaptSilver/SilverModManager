using System.Collections.ObjectModel;
using SilverModManager.Sdk.Hashes;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using DynamicData;
using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SilverModManager.Abstractions.GuidedInstallers;
using SilverModManager.Abstractions.GuidedInstallers.ValueObjects;
using SilverModManager.App.UI;
using SilverModManager.App.UI.Extensions;
using SilverModManager.Sdk.Jobs;
using SilverModManager.Sdk.Resources;
using SilverModManager.UI.Sdk;
using ReactiveUI;
using ReactiveUI.SourceGenerators;

namespace SilverModManager.Games.FOMOD.UI;

[UsedImplicitly]
public partial class GuidedInstallerStepViewModel : AViewModel<IGuidedInstallerStepViewModel>, IGuidedInstallerStepViewModel
{
    [Reactive] public partial string ModName { get; set; } = string.Empty;

    [Reactive] public partial string? Notice { get; set; }

    [Reactive] public partial bool ShowInstallationCompleteScreen { get; private set; }
    [Reactive] public partial GuidedInstallationStep? InstallationStep { get; set; }

    private readonly SourceCache<IGuidedInstallerGroupViewModel, GroupId> _groupsSource = new(x => x.Group.Id);
    private readonly ReadOnlyObservableCollection<IGuidedInstallerGroupViewModel> _groups;
    public ReadOnlyObservableCollection<IGuidedInstallerGroupViewModel> Groups => _groups;

    [Reactive] public partial IGuidedInstallerOptionViewModel? HighlightedOptionViewModel { get; set; }

    [Reactive] public partial IImage? HighlightedOptionImage { get; private set; }

    [Reactive] public partial Percent Progress { get; set; }
    public IFooterStepperViewModel FooterStepperViewModel { get; } = new FooterStepperViewModel();

    [Reactive] public partial TaskCompletionSource<UserChoice>? TaskCompletionSource { get; set; }

    [Reactive] public partial bool HasValidSelections { get; set; }

    private Percent _previousProgress = Percent.Zero;

    public GuidedInstallerStepViewModel(IServiceProvider serviceProvider) : this(
        serviceProvider.GetRequiredService<ILogger<GuidedInstallerStepViewModel>>(),
        ImagePipelines.GetGuidedInstallerRemoteImagePipeline(serviceProvider),
        ImagePipelines.GetGuidedInstallerFileImagePipeline(serviceProvider))
    {
    }

    /// <summary>
    /// Takes the collaborators directly so the design-time view model can supply stubs.
    /// </summary>
    internal GuidedInstallerStepViewModel(
        ILogger<GuidedInstallerStepViewModel> logger,
        IResourceLoader<Uri, Bitmap> remoteImagePipeline,
        IResourceLoader<FileIdentity, Bitmap> fileImagePipeline)
    {
        _groupsSource
            .Connect()
            .Bind(out _groups)
            .Subscribe();

        var goToNextCommand = ReactiveCommand.Create(() =>
        {
            CleanupImage();

            // NOTE(erri120): On the last step, we don't set the result but instead show a "installation complete"-screen.
            // The footer gates this command on a step being set, so there is nothing to advance without one.
            if (InstallationStep is not { } step)
                return;

            if (step.HasNextStep || ShowInstallationCompleteScreen)
            {
                var selectedOptions = GatherSelectedOptions();
                TaskCompletionSource?.TrySetResult(new UserChoice(new UserChoice.GoToNextStep(selectedOptions)));
            }
            else
            {
                _previousProgress = Progress;
                Progress = Percent.One;
                ShowInstallationCompleteScreen = true;
            }
        });

        var goToPrevCommand = ReactiveCommand.Create(() =>
        {
            CleanupImage();

            if (ShowInstallationCompleteScreen)
            {
                ShowInstallationCompleteScreen = false;
                Progress = _previousProgress;
            }
            else
            {
                TaskCompletionSource?.TrySetResult(new UserChoice(new UserChoice.GoToPreviousStep()));
            }
        });

        this.WhenActivated(disposables =>
        {
            var generation = 0;

            this.WhenAnyValue(vm => vm.HighlightedOptionViewModel)
                .Select(static x => x?.Option.Image)
                .Select(optionImage => (Image: optionImage, Generation: Interlocked.Increment(ref generation)))
                .Do(_ => CleanupImage())
                .Select(request => request.Image is null
                    ? Observable.Empty<(Bitmap Image, int Generation)>()
                    : Observable.FromAsync(ct => LoadOptionImageAsync(request.Image, remoteImagePipeline, fileImagePipeline, logger, ct))
                        .SubscribeOn(RxApp.TaskpoolScheduler)
                        .WhereNotNull()
                        .Select(bitmap => (Image: bitmap, request.Generation)))
                .Switch()
                .OnUI()
                .Subscribe(result =>
                {
                    if (result.Generation != Volatile.Read(ref generation))
                    {
                        result.Image.Dispose();
                        return;
                    }

                    HighlightedOptionImage = result.Image;
                }).DisposeWith(disposables);

            // create new groups when the step changes
            this.WhenAnyValue(vm => vm.InstallationStep)
                .Subscribe(step =>
                {
                    _groupsSource.Edit(updater =>
                    {
                        updater.Clear();
                        if (step is null) return;

                        var groups = step.Groups.Select(group => new GuidedInstallerGroupViewModel(group));
                        updater.AddOrUpdate(groups);
                    });

                    // highlight the first option in the first group as a default
                    if (_groupsSource.Count != 0)
                    {
                        var group = _groupsSource.Items.First();
                        group.HighlightedOption = group.Options.First();
                    }
                })
                .DisposeWith(disposables);

            // group highlighting
            _groupsSource
                .Connect()
                .WhenPropertyChanged(groupVM => groupVM.HighlightedOption, false)
                .Where(propertyValue => propertyValue.Value is not null)
                .Do(propertyValue =>
                {
                    HighlightedOptionViewModel = propertyValue.Value;

                    foreach (var groupVM in Groups)
                    {
                        if (ReferenceEquals(propertyValue.Sender, groupVM)) continue;
                        groupVM.HighlightedOption = null;
                    }
                })
                .Select(propertyValue => propertyValue.Value)
                .BindToVM(this, vm => vm.HighlightedOptionViewModel)
                .DisposeWith(disposables);

            // group validation results
            _groupsSource
                .Connect()
                .TrueForAll(groupVM => groupVM.HasValidSelectionObservable, b => b)
                .BindToVM(this, vm => vm.HasValidSelections)
                .DisposeWith(disposables);

            // CanGoNext
            this.WhenAnyValue(
                    vm => vm.TaskCompletionSource,
                    vm => vm.InstallationStep,
                    vm => vm.HasValidSelections,
                    (tcs, step, hasValidSelections) => tcs is not null && step is not null && hasValidSelections)
                .BindToVM(this, vm => vm.FooterStepperViewModel.CanGoNext)
                .DisposeWith(disposables);

            // CanGoPrev
            this.WhenAnyValue(
                    vm => vm.TaskCompletionSource,
                    vm => vm.InstallationStep,
                    vm => vm.ShowInstallationCompleteScreen,
                    (tcs, step, showInstallationCompleteScreen) => showInstallationCompleteScreen ||
                                                                   (tcs is not null && step is not null &&
                                                                    step.HasPreviousStep))
                .BindToVM(this, vm => vm.FooterStepperViewModel.CanGoPrev)
                .DisposeWith(disposables);

            // GoToNext
            this.WhenAnyObservable(vm => vm.FooterStepperViewModel.GoToNextCommand)
                .InvokeReactiveCommand(goToNextCommand)
                .DisposeWith(disposables);

            // GoToPrev
            this.WhenAnyObservable(vm => vm.FooterStepperViewModel.GoToPrevCommand)
                .InvokeReactiveCommand(goToPrevCommand)
                .DisposeWith(disposables);

            this.WhenAnyValue(vm => vm.Progress)
                .BindToVM(this, vm => vm.FooterStepperViewModel.Progress)
                .DisposeWith(disposables);

            Disposable.Create(() =>
            {
                Interlocked.Increment(ref generation);
                CleanupImage();
            }).DisposeWith(disposables);
        });
    }

    private static async Task<Bitmap?> LoadOptionImageAsync(
        OptionImage optionImage,
        IResourceLoader<Uri, Bitmap> remoteImagePipeline,
        IResourceLoader<FileIdentity, Bitmap> fileImagePipeline,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            var resource = await optionImage.Match(
                f0: uri => remoteImagePipeline.LoadResourceAsync(uri, cancellationToken),
                f1: imageHash => fileImagePipeline.LoadResourceAsync(imageHash.Identity, cancellationToken)
            );

            if (cancellationToken.IsCancellationRequested)
            {
                resource.Data.Dispose();
                return null;
            }

            var isEmpty = resource.Data.Size.Width <= 0 || resource.Data.Size.Height <= 0;
            if (!isEmpty) return resource.Data;

            logger.LogWarning("Image didn't load properly");
            resource.Data.Dispose();
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Failed to load image");
            return null;
        }
    }

    private void CleanupImage()
    {
        // NOTE(erri120): has to run on the UI thread to make sure that
        // Avalonia sees the change to the property before we dispose the
        // underlying image.
        // If Avalonia doesn't see the change and tries to render the disposed
        // bitmap you'll crash the application :)
        // https://github.com/Nexus-Mods/NexusMods.App/issues/3056
        Dispatcher.UIThread.Invoke(() =>
        {
            HighlightedOptionImage = null;
        });
    }

    private SelectedOption[] GatherSelectedOptions()
    {
        return Groups
            .SelectMany(groupVM => groupVM.Options
                .Where(optionVM => optionVM.IsChecked && optionVM.Option.Id != OptionId.DefaultValue)
                .Select(optionVM => new SelectedOption(groupVM.Group.Id, optionVM.Option.Id))
            )
            .ToArray();
    }
}
