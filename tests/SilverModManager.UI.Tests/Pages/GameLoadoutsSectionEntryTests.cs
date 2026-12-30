using System.Reactive.Linq;
using System.Runtime.CompilerServices;
using FluentAssertions;
using NexusMods.Paths;
using NSubstitute;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Synchronizers;
using SilverModManager.App.UI.Controls.LoadoutCard;
using SilverModManager.App.UI.Pages.MyLoadouts.GameLoadoutsSectionEntry;
using SilverModManager.App.UI.Windows;
using SilverModManager.Games.RedEngine.Cyberpunk2077;
using SilverModManager.Sdk.Errors;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Jobs;
using Loadout = SilverModManager.Sdk.Loadouts.Loadout;

namespace SilverModManager.UI.Tests.Pages;

/// <summary>
/// Creating a loadout from a game's section on My Loadouts reports user-facing refusals through
/// <see cref="IErrorPresenter"/> and stays silent when the player declined a backup-overflow prompt.
/// </summary>
public class GameLoadoutsSectionEntryTests(IServiceProvider provider) : AUiTest(provider)
{
    [Fact]
    public async Task AddLoadoutCommand_WhenCreateLoadoutThrowsUserFacingException_ReportsThroughErrorPresenter()
    {
        var installation = LocateStubbedInstallation<Cyberpunk2077Game>(Provider, GameStore.Unknown);
        var refusal = new SynchronizerPreflightException("Proton prefix is missing.");

        var loadoutManager = Substitute.For<ILoadoutManager>();
        loadoutManager.CreateLoadout(installation, Arg.Any<string?>(), Arg.Any<BackupOverflowChoice?>())
            .Returns(_ => new FaultedJobTask<CreateLoadoutJob, Loadout.ReadOnly>(refusal));

        var errorPresenter = Substitute.For<IErrorPresenter>();
        var services = new ServiceOverrides(
            Provider,
            (typeof(ILoadoutManager), loadoutManager),
            (typeof(IErrorPresenter), errorPresenter));

        using var vm = new GameLoadoutsSectionEntryViewModel(installation, Connection, services, Substitute.For<IWindowManager>());
        CreateNewLoadoutCardViewModel? card = null;
        await EventuallyOnUi(() =>
        {
            card = vm.CardViewModels.OfType<CreateNewLoadoutCardViewModel>().SingleOrDefault();
            card.Should().NotBeNull();
        });

        var thrown = new List<Exception>();
        using var errors = card!.AddLoadoutCommand.ThrownExceptions.Subscribe(thrown.Add);

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await OnUi(() =>
        {
            card.AddLoadoutCommand.Execute().Subscribe(_ => done.TrySetResult(), _ => done.TrySetResult());
        });
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));

        thrown.Should().BeEmpty("user-facing refusals must be handled rather than escaping to ReactiveUI");
        await errorPresenter.Received(1).Report(refusal, "creating a loadout");
    }

    [Fact]
    public async Task AddLoadoutCommand_WhenBackupOverflowDeclined_StaysSilent()
    {
        var installation = LocateStubbedInstallation<Cyberpunk2077Game>(Provider, GameStore.Unknown);
        var declined = new BackupOverflowException(
            installation,
            new BackupOverflow(Size.From(10), 1, Size.Zero, 0, Size.From(5), BackupOverflowOperation.Manage))
        {
            Declined = true,
        };

        var loadoutManager = Substitute.For<ILoadoutManager>();
        loadoutManager.CreateLoadout(installation, Arg.Any<string?>(), Arg.Any<BackupOverflowChoice?>())
            .Returns(_ => new FaultedJobTask<CreateLoadoutJob, Loadout.ReadOnly>(declined));

        var errorPresenter = Substitute.For<IErrorPresenter>();
        var services = new ServiceOverrides(
            Provider,
            (typeof(ILoadoutManager), loadoutManager),
            (typeof(IErrorPresenter), errorPresenter));

        using var vm = new GameLoadoutsSectionEntryViewModel(installation, Connection, services, Substitute.For<IWindowManager>());
        CreateNewLoadoutCardViewModel? card = null;
        await EventuallyOnUi(() =>
        {
            card = vm.CardViewModels.OfType<CreateNewLoadoutCardViewModel>().SingleOrDefault();
            card.Should().NotBeNull();
        });

        var thrown = new List<Exception>();
        using var errors = card!.AddLoadoutCommand.ThrownExceptions.Subscribe(thrown.Add);

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await OnUi(() =>
        {
            card.AddLoadoutCommand.Execute().Subscribe(_ => done.TrySetResult(), _ => done.TrySetResult());
        });
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));

        thrown.Should().BeEmpty("declining a backup prompt must not escape as an unhandled exception");
        await errorPresenter.DidNotReceiveWithAnyArgs().Report(default!, default!);
    }

    private sealed class FaultedJobTask<TJob, TResult>(Exception exception) : IJobTask<TJob, TResult>
        where TJob : IJobDefinition<TResult>
        where TResult : notnull
    {
        public IJob Job => throw new NotSupportedException();
        public TJob JobDefinition => throw new NotSupportedException();
        public TaskAwaiter<TResult> GetAwaiter() => Task.FromException<TResult>(exception).GetAwaiter();
        public TResult Result => throw exception;
    }

    private sealed class ServiceOverrides(IServiceProvider inner, params (Type ServiceType, object Instance)[] overrides) : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            foreach (var (type, instance) in overrides)
            {
                if (type == serviceType) return instance;
            }
            return inner.GetService(serviceType);
        }
    }
}
