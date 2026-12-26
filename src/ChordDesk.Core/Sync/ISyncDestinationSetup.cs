namespace ChordDesk.Core.Sync;

/// <summary>
/// A remote archive's observed metadata. <see cref="Revision"/> is opaque:
/// callers may compare it to notice change, but must never present it back
/// as a mutation precondition — the provider owns concurrency rules.
/// </summary>
public sealed record SyncArchiveInfo(string Revision, long SizeBytes);

/// <summary>
/// Provider-neutral destination setup: create a marked container and inspect
/// the archive inside a selected one. Every call verifies the expected
/// account id against the provider's signed-in account first — a mismatch
/// fails instead of acting on the wrong account. No credentials, endpoints,
/// or provider semantics cross the interface.
/// </summary>
public interface ISyncDestinationSetup
{
    /// <summary>Creates a new marked destination named <paramref name="name"/>
    /// on the signed-in account; the account id must match the one the caller
    /// already verified through discovery.</summary>
    Task<SyncDestination> CreateDestinationAsync(
        string expectedAccountId, string name, CancellationToken cancellationToken = default);

    /// <summary>Creates a new marked destination inside a destination the
    /// account can already access — the parent must be verified the same
    /// way as the account before the provider is asked to create
    /// anything.</summary>
    Task<SyncDestination> CreateChildDestinationAsync(
        string expectedAccountId, string parentId, string name, CancellationToken cancellationToken = default);

    /// <summary>Interactive provider pick: the user selects a folder on the
    /// provider's own picker and grants access to it in one flow. The
    /// returned destination is verified live — account first, then the
    /// folder itself — and is only added to the caller's list, never linked
    /// or written.</summary>
    Task<SyncDestination> AuthorizeFolderAsync(
        string expectedAccountId, CancellationToken cancellationToken = default);

    /// <summary>Observes the archive inside a destination the account can
    /// still access — an inaccessible id fails rather than reading as
    /// "no archive". Null means no archive is visible to the provider;
    /// scoped access cannot prove the folder is empty.</summary>
    Task<SyncArchiveInfo?> InspectArchiveAsync(
        string expectedAccountId, string destinationId, CancellationToken cancellationToken = default);
}

/// <summary>
/// One-shot creation of the initial archive inside a destination that
/// carries a provider-reserved archive slot. Creation only: implementations
/// never replace an existing archive and must refuse destinations that lack
/// a fixed slot — there is no safe retry-free overwrite.
/// </summary>
public interface ISyncInitialArchiveWriter
{
    /// <summary>Uploads <paramref name="archive"/> as the destination's
    /// archive exactly once — a destination that already shows an archive,
    /// or has no reserved slot, fails instead of writing.</summary>
    Task<SyncArchiveInfo> CreateInitialArchiveAsync(
        string expectedAccountId, string destinationId, ReadOnlyMemory<byte> archive,
        CancellationToken cancellationToken = default);
}
