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
/// Add-only exchange between the open library and a managed sibling folder
/// ("&lt;chosen parent&gt;/ChordDesk Sync") in ordinary library layout —
/// library.json, flat Songs/*.cho with *.png attachments and metadata
/// sidecars, Setlists/*.json. No archives, no updates, no deletes: only
/// missing item ids travel in either direction, and the same id with
/// different content is labelled a conflict and left untouched on both
/// sides.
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
        IReadOnlyDictionary<string, PortableFile> AllFiles);
    private sealed record Scanned(Inventory Inventory, List<FolderExchangeEntry> Conflicts);
    private sealed record PlannedItem(Item Source, FolderExchangeDirection Direction);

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
            var plan = BuildPlan(local.Inventory, remote.Inventory, conflicts);
            var entries = plan
                .Select(p => new FolderExchangeEntry(p.Source.Kind, p.Source.Id, p.Source.Name, p.Direction))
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
                Plan = plan,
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
        if (plan.Plan.Count == 0)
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

    /// <summary>Publishes each planned item's frozen bytes — referenced
    /// attachments first, then the metadata sidecar, the main file last.
    /// Identical existing bytes are skipped; path or inventory drift during
    /// placement refuses the whole run with the writes already made in the
    /// message — a silent skip would report a success that never happened.
    /// Nothing is ever overwritten or rolled back.</summary>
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
                    + "Additions already made were left in place — run Preview exchange again before retrying.", ex);
            }
        }
        return applied;

        static IOException Occupied(string relative) => new(
            $"The target '{relative}' changed since the preview — refusing to write over it.");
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
            allFiles, nameKeys, ref total, cancellationToken);
        ScanFlat(Path.Combine(root, LibraryFileLayout.SetlistsDirectory), LibraryFileLayout.SetlistsDirectory,
            allFiles, nameKeys, ref total, cancellationToken);

        var conflicts = new List<FolderExchangeEntry>();
        var items = BuildItems(allFiles, conflicts, cancellationToken);
        return new Scanned(new Inventory(markerHash, items, allFiles), conflicts);
    }

    private static void ScanFlat(string dir, string relativeDir,
        Dictionary<string, PortableFile> allFiles, HashSet<string> nameKeys,
        ref long total, CancellationToken cancellationToken)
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
            if (FileLibraryRepository.IsReparsePoint(path) || IsTempName(name))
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

    /// <summary>Add-only decisions: one-side items publish to the other
    /// side unless a target path or file name blocks them; both-side items
    /// either match byte-for-byte or conflict — nothing updates.</summary>
    private static List<PlannedItem> BuildPlan(
        Inventory local, Inventory remote, List<FolderExchangeEntry> conflicts)
    {
        var plan = new List<PlannedItem>();
        var claimsToShared = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var claimsToDevice = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Ids already in doubt (duplicates, titleless) were kept out of the
        // items map on purpose — never let the other side's copy cross.
        var blockedKeys = conflicts.Select(e => (e.Kind, e.ItemId)).ToHashSet();

        var keys = local.Items.Keys.Union(remote.Items.Keys)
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
                continue;
            }
            foreach (var file in item.Files)
                claims[file.Relative.Normalize(NormalizationForm.FormC)] = file.Hash;
            plan.Add(new PlannedItem(item, direction));
        }
        return plan;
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
    /// are display-only.</summary>
    private static bool SameItemBytes(Item a, Item b)
    {
        if (Signature(a).SequenceEqual(Signature(b)))
            return true;
        return SignatureWithout(a, HousekeepingSidecarPath(a))
            .SequenceEqual(SignatureWithout(b, HousekeepingSidecarPath(b)));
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

    private static string[] SignatureWithout(Item item, string? relative) =>
        item.Files.Where(f => relative is null || !string.Equals(f.Relative, relative, StringComparison.OrdinalIgnoreCase))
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
