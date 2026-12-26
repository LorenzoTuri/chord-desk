using ChordDesk.Core.Sync;
using ChordDesk.Sync.GoogleDrive.Authentication;

namespace ChordDesk.Sync.GoogleDrive.Transport;

/// <summary>
/// <see cref="ISyncDestinationDiscovery"/>, <see cref="ISyncDestinationSetup"/>,
/// and <see cref="ISyncInitialArchiveWriter"/> backed by Google Drive: wraps
/// <see cref="DriveDiscoveryClient"/> behind a <see cref="DriveTokenSession"/>
/// so one sign-in covers a short run of operations and nothing
/// credential-shaped ever crosses the Core boundary. Every call verifies the
/// expected account id against the live signed-in account first — a mismatch
/// fails instead of touching the wrong Drive. Uploads exist only for
/// destinations carrying a provider-reserved archive slot, and create-only:
/// no code path here ever replaces a remote file.
/// </summary>
public sealed class GoogleDriveDestinationDiscovery(HttpClient httpClient, IGoogleDriveAccessTokenSource tokens)
    : ISyncDestinationDiscovery, ISyncDestinationSetup, ISyncInitialArchiveWriter
{
    private readonly DriveDiscoveryClient _client = new(httpClient);
    private readonly DriveTokenSession _session = new(tokens, TimeProvider.System);

    public Task<SyncAccount> GetAccountAsync(CancellationToken cancellationToken = default) =>
        _session.UseAsync(async (token, ct) =>
        {
            var account = await _client.GetAccountAsync(token, ct);
            return new SyncAccount(account.PermissionId, account.DisplayName);
        }, cancellationToken);

    public Task<IReadOnlyList<SyncDestination>> ListDestinationsAsync(CancellationToken cancellationToken = default) =>
        _session.UseAsync<IReadOnlyList<SyncDestination>>(async (token, ct) =>
        {
            var folders = await _client.ListLibrariesAsync(token, ct);
            return folders.Select(ToDestination).ToArray();
        }, cancellationToken);

    /// <summary>One grant covers both reads — a diagnostic never re-prompts.</summary>
    public Task<SyncConnection> CheckAsync(CancellationToken cancellationToken = default) =>
        _session.UseAsync(async (token, ct) =>
        {
            var account = await _client.GetAccountAsync(token, ct);
            var folders = await _client.ListLibrariesAsync(token, ct);
            return new SyncConnection(
                new SyncAccount(account.PermissionId, account.DisplayName),
                folders.Select(ToDestination).ToArray());
        }, cancellationToken);

    /// <summary>Creates one marked folder at the Drive root — always
    /// explicit, and only on the verified account.</summary>
    public Task<SyncDestination> CreateDestinationAsync(
        string expectedAccountId, string name, CancellationToken cancellationToken = default) =>
        _session.UseAsync(async (token, ct) =>
        {
            await VerifyAccountAsync(token, expectedAccountId, ct);
            var folder = await _client.CreateLibraryAsync(name, token, ct);
            return ToDestination(folder);
        }, cancellationToken);

    /// <summary>Creates one marked folder inside a folder the account can
    /// already access — the parent is fetched and verified directly before
    /// the create is ever sent.</summary>
    public Task<SyncDestination> CreateChildDestinationAsync(
        string expectedAccountId, string parentId, string name, CancellationToken cancellationToken = default) =>
        _session.UseAsync(async (token, ct) =>
        {
            var parent = await RequireFolderAsync(token, expectedAccountId, parentId, ct);
            var folder = await _client.CreateLibraryAsync(name, token, ct, parent.Id);
            return ToDestination(folder);
        }, cancellationToken);

    /// <summary>Interactive picker: grants folder access and a token in one
    /// flow. The fresh grant verifies the expected account, the folder is
    /// fetched directly (listing can lag a brand-new grant), and only then
    /// is the grant adopted — a failed pick never displaces a working one.</summary>
    public async Task<SyncDestination> AuthorizeFolderAsync(
        string expectedAccountId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedAccountId);
        var grant = await tokens.PickFolderAsync(cancellationToken);
        await VerifyAccountAsync(grant.Token.Value, expectedAccountId, cancellationToken);
        var folder = await _client.GetFolderAsync(grant.FolderId, grant.Token.Value, cancellationToken);
        await _session.AdoptAsync(grant.Token, cancellationToken);
        return ToDestination(folder);
    }

    /// <summary>Metadata-only archive inspection — the folder is fetched
    /// directly so an inaccessible or unlisted id fails rather than reading
    /// as "no archive".</summary>
    public Task<SyncArchiveInfo?> InspectArchiveAsync(
        string expectedAccountId, string destinationId, CancellationToken cancellationToken = default) =>
        _session.UseAsync<SyncArchiveInfo?>(async (token, ct) =>
        {
            var folder = await RequireFolderAsync(token, expectedAccountId, destinationId, ct);
            return await _client.FindArchiveAsync(folder.Id, token, ct);
        }, cancellationToken);

    /// <summary>The create-only archive write — the client keeps the fixed
    /// slot, the one-shot POST, and the no-replace guarantees; this layer
    /// only re-verifies account and folder.</summary>
    public Task<SyncArchiveInfo> CreateInitialArchiveAsync(
        string expectedAccountId, string destinationId, ReadOnlyMemory<byte> archive,
        CancellationToken cancellationToken = default) =>
        _session.UseAsync(async (token, ct) =>
        {
            var folder = await RequireFolderAsync(token, expectedAccountId, destinationId, ct);
            return await _client.CreateInitialArchiveAsync(folder, archive, token, ct);
        }, cancellationToken);

    private static SyncDestination ToDestination(DriveLibraryFolder folder) =>
        new(folder.Id, folder.Name, folder.ParentId, folder.InitialArchiveId is not null);

    /// <summary>The live account id must equal the expected one, then the
    /// destination is fetched directly — a direct GET is authoritative where
    /// a list scan could lag a brand-new grant. Missing or wrong-type ids
    /// fail rather than reading as "no archive".</summary>
    private async Task<DriveLibraryFolder> RequireFolderAsync(
        string token, string expectedAccountId, string destinationId, CancellationToken cancellationToken)
    {
        await VerifyAccountAsync(token, expectedAccountId, cancellationToken);
        return await _client.GetFolderAsync(destinationId, token, cancellationToken);
    }

    /// <summary>The live account id must equal the expected one before any
    /// provider call that depends on it.</summary>
    private async Task VerifyAccountAsync(
        string suppliedToken, string expectedAccountId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedAccountId);
        var account = await _client.GetAccountAsync(suppliedToken, cancellationToken);
        if (!string.Equals(account.PermissionId, expectedAccountId, StringComparison.Ordinal))
            throw new InvalidDataException("The signed-in Drive account does not match the selected account.");
    }
}
