using System.Globalization;
using System.Text;
using System.Text.Json;
using ChordDesk.Core.Library;
using ChordDesk.Core.Setlists;
using ChordDesk.Core.Songs;
using ChordDesk.Core.Sync;
using ChordDesk.Storage.FileSystem;
using ChordDesk.Storage.FileSystem.Repositories;

namespace ChordDesk.Sync.FileSystem;

/// <summary>
/// Reviewed exchange between the open library and a managed sibling folder
/// ("&lt;chosen parent&gt;/ChordDesk Sync") in ordinary library layout —
/// library.json, flat Songs/*.cho with *.png attachments, metadata
/// sidecars and *.deleted.json tombstones, Setlists/*.json. No archives:
/// only missing item ids travel in either direction, and the same id with
/// different content is labelled a conflict and left untouched on both
/// sides. Song deletion syncs through tombstones — a marker postdating a
/// live copy plans a reviewed soft-delete (chart + sidecar move to Trash,
/// never a permanent delete), a newer live copy restores to the missing
/// side, and a live copy whose change date cannot be trusted is a
/// conflict; markers propagate like content and are kept indefinitely.
///
/// Preview is side-effect-free — it reads bounded byte snapshots of both
/// sides under the repository's mutation gate and freezes the exact bytes
/// the plan would publish; no directory, marker, or lock is created. Apply
/// recomputes both inventories under the same gate plus a cooperative peer
/// lock inside the chosen parent: any drift refuses before the first
/// write, and a mid-apply IO failure reports the writes already made
/// rather than pretending nothing happened — nothing is ever rolled back.
/// </summary>
internal sealed class FolderLibraryExchange : IFolderLibraryExchange, IStagedFolderLibraryExchange
{
    /// <summary>Reserved managed folder name inside the chosen parent.</summary>
    public const string ManagedDirectoryName = "ChordDesk Sync";

    private const int MaxFiles = PortableLibraryFileRules.MaxFiles;
    private const long MaxMarkerBytes = 4 * 1024;
    private const string TempPrefix = ".tmp-";
    private const string ExchangeIdProperty = "chordDeskExchangeId";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>A fresh managed-partner marker: the ordinary library shape
    /// plus an exchange id, so a plain library that happens to sit at
    /// "ChordDesk Sync" is never claimed.</summary>
    private static byte[] NewExchangeMarker() =>
        Utf8NoBom.GetBytes($"{{\"version\":1,\"{ExchangeIdProperty}\":\"{Guid.NewGuid():D}\"}}\n");

    private sealed record PortableFile(string Relative, byte[] Bytes, string Hash);
    private sealed record Item(SyncItemKind Kind, Guid Id, string Name, IReadOnlyList<PortableFile> Files);
    private sealed record Inventory(
        string? MarkerHash,
        IReadOnlyDictionary<(SyncItemKind, Guid), Item> Items,
        IReadOnlyDictionary<Guid, (SongDeletion Deletion, PortableFile File)> Deletions,
        IReadOnlyDictionary<string, PortableFile> AllFiles);
    private sealed record Scanned(Inventory Inventory, List<FolderExchangeEntry> Conflicts);
    private sealed record PlannedItem(Item Source, FolderExchangeDirection Direction);

    /// <summary>One reviewed tombstone action: ensure the latest marker on
    /// a side (write only when it lacks the latest deletion — the existing
    /// marker's bytes are the replace precondition), then optionally move a
    /// stale live copy (chart + valid sidecar only) to that side's Trash.
    /// The marker lands before any move — a soft-delete never outlives its
    /// tombstone.</summary>
    private sealed record PlannedDeletion(
        Guid SongId,
        string Name,
        FolderExchangeDirection Direction,
        byte[] MarkerBytes,
        string MarkerRelative,
        string? ExpectedMarkerHash,
        bool WriteMarker,
        Item? LiveItem);

    /// <summary>The concrete preview token — ownership is the provider
    /// binding: only this repository instance may apply it.</summary>
    private sealed class Preview : IFolderExchangePreview
    {
        public required FileLibraryRepository Owner { get; init; }
        public required string Parent { get; init; }
        public required string DestinationPath { get; init; }
        public required Inventory Local { get; init; }
        public required Inventory Remote { get; init; }
        public required bool RemoteAbsent { get; init; }
        /// <summary>Shared-folder previews require the managed exchange
        /// marker; provider-staged destinations are ordinary restored
        /// libraries and only carry the plain library marker.</summary>
        public required bool RequireExchangeMarker { get; init; }
        public required IReadOnlyList<PlannedItem> Plan { get; init; }
        public required IReadOnlyList<PlannedDeletion> Deletions { get; init; }
        public required IReadOnlyList<FolderExchangeEntry> Entries { get; init; }
    }

    // ---- preview ----------------------------------------------------------

    public Task<IFolderExchangePreview> PreviewFolderExchangeAsync(
        ILibraryStorage storage, string selectedParent, CancellationToken cancellationToken = default) =>
        Task.Run<IFolderExchangePreview>(
            () => CreatePreview(RequireFileStorage(storage), selectedParent,
                requireExchangeMarker: true, cancellationToken), cancellationToken);

    /// <summary>Provider-staged input: the destination is a restored library
    /// copy, not a user-claimed folder — the exchange marker is NOT required,
    /// but everything else (marker version, layout, safety, plan shape, apply
    /// rules) is identical. A destination created on apply still gets the
    /// normal managed marker.</summary>
    public Task<IFolderExchangePreview> PreviewStagedFolderExchangeAsync(
        ILibraryStorage storage, string selectedParent, CancellationToken cancellationToken = default) =>
        Task.Run<IFolderExchangePreview>(
            () => CreatePreview(RequireFileStorage(storage), selectedParent,
                requireExchangeMarker: false, cancellationToken), cancellationToken);

    /// <summary>The stateless service accepts the storage per call — only
    /// the file provider implements the locking/format contract used here.</summary>
    private static FileLibraryRepository RequireFileStorage(ILibraryStorage storage) =>
        storage as FileLibraryRepository
            ?? throw new NotSupportedException("Folder exchange is not available for this storage.");

    private static Preview CreatePreview(FileLibraryRepository repo, string selectedParent,
        bool requireExchangeMarker, CancellationToken cancellationToken)
    {
        repo.EnsureInitialized();
        ArgumentException.ThrowIfNullOrWhiteSpace(selectedParent);

        lock (repo.MutationGate) // one consistent read of both sides
        {
            var (parent, destination, remoteAbsent) = ResolvePartner(repo, selectedParent);
            var local = ScanExisting(repo.Root, repo, cancellationToken);

            Scanned remote;
            if (remoteAbsent)
            {
                remote = new Scanned(EmptyInventory(), new List<FolderExchangeEntry>());
            }
            else
            {
                // Only a folder carrying the exchange marker counts as ours —
                // unrelated user data is never claimed or scanned. Staged
                // previews skip the marker but keep every other check.
                remote = ScanExisting(destination, repo, cancellationToken, requireExchangeMarker);
            }

            var conflicts = local.Conflicts.Concat(remote.Conflicts).ToList();
            var (adds, deletions) = BuildPlan(local.Inventory, remote.Inventory, conflicts);
            var entries = adds
                .Select(p => new FolderExchangeEntry(p.Source.Kind, p.Source.Id, p.Source.Name, p.Direction))
                .Concat(deletions.Select(d => new FolderExchangeEntry(
                    SyncItemKind.Song, d.SongId, d.Name, d.Direction)))
                .Concat(conflicts)
                .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(e => e.ItemId.ToString("D"), StringComparer.Ordinal)
                .ToList();

            return new Preview
            {
                Owner = repo,
                Parent = parent,
                DestinationPath = destination,
                Local = local.Inventory,
                Remote = remote.Inventory,
                RemoteAbsent = remoteAbsent,
                RequireExchangeMarker = requireExchangeMarker,
                Plan = adds,
                Deletions = deletions,
                Entries = entries,
            };
        }
    }

    // ---- apply ------------------------------------------------------------

    public Task<int> ApplyFolderExchangeAsync(
        ILibraryStorage storage, IFolderExchangePreview preview, CancellationToken cancellationToken = default) =>
        Task.Run(() => Apply(RequireFileStorage(storage), preview, cancellationToken), cancellationToken);

