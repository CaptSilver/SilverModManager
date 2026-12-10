using FluentAssertions;
using SilverModManager.Abstractions.Loadouts.Verbs;
using SilverModManager.Abstractions.NexusModsLibrary.Models;
using SilverModManager.Abstractions.NexusWebApi.Types;
using SilverModManager.Games.TestFramework;
using Xunit;

namespace SilverModManager.Collections.Tests;

/// <summary>
/// The manifest of an uploaded collection names its author from the account's database row, which is written after the
/// account check; a signed-in user whose row is missing gets a readable refusal.
/// </summary>
public class CollectionUploadUserTests(ITestOutputHelper helper) : ACyberpunkIsolatedGameTest<CollectionUploadUserTests>(helper)
{
    private static UserInfo Account(uint id) => new() { UserId = SilverModManager.Abstractions.NexusWebApi.Types.UserId.From(id), Name = "silver", UserRole = UserRole.Free, AvatarUrl = null };

    [Fact]
    public void AnAccountWithoutADatabaseRowIsRefusedReadably()
    {
        var act = () => CollectionCreator.RequireStoredUser(Connection.Db, Account(9_000_001));

        var refusal = act.Should().Throw<LoadoutVerbRefusedException>().Which;
        refusal.Message.Should().Contain("Nexus Mods account");
    }

    [Fact]
    public async Task AnAccountWithARowIsReturned()
    {
        using var tx = Connection.BeginTransaction();
        _ = new User.New(tx) { NexusId = 9_000_002, Name = "silver" };
        await tx.Commit();

        var user = CollectionCreator.RequireStoredUser(Connection.Db, Account(9_000_002));

        user.Name.Should().Be("silver");
    }
}
