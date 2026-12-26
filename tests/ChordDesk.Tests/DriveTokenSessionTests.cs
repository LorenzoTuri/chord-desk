using System.Net;
using ChordDesk.Sync.GoogleDrive.Authentication;

namespace ChordDesk.Tests;

/// <summary>
/// Token-grant reuse: a manual clock and a fake source prove how long one
/// sign-in covers follow-up calls — no provider contact anywhere.
/// </summary>
public class DriveTokenSessionTests
{
    private sealed class ManualTimeProvider : TimeProvider
    {
        public long Ticks { get; private set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
        public void Advance(TimeSpan span) => Ticks += span.Ticks;
    }

    private sealed class FakeTokenSource : IGoogleDriveAccessTokenSource
    {
        private readonly TimeSpan? _lifetime;
        public int Calls { get; private set; }

        public FakeTokenSource(TimeSpan? lifetime = null) => _lifetime = lifetime;

        public Task<GoogleDriveAccessToken> GetAccessTokenAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new GoogleDriveAccessToken($"tok-{Calls}", _lifetime));
        }
    }

    private static Task<string> Read(DriveTokenSession session) =>
        session.UseAsync((token, _) => Task.FromResult(token), CancellationToken.None);

    [Fact]
    public async Task A_grant_is_reused_for_follow_up_operations()
    {
        var source = new FakeTokenSource(TimeSpan.FromMinutes(10));
        var session = new DriveTokenSession(source, new ManualTimeProvider());

        Assert.Equal("tok-1", await Read(session));
        Assert.Equal("tok-1", await Read(session));
        Assert.Equal(1, source.Calls);
    }

    [Fact]
    public async Task A_grant_past_its_reuse_window_reauthorizes()
    {
        var time = new ManualTimeProvider();
        var source = new FakeTokenSource(TimeSpan.FromMinutes(10));
        var session = new DriveTokenSession(source, time);
        var reuseFor = TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(30); // lifetime minus margin

        await Read(session);
        time.Advance(reuseFor - TimeSpan.FromSeconds(1));
        Assert.Equal("tok-1", await Read(session)); // still inside the window
        Assert.Equal(1, source.Calls);

        time.Advance(TimeSpan.FromSeconds(2)); // now past it
        Assert.Equal("tok-2", await Read(session));
        Assert.Equal(2, source.Calls);
    }

    [Fact]
    public async Task An_unknown_lifetime_reuses_for_five_minutes()
    {
        var time = new ManualTimeProvider();
        var source = new FakeTokenSource(lifetime: null);
        var session = new DriveTokenSession(source, time);

        await Read(session);
        time.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        Assert.Equal("tok-1", await Read(session));
        Assert.Equal(1, source.Calls);

        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("tok-2", await Read(session));
        Assert.Equal(2, source.Calls);
    }

    [Fact]
    public async Task A_401_drops_the_grant_without_retrying_the_operation()
    {
        var source = new FakeTokenSource(TimeSpan.FromMinutes(10));
        var session = new DriveTokenSession(source, new ManualTimeProvider());
        var attempts = 0;

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => session.UseAsync<int>((_, _) =>
        {
            attempts++;
            throw new HttpRequestException("denied", null, HttpStatusCode.Unauthorized);
        }, CancellationToken.None));

        Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
        Assert.Equal(1, attempts);            // the operation ran once — never replayed
        Assert.Equal("tok-2", await Read(session)); // the next operation reauthorizes
        Assert.Equal(2, source.Calls);
    }

    [Fact]
    public async Task A_403_keeps_the_grant()
    {
        var source = new FakeTokenSource(TimeSpan.FromMinutes(10));
        var session = new DriveTokenSession(source, new ManualTimeProvider());

        await Assert.ThrowsAsync<HttpRequestException>(() => session.UseAsync<int>((_, _) =>
            throw new HttpRequestException("forbidden", null, HttpStatusCode.Forbidden),
            CancellationToken.None));

        Assert.Equal("tok-1", await Read(session)); // same grant — 403 is not an expiry signal
        Assert.Equal(1, source.Calls);
    }

    [Fact]
    public async Task A_failed_grant_caches_nothing()
    {
        var source = new FakeTokenSource(TimeSpan.FromMinutes(10));
        var session = new DriveTokenSession(source, new ManualTimeProvider());
        var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => session.UseAsync((token, _) => Task.FromResult(token), cts.Token));

        Assert.Equal(0, source.Calls);
        Assert.Equal("tok-1", await Read(session)); // a later uncancelled call works fresh
        Assert.Equal(1, source.Calls);
    }
}
