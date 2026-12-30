using System.Net;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using SilverModManager.Abstractions.Collections;
using SilverModManager.Abstractions.Games.FileHashes;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.Abstractions.NexusModsLibrary.Models;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.Games.TestFramework;
using SilverModManager.Games.TestFramework.Helpers;
using SilverModManager.Networking.NexusWebApi;
using SilverModManager.Networking.NexusWebApi.Errors;
using SilverModManager.Sdk.Errors;
using SilverModManager.Sdk.NexusModsApi;

namespace SilverModManager.Collections.Tests;

/// <summary>
/// Creating a collection on Nexus Mods must link the local group as soon as the remote collection exists, and surface
/// GraphQL failures during metadata prefill or revision publishing as readable user-facing errors.
/// </summary>
public class CollectionCreatorFailureTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<CollectionCreatorFailureTests>(helper)
{
    private const uint AuthorId = 9001;
    private const int RemoteCollectionId = 4242;
    private const string RemoteSlug = "created-slug";

    private readonly IGraphQlClient _graphQl = Substitute.For<IGraphQlClient>();

    private sealed class OkUploadHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }

    private sealed class OkUploadClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new OkUploadHandler());
    }

    private sealed class CyberpunkDomains : IGameDomainToGameIdMappingCache
    {
        public GameDomain GetDomain(NexusModsGameId id) => GameDomain.From("cyberpunk2077");
        public NexusModsGameId GetId(GameDomain domain) => OfflineCollections.Game;
    }

    protected override IServiceCollection AddServices(IServiceCollection services)
    {
        var login = Substitute.For<ILoginManager>();
        login.GetUserInfoAsync(Arg.Any<CancellationToken>()).Returns(new UserInfo
        {
            UserId = SilverModManager.Abstractions.NexusWebApi.Types.UserId.From(AuthorId),
            Name = "silver-author",
            UserRole = UserRole.Premium,
            AvatarUrl = null,
        });

        base.AddServices(services);
        services.Replace(ServiceDescriptor.Singleton(login));
        services.Replace(ServiceDescriptor.Singleton(_graphQl));
        services.Replace(ServiceDescriptor.Singleton<IGameDomainToGameIdMappingCache>(new CyberpunkDomains()));
        services.Replace(ServiceDescriptor.Singleton<IHttpClientFactory>(new OkUploadClientFactory()));
        services.Replace(ServiceDescriptor.Singleton(new HttpClient(new OkUploadHandler())));
        return services;
    }

    private static (ICollection Collection, ICollectionRevision Revision) MakeRemoteCollection(int revisionNumber = 1, int revisionId = 100)
    {
        var user = Substitute.For<ICreateCollection_CreateCollection_Collection_User>();
        user.MemberId.Returns((int)AuthorId);
        user.Name.Returns("silver-author");
        user.Avatar.Returns("https://example.test/avatar.png");

        var game = Substitute.For<ICreateCollection_CreateCollection_Collection_Game>();
        game.Id.Returns((int)OfflineCollections.Game.Value);

        var collection = Substitute.For<ICollection>();
        collection.Id.Returns(RemoteCollectionId);
        collection.Slug.Returns(RemoteSlug);
        collection.Name.Returns("My shared collection");
        collection.Summary.Returns("Summary");
        collection.Endorsements.Returns(0);
        collection.TotalDownloads.Returns(0);
        collection.CollectionStatus.Returns(SilverModManager.Networking.NexusWebApi.CollectionStatus.Unlisted);
        collection.User.Returns(user);
        collection.Game.Returns(game);

        var revision = Substitute.For<ICollectionRevision>();
        revision.Id.Returns(revisionId);
        revision.RevisionNumber.Returns(revisionNumber);

        return (collection, revision);
    }

    private static ICategory MakeDefaultCategory()
    {
        var category = Substitute.For<ICategory>();
        category.Id.Returns(1);
        category.Name.Returns("Miscellaneous");
        category.Approved.Returns(true);
        category.DiscardedAt.Returns((DateTimeOffset?)null);
        return category;
    }

    private void SetupCreateAndUploadUrls(ICollection collection, ICollectionRevision revision)
    {
        var archiveUpload = new PresignedUploadUrl(new Uri("https://upload.test/archive.zip"), "uuid-archive");
        var mediaUpload = new PresignedUploadUrl(new Uri("https://upload.test/tile.webp"), "uuid-media");
        var defaultCategory = MakeDefaultCategory();

        _graphQl.RequestCollectionRevisionUploadUrl(default)
            .ReturnsForAnyArgs(new GraphQlResult<PresignedUploadUrl>(archiveUpload));
        _graphQl.CreateCollection(default!, default, default)
            .ReturnsForAnyArgs(new GraphQlResult<(ICollection, ICollectionRevision), Invalid>((collection, revision)));
        _graphQl.QueryGameCategories(default, default)
            .ReturnsForAnyArgs(new GraphQlResult<ICategory[], NotFound>([defaultCategory]));
        _graphQl.RequestMediaUploadUrl(default!, default)
            .ReturnsForAnyArgs(new GraphQlResult<PresignedUploadUrl>(mediaUpload));
        _graphQl.AddTileImageToCollection(default, default, default!, default)
            .ReturnsForAnyArgs(new GraphQlResult<NoData, NotFound>(new NoData()));
    }

    private async Task<CollectionGroup.ReadOnly> CreateAuthorAndGroup()
    {
        using (var tx = Connection.BeginTransaction())
        {
            _ = new User.New(tx) { NexusId = AuthorId, Name = "silver-author" };
            await tx.Commit();
        }

        var loadout = await CreateLoadout();
        return await CollectionCreator.CreateNewCollectionGroup(Connection, loadout.LoadoutId, "My shared collection");
    }

    [Fact]
    public async Task CreateCollection_WhenPrefillFails_LinksGroupAsDraftAndThrowsUserFacingException()
    {
        var (collection, revision) = MakeRemoteCollection();
        SetupCreateAndUploadUrls(collection, revision);
        _graphQl.AddRequiredCollectionMetadata(default, default!, default!, default!, default)
            .ReturnsForAnyArgs(new GraphQlResult<ICollection, NotFound>(new NotFound { Message = "Category metadata rejected" }));

        var group = await CreateAuthorAndGroup();

        var act = async () => await CollectionCreator.CreateCollection(
            ServiceProvider,
            group.CollectionGroupId,
            SilverModManager.Abstractions.NexusModsLibrary.Models.CollectionStatus.Unlisted,
            CancellationToken.None);

        var ex = (await act.Should().ThrowAsync<UserFacingException>()).Which;
        ex.Message.Should().Contain("metadata").And.Contain("Category metadata rejected");

        var managed = ManagedCollectionLoadoutGroup.Load(Connection.Db, group.Id);
        managed.IsValid().Should().BeTrue("the local group must be linked right after the remote collection is created");
        managed.Collection.CollectionId.Should().Be(CollectionId.From(RemoteCollectionId));
        managed.CurrentRevisionNumber.Should().Be(RevisionNumber.From(1));
        managed.LastPublishedRevisionNumber.HasValue.Should().BeFalse();
        managed.ToStatus().Should().Be(RevisionStatus.Draft);
    }

    [Fact]
    public async Task CreateCollection_WhenPublishFails_LinksGroupAsDraftAndThrowsUserFacingException()
    {
        var (collection, revision) = MakeRemoteCollection();
        SetupCreateAndUploadUrls(collection, revision);
        _graphQl.AddRequiredCollectionMetadata(default, default!, default!, default!, default)
            .ReturnsForAnyArgs(new GraphQlResult<ICollection, NotFound>(collection));
        _graphQl.PublishRevision(default, default)
            .ReturnsForAnyArgs(new GraphQlResult<NoData, NotFound, Invalid>(new Invalid { Message = "Revision cannot be published" }));

        var group = await CreateAuthorAndGroup();

        var act = async () => await CollectionCreator.CreateCollection(
            ServiceProvider,
            group.CollectionGroupId,
            SilverModManager.Abstractions.NexusModsLibrary.Models.CollectionStatus.Unlisted,
            CancellationToken.None);

        var ex = (await act.Should().ThrowAsync<UserFacingException>()).Which;
        ex.Message.Should().Contain("publish").And.Contain("Revision cannot be published");

        var managed = ManagedCollectionLoadoutGroup.Load(Connection.Db, group.Id);
        managed.IsValid().Should().BeTrue("the local group must remain linked after publish fails so retries do not create duplicates");
        managed.Collection.CollectionId.Should().Be(CollectionId.From(RemoteCollectionId));
        managed.CurrentRevisionNumber.Should().Be(RevisionNumber.From(1));
        managed.LastPublishedRevisionNumber.HasValue.Should().BeFalse();
        managed.ToStatus().Should().Be(RevisionStatus.Draft);
    }

    [Fact]
    public async Task UploadAndPublishRevision_WhenPublishFails_ThrowsUserFacingException()
    {
        var (collection, revision) = MakeRemoteCollection(revisionNumber: 2, revisionId: 200);
        SetupCreateAndUploadUrls(collection, revision);
        _graphQl.AddRequiredCollectionMetadata(default, default!, default!, default!, default)
            .ReturnsForAnyArgs(new GraphQlResult<ICollection, NotFound>(collection));
        _graphQl.PublishRevision(default, default)
            .ReturnsForAnyArgs(
                new GraphQlResult<NoData, NotFound, Invalid>(new NoData()),
                new GraphQlResult<NoData, NotFound, Invalid>(new Invalid { Message = "Publish denied for revision 2" }));
        _graphQl.CreateOrUpdateRevision(default, default!, default, default)
            .ReturnsForAnyArgs(new GraphQlResult<(ICollection, ICollectionRevision), Invalid, NotFound>((collection, revision)));
        _graphQl.QueryCollectionRevision(default, default, default)
            .ReturnsForAnyArgs(new GraphQlResult<ICollectionRevision, NotFound>(new NotFound { Message = "No revision" }));

        var group = await CreateAuthorAndGroup();
        await CollectionCreator.CreateCollection(
            ServiceProvider,
            group.CollectionGroupId,
            SilverModManager.Abstractions.NexusModsLibrary.Models.CollectionStatus.Unlisted,
            CancellationToken.None);

        var act = async () => await CollectionCreator.UploadAndPublishRevision(
            ServiceProvider,
            ManagedCollectionLoadoutGroupId.From(group.Id),
            CancellationToken.None);

        var ex = (await act.Should().ThrowAsync<UserFacingException>()).Which;
        ex.Message.Should().Contain("publish").And.Contain("Publish denied for revision 2");
    }
}
