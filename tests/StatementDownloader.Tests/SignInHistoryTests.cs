using StatementDownloader.Core;

namespace StatementDownloader.Tests;

/// <summary>Removing failed sign-ins from an account's history.</summary>
public sealed class SignInHistoryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sd-signins-").FullName;
    private readonly JsonAuthStateStore _store;
    private static readonly DateTimeOffset T0 = new(2026, 1, 5, 8, 0, 0, TimeSpan.Zero);

    public SignInHistoryTests()
    {
        _store = new JsonAuthStateStore(new AppPaths(Path.Combine(_dir, "config.yaml"), _dir));
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private async Task Seed()
    {
        await _store.AppendEventAsync(new AuthEvent { AccountId = "bank-a", AtUtc = T0, Succeeded = false, Reason = AuthFailureReason.SiteUnavailable, Detail = "Timeout" });
        await _store.AppendEventAsync(new AuthEvent { AccountId = "bank-a", AtUtc = T0.AddMinutes(5).AddTicks(1234567), Succeeded = false, Reason = AuthFailureReason.SiteChanged });
        await _store.AppendEventAsync(new AuthEvent { AccountId = "bank-a", AtUtc = T0.AddMinutes(10), Succeeded = true });
        await _store.AppendEventAsync(new AuthEvent { AccountId = "bank-b", AtUtc = T0, Succeeded = false, Reason = AuthFailureReason.SiteUnavailable });
    }

    [Fact]
    public async Task RemovesOneFailedSignInByItsTime()
    {
        await Seed();
        // The page sends back the time it was given, sub-second ticks included.
        var at = DateTimeOffset.Parse(T0.AddMinutes(5).AddTicks(1234567).ToString("O"));
        Assert.Equal(1, await _store.RemoveFailedEventsAsync("bank-a", at));
        var left = await _store.GetEventsAsync("bank-a");
        Assert.Equal(2, left.Count);
        Assert.DoesNotContain(left, e => e.Reason == AuthFailureReason.SiteChanged);
        Assert.Single(await _store.GetEventsAsync("bank-b"));
    }

    [Fact]
    public async Task RemovesAllFailedButKeepsSuccessesAndOtherAccounts()
    {
        await Seed();
        Assert.Equal(2, await _store.RemoveFailedEventsAsync("bank-a"));
        var left = Assert.Single(await _store.GetEventsAsync("bank-a"));
        Assert.True(left.Succeeded);
        Assert.Single(await _store.GetEventsAsync("bank-b"));
    }

    [Fact]
    public async Task NeverRemovesASuccessfulSignIn()
    {
        await Seed();
        Assert.Equal(0, await _store.RemoveFailedEventsAsync("bank-a", T0.AddMinutes(10)));
        Assert.Equal(3, (await _store.GetEventsAsync("bank-a")).Count);
    }
}
