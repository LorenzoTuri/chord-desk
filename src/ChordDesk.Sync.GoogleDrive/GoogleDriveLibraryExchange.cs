using System.Net;
using ChordDesk.Core.Library;
using ChordDesk.Core.Sync;
using ChordDesk.Sync.GoogleDrive.Authentication;
using ChordDesk.Sync.GoogleDrive.Transport;

namespace ChordDesk.Sync.GoogleDrive;

/// <summary>
/// Google Drive ZIP exchange: the single accessible <c>ChordDesk.zip</c> is
/// downloaded into a fresh private workspace, unpacked through the archive
/// pipeline, and planned with the same reviewed filesystem provider used by
/// the shared-folder exchange — the staged copy is the "remote" side.
/// Apply replays the reviewed plan (including tombstone records and
/// soft-deletes of stale copies, which move to the staging Trash and never
/// reach the uploaded archive), then uploads the MERGED staging directory
/// (never the whole local library) back to the same file, bound by
/// id + version + strong ETag. Remote-only content that conflicts with the
/// local copy is preserved on both sides; the merged ZIP writes back as a
/// new revision of the same file, and no remote write is ever retried.
///
/// The workspace exists only for one preview's lifetime: created per call
/// under the caller's app-private parent, deleted by the preview's Dispose
/// (or immediately on failure). Nothing is scanned, reused, or cleaned
/// outside that one directory.
/// </summary>
internal sealed class GoogleDriveLibraryExchange : IDriveLibraryExchange
{
    /// <summary>Managed destination inside the workspace — same reserved
    /// name the filesystem exchange owns.</summary>
    private const string ManagedDirectoryName = "ChordDesk Sync";

    private readonly DriveDiscoveryClient _discovery;
    private readonly DriveExchangeClient _exchange;
    private readonly DriveTokenSession _session;
    private readonly ILibraryStorageFactory _storageFactory;
    private readonly IFolderLibraryExchange _folderExchange;
    private readonly IStagedFolderLibraryExchange _stagedExchange;

    public GoogleDriveLibraryExchange(
        HttpClient httpClient,
        IGoogleDriveAccessTokenSource tokens,
        ILibraryStorageFactory storageFactory,
        IFolderLibraryExchange folderExchange,
        IStagedFolderLibraryExchange stagedExchange)
    {
        _discovery = new DriveDiscoveryClient(httpClient);
        _exchange = new DriveExchangeClient(httpClient);
        _session = new DriveTokenSession(tokens, TimeProvider.System);
        _storageFactory = storageFactory;
        _folderExchange = folderExchange;
        _stagedExchange = stagedExchange;
    }

    /// <summary>The concrete preview handle — owns the private workspace
    /// until disposed, binds the repository instance, account, remote
    /// revision, upload precondition, and the frozen filesystem plan.</summary>
    private sealed class Preview : IDriveExchangePreview
    {
        public required ILibraryStorage Owner { get; init; }
        public required string Workspace { get; init; }
        public required string Destination { get; init; }
        public required string AccountId { get; init; }
        public required string? AccountDisplayName { get; init; }
        public required bool ArchiveExists { get; init; }
        public required DriveExchangeClient.RemoteArchive? Remote { get; init; }
        public required string? StrongEtag { get; init; }
        /// <summary>Non-null when the reviewed outbound items cannot be
        /// uploaded — Apply refuses BEFORE any local mutation with this text.</summary>
        public required string? UploadBlocked { get; init; }
        public required IFolderExchangePreview StagedPreview { get; init; }
        public required IReadOnlyList<FolderExchangeEntry> Entries { get; init; }

        private int _disposed;
        private int _claimed;

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        /// <summary>One-use claim — the plan (and its remote revision
        /// binding) is stale after any apply attempt.</summary>
        public bool TryClaim() => Interlocked.Exchange(ref _claimed, 1) == 0;