    private static int Apply(FileLibraryRepository repo, IFolderExchangePreview preview, CancellationToken cancellationToken)
    {
        repo.EnsureInitialized();
        // Provider type + owner identity: a preview from another storage or
        // another instance of this provider can never drive writes here.
        if (preview is not Preview plan || !ReferenceEquals(plan.Owner, repo))
            throw new ArgumentException("The exchange preview was not prepared by this library.", nameof(preview));
        if (plan.Plan.Count == 0 && plan.Deletions.Count == 0)
            return 0; // nothing to exchange — no lock, no partner folder, no writes

        lock (repo.MutationGate)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Refuse stale local state before the partner side gets even the
            // empty lock artifact — the mutation gate keeps the scan true.
            var freshLocal = ScanExisting(repo.Root, repo, cancellationToken);
            if (!SameInventory(plan.Local, freshLocal.Inventory))
                throw new LibraryConflictException("The library changed since the preview — run Preview exchange again.");

            // The peer lock is the partner's repository lock path: a partner
            // opened as a live library (or a concurrent exchange) holds it
            // and blocks this run, and vice versa.
            var lockPath = plan.DestinationPath + ".lock";
            // Full ancestor walk, not a leaf check: a parent turned symlink
            // since the preview must fail BEFORE the lock file gets created
            // somewhere outside the allowed boundary.
            repo.EnsureNoReparsePoints(lockPath);

            FileStream peerLock;
            try
            {
                peerLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when (ex is not (FileNotFoundException or DirectoryNotFoundException))
            {
                throw new IOException(
                    "The shared folder is in use by another ChordDesk instance — try again shortly.", ex);
            }

            using (peerLock)
            {
                // Re-resolve under the lock — the absent/present state the
                // preview saw may have changed while waiting for the lock.
                var (parent, destination, remoteAbsentNow) =
                    ResolvePartner(repo, plan.Parent);
                cancellationToken.ThrowIfCancellationRequested();

                var freshRemote = ReconcileRemote(
                    repo, plan, parent, destination, remoteAbsentNow, cancellationToken);
                return WritePlan(repo, plan, destination, freshLocal.Inventory, freshRemote, cancellationToken);
            }
        }
    }

    /// <summary>Under the peer lock: an existing managed folder must match
    /// the preview exactly; a missing one is claimed via a uniquely named
    /// staging sibling moved into place without overwrite — a race winner's
    /// content is a refusal, never adopted as "absent".</summary>
    private static Inventory ReconcileRemote(
        FileLibraryRepository repo, Preview plan, string parent, string destination,
        bool remoteAbsentNow, CancellationToken cancellationToken)
    {
        if (remoteAbsentNow)
        {
            if (!plan.RemoteAbsent)
                throw new LibraryConflictException("The shared folder disappeared since the preview — run Preview exchange again.");
            ClaimRemote(parent, destination, cancellationToken);
            var claimed = ScanExisting(destination, repo, cancellationToken, plan.RequireExchangeMarker).Inventory;
            if (claimed.Items.Count != 0 || claimed.AllFiles.Count != 0)
                throw new LibraryConflictException(
                    "The shared folder gained content before the exchange could claim it — run Preview exchange again.");
            return claimed;
        }

        if (plan.RemoteAbsent)
            throw new LibraryConflictException("The shared folder appeared since the preview — run Preview exchange again.");
        var freshRemote = ScanExisting(destination, repo, cancellationToken, plan.RequireExchangeMarker).Inventory;
        if (!SameInventory(plan.Remote, freshRemote))
            throw new LibraryConflictException("The shared folder changed since the preview — run Preview exchange again.");
        return freshRemote;
    }

    /// <summary>Creates the managed partner in a uniquely named sibling
    /// first — marker and layout complete — then moves it into place with
    /// <see cref="Directory.Move(string,string)"/>, which cannot overwrite:
    /// if another writer beat us to the destination the move fails and the
    /// stale-check on the next pass decides. Only the staging dir we created
    /// is ever cleaned up.</summary>
    private static void ClaimRemote(string parent, string destination, CancellationToken cancellationToken)
    {
        var staging = Path.Combine(parent, ".ChordDesk-Sync.init-" + Guid.NewGuid().ToString("N"));
        var songsDir = Path.Combine(staging, LibraryFileLayout.SongsDirectory);
        var setlistsDir = Path.Combine(staging, LibraryFileLayout.SetlistsDirectory);
        var markerPath = Path.Combine(staging, "library.json");
        var markerCreated = false;
        Directory.CreateDirectory(staging);
        try
        {
            Directory.CreateDirectory(songsDir);
            Directory.CreateDirectory(setlistsDir);
            var markerBytes = NewExchangeMarker();
            using (var stream = new FileStream(
                markerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                markerCreated = true;
                stream.Write(markerBytes, 0, markerBytes.Length);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(staging, destination); // fails rather than overwrite an appearing destination
        }
        catch
        {
            // Only artifacts this run provably created — never recursive,
            // never anything a racing writer might have dropped in staging.
            if (markerCreated)
            {
                try { if (File.Exists(markerPath)) File.Delete(markerPath); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            }
            foreach (var dir in new[] { songsDir, setlistsDir, staging })
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: false); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
    }

    /// <summary>Publishes the reviewed plan: tombstone actions first —
    /// every marker lands before the stale copy it retires moves to that
    /// side's Trash — then each planned item's frozen bytes (referenced
    /// attachments first, then the metadata sidecar, the main file last).
    /// Identical existing bytes are skipped; path or inventory drift during
    /// placement refuses the whole run with the writes already made in the
    /// message — a silent skip would report a success that never happened.
    /// Trashed copies land under unique Trash names; nothing is ever
    /// overwritten outside a verified marker replace or rolled back.</summary>
    private static int WritePlan(
        FileLibraryRepository repo, Preview plan, string destination,
        Inventory freshLocal, Inventory freshRemote, CancellationToken cancellationToken)
    {
        var applied = 0;
        var filesWritten = 0;
        var claimsToShared = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var claimsToDevice = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var writtenToShared = new HashSet<string>(StringComparer.Ordinal); // own File.Move results
        var writtenToDevice = new HashSet<string>(StringComparer.Ordinal);

        // Resources an incoming song will still need on each target — a
        // deletion never takes a file a planned add is about to reference.
        // Derived from the add's primary chart bytes, never its sidecar.
        var protectedToShared = ProtectedSongResources(plan, towardShared: true);
        var protectedToDevice = ProtectedSongResources(plan, towardShared: false);

        foreach (var deletion in plan.Deletions)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var toShared = deletion.Direction
                    is FolderExchangeDirection.DeleteOnSharedFolder
                    or FolderExchangeDirection.RecordDeletionOnSharedFolder;
                var targetRoot = toShared ? destination : repo.Root;
                var receiver = toShared ? freshRemote : freshLocal;

                if (deletion.WriteMarker)
                {
                    var markerKey = deletion.MarkerRelative.Normalize(NormalizationForm.FormC);
                    var markerTarget = CombineInside(targetRoot, deletion.MarkerRelative);
                    if (deletion.ExpectedMarkerHash is null)
                    {
                        if (receiver.AllFiles.ContainsKey(markerKey)
                            || File.Exists(markerTarget)
                            || FileLibraryRepository.IsReparsePoint(markerTarget))
                            throw Occupied(deletion.MarkerRelative);
                        PlaceFile(repo, markerTarget, deletion.MarkerBytes, cancellationToken);
                    }
                    else
                    {
                        // The preview saw a marker here — SameInventory
                        // guaranteed it is still the same file; re-verify the
                        // exact bytes before replacing, never blind-overwrite.
                        if (!receiver.AllFiles.TryGetValue(markerKey, out var existing)
                            || !string.Equals(existing.Relative, deletion.MarkerRelative, StringComparison.Ordinal)
                            || !string.Equals(existing.Hash, deletion.ExpectedMarkerHash, StringComparison.Ordinal))
                            throw Occupied(deletion.MarkerRelative);
                        VerifyBytesOnDisk(markerTarget, existing, cancellationToken);
                        ReplaceFile(repo, markerTarget, deletion.MarkerBytes, cancellationToken);
                    }
                    filesWritten++;
                }

                if (deletion.LiveItem is { } live)
                    filesWritten += SoftDeleteSong(repo, targetRoot, live,
                        toShared ? protectedToShared : protectedToDevice, cancellationToken);
                applied++;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException
                or UnauthorizedAccessException or OperationCanceledException)
            {
                if (filesWritten == 0 && ex is OperationCanceledException)
                    throw; // nothing written — plain cancellation, no changes implied
                throw new IOException(
                    $"The exchange stopped after writing {filesWritten} file(s): {ex.Message} "
                    + "Changes already made were left in place — run Preview exchange again before retrying.", ex);
            }
        }

        foreach (var planned in plan.Plan)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var toShared = planned.Direction == FolderExchangeDirection.ToSharedFolder;
                var targetRoot = toShared ? destination : repo.Root;
                var receiver = toShared ? freshRemote : freshLocal;
                var claims = toShared ? claimsToShared : claimsToDevice;
                var written = toShared ? writtenToShared : writtenToDevice;

                // Preflight the whole item: the fresh inventory already
                // matched the preview, so any occupied or mismatched path
                // here is drift — refuse, never silently drop the item.
                foreach (var file in planned.Source.Files)
                {
                    var key = file.Relative.Normalize(NormalizationForm.FormC);
                    if (receiver.AllFiles.TryGetValue(key, out var existing))
                    {
                        // Same path must mean the same bytes AND the same
                        // name — a casing/Unicode alias is drift, not a match.
                        if (!string.Equals(existing.Relative, file.Relative, StringComparison.Ordinal)
                            || !string.Equals(existing.Hash, file.Hash, StringComparison.Ordinal))
                            throw Occupied(file.Relative);
                        continue;
                    }
                    if (claims.TryGetValue(key, out var claimed))
                    {
                        // An earlier planned item owns this path — identical
                        // bytes are shared, different bytes refuse the run.
                        if (!string.Equals(claimed, file.Hash, StringComparison.Ordinal))
                            throw Occupied(file.Relative);
                        continue;
                    }
                    var target = CombineInside(targetRoot, file.Relative);
                    if (File.Exists(target) || FileLibraryRepository.IsReparsePoint(target))
                        throw Occupied(file.Relative); // untracked occupant — never overwrite
                }
                foreach (var file in planned.Source.Files)
                    claims[file.Relative.Normalize(NormalizationForm.FormC)] = file.Hash;

                foreach (var file in planned.Source.Files)
                {
                    var key = file.Relative.Normalize(NormalizationForm.FormC);
                    if (receiver.AllFiles.TryGetValue(key, out var existing)
                        && string.Equals(existing.Relative, file.Relative, StringComparison.Ordinal)
                        && string.Equals(existing.Hash, file.Hash, StringComparison.Ordinal))
                        continue; // identical bytes already in place — idempotent
                    var target = CombineInside(targetRoot, file.Relative);
                    if (File.Exists(target))
                    {
                        if (written.Contains(file.Relative))
                            continue; // an earlier item already wrote these exact bytes
                        throw Occupied(file.Relative); // appeared since preflight
                    }
                    PlaceFile(repo, target, file.Bytes, cancellationToken);
                    written.Add(file.Relative);
                    filesWritten++;
                }
                applied++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                if (filesWritten == 0 && ex is OperationCanceledException)
                    throw; // nothing written — plain cancellation, no additions implied
                throw new IOException(
                    $"The exchange stopped after writing {filesWritten} file(s): {ex.Message} "
                    + "Changes already made were left in place — run Preview exchange again before retrying.", ex);
            }
        }
        return applied;

