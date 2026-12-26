using System.Net;

namespace ChordDesk.Sync.GoogleDrive.Authentication;

/// <summary>
/// Reuses one granted token across the follow-up calls of a short session so
/// a Connect → list → create/inspect sequence prompts once. Reuse is bounded
/// by the provider-reported lifetime minus a safety margin, measured from the
/// start of the authorization on a monotonic clock. Nothing is persisted;
/// a failed or cancelled grant caches nothing, and a 401 drops only the grant
/// that failed — the operation itself is never retried.
/// </summary>
internal sealed class DriveTokenSession(IGoogleDriveAccessTokenSource source, TimeProvider timeProvider)
{
    private readonly SemaphoreSlim _authorization = new(1, 1);
    private SessionToken? _current;

    private sealed record SessionToken(GoogleDriveAccessToken Token, long StartedAt, TimeSpan ReuseFor);

    private async Task<SessionToken> GetAsync(CancellationToken cancellationToken)
    {
        await _authorization.WaitAsync(cancellationToken);
        try
        {
            var cached = Volatile.Read(ref _current);
            if (cached is not null && timeProvider.GetElapsedTime(cached.StartedAt) < cached.ReuseFor)
                return cached;
            var start = timeProvider.GetTimestamp();
            var token = await source.GetAccessTokenAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var next = new SessionToken(token, start, ReuseWindow(token));
            Volatile.Write(ref _current, next);
            return next;
        }
        finally
        {
            _authorization.Release();
        }
    }

    /// <summary>Adopts a grant produced outside the normal flow — e.g. an
    /// interactive picker that returned token and folder together — under
    /// the same gate and reuse window. Callers adopt only after the grant
    /// proved itself, so a failed pick never displaces a working one.</summary>
    public async Task AdoptAsync(GoogleDriveAccessToken token, CancellationToken cancellationToken)
    {
        await _authorization.WaitAsync(cancellationToken);
        try
        {
            var start = timeProvider.GetTimestamp();
            cancellationToken.ThrowIfCancellationRequested();
            Volatile.Write(ref _current, new SessionToken(token, start, ReuseWindow(token)));
        }
        finally
        {
            _authorization.Release();
        }
    }

    /// <summary>Runs one provider operation on the session grant. A 401
    /// invalidates that grant and propagates — the caller signs in again;
    /// any other status leaves the grant standing.</summary>
    public async Task<T> UseAsync<T>(
        Func<string, CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
    {
        var grant = await GetAsync(cancellationToken);
        try
        {
            return await operation(grant.Token.Value, cancellationToken);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            Interlocked.CompareExchange(ref _current, null, grant);
            throw;
        }
    }

    /// <summary>Drops the cached grant only while it is still the exact token
    /// the caller saw fail — for failures swallowed inside an operation
    /// (a late write 401 caught before it can reach <see cref="UseAsync{T}"/>'s
    /// filter). A grant re-issued in the meantime is never clobbered, and
    /// the token value is compared in place, never stored or logged anew.</summary>
    public void Invalidate(string tokenValue)
    {
        var cached = Volatile.Read(ref _current);
        if (cached is not null && string.Equals(cached.Token.Value, tokenValue, StringComparison.Ordinal))
            Interlocked.CompareExchange(ref _current, null, cached);
    }

    /// <summary>Provider-reported lifetime minus a safety margin — an
    /// unknown lifetime gets a short default.</summary>
    private static TimeSpan ReuseWindow(GoogleDriveAccessToken token) =>
        token.Lifetime is { } lifetime
            ? lifetime - TimeSpan.FromSeconds(30)
            : TimeSpan.FromMinutes(5);
}
