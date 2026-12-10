using FluentAssertions;
using NSubstitute;
using SilverModManager.Abstractions.Collections;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.Loadouts.Verbs;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.App.UI.Pages.LoadoutPage;
using SilverModManager.App.UI.Windows;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Sdk.Games;
using SilverModManager.Sdk.Loadouts;
using SilverModManager.UI.Sdk;
using SilverModManager.UI.Tests.Pages.Collections;

namespace SilverModManager.UI.Tests.Pages;

/// <summary>
/// Uploading a collection starts with a toast, then asks Nexus Mods who the user is. A refusal on the way (nobody signed in,
/// Nexus Mods not answering) is shown as its own dialog, not left for the log.
/// </summary>
public class CollectionUploadRefusalTests(IServiceProvider provider) : AUiTest(provider)
{
    private readonly IErrorPresenter _errors = Substitute.For<IErrorPresenter>();

    private async Task<LoadoutViewModel> PageWith(ILoginManager login)
    {
        var loadout = await SeedLoadoutRow(GameStore.Steam, $"Upload {Guid.NewGuid()}");
        var revision = await CollectionSeed.AddRevision(Connection, loadout.InstallationInstance.Game.NexusModsGameId.Value, "Mine", 1);

        using var tx = Connection.BeginTransaction();
        var group = new ManagedCollectionLoadoutGroup.New(tx, out var id)
        {
            CollectionId = revision.CollectionId,
            CurrentRevisionNumber = RevisionNumber.From(1),
            LastUploadDate = DateTimeOffset.UtcNow,
            CollectionGroup = new CollectionGroup.New(tx, id)
            {
                IsReadOnly = false,
                LoadoutItemGroup = new LoadoutItemGroup.New(tx, id)
                {
                    IsGroup = true,
                    LoadoutItem = new LoadoutItem.New(tx, id) { Name = "Mine (group)", LoadoutId = loadout.LoadoutId },
                },
            },
        };
        var managed = (await tx.Commit()).Remap(group);

        var services = new ServicesWithSources(Provider).With(login).With(_errors).With(Substitute.For<IWindowNotificationService>());
        return await OnUi(() => Task.FromResult(new LoadoutViewModel(Substitute.For<IWindowManager>(), services, loadout.LoadoutId, CollectionGroupId.From(managed.Id))));
    }

    private static ILoginManager SignedOut()
    {
        var login = Substitute.For<ILoginManager>();
        login.GetUserInfoAsync(Arg.Any<CancellationToken>()).Returns(new ValueTask<UserInfo?>((UserInfo?)null));
        return login;
    }

    [Fact]
    public async Task UploadingADraftWhileSignedOutShowsTheRefusal()
    {
        var page = await PageWith(SignedOut());

        page.CommandUploadDraftRevision.Execute(R3.Unit.Default);

        await Eventually(() => _errors.Received(1).Report(
            Arg.Is<Exception>(e => e is LoadoutVerbRefusedException && e.Message.Contains("Sign in to Nexus Mods to upload a collection")), Arg.Any<string>()));
    }

    [Fact]
    public async Task PublishingARevisionWhileSignedOutShowsTheRefusal()
    {
        var page = await PageWith(SignedOut());

        page.CommandUploadAndPublishRevision.Execute(R3.Unit.Default);

        await Eventually(() => _errors.Received(1).Report(
            Arg.Is<Exception>(e => e is LoadoutVerbRefusedException && e.Message.Contains("Sign in to Nexus Mods to upload a collection")), Arg.Any<string>()));
    }

    [Fact]
    public async Task UploadingADraftWhileNexusDoesNotAnswerShowsTheOutage()
    {
        var login = Substitute.For<ILoginManager>();
        login.GetUserInfoAsync(Arg.Any<CancellationToken>()).Returns<ValueTask<UserInfo?>>(_ => throw new HttpRequestException("Connection refused"));
        var page = await PageWith(login);

        page.CommandUploadDraftRevision.Execute(R3.Unit.Default);

        await Eventually(() => _errors.Received(1).Report(
            Arg.Is<Exception>(e => e is LoadoutVerbRefusedException && e.Message.Contains("did not answer")), Arg.Any<string>()));
    }
}
