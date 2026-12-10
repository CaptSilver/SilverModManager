using FluentAssertions;
using R3;
using SilverModManager.Abstractions.NexusWebApi;
using SilverModManager.Abstractions.NexusWebApi.Types;

namespace SilverModManager.Networking.NexusWebApi.Tests;

/// <summary>
/// The premium flag as a stream, which a button binds to: it has to fall back to false when the user signs out, or the
/// button keeps offering automatic downloads to an account that is gone.
/// </summary>
public class IsPremiumObservableTests
{
    private sealed class UserStream(BehaviorSubject<UserInfo?> info) : ILoginManager
    {
        public Observable<UserInfo?> UserInfoObservable => info;
        public UserInfo? UserInfo => info.Value;
        public Task LoginAsync(CancellationToken token = default) => throw new NotSupportedException();
        public Task LoginWithApiKeyAsync(CancellationToken token = default) => throw new NotSupportedException();
        public ValueTask<UserInfo?> GetUserInfoAsync(CancellationToken token = default) => throw new NotSupportedException();
        public Task<bool> GetIsUserLoggedInAsync(CancellationToken token = default) => throw new NotSupportedException();
        public Task<bool> EnsureLoggedIn(string message, CancellationToken token = default) => throw new NotSupportedException();
        public Task Logout() => throw new NotSupportedException();
        public IDisposable RefreshOnObservable(Observable<bool> triggerObservable) => throw new NotSupportedException();
    }

    private static UserInfo User(UserRole role) => new() { UserId = UserId.From(1), Name = "silver", UserRole = role, AvatarUrl = null };

    [Fact]
    public void SigningOutEmitsFalse()
    {
        var info = new BehaviorSubject<UserInfo?>(User(UserRole.Premium));
        var seen = new List<bool>();
        using var subscription = ((ILoginManager)new UserStream(info)).IsPremiumObservable.Subscribe(seen.Add);

        info.OnNext(null);

        seen.Should().Equal(true, false);
    }
}