        /// <summary>Frees the workspace exactly once — a second Dispose and
        /// a path recreated by something else are both ignored.</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                TryDeleteWorkspace(Workspace);
        }
    }

    // ---- preview ----------------------------------------------------------

    public Task<IDriveExchangePreview> PreviewAsync(
        ILibraryStorage storage, string privateTempParent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentException.ThrowIfNullOrWhiteSpace(privateTempParent);
        return _session.UseAsync(
            (token, ct) => CreatePreview(storage, privateTempParent, token, ct),
            cancellationToken);
    }

    private async Task<IDriveExchangePreview> CreatePreview(
        ILibraryStorage storage, string privateTempParent, string token, CancellationToken cancellationToken)
    {
        var account = await _discovery.GetAccountAsync(token, cancellationToken);
        var remote = await _exchange.FindArchiveAsync(token, cancellationToken);

        var workspace = CreateWorkspace(privateTempParent);
        try
        {
            var destination = Path.Combine(workspace, ManagedDirectoryName);
            string? strongEtag = null;
            string? uploadBlocked = null;

            if (remote is not null)
            {
                if (!remote.CanDownload)
                {
                    throw new DriveConnectionSetupException(
                        "ChordDesk can see ChordDesk.zip but is not allowed to download it — grant the app access to the file in Google Drive.");
                }

                // Download into workspace scratch, then prove the remote file
                // is still the same revision before trusting the bytes.
                var downloadPath = Path.Combine(workspace, "download.zip");
                await _exchange.DownloadAsync(remote, downloadPath, token, cancellationToken);
                await RequireSameArchiveAsync(remote, token, cancellationToken);

                // Unpack via the archive pipeline into a TEMP repository —
                // the user's library is never touched by a preview.
                var tempRepo = _storageFactory.Create(destination);
                IPreparedLibraryRestore? prepared = null;
                try
                {
                    tempRepo.Initialize();
                    await using (var input = new FileStream(downloadPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                        prepared = await tempRepo.PrepareRestoreAsync(input, cancellationToken);
                    await tempRepo.ApplyRestoreAsync(prepared, cancellationToken);
                }
                finally
                {
                    prepared?.Dispose();
                    tempRepo.Dispose(); // releases the destination lock for the staged exchange
                }
                try { File.Delete(downloadPath); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            }

            // Same add-only filesystem plan — the staged copy needs no
            // exchange marker; the user's repository stays read-only here.
            var staged = await _stagedExchange.PreviewStagedFolderExchangeAsync(
                storage, workspace, cancellationToken);
            var outbound = staged.Entries.Count(e => e.Direction
                is FolderExchangeDirection.ToSharedFolder
                or FolderExchangeDirection.DeleteOnSharedFolder
                or FolderExchangeDirection.RecordDeletionOnSharedFolder);

            if (remote is not null && outbound > 0)
            {
                // The upload precondition is acquired now so Apply never
                // mutates locally when the remote cannot be written.
                if (!remote.CanEdit)
                {
                    uploadBlocked =
                        "ChordDesk is not allowed to update this ChordDesk.zip — grant the app edit access to it, or move the file aside and preview again to upload a fresh copy.";
                }
                else
                {
                    var revision = await _exchange.GetRevisionAsync(remote.Id, token, cancellationToken);
                    if (revision.Version != remote.Version)
                    {
                        throw new InvalidDataException(
                            "The Drive archive revision changed while previewing — run Preview exchange again.");
                    }
                    if (revision.StrongEtag is null)
                    {
                        uploadBlocked =
                            "Drive did not provide a strong ETag for this ChordDesk.zip — it can be downloaded but not safely updated. Preview again after Drive settles, or move the file aside for a fresh upload.";
                    }
                    else
                    {
                        strongEtag = revision.StrongEtag;
                    }
                }
            }

            return new Preview
            {
                Owner = storage,
                Workspace = workspace,
                Destination = destination,
                AccountId = account.PermissionId,
                AccountDisplayName = account.DisplayName,
                ArchiveExists = remote is not null,
                Remote = remote,
                StrongEtag = strongEtag,
                UploadBlocked = uploadBlocked,
                StagedPreview = staged,
                Entries = staged.Entries,
            };
        }
        catch
        {
            TryDeleteWorkspace(workspace); // only the workspace this call created
            throw;
        }
    }

    // ---- apply ------------------------------------------------------------

    public Task<DriveExchangeResult> ApplyAsync(
        ILibraryStorage storage, IDriveExchangePreview preview, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(storage);
        if (preview is not Preview plan || !ReferenceEquals(plan.Owner, storage))
            throw new ArgumentException("The exchange preview was not prepared by this library.", nameof(preview));
        if (plan.IsDisposed)
            throw new InvalidOperationException("This preview was already disposed — run Preview exchange again.");
        if (!plan.TryClaim())
            throw new InvalidOperationException("This preview was already used — run Preview exchange again.");
        return _session.UseAsync(
            (token, ct) => ApplyCore(storage, plan, token, ct),
            cancellationToken);
    }

    private async Task<DriveExchangeResult> ApplyCore(
        ILibraryStorage storage, Preview plan, string token, CancellationToken cancellationToken)
    {
        // Account + remote revision must still match the review BEFORE any
        // local write; outbound items also need a working upload path first.
        var account = await _discovery.GetAccountAsync(token, cancellationToken);
        if (!string.Equals(account.PermissionId, plan.AccountId, StringComparison.Ordinal))
            throw new InvalidDataException(
                "The signed-in Drive account changed since the preview — run Preview exchange again.");
        await RequireSameRemoteAsync(plan, token, cancellationToken);

        var outbound = plan.Entries.Count(e => e.Direction
            is FolderExchangeDirection.ToSharedFolder
            or FolderExchangeDirection.DeleteOnSharedFolder
            or FolderExchangeDirection.RecordDeletionOnSharedFolder);
        var inbound = plan.Entries.Count(e => e.Direction
            is FolderExchangeDirection.ToDevice
            or FolderExchangeDirection.DeleteOnDevice
            or FolderExchangeDirection.RecordDeletionOnDevice);
        if (outbound > 0 && plan.UploadBlocked is { } blocked)
            throw new InvalidOperationException(blocked + " Nothing was changed.");
        if (outbound > 0 && plan.ArchiveExists && plan.StrongEtag is null)
            throw new InvalidOperationException(
                "The remote archive cannot be updated safely — run Preview exchange again. Nothing was changed.");

        var changed = await _folderExchange.ApplyFolderExchangeAsync(storage, plan.StagedPreview, cancellationToken);

        // Inbound-only plans never rewrite the remote ZIP.
        if (outbound == 0)
            return new DriveExchangeResult(changed, Uploaded: false);

        // `changed` counts BOTH directions of the staged merge — the warning
        // wording below must only claim what actually landed on this device.
        var prefix = inbound > 0
            ? $"{inbound} change(s) were applied to this device, but the Drive upload did not complete"
            : "The Drive upload did not complete";

        // The merged staging directory is packaged — remote-only conflicting
        // content travels back untouched; the local library is never exported.
        var packagePath = Path.Combine(plan.Workspace, "merged.zip");
        try
        {
            using (var scratch = _storageFactory.Create(plan.Destination))
            {
                scratch.Initialize();
                await using (var output = new FileStream(packagePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await scratch.ExportArchiveAsync(output, cancellationToken);
            }
            var length = new FileInfo(packagePath).Length;
            if (length <= 0 || length > DriveExchangeClient.MaxArchiveBytes)
            {
                return new DriveExchangeResult(changed, Uploaded: false,
                    prefix + " — the merged archive exceeds the upload size limit. Run Preview exchange again.");
            }

            // Re-verify immediately before the write — the If-Match ETag
            // still binds the request itself; the listing is the friendlier
            // pre-check.
            await RequireSameRemoteAsync(plan, token, cancellationToken);
            if (plan.ArchiveExists)
            {
                await _exchange.UploadArchiveAsync(
                    plan.Remote!.Id, plan.StrongEtag!, packagePath, token, cancellationToken);
            }
            else
            {
                await _exchange.CreateArchiveAsync(packagePath, token, cancellationToken);
            }
            return new DriveExchangeResult(changed, Uploaded: true);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException
            or InvalidOperationException or OperationCanceledException or ArgumentException
            or UnauthorizedAccessException)
        {
            // Local commit already happened — report it honestly and point at
            // re-preview; no rollback, no remote deletion, no retry.
            if (ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized })
                _session.Invalidate(token); // the grant died inside the operation — the next preview re-auths
            return new DriveExchangeResult(changed, Uploaded: false,
                prefix + $" — {UploadReason(ex)}"
                + " Run Preview exchange again to see the remote state before retrying.");
        }
        finally
        {
            try { if (File.Exists(packagePath)) File.Delete(packagePath); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Authored upload failure text — status-shaped, never the raw
    /// exception (which could carry request URIs).</summary>
    private static string UploadReason(Exception ex) => ex switch
    {
        OperationCanceledException => "the request was cancelled or timed out.",
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } =>
            "the Drive sign-in expired during the upload.",
        HttpRequestException { StatusCode: HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed } =>
            "the remote archive changed since the preview.",
        HttpRequestException => "the upload could not be confirmed.",
        _ => "the upload could not be confirmed.",
    };

    /// <summary>The remote listing must still show exactly the reviewed
    /// state — same file id + version, or still absent entirely.</summary>
    private async Task RequireSameRemoteAsync(Preview plan, string token, CancellationToken cancellationToken)
    {
        var remote = await _exchange.FindArchiveAsync(token, cancellationToken);
        if (plan.ArchiveExists)
        {
            if (remote is null || remote.Id != plan.Remote!.Id || remote.Version != plan.Remote.Version)
                throw new InvalidDataException(
                    "The Drive archive changed since the preview — run Preview exchange again.");
        }
        else if (remote is not null)
        {
            throw new InvalidDataException(
                "A ChordDesk.zip appeared on Drive since the preview — run Preview exchange again.");
        }
    }

    /// <summary>Post-download check: the listing must still report the same
    /// id + version that supplied the bytes.</summary>
    private async Task RequireSameArchiveAsync(
        DriveExchangeClient.RemoteArchive expected, string token, CancellationToken cancellationToken)
    {
        var remote = await _exchange.FindArchiveAsync(token, cancellationToken);
        if (remote is null || remote.Id != expected.Id || remote.Version != expected.Version)
            throw new InvalidDataException(
                "The Drive archive changed while it downloaded — run Preview exchange again.");
    }

    /// <summary>A fresh, exclusively-owned scratch directory under the
    /// caller's app-private parent.</summary>
    private static string CreateWorkspace(string privateTempParent)
    {
        var parent = Path.GetFullPath(privateTempParent);
        Directory.CreateDirectory(parent); // the app-private parent may not exist yet
        var workspace = Path.Combine(parent, ".chorddesk-drive-" + Guid.NewGuid().ToString("N"));
        if (File.Exists(workspace) || Directory.Exists(workspace))
            throw new InvalidOperationException("The exchange workspace path was unexpectedly occupied.");
        Directory.CreateDirectory(workspace);
        return workspace;
    }

    /// <summary>Best-effort removal of the one workspace this exchange
    /// created — the tree contains only app artifacts (download, restored
    /// staging, locks, rollback, merged zip); a locked or vanished path is
    /// simply left behind. A reparse point anywhere in the tree — or the
    /// root itself having been replaced by a link — aborts the cleanup
    /// entirely: nothing outside the owned plain-tree workspace is ever
    /// enumerated, followed, or deleted.</summary>
    private static void TryDeleteWorkspace(string workspace)
    {
        try
        {
            if (!Directory.Exists(workspace)
                || (File.GetAttributes(workspace) & FileAttributes.ReparsePoint) != 0)
            {
                return; // gone already, or replaced by a link — leave it alone
            }

            // Enumerate the whole tree without following links first; any
            // reparse point leaves the workspace untouched rather than
            // deleting through or around it.
            var directories = new List<string>();
            var files = new List<string>();
            var pending = new Stack<string>();
            pending.Push(workspace);
            var blocked = false;
            while (pending.Count > 0 && !blocked)
            {
                var current = pending.Pop();
                directories.Add(current);
                foreach (var entry in Directory.EnumerateFileSystemEntries(current))
                {
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        blocked = true;
                        break;
                    }
                    if ((attributes & FileAttributes.Directory) != 0)
                        pending.Push(entry);
                    else
                        files.Add(entry);
                }
            }
            if (blocked)
                return;

            foreach (var file in files)
                File.Delete(file);
            for (var i = directories.Count - 1; i >= 0; i--) // children before parents, root last
                Directory.Delete(directories[i]);
        }
        catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
    }
}