        static IOException Occupied(string relative) => new(
            $"The target '{relative}' changed since the preview — refusing to write over it.");
    }

    /// <summary>Resource leaves referenced by any song this same apply
    /// will ADD to one target — a deletion must never take a file an
    /// incoming chart needs. Read from each plan item's primary chart
    /// bytes (<c>Files[^1]</c>), never from sidecar claims.</summary>
    private static HashSet<string> ProtectedSongResources(Preview plan, bool towardShared)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var planned in plan.Plan)
        {
            if ((planned.Direction == FolderExchangeDirection.ToSharedFolder) != towardShared
                || planned.Source.Kind != SyncItemKind.Song || planned.Source.Files.Count == 0)
                continue;
            var main = planned.Source.Files[^1];
            try
            {
                foreach (var leaf in SongResources.ReferencedFiles(ChordProCodec.Parse(
                    FileLibraryRepository.DecodeUtf8(main.Bytes), Path.GetFileName(main.Relative))))
                    names.Add(leaf);
            }
            catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException)
            {
                // unparseable chart — its attachments never made the plan anyway
            }
        }
        return names;
    }

    /// <summary>Moves a stale live copy into the target side's Trash —
    /// chart + sidecar + the companion resources only this chart still
    /// uses: shared files stay behind, the tombstone stays in Songs/.
    /// Companions are only the tracked, byte-verified payloads the chart
    /// references (never the sidecar's claims), and the exclusivity scan
    /// re-parses the sibling charts on disk at move time — any unreadable
    /// sibling protects everything. Source bytes are re-confirmed against
    /// the previewed inventory at move time and all paths pass the same
    /// reparse checks; sidecar and companions move first and are restored
    /// in reverse if the chart move fails — nothing is ever deleted
    /// outright. With companions the unit lands together in a unique
    /// <c>Trash/&lt;song-id&gt;.&lt;guid&gt;/</c> folder under the original
    /// leaf names; without them the flat unique-name convention holds.
    /// Returns the number of files moved so mid-apply failure reports
    /// count real changes.</summary>
    private static int SoftDeleteSong(
        FileLibraryRepository repo, string targetRoot,
        Item item, ISet<string> protectedLeaves, CancellationToken cancellationToken)
    {
        var trashDir = Path.Combine(targetRoot, LibraryFileLayout.TrashDirectory);
        repo.EnsureNoReparsePoints(trashDir);
        Directory.CreateDirectory(trashDir);
        repo.EnsureNoReparsePoints(trashDir);

        var main = item.Files[^1]; // the chart is always last
        var sidecarRelative = LibraryFileLayout.SongsDirectory + "/" + SyncItemMetadataCodec.FileName(item.Id);
        var sidecar = item.Files.FirstOrDefault(
            f => f.Relative.Equals(sidecarRelative, StringComparison.OrdinalIgnoreCase));

        var mainPath = CombineInside(targetRoot, main.Relative);
        var sidecarPath = sidecar is null ? null : CombineInside(targetRoot, sidecar.Relative);
        repo.EnsureNoReparsePoints(mainPath);
        if (sidecarPath is not null)
            repo.EnsureNoReparsePoints(sidecarPath);
        VerifyBytesOnDisk(mainPath, main, cancellationToken);
        if (sidecar is not null && sidecarPath is not null)
            VerifyBytesOnDisk(sidecarPath, sidecar, cancellationToken);
        if (FileLibraryRepository.IsReparsePoint(mainPath)
            || (sidecarPath is not null && FileLibraryRepository.IsReparsePoint(sidecarPath)))
            throw new IOException(
                $"The song '{item.Name}' changed since the preview — refusing to move it.");

        // Exclusive companions: tracked payloads the verified chart bytes
        // reference, minus what incoming songs need, minus what any other
        // on-disk chart still uses — proven at move time, so two stale
        // charts sharing a file see the first conservatively keep it and
        // the second (after the first moved) take it. An unparseable chart
        // proves nothing and keeps all — but an expected companion whose
        // bytes drifted fails the move like the chart does.
        var companions = new List<(string Path, string Relative)>();
        IReadOnlyList<string> referenced;
        try
        {
            referenced = SongResources.ReferencedFiles(ChordProCodec.Parse(
                FileLibraryRepository.DecodeUtf8(main.Bytes), Path.GetFileName(main.Relative)));
        }
        catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException)
        {
            referenced = Array.Empty<string>(); // unparseable chart — prove nothing, keep all
        }
        referenced = referenced.Where(n => !protectedLeaves.Contains(n)).ToArray();
        if (referenced.Count > 0)
        {
            var exclusive = SongResourceCleanup.FindExclusiveSongResources(
                Path.Combine(targetRoot, LibraryFileLayout.SongsDirectory),
                mainPath, referenced, cancellationToken);
            foreach (var leaf in exclusive)
            {
                var file = item.Files.FirstOrDefault(f =>
                    f != main && f != sidecar
                    && string.Equals(Path.GetFileName(f.Relative), leaf, StringComparison.OrdinalIgnoreCase)
                    && f.Relative.StartsWith(LibraryFileLayout.SongsDirectory + "/", StringComparison.OrdinalIgnoreCase));
                if (file is null)
                    continue; // referenced but never a tracked payload — leave it
                var companionPath = CombineInside(targetRoot, file.Relative);
                repo.EnsureNoReparsePoints(companionPath);
                if (!File.Exists(companionPath) || FileLibraryRepository.IsReparsePoint(companionPath))
                    continue; // gone or redirected — nothing to move
                VerifyBytesOnDisk(companionPath, file, cancellationToken);
                companions.Add((companionPath, file.Relative));
            }
        }

        string? groupDir = null;
        if (companions.Count > 0)
            groupDir = Path.Combine(trashDir, $"{item.Id:D}.{Guid.NewGuid():N}");

        string TargetFor(string source) => groupDir is null
            ? UniqueTrashPath(trashDir, source)
            : Path.Combine(groupDir, Path.GetFileName(source));

        var moved = 0;
        var groupCreated = false;
        var staged = new List<(string From, string To)>();
        try
        {
            if (groupDir is not null)
            {
                repo.EnsureNoReparsePoints(groupDir);
                Directory.CreateDirectory(groupDir);
                groupCreated = true;
            }
            if (sidecarPath is not null)
            {
                var sidecarTarget = TargetFor(sidecarPath);
                File.Move(sidecarPath, sidecarTarget);
                staged.Add((sidecarPath, sidecarTarget));
                moved++;
            }
            foreach (var (companionPath, _) in companions)
            {
                var companionTarget = TargetFor(companionPath);
                File.Move(companionPath, companionTarget);
                staged.Add((companionPath, companionTarget));
                moved++;
            }
            var chartTarget = TargetFor(mainPath);
            File.Move(mainPath, chartTarget);
            moved++;
        }
        catch
        {
            for (var i = staged.Count - 1; i >= 0; i--)
            {
                try { File.Move(staged[i].To, staged[i].From); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            }
            // only remove the folder THIS operation created — an empty
            // preexisting directory is not ours to take
            if (groupCreated && groupDir is not null)
            {
                try
                {
                    if (Directory.Exists(groupDir) && !Directory.EnumerateFileSystemEntries(groupDir).Any())
                        Directory.Delete(groupDir);
                }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
        return moved;
    }

    /// <summary>Re-reads a file and confirms it still carries the exact
    /// bytes the preview hashed — a cheap belt behind SameInventory for the
    /// moments between re-scan and the move.</summary>
    private static void VerifyBytesOnDisk(string path, PortableFile expected, CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
            throw new IOException($"The file '{expected.Relative}' changed since the preview — refusing to use it.");
        var total = 0L;
        var bytes = ReadBounded(path, PortableLibraryFileRules.EntryByteLimit(info.Name), ref total, cancellationToken);
        if (!string.Equals(FileLibraryRepository.RevisionOf(bytes), expected.Hash, StringComparison.Ordinal))
            throw new IOException($"The file '{expected.Relative}' changed since the preview — refusing to use it.");
    }

    /// <summary>Unique trash target for a moved file — the original leaf
    /// plus a random stem, same convention as the repository's own trash.</summary>
    private static string UniqueTrashPath(string trashDir, string sourcePath) =>
        Path.Combine(trashDir,
            $"{Path.GetFileNameWithoutExtension(sourcePath)}.{Guid.NewGuid():N}{Path.GetExtension(sourcePath)}");

    /// <summary>Replaces an existing file's bytes atomically — used only for
    /// marker updates whose expected content was verified just before.
    /// </summary>
    private static void ReplaceFile(FileLibraryRepository repo, string target, byte[] bytes, CancellationToken cancellationToken)
    {
        repo.EnsureNoReparsePoints(target);
        var dir = Path.GetDirectoryName(target)!;
        var temp = Path.Combine(dir, TempPrefix + Guid.NewGuid().ToString("N"));
        var created = false;
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            if (created)
            {
                try { if (File.Exists(temp)) File.Delete(temp); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static void PlaceFile(FileLibraryRepository repo, string target, byte[] bytes, CancellationToken cancellationToken)
    {
        repo.EnsureNoReparsePoints(target);
        var dir = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(dir);
        var temp = Path.Combine(dir, TempPrefix + Guid.NewGuid().ToString("N"));
        var created = false; // CreateNew can fail on a preexisting temp — that file is not ours
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, target, overwrite: false);
        }
        finally
        {
            if (created)
            {
                try { if (File.Exists(temp)) File.Delete(temp); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    // ---- partner path -----------------------------------------------------

    /// <summary>Canonical parent + managed destination: parent must be an
    /// existing real directory inside an allowed boundary, and neither
    /// direction of library↔partner containment is allowed. The reserved
    /// path must be a real directory or genuinely absent — only a
    /// file/directory-not-found after the parent verified counts as absent;
    /// anything else (device gone, access denied) fails.</summary>
    private static (string Parent, string Destination, bool RemoteAbsent) ResolvePartner(
        FileLibraryRepository repo, string selectedParent)
    {
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(selectedParent));

        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(parent);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new IOException($"The selected folder is not available: {parent}", ex);
        }
        if (!attributes.HasFlag(FileAttributes.Directory))
            throw new IOException($"The selected location is not a folder: {parent}");
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException($"The selected folder is a reparse point or symlink: {parent}");

        repo.EnsureNoReparsePoints(parent); // ancestors within the OS boundary

        // Picking the managed folder itself would nest a second
        // "ChordDesk Sync" inside it — the anchor is always its parent.
        if (Path.GetFileName(parent).Equals(ManagedDirectoryName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "Select the parent of ChordDesk Sync, not the exchange folder itself.");

        var destination = Path.TrimEndingDirectorySeparator(
            Path.Combine(parent, ManagedDirectoryName));
        repo.EnsureNoReparsePoints(destination);

        // The managed partner must never overlap the open library — a parent
        // picked inside the library (or the library inside the partner)
        // would let the exchange read and write the same tree.
        if (ContainsOrEquals(repo.Root, destination) || ContainsOrEquals(destination, repo.Root))
            throw new InvalidOperationException(
                "The shared folder overlaps the open library — choose a location outside it.");

        bool remoteAbsent;
        try
        {
            var destAttributes = File.GetAttributes(destination);
            if ((destAttributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException(
                    $"The managed folder path is a reparse point or symlink: {destination}");
            if ((destAttributes & FileAttributes.Directory) == 0)
                throw new InvalidOperationException(
                    $"The path '{destination}' is not a folder — refusing to use it.");
            remoteAbsent = false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            remoteAbsent = true; // verified parent, nothing at the reserved name
        }
        return (parent, destination, remoteAbsent);
    }

    /// <summary>True when <paramref name="path"/> is <paramref name="ancestor"/>
    /// itself or sits underneath it.</summary>
    private static bool ContainsOrEquals(string ancestor, string path)
    {
        var relative = Path.GetRelativePath(ancestor, path);
        return relative == "."
            || (relative.Length > 0
                && !Path.IsPathRooted(relative)
                && !relative.Equals("..", StringComparison.Ordinal)
                && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal));
    }

    /// <summary>Target inside a library root — relatives are internally
    /// constructed ("Songs/name", "Setlists/name"), never user input.</summary>
    private static string CombineInside(string root, string relative) =>
        Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));

    private static bool IsTempName(string name) =>
        name.StartsWith(TempPrefix, StringComparison.OrdinalIgnoreCase) && name.Length == TempPrefix.Length + 32;

    // ---- inventory --------------------------------------------------------

    private static Inventory EmptyInventory() => new(
        null,
        new Dictionary<(SyncItemKind, Guid), Item>(),
        new Dictionary<Guid, (SongDeletion Deletion, PortableFile File)>(),
        new Dictionary<string, PortableFile>(StringComparer.OrdinalIgnoreCase));

    /// <summary>Exact byte inventory of one library root: every file under
    /// the marker, Songs/ and Setlists/ is hashed into
    /// <see cref="Inventory.AllFiles"/> (staleness covers all known content);
    /// only cleanly parsed, titled songs and filename-matched setlists
    /// become items. Reparse-pointed files are never read; unexpected
    /// subdirectories or colliding names fail the scan outright.</summary>
    private static Scanned ScanExisting(
        string root, FileLibraryRepository repo, CancellationToken cancellationToken,
        bool requireExchangeMarker = false)
    {
        var allFiles = new Dictionary<string, PortableFile>(StringComparer.OrdinalIgnoreCase);
        var nameKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var total = 0L;

        var marker = Path.Combine(root, "library.json");
        if (!File.Exists(marker))
            throw new InvalidDataException(requireExchangeMarker
                ? $"The folder '{root}' has no library.json — it is not a managed ChordDesk folder and will be left alone."
                : $"The library folder '{root}' has no library.json — refusing to scan it.");
        repo.EnsureNoReparsePoints(marker);
        var markerBytes = ReadBounded(marker, MaxMarkerBytes, ref total, cancellationToken);
        FileLibraryRepository.ValidateMarker(markerBytes);
        if (requireExchangeMarker)
            RequireExchangeId(markerBytes, root); // plain libraries are never claimed
        var markerHash = FileLibraryRepository.RevisionOf(markerBytes);

        var knownDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            LibraryFileLayout.SongsDirectory,
            LibraryFileLayout.SetlistsDirectory,
            LibraryFileLayout.TrashDirectory,
        };
        foreach (var entry in Directory.EnumerateFileSystemEntries(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(entry);
            if (Directory.Exists(entry))
            {
                if (FileLibraryRepository.IsReparsePoint(entry))
                    throw new InvalidDataException($"The library folder '{entry}' is a reparse point — refusing to scan through it.");
                if (!knownDirs.Contains(name))
                    throw new InvalidDataException($"Unexpected folder '{name}' in the library — refusing to scan unknown content.");
                continue;
            }
            if (FileLibraryRepository.IsReparsePoint(entry))
                continue; // linked files are never read or written
            if (name.Equals("library.json", StringComparison.OrdinalIgnoreCase) || IsTempName(name))
                continue;
            Track(entry, name, allFiles, nameKeys, ref total, cancellationToken);
        }

        ScanFlat(Path.Combine(root, LibraryFileLayout.SongsDirectory), LibraryFileLayout.SongsDirectory,
            allFiles, nameKeys, ref total, cancellationToken,
            skipLeaf: static n => n.EndsWith(SongAudioReference.Extension, StringComparison.OrdinalIgnoreCase)
                || ScoreFileReference.IsSafeFileName(n));
        ScanFlat(Path.Combine(root, LibraryFileLayout.SetlistsDirectory), LibraryFileLayout.SetlistsDirectory,
            allFiles, nameKeys, ref total, cancellationToken);

        // Audio + score companions travel only attached to a live chart:
        // the files skipped above are read ONCE into memory — but only the
        // names an existing chart actually references. Orphans and stray
        // companions stay untracked (they still occupy their path for apply
        // preflight).
        var (audioRefs, scoreRefs) = ReferencedCompanionNames(allFiles, cancellationToken);
        var songsDir = Path.Combine(root, LibraryFileLayout.SongsDirectory);
        foreach (var name in audioRefs.Concat(scoreRefs))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var companionPath = Path.Combine(songsDir, name);
            if (FileLibraryRepository.IsReparsePoint(companionPath) || !File.Exists(companionPath))
                continue;
            Track(companionPath, LibraryFileLayout.SongsDirectory + "/" + name,
                allFiles, nameKeys, ref total, cancellationToken);
        }

        var conflicts = new List<FolderExchangeEntry>();
        var deletions = BuildDeletions(allFiles, cancellationToken);
        var items = BuildItems(allFiles, conflicts, cancellationToken);
        return new Scanned(new Inventory(markerHash, items, deletions, allFiles), conflicts);
    }

    /// <summary>The distinct safe audio and score names referenced by any
    /// chart's bytes in this scan — parsed through the real codec in one
    /// pass, never inferred from file names. The codec already proves a
    /// score envelope is owned by the chart's own id.</summary>
    private static (HashSet<string> Audio, HashSet<string> Score) ReferencedCompanionNames(
        Dictionary<string, PortableFile> allFiles, CancellationToken cancellationToken)
    {
        var audio = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var score = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in allFiles.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = file.Relative;
            if (!relative.StartsWith(LibraryFileLayout.SongsDirectory + "/", StringComparison.OrdinalIgnoreCase)
                || !relative.EndsWith(LibraryFileLayout.SongExtension, StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                var document = ChordProCodec.Parse(
                    FileLibraryRepository.DecodeUtf8(file.Bytes), Path.GetFileName(relative));
                foreach (var name in SongAudioReference.ReferencedFiles(document.Metadata))
                    audio.Add(name);
                if (ScoreFileReference.IsSafeFileName(document.ScoreFile))
                    score.Add(document.ScoreFile!);
            }
            catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException)
            {
                continue; // unparseable chart — no references to honor
            }
        }
        return (audio, score);
    }

    /// <summary>Parses every <c>Songs/&lt;guid&gt;.deleted.json</c> tombstone
    /// into the deletion table. Tombstones are fail-closed: a marker-shaped
    /// name without a parseable id, or deletion content that does not
    /// validate against that id, refuses the whole scan — a guessed-at
    /// deletion is worse than no exchange at all. Non-marker names are
    /// untouched.</summary>
    private static Dictionary<Guid, (SongDeletion Deletion, PortableFile File)> BuildDeletions(
        Dictionary<string, PortableFile> allFiles, CancellationToken cancellationToken)
    {
        var deletions = new Dictionary<Guid, (SongDeletion, PortableFile)>();
        foreach (var file in allFiles.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = file.Relative;
            if (!relative.StartsWith(LibraryFileLayout.SongsDirectory + "/", StringComparison.OrdinalIgnoreCase))
                continue;
            var leaf = Path.GetFileName(relative);
            if (!LibraryFileLayout.IsDeletionName(leaf))
                continue;
            if (!SongDeletionCodec.TryGetId(leaf, out var id))
                throw new InvalidDataException(
                    $"Deletion tombstone '{relative}' must be named 'Songs/<guid>{SongDeletionCodec.FileSuffix}' — fix or remove it before exchanging.");
            // Read enforces identity + format — a malformed marker stops
            // the entire exchange rather than arbitrating with half-truths.
            deletions[id] = (SongDeletionCodec.Read(file.Bytes, id), file);
        }
        return deletions;
    }

    private static void ScanFlat(string dir, string relativeDir,
        Dictionary<string, PortableFile> allFiles, HashSet<string> nameKeys,
        ref long total, CancellationToken cancellationToken,
        Func<string, bool>? skipLeaf = null)
    {
        if (!Directory.Exists(dir))
            return;
        if (FileLibraryRepository.IsReparsePoint(dir))
            throw new InvalidDataException($"The library folder '{dir}' is a reparse point — refusing to scan through it.");
        foreach (var sub in Directory.EnumerateDirectories(dir))
            throw new InvalidDataException($"Unexpected nested folder '{sub}' — the library layout is flat.");
        foreach (var path in Directory.EnumerateFiles(dir))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if (FileLibraryRepository.IsReparsePoint(path) || IsTempName(name)
                || skipLeaf?.Invoke(name) == true)
                continue;
            Track(path, relativeDir + "/" + name, allFiles, nameKeys, ref total, cancellationToken);
        }
    }

    /// <summary>Reads one file into the inventory with an exact bounded
    /// read: the byte count must equal the stream's length or the file
    /// changed underneath us.</summary>
    private static void Track(string path, string relative,
        Dictionary<string, PortableFile> allFiles, HashSet<string> nameKeys,
        ref long total, CancellationToken cancellationToken)
    {
        // Names that collide under case/NFC-insensitive comparison cannot
        // both be represented — same rule as the archive.
        if (!nameKeys.Add(relative.Normalize(NormalizationForm.FormC)))
            throw new InvalidDataException($"Colliding file names in the library — '{relative}' is not unique.");
        var bytes = ReadBounded(path, PortableLibraryFileRules.EntryByteLimit(Path.GetFileName(path)), ref total, cancellationToken);
        // Keys are NFC-normalized so path comparisons are canonical; the
        // record keeps the true disk name for copying and drift checks.
        allFiles.Add(relative.Normalize(NormalizationForm.FormC),
            new PortableFile(relative, bytes, FileLibraryRepository.RevisionOf(bytes)));
        if (allFiles.Count > MaxFiles)
            throw new IOException($"The library has more than {MaxFiles} files — too large to exchange.");
    }

    private static byte[] ReadBounded(string path, long limit, ref long total, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > limit)
            throw new InvalidDataException($"Library file '{path}' exceeds its size limit.");
        using var memory = new MemoryStream(stream.Length <= int.MaxValue ? (int)stream.Length : 81920);
        var buffer = new byte[81920];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            memory.Write(buffer, 0, read);
            if (memory.Length > limit)
                throw new InvalidDataException($"Library file '{path}' grew past its size limit while reading.");
            total += read;
            if (total > PortableLibraryFileRules.MaxTotalBytes)
                throw new IOException("The library exceeds the 100 MiB exchange limit.");
        }
        var bytes = memory.ToArray();
        if (bytes.Length != stream.Length)
            throw new IOException($"Library file '{path}' changed while it was read.");
        return bytes;
    }

    /// <summary>The managed-partner marker carries a generated exchange id —
    /// an ordinary library (or anything else) at the reserved path is
    /// refused, never claimed.</summary>
    private static void RequireExchangeId(byte[] markerBytes, string root)
    {
        try
        {
            using var doc = JsonDocument.Parse(markerBytes);
            if (doc.RootElement.TryGetProperty(ExchangeIdProperty, out var id)
                && id.ValueKind == JsonValueKind.String
                && Guid.TryParseExact(id.GetString(), "D", out _))
                return;
        }
        catch (JsonException)
        {
        }
        throw new InvalidDataException(
            $"The folder '{root}' is a library but not a managed ChordDesk Sync folder — it will be left alone.");
    }

    /// <summary>Groups inventory files into items: songs by their parsed id
    /// (embedded id wins, else the file name — legacy names are never
    /// rewritten), referenced PNGs and matching sidecars attach beside the
    /// main file, setlists by the filename GUID. Duplicated ids and
    /// unparseable files stay out of items but keep occupying their paths.
    /// </summary>
    private static IReadOnlyDictionary<(SyncItemKind, Guid), Item> BuildItems(
        Dictionary<string, PortableFile> allFiles, List<FolderExchangeEntry> conflicts, CancellationToken cancellationToken)
    {
        var items = new Dictionary<(SyncItemKind, Guid), Item>();

        var candidates = new List<(Guid Id, string Name, PortableFile Main, SongDocument Document)>();
        var titlelessSongIds = new HashSet<Guid>();
        foreach (var file in allFiles.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = file.Relative; // true disk name — keys are NFC-normalized
            if (!relative.StartsWith(LibraryFileLayout.SongsDirectory + "/", StringComparison.OrdinalIgnoreCase))
                continue;
            var leaf = Path.GetFileName(relative);
            if (!leaf.EndsWith(LibraryFileLayout.SongExtension, StringComparison.OrdinalIgnoreCase))
                continue;

            SongDocument document;
            try
            {
                var text = FileLibraryRepository.DecodeUtf8(file.Bytes);
                document = ChordProCodec.Parse(text, leaf); // file name preserved for legacy id derivation
            }
            catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException)
            {
                continue; // not a usable item — the file still occupies its path
            }
            if (string.IsNullOrWhiteSpace(document.Metadata.Title))
            {
                // Cannot be saved on the other side, but it still owns this
                // id — block it instead of letting the other side's copy in.
                if (titlelessSongIds.Add(document.Id))
                    conflicts.Add(new FolderExchangeEntry(
                        SyncItemKind.Song, document.Id, leaf, FolderExchangeDirection.Conflict,
                        "This song has no title — it cannot be exchanged until it is named."));
                continue;
            }
            candidates.Add((document.Id, document.Metadata.Title, file, document));
        }

        foreach (var group in candidates.GroupBy(c => c.Id))
        {
            var list = group.ToList();
            if (list.Count > 1)
            {
                conflicts.Add(new FolderExchangeEntry(
                    SyncItemKind.Song, group.Key, list[0].Name, FolderExchangeDirection.Conflict,
                    $"{list.Count} files claim this song ID — resolve them before it can be exchanged."));
                continue;
            }
            var candidate = list[0];
            var files = new List<PortableFile>();

            // Referenced attachments travel first, then the sidecar, the
            // chart itself last — a chart never lands before its files.
            foreach (var leaf in ChordProImageReference.FindRelativePaths(candidate.Document.Body)
                         .OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                if (allFiles.TryGetValue(
                        (LibraryFileLayout.SongsDirectory + "/" + leaf).Normalize(NormalizationForm.FormC),
                        out var png)
                    && ChordProInlineImage.HasPngStructure(png.Bytes))
                    files.Add(png);
            }

            // Referenced audio rides with the chart — a usable MP3 that was
            // tracked during the second scan pass; unusable payloads stay
            // behind so a bad file can never silently substitute audio.
            foreach (var leaf in SongAudioReference.ReferencedFiles(candidate.Document.Metadata)
                         .OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                if (allFiles.TryGetValue(
                        (LibraryFileLayout.SongsDirectory + "/" + leaf).Normalize(NormalizationForm.FormC),
                        out var mp3)
                    && SongAudioReference.IsUsable(mp3.Bytes))
                    files.Add(mp3);
            }

            // The score companion is part of the song's content — a
            // referenced score that is missing or fails the bounded
            // preflight conflicts the id outright, blocking BOTH directions
            // so a partial or corrupt copy can never land on either side.
            if (candidate.Document.ScoreFile is { } scoreLeaf)
            {
                if (!allFiles.TryGetValue(
                        (LibraryFileLayout.SongsDirectory + "/" + scoreLeaf).Normalize(NormalizationForm.FormC),
                        out var score)
                    || !IsScoreUsable(scoreLeaf, score.Bytes))
                {
                    conflicts.Add(new FolderExchangeEntry(
                        SyncItemKind.Song, candidate.Id, candidate.Name, FolderExchangeDirection.Conflict,
                        "The score file referenced by this song is missing or invalid — fix it before exchanging."));
                    continue;
                }
                files.Add(score);
            }

            var sidecarRelative = LibraryFileLayout.SongsDirectory + "/" + SyncItemMetadataCodec.FileName(candidate.Id);
            if (allFiles.TryGetValue(sidecarRelative.Normalize(NormalizationForm.FormC), out var sidecar)
                && TryReadSidecar(sidecar.Bytes, SyncItemKind.Song, candidate.Id))
                files.Add(sidecar);

            files.Add(candidate.Main);
            items[(SyncItemKind.Song, candidate.Id)] =
                new Item(SyncItemKind.Song, candidate.Id, candidate.Name, files);
        }

        var duplicateSetlistIds = new HashSet<Guid>();
        foreach (var file in allFiles.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = file.Relative; // true disk name — keys are NFC-normalized
            if (!relative.StartsWith(LibraryFileLayout.SetlistsDirectory + "/", StringComparison.OrdinalIgnoreCase))
                continue;
            var leaf = Path.GetFileName(relative);
            if (!leaf.EndsWith(LibraryFileLayout.SetlistExtension, StringComparison.OrdinalIgnoreCase)
                || LibraryFileLayout.IsMetadataName(leaf))
                continue;

            Setlist setlist;
            try
            {
                setlist = FileLibraryRepository.ParseSetlist(file.Bytes, leaf);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                continue;
            }

            // Two files can resolve to one id (N- vs D-format GUID names) —
            // the id is ambiguous, so the item is removed and conflicted
            // once rather than the second file silently replacing the first.
            var key = (SyncItemKind.Setlist, setlist.Id);
            if (duplicateSetlistIds.Contains(setlist.Id))
                continue;
            if (items.Remove(key))
            {
                duplicateSetlistIds.Add(setlist.Id);
                conflicts.Add(new FolderExchangeEntry(
                    SyncItemKind.Setlist, setlist.Id, setlist.Name, FolderExchangeDirection.Conflict,
                    "Multiple setlist files claim this ID — resolve them before it can be exchanged."));
                continue;
            }

            var files = new List<PortableFile>();
            var sidecarRelative = LibraryFileLayout.SetlistsDirectory + "/" + SyncItemMetadataCodec.FileName(setlist.Id);
            if (allFiles.TryGetValue(sidecarRelative.Normalize(NormalizationForm.FormC), out var sidecar)
                && TryReadSidecar(sidecar.Bytes, SyncItemKind.Setlist, setlist.Id))
                files.Add(sidecar);
            files.Add(file);
            items[key] = new Item(SyncItemKind.Setlist, setlist.Id, setlist.Name, files);
        }

        return items;
    }

    /// <summary>The bounded score preflight as a boolean — an unreadable
    /// payload refuses item assembly, never lands as a usable file.</summary>
    private static bool IsScoreUsable(string leaf, byte[] bytes)
    {
        try
        {
            ScoreFileReference.Validate(leaf, bytes);
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static bool TryReadSidecar(byte[] bytes, SyncItemKind kind, Guid id)
    {
        try
        {
            _ = SyncItemMetadataCodec.Read(bytes, kind, id);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
        {
            return false; // malformed or mismatched — it just occupies its path
        }
    }

    // ---- plan -------------------------------------------------------------

    /// <summary>Two plan kinds: add-only publishing for ids untouched by a
    /// tombstone, and reviewed deletion actions (marker records and Trash
    /// moves) for ids that carry one. One-side items publish to the other
    /// side unless a target path or file name blocks them; both-side items
    /// either match byte-for-byte or conflict — nothing updates. Tombstoned
    /// song ids leave the add-only path entirely so the deletion rules own
    /// them end to end.</summary>
    private static (List<PlannedItem> Adds, List<PlannedDeletion> Deletions) BuildPlan(
        Inventory local, Inventory remote, List<FolderExchangeEntry> conflicts)
    {
        var adds = new List<PlannedItem>();
        var deletions = new List<PlannedDeletion>();
        var claimsToShared = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var claimsToDevice = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Ids already in doubt (duplicates, titleless) were kept out of the
        // items map on purpose — never let the other side's copy cross.
        var blockedKeys = conflicts.Select(e => (e.Kind, e.ItemId)).ToHashSet();

        var tombstoned = new HashSet<Guid>(local.Deletions.Keys);
        tombstoned.UnionWith(remote.Deletions.Keys);

        var keys = local.Items.Keys.Union(remote.Items.Keys)
            .Where(k => k.Item1 != SyncItemKind.Song || !tombstoned.Contains(k.Item2))
            .OrderBy(k => k.Item1)
            .ThenBy(k => k.Item2.ToString("D"), StringComparer.Ordinal)
            .ToList();
        foreach (var key in keys)
        {
            if (blockedKeys.Contains(key))
                continue;
            var hasLocal = local.Items.TryGetValue(key, out var localItem);
            var hasRemote = remote.Items.TryGetValue(key, out var remoteItem);

            if (hasLocal && hasRemote)
            {
                if (!SameItemBytes(localItem!, remoteItem!))
                    conflicts.Add(new FolderExchangeEntry(
                        key.Item1, key.Item2, localItem!.Name, FolderExchangeDirection.Conflict,
                        ConflictWarning(localItem!, remoteItem!)));
                continue;
            }

            var item = hasLocal ? localItem! : remoteItem!;
            var direction = hasLocal ? FolderExchangeDirection.ToSharedFolder : FolderExchangeDirection.ToDevice;
            var targetFiles = hasLocal ? remote.AllFiles : local.AllFiles;
            var claims = hasLocal ? claimsToShared : claimsToDevice;
            if (TryPlanAdd(item, targetFiles, claims, direction, conflicts) is { } planned)
                adds.Add(planned);
        }

        foreach (var id in tombstoned.OrderBy(i => i.ToString("D"), StringComparer.Ordinal))
        {
            if (blockedKeys.Contains((SyncItemKind.Song, id)))
                continue;
            PlanDeletion(id, local, remote, conflicts, adds, deletions, claimsToShared, claimsToDevice);
        }
        return (adds, deletions);
    }

    /// <summary>
    /// Tombstone arbitration for one song id: the latest valid deletion
    /// governs. A live copy needs a TRUSTED change instant (sidecar date
    /// whose first-party <c>sha256:</c> stamp matches the current chart
    /// bytes) — anything else (no sidecar, opaque imported stamp, stale
    /// stamp) is a conflict with zero side effects. A stale live copy
    /// (&lt;= deletion instant) plans a reviewed soft-delete to Trash; a
    /// strictly newer live copy is left and restored to the missing side
    /// through the ordinary add path; two live copies both newer than the
    /// tombstone fall back to the original equality/conflict rule. Every
    /// side lacking the latest marker records it — a delete row carries its
    /// own marker write, other sides get record-only rows. Tombstones are
    /// never removed.
    /// </summary>
    private static void PlanDeletion(
        Guid id, Inventory local, Inventory remote, List<FolderExchangeEntry> conflicts,
        List<PlannedItem> adds, List<PlannedDeletion> deletions,
        Dictionary<string, string> claimsToShared, Dictionary<string, string> claimsToDevice)
    {
        local.Deletions.TryGetValue(id, out var localDel);
        remote.Deletions.TryGetValue(id, out var remoteDel);

        // Latest wins; equal instants are the same deletion semantically.
        var latest = localDel.File is null ? remoteDel
            : remoteDel.File is null ? localDel
            : remoteDel.Deletion.DeletedAtUtc > localDel.Deletion.DeletedAtUtc ? remoteDel
            : localDel;
        var markerBytes = SongDeletionCodec.Write(latest.Deletion);
        var markerCanonical = LibraryFileLayout.SongsDirectory + "/" + SongDeletionCodec.FileName(id);

        local.Items.TryGetValue((SyncItemKind.Song, id), out var localItem);
        remote.Items.TryGetValue((SyncItemKind.Song, id), out var remoteItem);
        var name = localItem?.Name ?? remoteItem?.Name ?? $"Deleted song {id:D}";

        var localWhen = localItem is null ? (DateTimeOffset?)null : TrustedChangeUtc(localItem);
        var remoteWhen = remoteItem is null ? (DateTimeOffset?)null : TrustedChangeUtc(remoteItem);
        if ((localItem is not null && localWhen is null)
            || (remoteItem is not null && remoteWhen is null))
        {
            conflicts.Add(new FolderExchangeEntry(SyncItemKind.Song, id, name,
                FolderExchangeDirection.Conflict,
                "This song has a deletion marker, but a live copy's change date cannot be verified — kept unchanged on both sides."));
            return;
        }

        var localStale = localItem is not null && localWhen <= latest.Deletion.DeletedAtUtc;
        var remoteStale = remoteItem is not null && remoteWhen <= latest.Deletion.DeletedAtUtc;
        var localNeedsMarker = localDel.File is null || localDel.Deletion.DeletedAtUtc < latest.Deletion.DeletedAtUtc;
        var remoteNeedsMarker = remoteDel.File is null || remoteDel.Deletion.DeletedAtUtc < latest.Deletion.DeletedAtUtc;

        if (localStale)
        {
            deletions.Add(new PlannedDeletion(id, name, FolderExchangeDirection.DeleteOnDevice,
                markerBytes, localDel.File?.Relative ?? markerCanonical, localDel.File?.Hash,
                localNeedsMarker, localItem));
            localNeedsMarker = false;
        }
        if (remoteStale)
        {
            deletions.Add(new PlannedDeletion(id, name, FolderExchangeDirection.DeleteOnSharedFolder,
                markerBytes, remoteDel.File?.Relative ?? markerCanonical, remoteDel.File?.Hash,
                remoteNeedsMarker, remoteItem));
            remoteNeedsMarker = false;
        }

        if (localItem is not null && remoteItem is not null && !localStale && !remoteStale)
        {
            // Both live copies postdate the deletion — the original rule.
            if (!SameItemBytes(localItem, remoteItem))
                conflicts.Add(new FolderExchangeEntry(SyncItemKind.Song, id, name,
                    FolderExchangeDirection.Conflict, ConflictWarning(localItem, remoteItem)));
        }
        else if (localItem is not null && remoteItem is null && !localStale)
        {
            // A strictly newer live copy restores to the missing side; the
            // tombstone stays, protecting devices that saw the delete.
            if (TryPlanAdd(localItem, remote.AllFiles, claimsToShared,
                    FolderExchangeDirection.ToSharedFolder, conflicts) is { } planned)
                adds.Add(planned);
        }
        else if (remoteItem is not null && localItem is null && !remoteStale)
        {
            if (TryPlanAdd(remoteItem, local.AllFiles, claimsToDevice,
                    FolderExchangeDirection.ToDevice, conflicts) is { } planned)
                adds.Add(planned);
        }

        if (localNeedsMarker)
            deletions.Add(new PlannedDeletion(id, name, FolderExchangeDirection.RecordDeletionOnDevice,
                markerBytes, localDel.File?.Relative ?? markerCanonical, localDel.File?.Hash,
                WriteMarker: true, LiveItem: null));
        if (remoteNeedsMarker)
            deletions.Add(new PlannedDeletion(id, name, FolderExchangeDirection.RecordDeletionOnSharedFolder,
                markerBytes, remoteDel.File?.Relative ?? markerCanonical, remoteDel.File?.Hash,
                WriteMarker: true, LiveItem: null));
    }

    /// <summary>One-side item publishes to the other side — null (and a
    /// recorded conflict) when a target path or file name blocks it.</summary>
    private static PlannedItem? TryPlanAdd(
        Item item, IReadOnlyDictionary<string, PortableFile> targetFiles,
        Dictionary<string, string> claims, FolderExchangeDirection direction,
        List<FolderExchangeEntry> conflicts)
    {
        string? blocked = null;
        foreach (var file in item.Files)
        {
            var pathKey = file.Relative.Normalize(NormalizationForm.FormC);
            if (targetFiles.TryGetValue(pathKey, out var existing)
                && !string.Equals(existing.Hash, file.Hash, StringComparison.Ordinal))
            {
                blocked = $"'{file.Relative}' already exists on the other side with different content.";
                break;
            }
            if (claims.TryGetValue(pathKey, out var claimed)
                && !string.Equals(claimed, file.Hash, StringComparison.Ordinal))
            {
                blocked = $"Another exchanged item also needs '{file.Relative}' with different content.";
                break;
            }
            if (!IsPortableLeafName(Path.GetFileName(file.Relative)))
            {
                blocked = $"'{file.Relative}' is not a portable file name.";
                break;
            }
        }
        if (blocked is not null)
        {
            conflicts.Add(new FolderExchangeEntry(item.Kind, item.Id, item.Name, FolderExchangeDirection.Conflict, blocked));
            return null;
        }
        foreach (var file in item.Files)
            claims[file.Relative.Normalize(NormalizationForm.FormC)] = file.Hash;
        return new PlannedItem(item, direction);
    }

    /// <summary>The sidecar's recorded instant for tombstone arbitration —
    /// STRICTER than the display label: only a first-party
    /// <c>sha256:</c> stamp that still matches the item's current primary
    /// bytes (<see cref="Item.Files"/> keeps the chart/setlist last) proves
    /// the date belongs to this content. No sidecar, no date, an unreadable
    /// sidecar, a stale first-party stamp, or an opaque imported stamp all
    /// return null — the caller refuses rather than guesses. Filesystem
    /// mtimes are never consulted.</summary>
    private static DateTimeOffset? TrustedChangeUtc(Item item)
    {
        var canonical = (item.Kind == SyncItemKind.Song
                ? LibraryFileLayout.SongsDirectory
                : LibraryFileLayout.SetlistsDirectory)
            + "/" + SyncItemMetadataCodec.FileName(item.Id);
        foreach (var file in item.Files)
        {
            if (!file.Relative.Equals(canonical, StringComparison.OrdinalIgnoreCase))
                continue;
            SyncItemMetadata metadata;
            try
            {
                metadata = SyncItemMetadataCodec.Read(file.Bytes, item.Kind, item.Id);
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            {
                return null;
            }
            if (metadata.ChangedAtUtc is not { } changed
                || metadata.ContentFingerprint is not { } fingerprint
                || !SyncItemMetadataCodec.IsContentStamp(fingerprint)
                || !string.Equals(fingerprint,
                    SyncItemMetadataCodec.StampForContent(item.Files[^1].Bytes), StringComparison.Ordinal))
                return null;
            return changed.ToUniversalTime();
        }
        return null;
    }

    /// <summary>Leaf names must be writable on both Windows and
    /// Android/FAT-style volumes.</summary>
    private static bool IsPortableLeafName(string name)
    {
        try
        {
            PortableLibraryFileRules.ValidateFileName(name, name);
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>Two copies of one item agree when the same relative paths
    /// carry the same bytes — a rename is already a difference. One
    /// tolerated asymmetry: a HOUSEKEEPING sidecar (valid codec metadata
    /// for the item with no meaningful properties and either no stamp —
    /// the legacy undated stub — or a first-party <c>sha256:</c> stamp of
    /// any vintage) is filtered from each side's signature independently.
    /// The recorded instant and stamp are bookkeeping, not content, so an
    /// export-synthesized or freshly saved sidecar never manufactures a
    /// conflict; the real files — chart/setlist bytes and PNGs — still
    /// compare exactly, and a stamped-with-properties or opaque sidecar
    /// stays a plain bytewise compare. There is no last-write-wins: dates
    /// are display-only. Songs get one more equivalence: a chart edited
    /// by another editor may carry a UTF-8 BOM or CR/CRLF line endings —
    /// when both primaries (always the last file entry) share the same
    /// relative path and decode to identical LF-normalized text, the
    /// remaining files still compare bytewise. Setlists, attachments and
    /// real sidecars never take this branch, and no file bytes are
    /// rewritten for it.</summary>
    private static bool SameItemBytes(Item a, Item b)
    {
        if (Signature(a).SequenceEqual(Signature(b)))
            return true;
        if (SignatureWithout(a, HousekeepingSidecarPath(a))
            .SequenceEqual(SignatureWithout(b, HousekeepingSidecarPath(b))))
            return true;
        var left = a.Files[^1];
        var right = b.Files[^1];
        if (a.Kind != SyncItemKind.Song || b.Kind != SyncItemKind.Song
            || !string.Equals(left.Relative, right.Relative, StringComparison.Ordinal))
            return false;
        if (!string.Equals(
                FileLibraryRepository.DecodeUtf8(left.Bytes)
                    .Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'),
                FileLibraryRepository.DecodeUtf8(right.Bytes)
                    .Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'),
                StringComparison.Ordinal))
            return false;
        return SignatureWithout(a, HousekeepingSidecarPath(a), left.Relative)
            .SequenceEqual(SignatureWithout(b, HousekeepingSidecarPath(b), right.Relative));
    }

    /// <summary>The canonical sidecar path for <paramref name="item"/> when
    /// its file list carries exactly that one sidecar and it is pure
    /// bookkeeping — null for no sidecar, a real stamped/propertied one,
    /// an unreadable one, or a duplicated path.</summary>
    private static string? HousekeepingSidecarPath(Item item)
    {
        var canonical = (item.Kind == SyncItemKind.Song
                ? LibraryFileLayout.SongsDirectory
                : LibraryFileLayout.SetlistsDirectory)
            + "/" + SyncItemMetadataCodec.FileName(item.Id);
        string? found = null;
        foreach (var file in item.Files)
        {
            if (!file.Relative.Equals(canonical, StringComparison.OrdinalIgnoreCase))
                continue;
            if (found is not null || !IsHousekeepingSidecar(item, file.Bytes))
                return null;
            found = file.Relative;
        }
        return found;
    }

    /// <summary>Housekeeping means: codec-valid for this exact item, no
    /// meaningful properties, and either the legacy undated stub or a
    /// first-party <c>sha256:</c> stamp — which may be stale after an
    /// external edit, and is safe to ignore either way because the content
    /// it stamps is compared separately.</summary>
    private static bool IsHousekeepingSidecar(Item item, byte[] bytes)
    {
        SyncItemMetadata metadata;
        try
        {
            metadata = SyncItemMetadataCodec.Read(bytes, item.Kind, item.Id);
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
        {
            return false;
        }
        if (metadata.Properties is { Count: > 0 })
            return false; // a real sidecar — bytewise semantics
        return metadata.ContentFingerprint is null
            || SyncItemMetadataCodec.IsContentStamp(metadata.ContentFingerprint);
    }

    /// <summary>The conflict message with the recorded change instants
    /// appended when either sidecar supplies one — dates are informational
    /// only; add-only exchange never orders by clock.</summary>
    private static string ConflictWarning(Item local, Item remote)
    {
        const string unchanged = "Both sides hold different content for this item — kept unchanged on both.";
        var localDate = SidecarChangedLabel(local);
        var remoteDate = SidecarChangedLabel(remote);
        return localDate is null && remoteDate is null
            ? unchanged
            : $"{unchanged} This device: {localDate ?? "unknown"}; Other copy: {remoteDate ?? "unknown"}.";
    }

    /// <summary>The sidecar's recorded instant for display, or null when
    /// there is none to trust. A first-party stamp that does not match the
    /// item's current primary bytes (<see cref="Item.Files"/> keeps the
    /// chart/setlist last) proves the stamp predates an external edit —
    /// report unknown rather than a stale date. File mtimes are never
    /// consulted.</summary>
    private static string? SidecarChangedLabel(Item item)
    {
        var canonical = (item.Kind == SyncItemKind.Song
                ? LibraryFileLayout.SongsDirectory
                : LibraryFileLayout.SetlistsDirectory)
            + "/" + SyncItemMetadataCodec.FileName(item.Id);
        foreach (var file in item.Files)
        {
            if (!file.Relative.Equals(canonical, StringComparison.OrdinalIgnoreCase))
                continue;
            SyncItemMetadata metadata;
            try
            {
                metadata = SyncItemMetadataCodec.Read(file.Bytes, item.Kind, item.Id);
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            {
                return null;
            }
            if (metadata.ChangedAtUtc is not { } changed)
                return null;
            if (metadata.ContentFingerprint is { } fingerprint
                && SyncItemMetadataCodec.IsContentStamp(fingerprint)
                && !string.Equals(fingerprint,
                    SyncItemMetadataCodec.StampForContent(item.Files[^1].Bytes), StringComparison.Ordinal))
                return null; // stale stamp — the recorded date describes other bytes
            return changed.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
        }
        return null;
    }

    private static string[] SignatureWithout(Item item, string? relative, string? alsoRelative = null) =>
        item.Files.Where(f =>
                (relative is null || !string.Equals(f.Relative, relative, StringComparison.OrdinalIgnoreCase))
                && (alsoRelative is null || !string.Equals(f.Relative, alsoRelative, StringComparison.OrdinalIgnoreCase)))
            .Select(f => f.Relative + "=" + f.Hash).OrderBy(s => s, StringComparer.Ordinal).ToArray();

    private static string[] Signature(Item item) =>
        item.Files.Select(f => f.Relative + "=" + f.Hash).OrderBy(s => s, StringComparer.Ordinal).ToArray();

    /// <summary>Full-inventory staleness: marker bytes plus every known
    /// file's hash must match exactly.</summary>
    private static bool SameInventory(Inventory expected, Inventory fresh)
    {
        if (!string.Equals(expected.MarkerHash, fresh.MarkerHash, StringComparison.Ordinal)
            || expected.AllFiles.Count != fresh.AllFiles.Count)
            return false;
        foreach (var file in expected.AllFiles.Values)
            if (!fresh.AllFiles.TryGetValue(file.Relative.Normalize(NormalizationForm.FormC), out var current)
                || !string.Equals(current.Relative, file.Relative, StringComparison.Ordinal)
                || !string.Equals(current.Hash, file.Hash, StringComparison.Ordinal))
                return false;
        return true;
    }
}
