namespace ChordDesk.Core.Sync;

/// <summary>
/// The account a sync destination is bound to. <see cref="Id"/> is opaque
/// within its provider — never parsed, displayed as an identity detail, or
/// compared across providers.
/// </summary>
public sealed record SyncAccount(string Id, string? DisplayName);

/// <summary>
/// A provider-side container sync can see (e.g. a Drive folder). The id is
/// opaque within its provider — callers bind by id, never by name.
/// <see cref="ParentId"/> is the visible parent container id when known, for
/// tree display only. <see cref="CanCreateInitialArchive"/> means the
/// destination carries a provider-reserved archive slot, so an initial
/// archive upload is permitted — anything else stays read-only.
/// </summary>
public sealed record SyncDestination(
    string Id, string Name, string? ParentId = null, bool CanCreateInitialArchive = false);

/// <summary>
/// The result of a read-only connectivity check: the bound account plus
/// every visible destination the provider reported.
/// </summary>
public sealed record SyncConnection(SyncAccount Account, IReadOnlyList<SyncDestination> Destinations);

/// <summary>
/// Provider-neutral read-only discovery: who is signed in and which
/// destinations are visible and usable. Implementations keep all provider
/// and OAuth details behind the interface — callers and UI see only opaque
/// ids and display strings, never credentials, endpoints, or provider
/// semantics.
/// </summary>
public interface ISyncDestinationDiscovery
{
    /// <summary>The account the destination provider is bound to.</summary>
    Task<SyncAccount> GetAccountAsync(CancellationToken cancellationToken = default);

    /// <summary>Every visible destination on the account; identical names
    /// stay distinct — selection is by id only.</summary>
    Task<IReadOnlyList<SyncDestination>> ListDestinationsAsync(CancellationToken cancellationToken = default);

    /// <summary>One read-only check — a single provider authentication covers
    /// the account lookup and the destination listing together.</summary>
    Task<SyncConnection> CheckAsync(CancellationToken cancellationToken = default);
}
