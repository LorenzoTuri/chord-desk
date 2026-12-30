using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ChordDesk.Core.Identity;
using ChordDesk.Core.Library;
using ChordDesk.Core.Setlists;
using ChordDesk.Core.Songs;
using ChordDesk.Core.Sync;

namespace ChordDesk.Storage.FileSystem.Repositories;

/// <summary>
/// File-backed library:
///   Data/library.json    version marker ("{"version":1}")
///   Data/Songs/*.cho     source of truth, UTF-8 ChordPro
///   Data/Setlists/*.json one independent camelCase file per setlist
///   Data/Trash/          recoverable app-deleted items, excluded from scans
///   Data.lock            exclusive app-instance lock, held BESIDE the root so
///                        an archive-restore directory swap never moves it.
///
/// Scans skip reparse points, surface invalid/unreadable files as issues, and
/// exclude every member of a duplicate-ID or duplicate-filename-alias group
/// from the usable list (conflicts are surfaced, never silently resolved).
/// Saves write to a same-directory temp file and atomically replace, checked
/// against the expected content revision and identity.
/// </summary>
public sealed class FileLibraryRepository : ILibraryStorage
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly UTF8Encoding Utf8Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly string _root;
    /// <summary>
    /// Optional OS-provided boundary directories (Android: the app-private
    /// directory and — when the user opts in — the shared external-storage
    /// root). When set, the root must sit strictly inside one of them and
    /// reparse-point validation walks from a target up through that boundary
    /// and stops — ancestors above it may legitimately be system-managed
    /// symlinks (e.g. /data/user/0) and are never checked.
    /// </summary>
    private readonly IReadOnlyList<string>? _boundaries;
    private readonly object _mutationGate = new();
    private FileStream? _lockFile;
    private IReadOnlyDictionary<Guid, string> _songPaths = new Dictionary<Guid, string>();
    private bool _initialized;
    private bool _disposed;

    /// <summary>Shared by the archive layer: scans and mutations all take this gate.</summary>
    internal object MutationGate => _mutationGate;

    /// <summary>
    /// Called (with <see cref="MutationGate"/> held) after the root directory
    /// was swapped by an archive restore — every cached path is stale.
    /// </summary>
    internal void NoteReplacedRoot() => _songPaths = new Dictionary<Guid, string>();

    public FileLibraryRepository(string root) : this(root, (string?)null)
    {
    }

    /// <summary>
    /// Internal ctor: the optional boundary is supplied by the bootstrap
    /// (FileSystem.AppDataDirectory) — never user input.
    /// </summary>
    internal FileLibraryRepository(string root, string? appPrivateDirectory)
        : this(root, string.IsNullOrWhiteSpace(appPrivateDirectory)
            ? null
            : new[] { appPrivateDirectory })
    {
    }

    /// <summary>
    /// Internal ctor: the boundary list is supplied by the bootstrap — OS
    /// directories only (app-private, shared external-storage root), never
    /// user input.
    /// </summary>
    internal FileLibraryRepository(string root, IReadOnlyList<string>? boundaries)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        _root = Path.GetFullPath(root);
        _boundaries = boundaries is { Count: > 0 }
            ? boundaries
                .Where(b => !string.IsNullOrWhiteSpace(b))
                .Select(b => Path.GetFullPath(b.Trim()))
                .ToArray()
            : null;
        if (_boundaries is { Count: 0 })
            _boundaries = null;

        // The root must be a STRICT descendant of a boundary: its sibling
        // lock/staging/rollback paths live beside it and have to stay inside.
        if (_boundaries is not null && ContainingBoundary(_root) is null)
            throw new InvalidOperationException(
                $"Library root '{root}' must be a folder inside an allowed boundary ({string.Join(", ", _boundaries)}) — its sibling lock and staging paths would escape it.");
    }

    public string Root => _root;
    public string SongsPath => Path.Combine(_root, LibraryFileLayout.SongsDirectory);
    public string SetlistsPath => Path.Combine(_root, LibraryFileLayout.SetlistsDirectory);
    public string TrashPath => Path.Combine(_root, LibraryFileLayout.TrashDirectory);
    public string LockPath => _root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + ".lock";

    /// <summary>
    /// Create the layout, validate the version marker, and take the exclusive
    /// app-instance lock. Order matters: reparse checks on root/ancestors and
    /// the lock path run first, the lock (a sibling of the root) is acquired
    /// BEFORE any crash-recovery or directory creation, so a second instance
    /// can never run recovery while the first is mid-restore. Any failure
    /// after acquisition releases the lock.
    /// </summary>
    public void Initialize()
    {
        ThrowIfDisposed();
        if (_initialized)
            return;

        EnsureNoReparsePoints(_root); // root and every ancestor
        if (IsReparsePoint(LockPath))
            throw new InvalidOperationException($"Library lock file must not be a reparse point: {LockPath}");

        // The lock sits BESIDE the root — its parent must exist to open it.
        var lockParent = Path.GetDirectoryName(LockPath)
            ?? throw new InvalidOperationException(
                $"Library root '{_root}' has no parent directory — the sibling lock file cannot be placed.");
        Directory.CreateDirectory(lockParent);

        try
        {
            _lockFile = new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new LibraryLockException(
                $"The library is already open in another ChordDesk instance ({LockPath}).", ex);
        }

        try
        {
            RecoverInterruptedRestore(); // under the lock, before any directory creation

            foreach (var dir in new[] { SongsPath, SetlistsPath, TrashPath })
                if (IsReparsePoint(dir))
                    throw new InvalidOperationException($"Library directory must not be a reparse point: {dir}");
            if (IsReparsePoint(Path.Combine(_root, "library.json")))
                throw new InvalidOperationException($"Library marker must not be a reparse point: {Path.Combine(_root, "library.json")}");

            Directory.CreateDirectory(SongsPath);
            Directory.CreateDirectory(SetlistsPath);
            Directory.CreateDirectory(TrashPath);

            var marker = Path.Combine(_root, "library.json");
            if (File.Exists(marker))
                ValidateMarker(marker);
            else
                File.WriteAllText(marker, "{\"version\":1}\n", Utf8NoBom);

            _initialized = true;
        }
        catch
        {
            _lockFile?.Dispose();
            _lockFile = null;
            throw;
        }
    }

    /// <summary>
    /// Crash recovery for archive restore — runs under the exclusive lock, so
    /// a second instance can never reach it mid-swap. The journal's recorded
    /// `rollback` name selects the folder to move back, but only after the
    /// strict &lt;root&gt;.rollback-&lt;guid:N&gt; basename check, parent
    /// containment and a reparse-point rejection — absolute, traversal or
    /// redirected paths can never be restored. Journals without the field
    /// (legacy) fall back to a single strictly-named sibling; zero or many
    /// fail explicitly. A present root means the swap completed and the
    /// journal is stale.
    /// </summary>
    private void RecoverInterruptedRestore()
    {
        var journal = _root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + ".restore-journal";
        // Reparse check BEFORE existence: a planted link must never
        // masquerade as "no journal" or drive the recovery below.
        if (IsReparsePoint(journal))
            throw new InvalidDataException($"The restore journal at {journal} is a reparse point — refusing to recover through it.");
        if (!File.Exists(journal))
            return;

        var parent = Directory.GetParent(_root)
            ?? throw new InvalidOperationException($"Cannot recover library root '{_root}': no parent directory.");
        var rootName = Path.GetFileName(_root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

        if (!Directory.Exists(_root))
        {
            // The journal's `rollback` field names the folder the apply step
            // moved — validated against the exact deterministic naming so it
            // can never select an absolute, traversal or legacy-backup path.
            var designated = JournalRollbackName(journal);
            if (designated is not null)
            {
                if (!IsRollbackName(designated, rootName))
                    throw new InvalidDataException(
                        $"The restore journal names an invalid rollback '{designated}' — refusing to recover (manual restore required).");
                var candidate = Path.Combine(parent.FullName, designated);
                if (!Directory.Exists(candidate) || IsReparsePoint(candidate))
                    throw new InvalidDataException(
                        $"The restore journal names '{designated}' but no safe rollback folder exists — recover manually.");
                Directory.Move(candidate, _root);
            }
            else
            {
                // Legacy journals without a rollback field: only a single
                // unambiguous, strictly-named sibling may be auto-restored.
                var rollbacks = parent.EnumerateDirectories()
                    .Where(d => IsRollbackName(d.Name, rootName))
                    .ToList();
                switch (rollbacks.Count)
                {
                    case 1:
                        if (IsReparsePoint(rollbacks[0].FullName))
                            throw new InvalidDataException(
                                $"The rollback folder '{rollbacks[0].FullName}' is a reparse point — refusing to restore it.");
                        Directory.Move(rollbacks[0].FullName, _root);
                        break;
                    case 0:
                        throw new InvalidDataException(
                            $"A restore journal exists at {journal} but neither the library nor a '{rootName}.rollback-<guid>' folder was found — recover manually.");
                    default:
                        throw new InvalidDataException(
                            $"A restore journal exists at {journal} and multiple '{rootName}.rollback-<guid>' folders are present — recover manually.");
                }
            }
        }

        if (File.Exists(journal))
            File.Delete(journal);
    }

    /// <summary>
    /// The rollback folder name recorded by the apply step, or null when the
    /// field is absent (legacy journal). A malformed journal fails
    /// explicitly rather than guessing.
    /// </summary>
    private static string? JournalRollbackName(string journal)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(journal));
            if (!doc.RootElement.TryGetProperty("rollback", out var el) || el.ValueKind == JsonValueKind.Null)
                return null;
            return el.GetString();
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"The restore journal at {journal} is unreadable — recover manually.", ex);
        }
    }

    /// <summary>Only the exact deterministic naming the apply step produces: root name + ".rollback-" + a GUID in N format.</summary>
    internal static bool IsRollbackName(string name, string rootName)
    {
        var prefix = rootName + ".rollback-";
        return name.StartsWith(prefix, StringComparison.Ordinal)
            && Guid.TryParseExact(name[prefix.Length..], "N", out _);
    }

    /// <summary>Only the exact deterministic naming the prepare step produces: root name + ".restore-" + a GUID in N format.</summary>
    internal static bool IsStagingName(string name, string rootName)
    {
        var prefix = rootName + ".restore-";
        return name.StartsWith(prefix, StringComparison.Ordinal)
            && Guid.TryParseExact(name[prefix.Length..], "N", out _);
    }

    private static void ValidateMarker(string markerPath) => ValidateMarker(File.ReadAllBytes(markerPath));

    /// <summary>The exact marker shape, validated on already-bounded bytes —
    /// shared with the folder-exchange probe, which never reads unbounded.</summary>
    internal static void ValidateMarker(byte[] markerBytes)
    {
        try
        {
            using var doc = JsonDocument.Parse(markerBytes);
            var version = doc.RootElement.TryGetProperty("version", out var v) && v.TryGetInt32(out var n) ? n : -1;
            if (version != 1)
                throw new InvalidDataException($"Unsupported library version {version}.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Malformed library marker: {ex.Message}", ex);
        }
    }

    public Task<LibrarySnapshot> ScanAsync(CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        lock (_mutationGate) // serialize scans and mutations so _songPaths stays exact
            return Task.FromResult(Scan(cancellationToken));
    }

    private LibrarySnapshot Scan(CancellationToken cancellationToken)
    {
        var issues = new List<LibraryIssue>();
        var candidates = new List<Candidate>();

        foreach (var (dir, rel) in new[] { (SongsPath, LibraryFileLayout.SongsDirectory), (SetlistsPath, LibraryFileLayout.SetlistsDirectory), (TrashPath, LibraryFileLayout.TrashDirectory) })
            if (IsReparsePoint(dir))
                issues.Add(new LibraryIssue(LibraryIssueKind.ReparsePoint, rel, "Library directory is a reparse point and was skipped."));

        foreach (var path in EnumerateFiles(SongsPath, LibraryFileLayout.SongPattern))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fileName = Path.GetFileName(path);
            var relative = Relative(LibraryFileLayout.SongsDirectory, fileName);

            if (IsReparsePoint(path))
            {
                issues.Add(new LibraryIssue(LibraryIssueKind.ReparsePoint, relative, "Reparse points and symlinks are not followed."));
                continue;
            }

            Candidate? candidate = null;
            try
            {
                var bytes = File.ReadAllBytes(path);
                var text = DecodeUtf8(bytes);
                var document = ChordProCodec.Parse(text, fileName);
                var meta = document.Metadata;
                candidate = new Candidate(document.Id, path, relative, SongIdentity.NormalizeName(Path.GetFileNameWithoutExtension(fileName)),
                    new SongSummary(document.Id, meta.Title ?? string.Empty, meta.Artist, meta.Tags)
                    {
                        Album = meta.Album,
                        Year = meta.Year,
                        Key = meta.Key,
                        Capo = meta.Capo,
                        DurationSeconds = meta.DurationSeconds,
                        ScoreFile = document.ScoreFile,
                    });

                if (string.IsNullOrWhiteSpace(document.Metadata.Title))
                    issues.Add(new LibraryIssue(LibraryIssueKind.MissingTitle, relative, "The sheet has no title; add one before it can be saved."));
                CheckScoreCompanion(document, relative, issues);
            }
            catch (DecoderFallbackException)
            {
                issues.Add(new LibraryIssue(LibraryIssueKind.Invalid, relative, "The file is not valid UTF-8 text."));
            }
            catch (InvalidDataException ex)
            {
                issues.Add(new LibraryIssue(LibraryIssueKind.Invalid, relative, ex.Message));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                issues.Add(new LibraryIssue(LibraryIssueKind.Unreadable, relative, ex.Message));
            }

            if (candidate is not null)
                candidates.Add(candidate);
        }

        // Exclude whole filename-alias groups FIRST; only survivors then take
        // part in the duplicate-ID check, so deleting one file can never
        // silently resurrect an alias-collided other.
        var aliased = new HashSet<Candidate>();
        foreach (var group in candidates.GroupBy(c => c.NormalizedName).Where(g => g.Count() > 1))
        {
            foreach (var c in group)
            {
                aliased.Add(c);
                issues.Add(new LibraryIssue(LibraryIssueKind.DuplicateAlias, c.RelativePath,
                    $"File name collides with another sheet when normalized ({group.Key})."));
            }
        }

        var survivors = candidates.Where(c => !aliased.Contains(c)).ToList();
        var excluded = new HashSet<Guid>();
        foreach (var group in survivors.GroupBy(c => c.Id).Where(g => g.Count() > 1))
        {
            foreach (var c in group)
            {
                excluded.Add(c.Id);
                issues.Add(new LibraryIssue(LibraryIssueKind.DuplicateId, c.RelativePath,
                    $"Another file claims the same song ID {c.Id:D}; resolve the conflict to use either copy."));
            }
        }

        var usable = survivors
            .Where(c => !excluded.Contains(c.Id))
            .ToList();

        _songPaths = usable.ToDictionary(c => c.Id, c => c.Path);

        var songs = usable
            .Select(c => c.Summary)
            .OrderBy(s => s.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.Artist, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var setlists = LoadSetlists(issues, cancellationToken);

        return new LibrarySnapshot(songs, setlists, issues);
    }

    /// <summary>Scan-time companion check: a chart that references a score
    /// file reports the missing or structurally invalid payload as an issue —
    /// the song itself stays usable, and no other song is discarded.</summary>
    private void CheckScoreCompanion(SongDocument document, string relative, List<LibraryIssue> issues)
    {
        if (document.ScoreFile is not { } leaf)
            return;
        var scorePath = Path.Combine(SongsPath, leaf); // leaf is a safe flat name
        try
        {
            EnsureNoReparsePoints(scorePath);
            var info = new FileInfo(scorePath);
            if (!info.Exists || IsReparsePoint(scorePath))
            {
                issues.Add(new LibraryIssue(LibraryIssueKind.Invalid, relative,
                    $"The referenced score file '{leaf}' is missing."));
                return;
            }
            if (info.Length < 1 || info.Length > ScoreFileReference.MaxBytes)
            {
                issues.Add(new LibraryIssue(LibraryIssueKind.Invalid, relative,
                    $"The referenced score file '{leaf}' is empty or over the 16 MiB limit."));
                return;
            }
            ScoreFileReference.Validate(leaf, ReadBoundedScore(scorePath));
        }
        catch (InvalidDataException ex)
        {
            issues.Add(new LibraryIssue(LibraryIssueKind.Invalid, relative, ex.Message));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or InvalidOperationException)
        {
            issues.Add(new LibraryIssue(LibraryIssueKind.Unreadable, relative,
                $"The referenced score file '{leaf}' could not be read: {ex.Message}"));
        }
    }

    public Task<SongSnapshot?> OpenSongAsync(Guid id, CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        if (!_songPaths.TryGetValue(id, out var path) || IsReparsePoint(path) || !File.Exists(path))
            return Task.FromResult<SongSnapshot?>(null);

        try
        {
            var bytes = File.ReadAllBytes(path);
            var document = ChordProCodec.Parse(DecodeUtf8(bytes), Path.GetFileName(path));
            // A file replaced underneath us must not answer for the requested ID.
            if (document.Id != id)
                return Task.FromResult<SongSnapshot?>(null);
            var snapshot = new SongSnapshot(document, Relative(LibraryFileLayout.SongsDirectory, Path.GetFileName(path)),
                RevisionOf(bytes), LoadReferencedImages(document));
            return Task.FromResult<SongSnapshot?>(snapshot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return Task.FromResult<SongSnapshot?>(null);
        }
    }

    public Task<SongSnapshot> SaveSongAsync(
        SongDocument document,
        SongSnapshot? expected,
        CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, byte[]>? attachments = null,
        SyncItemMetadata? initialMetadata = null)
    {
        EnsureInitialized();
        ArgumentNullException.ThrowIfNull(document);
        var serialized = ChordProCodec.Serialize(document); // enforces the non-empty title invariant
        var bytes = Utf8NoBom.GetBytes(serialized);

        lock (_mutationGate)
        {
            string relative;
            bool overwrite;
            SongDocument? existing = null;
            if (expected is not null && expected.Document.Id == document.Id)
            {
                var path = ResolveRelative(expected.RelativePath);
                var currentBytes = VerifyExpected(path, expected); // a conflict lands before ANY write
                existing = ChordProCodec.Parse(DecodeUtf8(currentBytes), Path.GetFileName(path));
                relative = expected.RelativePath;
                overwrite = true;
            }
            else
            {
                // New arrangement (or an explicit ID change): always a fresh
                // GUID file name, and never clobber whatever is already there.
                relative = Relative(LibraryFileLayout.SongsDirectory, $"{document.Id:D}{LibraryFileLayout.SongExtension}");
                overwrite = false;
            }

            var target = ResolveRelative(relative);
            cancellationToken.ThrowIfCancellationRequested();

            // A supplied sidecar only ever describes a brand-new chart — an
            // update or an id mismatch is rejected before ANY write.
            if (initialMetadata is not null
                && (overwrite || initialMetadata.Kind != SyncItemKind.Song
                    || initialMetadata.ItemId != document.Id))
                throw new ArgumentException(
                    "Initial song metadata must describe a new chart with the same id.",
                    nameof(initialMetadata));

            // Chart↔score type can never flip silently on an existing id:
            // detaching the envelope is refused outright, and a new score
            // leaf is only an explicit replace when its pending payload is
            // supplied with the save.
            if (document.ScoreFile is not null
                && !ScoreFileReference.BelongsTo(document.ScoreFile, document.Id))
                throw new ArgumentException(
                    "The score reference must be a generated score-* name owned by this song's id.",
                    nameof(document));
            var oldScore = existing?.ScoreFile;
            if (oldScore is not null && document.ScoreFile is null)
                throw new InvalidOperationException(
                    "A score companion cannot be detached by a plain save — replace it with new score bytes instead.");
            var retiringScoreLeaf = oldScore is not null && document.ScoreFile is not null
                && !string.Equals(oldScore, document.ScoreFile, StringComparison.Ordinal)
                ? oldScore : null;
            var stagedOldScore = StageScoreForRetire(retiringScoreLeaf);

            // Referenced PNG + MP3 + score attachments land before the
            // sidecar+chart unit — create-only so nothing preexisting is
            // overwritten; anything written here is removed again if a later
            // write fails.
            var createdCompanions = new List<string>();
            try
            {
                WriteImageAttachments(document, attachments, createdCompanions);
                WriteAudioAttachments(document, attachments, createdCompanions);
                WriteScoreAttachment(document, attachments, createdCompanions);
                SaveItemWithSidecar(target, bytes, overwrite,
                    SyncItemKind.Song, document.Id, initialMetadata,
                    SongResources.ReferencedFiles(document));
            }
            catch
            {
                foreach (var created in createdCompanions)
                {
                    try { File.Delete(created); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                throw;
            }
            // Commit succeeded — retire the replaced score leaf to a grouped
            // Trash folder (no tombstone: a replacement is not a deletion).
            if (retiringScoreLeaf is not null)
                RetireScoreToTrash(document.Id, retiringScoreLeaf, stagedOldScore);
            _songPaths = new Dictionary<Guid, string>(_songPaths) { [document.Id] = target };
            return Task.FromResult(new SongSnapshot(document, relative, RevisionOf(bytes),
                LoadReferencedImages(document)));
        }
    }

    /// <summary>
    /// Writes the pending PNG attachments the document actually references.
    /// Only safe leaf names with a valid PNG payload are considered; an
    /// already-present file is left alone (images may be shared between
    /// charts). Records each path as it is created, for failure cleanup.
    /// </summary>
    private void WriteImageAttachments(SongDocument document, IReadOnlyDictionary<string, byte[]>? attachments, List<string> created)
    {
        if (attachments is not { Count: > 0 })
            return;

        var referenced = new HashSet<string>(
            ChordProImageReference.FindRelativePaths(document.Body), StringComparer.OrdinalIgnoreCase);
        if (referenced.Count == 0)
            return;

        foreach (var (name, png) in attachments)
        {
            if (!ChordProImageReference.IsSafeFileName(name)
                || !referenced.Contains(name)
                || !ChordProInlineImage.TryCreatePng(png, out _))
                continue;

            var target = ResolveRelative(Relative(LibraryFileLayout.SongsDirectory, name));
            if (File.Exists(target) || IsReparsePoint(target))
                continue; // never overwrite an existing PNG
            WriteAtomic(target, png, overwrite: false);
            created.Add(target);
        }
    }

    /// <summary>
    /// Writes the pending MP3 attachments the document's metadata actually
    /// references. Only generated leaf names with a usable MP3 payload are
    /// considered; an already-present file must carry the EXACT same bytes —
    /// anything else refuses the save, because audio is never silently
    /// substituted. Old audio a chart no longer references is left on disk
    /// deliberately (deleted charts keep theirs too — local recovery).
    /// </summary>
    private void WriteAudioAttachments(SongDocument document, IReadOnlyDictionary<string, byte[]>? attachments, List<string> created)
    {
        if (attachments is not { Count: > 0 })
            return;

        var referenced = SongAudioReference.ReferencedFiles(document.Metadata);
        if (referenced.Count == 0)
            return;
        var wanted = new HashSet<string>(referenced, StringComparer.OrdinalIgnoreCase);

        foreach (var (name, mp3) in attachments)
        {
            if (!wanted.Contains(name)
                || !SongAudioReference.IsSafeFileName(name)
                || !SongAudioReference.IsUsable(mp3))
                continue;

            var target = ResolveRelative(Relative(LibraryFileLayout.SongsDirectory, name));
            if (File.Exists(target) || IsReparsePoint(target))
            {
                // Occupied: identical bytes are an idempotent re-save —
                // different content is a hard refusal, not a substitution.
                if (IsReparsePoint(target)
                    || new FileInfo(target).Length != mp3.Length
                    || !File.ReadAllBytes(target).AsSpan().SequenceEqual(mp3))
                    throw new IOException($"The audio file '{name}' already exists with different content.");
                continue;
            }
            WriteAtomic(target, mp3, overwrite: false);
            created.Add(target);
        }
    }

    /// <summary>
    /// Resolves the score companion for a save. A pending payload keyed under
    /// the envelope's exact leaf is validated by the score preflight and
    /// written create-only — an occupied path must carry the identical bytes,
    /// never a silent substitution. With no payload, the same-leaf metadata
    /// edit keeps the file that is already there: it must exist and still
    /// pass validation. Anything else — missing file, bad payload, foreign
    /// occupied bytes — refuses the save.
    /// </summary>
    private void WriteScoreAttachment(SongDocument document, IReadOnlyDictionary<string, byte[]>? attachments, List<string> created)
    {
        if (document.ScoreFile is not { } leaf)
            return;
        var target = ResolveRelative(Relative(LibraryFileLayout.SongsDirectory, leaf));
        EnsureNoReparsePoints(target); // ancestors must not redirect the read/write out

        if (attachments is not null && attachments.TryGetValue(leaf, out var payload))
        {
            ScoreFileReference.Validate(leaf, payload); // refuses the save on bad bytes
            if (File.Exists(target) || IsReparsePoint(target))
            {
                // Occupied: identical bytes are an idempotent re-save —
                // different content is a hard refusal, not an overwrite.
                if (IsReparsePoint(target)
                    || new FileInfo(target).Length != payload.Length
                    || !ReadBoundedScore(target).AsSpan().SequenceEqual(payload))
                    throw new IOException($"The score file '{leaf}' already exists with different content.");
                return;
            }
            WriteAtomic(target, payload, overwrite: false);
            created.Add(target);
            return;
        }

        // Metadata edit carrying the same leaf: the referenced payload must
        // already be on disk and still pass the preflight — a missing or
        // broken score fails the save rather than committing a dangling
        // envelope.
        if (IsReparsePoint(target) || !File.Exists(target))
            throw new IOException($"The referenced score file '{leaf}' is missing — supply its bytes with the save.");
        ScoreFileReference.Validate(leaf, ReadBoundedScore(target));
    }

    /// <summary>One bounded read of a score payload on disk: the leaf
    /// itself must not be a reparse point (instance callers run the
    /// boundary-aware <see cref="EnsureNoReparsePoints"/> ancestor walk
    /// first), the size is checked before allocation on a shared-read
    /// stream, then an exact read whose length is re-verified — a file that
    /// grew or shrank mid-read is rejected, never silently trusted.</summary>
    internal static byte[] ReadBoundedScore(string path)
    {
        if (IsReparsePoint(path))
            throw new InvalidOperationException($"Reparse points and symlinks are not allowed in the library path: {path}");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var length = stream.Length;
        if (length < 1 || length > ScoreFileReference.MaxBytes)
            throw new InvalidDataException("The score file is empty or over the 16 MiB limit.");
        var bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        if (stream.Position != stream.Length)
            throw new IOException("The score file changed size while being read.");
        return bytes;
    }

    /// <summary>Reads the exclusive bytes of a score leaf about to be
    /// replaced, before any commit — the copy survives even if the later
    /// move to Trash fails. Null when nothing provable is on disk.</summary>
    private byte[]? StageScoreForRetire(string? leaf)
    {
        if (leaf is null)
            return null;
        var path = ResolveRelative(Relative(LibraryFileLayout.SongsDirectory, leaf));
        try
        {
            EnsureNoReparsePoints(path);
            var info = new FileInfo(path);
            if (!info.Exists || IsReparsePoint(path) || info.Length > ScoreFileReference.MaxBytes)
                return null;
            return ReadBoundedScore(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or InvalidOperationException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>Moves the replaced score leaf into a unique grouped Trash
    /// folder under its original name (the same convention a deletion uses)
    /// — or writes the staged copy when the source already vanished. The
    /// owner-bound leaf guarantees no other chart can reference it, and a
    /// cleanup failure deliberately leaves the file in Songs/ as a harmless
    /// orphan rather than failing a save that already committed.</summary>
    private void RetireScoreToTrash(Guid songId, string leaf, byte[]? staged)
    {
        try
        {
            var source = ResolveRelative(Relative(LibraryFileLayout.SongsDirectory, leaf));
            if ((!File.Exists(source) || IsReparsePoint(source)) && staged is null)
                return; // nothing to retire
            EnsureNoReparsePoints(TrashPath);
            var groupDir = Path.Combine(TrashPath, $"{songId:D}.{Guid.NewGuid():N}");
            Directory.CreateDirectory(groupDir);
            EnsureNoReparsePoints(groupDir);
            var retired = Path.Combine(groupDir, leaf);
            if (File.Exists(source) && !IsReparsePoint(source))
                File.Move(source, retired);
            else
                File.WriteAllBytes(retired, staged!);
            if (Directory.Exists(groupDir) && !Directory.EnumerateFileSystemEntries(groupDir).Any())
                Directory.Delete(groupDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or InvalidOperationException)
        {
            // harmless orphan — the save already committed, so an unmovable
            // old payload simply stays behind.
        }
    }

    /// <summary>
    /// Returns the score companion bytes the song's CURRENT saved chart
    /// references — parsed under the mutation gate from the verified chart
    /// on disk (never from caller-supplied snapshots), bounded at the score
    /// cap and revalidated by the score preflight. Anything unprovable
    /// answers null.
    /// </summary>
    public Task<byte[]?> OpenSongScoreAsync(Guid songId, CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        lock (_mutationGate)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_songPaths.TryGetValue(songId, out var path)
                    || IsReparsePoint(path) || !File.Exists(path))
                    return Task.FromResult<byte[]?>(null);
                EnsureNoReparsePoints(path);

                // bounded chart read — shared-open, exact length, deny drift
                byte[] bytes;
                {
                    using var chart = new FileStream(
                        path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    var length = chart.Length;
                    if (length < 1 || length > PortableLibraryFileRules.MaxSheetBytes)
                        return Task.FromResult<byte[]?>(null);
                    bytes = new byte[(int)length];
                    chart.ReadExactly(bytes);
                    if (chart.Position != chart.Length)
                        return Task.FromResult<byte[]?>(null); // grew mid-read
                }
                var document = ChordProCodec.Parse(DecodeUtf8(bytes), Path.GetFileName(path));
                if (document.Id != songId)
                    return Task.FromResult<byte[]?>(null);
                if (!ScoreFileReference.BelongsTo(document.ScoreFile, songId))
                    return Task.FromResult<byte[]?>(null);

                var target = ResolveRelative(Relative(LibraryFileLayout.SongsDirectory, document.ScoreFile!));
                EnsureNoReparsePoints(target);
                if (!File.Exists(target) || IsReparsePoint(target))
                    return Task.FromResult<byte[]?>(null);
                var payload = ReadBoundedScore(target);
                ScoreFileReference.Validate(document.ScoreFile!, payload);
                return Task.FromResult<byte[]?>(payload);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or InvalidDataException or DecoderFallbackException or InvalidOperationException
                or EndOfStreamException)
            {
                return Task.FromResult<byte[]?>(null);
            }
        }
    }

    /// <summary>
    /// Opens a referenced audio attachment as a bounded read-only stream —
    /// the CURRENT saved chart must reference this exact leaf name, so an
    /// unsaved or renamed slot can never address an arbitrary file. The
    /// stream is a plain open beneath the mutation gate: size capped,
    /// reparse-checked on the file and every ancestor.
    /// </summary>
    public Task<Stream?> OpenSongAudioAsync(Guid songId, string fileName, CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        if (!SongAudioReference.IsSafeFileName(fileName))
            return Task.FromResult<Stream?>(null);

        lock (_mutationGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!_songPaths.TryGetValue(songId, out var path)
                    || IsReparsePoint(path) || !File.Exists(path))
                    return Task.FromResult<Stream?>(null);
                EnsureNoReparsePoints(path); // chart ancestors must not redirect out

                // bounded chart read — shared-open, exact length, deny drift
                byte[] bytes;
                {
                    using var chart = new FileStream(
                        path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    var length = chart.Length;
                    if (length < 1 || length > PortableLibraryFileRules.MaxSheetBytes)
                        return Task.FromResult<Stream?>(null);
                    bytes = new byte[(int)length];
                    chart.ReadExactly(bytes);
                    if (chart.Position != chart.Length)
                        return Task.FromResult<Stream?>(null); // grew mid-read
                }
                var document = ChordProCodec.Parse(DecodeUtf8(bytes), Path.GetFileName(path));
                if (document.Id != songId)
                    return Task.FromResult<Stream?>(null);
                if (!SongAudioReference.ReferencedFiles(document.Metadata)
                        .Contains(fileName, StringComparer.OrdinalIgnoreCase))
                    return Task.FromResult<Stream?>(null); // not referenced — never open by name alone

                var target = ResolveRelative(Relative(LibraryFileLayout.SongsDirectory, fileName));
                EnsureNoReparsePoints(target); // ancestors must not redirect out
                if (!File.Exists(target) || IsReparsePoint(target))
                    return Task.FromResult<Stream?>(null);
                // open first, then bound — a rejected size still disposes
                var stream = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length < 1 || stream.Length > SongAudioReference.MaxBytes)
                {
                    stream.Dispose();
                    return Task.FromResult<Stream?>(null);
                }
                return Task.FromResult<Stream?>(stream);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or InvalidDataException or DecoderFallbackException or InvalidOperationException
                or EndOfStreamException)
            {
                return Task.FromResult<Stream?>(null);
            }
        }
    }
    /// renderable-PNG checks — missing, oversized, malformed or redirected
    /// files are skipped quietly so a damaged library still opens.
    /// </summary>
    private IReadOnlyDictionary<string, byte[]>? LoadReferencedImages(SongDocument document)
    {
        var referenced = ChordProImageReference.FindRelativePaths(document.Body);
        if (referenced.Count == 0)
            return null;

        Dictionary<string, byte[]>? images = null;
        foreach (var leaf in referenced)
        {
            var path = ResolveRelative(Relative(LibraryFileLayout.SongsDirectory, leaf)); // leaf is a safe flat name
            if (!File.Exists(path) || IsReparsePoint(path))
                continue;
            try
            {
                EnsureNoReparsePoints(path); // ancestors must not redirect out
            }
            catch (InvalidOperationException)
            {
                continue;
            }

            var info = new FileInfo(path);
            if (info.Length < 1 || info.Length > ChordProInlineImage.MaxImageBytes)
                continue; // bounded read — never allocate past the image cap

            byte[] png;
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var memory = new MemoryStream();
                stream.CopyTo(memory);
                png = memory.ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (!ChordProInlineImage.TryCreatePng(png, out _))
                continue; // not a renderable PNG — dims/size validation failed
            (images ??= new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase))[leaf] = png;
        }
        return images;
    }

    /// <summary>
    /// Deletion records a permanent tombstone — <c>Songs/&lt;id&gt;.deleted.json</c>
    /// — BEFORE the chart leaves, so a partial failure can never produce a
    /// song that vanished without a marker. The recorded instant is
    /// <see cref="DateTimeOffset.UtcNow"/> but never earlier than a valid
    /// existing tombstone (the marker survives restore+delete cycles and
    /// keeps its latest date; an unsafe or malformed marker refuses the
    /// delete rather than being replaced). The chart + sidecar then move to
    /// Trash; setlists and image files are untouched.
    /// </summary>
    public Task DeleteSongAsync(SongSnapshot expected, CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        ArgumentNullException.ThrowIfNull(expected);

        lock (_mutationGate)
        {
            var path = ResolveRelative(expected.RelativePath);
            var chartBytes = VerifyExpected(path, expected);
            cancellationToken.ThrowIfCancellationRequested();
            var companions = ExclusiveCompanions(path, chartBytes, cancellationToken);
            var (markerPath, priorMarker) = WriteSongDeletion(expected.Document.Id);
            try
            {
                MoveItemToTrash(path, SyncItemKind.Song, expected.Document.Id, companions);
            }
            catch
            {
                // best effort, same convention as the sidecar rollback —
                // a failed move restores the marker's previous state
                try
                {
                    if (priorMarker is not null)
                        WriteAtomic(markerPath, priorMarker, overwrite: true);
                    else if (File.Exists(markerPath))
                        File.Delete(markerPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                throw;
            }
            _songPaths = new Dictionary<Guid, string>(_songPaths.Where(kv => kv.Key != expected.Document.Id));
        }

        return Task.CompletedTask;
    }

    /// <summary>Writes the tombstone for <paramref name="id"/> at its
    /// canonical path and returns the path plus the previous marker bytes
    /// (null when newly created) for rollback. A pre-existing marker must
    /// parse as this song's tombstone — anything else refuses.</summary>
    private (string Path, byte[]? PriorBytes) WriteSongDeletion(Guid id)
    {
        var markerPath = ResolveRelative(Relative(
            LibraryFileLayout.SongsDirectory, SongDeletionCodec.FileName(id)));

        byte[]? priorBytes = null;
        DateTimeOffset? priorInstant = null;
        if (File.Exists(markerPath) || IsReparsePoint(markerPath))
        {
            if (IsReparsePoint(markerPath)
                || new FileInfo(markerPath).Length > SongDeletionCodec.MaxBytes)
                throw new IOException($"The deletion marker '{markerPath}' is not a readable tombstone — refusing to replace it.");
            priorBytes = File.ReadAllBytes(markerPath);
            priorInstant = SongDeletionCodec.Read(priorBytes, id).DeletedAtUtc;
        }

        // Monotonic: never let the recorded instant move backwards.
        var now = DateTimeOffset.UtcNow;
        var deletedAt = priorInstant is { } prior && prior > now ? prior : now;
        WriteAtomic(markerPath,
            SongDeletionCodec.Write(new SongDeletion(id, deletedAt)),
            overwrite: priorBytes is not null);
        return (markerPath, priorBytes);
    }

    public Task<Setlist> SaveSetlistAsync(Setlist setlist, CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        ArgumentNullException.ThrowIfNull(setlist);
        ValidateSetlist(setlist);

        var dto = new SetlistFileDto
        {
            Id = setlist.Id,
            Name = setlist.Name,
            Entries = setlist.Entries.Select(e => (SetlistEntryDto?)new SetlistEntryDto { Id = e.Id, SongId = e.SongId }).ToList(),
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(dto, JsonOptions);

        lock (_mutationGate)
        {
            var relative = SetlistRelativePath(setlist.Id);
            var target = ResolveRelative(relative);
            cancellationToken.ThrowIfCancellationRequested();
            if (setlist.Revision is { } revision)
                VerifyExpectedRevision(target, relative, revision);
            // null revision is create-only — never clobber an existing file
            SaveItemWithSidecar(target, bytes, overwrite: setlist.Revision is not null,
                SyncItemKind.Setlist, setlist.Id, initialMetadata: null);
        }

        return Task.FromResult(setlist with { Revision = RevisionOf(bytes) });
    }

    public Task DeleteSetlistAsync(Setlist expected, CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        ArgumentNullException.ThrowIfNull(expected);
        var revision = expected.Revision
            ?? throw new ArgumentException("A setlist revision is required for deletion.", nameof(expected));

        lock (_mutationGate)
        {
            var relative = SetlistRelativePath(expected.Id);
            var target = ResolveRelative(relative);
            cancellationToken.ThrowIfCancellationRequested();
            VerifyExpectedRevision(target, relative, revision);
            MoveItemToTrash(target, SyncItemKind.Setlist, expected.Id);
        }

        return Task.CompletedTask;
    }

    // ---- ILibraryStorage: monitor + archive forwarding ------------------

    public ILibraryChangeMonitor CreateMonitor() => new Monitoring.LibraryWatcher(this);

    public Task ExportArchiveAsync(Stream destination, CancellationToken cancellationToken = default) =>
        Archive.LibraryArchive.ExportAsync(this, destination, cancellationToken);

    public async Task<IPreparedLibraryRestore> PrepareRestoreAsync(Stream archive, CancellationToken cancellationToken = default) =>
        await Archive.LibraryArchive.PrepareRestoreAsync(this, archive, cancellationToken).ConfigureAwait(false);

    /// <summary>Only handles prepared by this provider are applied — a foreign
    /// handle is rejected before any file IO happens.</summary>
    public Task ApplyRestoreAsync(IPreparedLibraryRestore prepared, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        if (prepared is not Archive.PreparedLibraryRestore fileRestore)
            throw new ArgumentException("The restore was not prepared by the file storage provider.", nameof(prepared));
        return Archive.LibraryArchive.ApplyRestoreAsync(this, fileRestore, cancellationToken);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _lockFile?.Dispose();
    }

    // ---- setlists -------------------------------------------------------

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    private sealed class SetlistFileDto
    {
        public Guid Id { get; set; }
        public string? Name { get; set; }
        public List<SetlistEntryDto?>? Entries { get; set; }
    }

    private sealed class SetlistEntryDto
    {
        public Guid Id { get; set; }
        public Guid SongId { get; set; }
    }

    private List<Setlist> LoadSetlists(List<LibraryIssue> issues, CancellationToken cancellationToken)
    {
        var setlists = new List<Setlist>();
        foreach (var path in EnumerateFiles(SetlistsPath, LibraryFileLayout.SetlistPattern))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fileName = Path.GetFileName(path);
            var relative = Relative(LibraryFileLayout.SetlistsDirectory, fileName);

            // Sync sidecars share the *.json glob — they are metadata, not setlists.
            if (LibraryFileLayout.IsMetadataName(fileName))
                continue;

            if (IsReparsePoint(path))
            {
                issues.Add(new LibraryIssue(LibraryIssueKind.ReparsePoint, relative, "Reparse points and symlinks are not allowed."));
                continue;
            }

            try
            {
                var bytes = File.ReadAllBytes(path);
                var setlist = ParseSetlist(bytes, fileName);
                setlists.Add(setlist with { Revision = RevisionOf(bytes) });
            }
            catch (JsonException ex)
            {
                issues.Add(new LibraryIssue(LibraryIssueKind.InvalidSetlist, relative, $"Malformed JSON: {ex.Message}"));
            }
            catch (InvalidDataException ex)
            {
                issues.Add(new LibraryIssue(LibraryIssueKind.InvalidSetlist, relative, ex.Message));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                issues.Add(new LibraryIssue(LibraryIssueKind.Unreadable, relative, ex.Message));
            }
        }

        return setlists.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Parses one setlist file: the file name's GUID must equal the
    /// embedded id — the same rule the live scan enforces. Shared with the
    /// folder exchange, which needs items without opening a repository.</summary>
    internal static Setlist ParseSetlist(byte[] bytes, string fileName)
    {
        var dto = JsonSerializer.Deserialize<SetlistFileDto>(bytes, JsonOptions);
        // The file name carries the identity: edits/deletes target the
        // file, so a mismatched embedded id is reported, not trusted.
        if (dto is null ||
            !Guid.TryParse(Path.GetFileNameWithoutExtension(fileName), out var fileId) ||
            dto.Id != fileId)
        {
            throw new InvalidDataException("Setlist file name must be the setlist's GUID (e.g. <id>.json).");
        }
        return ToSetlist(dto);
    }

    private static Setlist ToSetlist(SetlistFileDto? dto)
    {
        if (dto is null || dto.Id == Guid.Empty || string.IsNullOrWhiteSpace(dto.Name) || dto.Entries is null)
            throw new InvalidDataException("A setlist file needs a non-empty id, name and entries array.");

        var entries = new List<SetlistEntry>(dto.Entries.Count);
        var seen = new HashSet<Guid>();
        foreach (var e in dto.Entries)
        {
            if (e is null)
                throw new InvalidDataException("Setlist entries must not be null.");
            if (e.Id == Guid.Empty || e.SongId == Guid.Empty)
                throw new InvalidDataException("Every setlist entry needs a non-empty id and songId.");
            if (!seen.Add(e.Id))
                throw new InvalidDataException($"Duplicate setlist entry id {e.Id:D}.");
            entries.Add(new SetlistEntry(e.Id, e.SongId)); // missing song refs stay visible as unavailable
        }

        return new Setlist(dto.Id, dto.Name, entries);
    }

    private static void ValidateSetlist(Setlist setlist)
    {
        if (setlist.Id == Guid.Empty || string.IsNullOrWhiteSpace(setlist.Name) || setlist.Entries is null)
            throw new InvalidDataException("A setlist needs a non-empty id, name and entries list.");
        if (setlist.Entries.Any(e => e.Id == Guid.Empty || e.SongId == Guid.Empty))
            throw new InvalidDataException("Every setlist entry needs a non-empty id and songId.");
        if (setlist.Entries.Select(e => e.Id).Distinct().Count() != setlist.Entries.Count)
            throw new InvalidDataException("Duplicate setlist entry ids are not allowed.");
    }

    // ---- helpers ---------------------------------------------------------

    private sealed record Candidate(Guid Id, string Path, string RelativePath, string NormalizedName, SongSummary Summary);

    /// <summary>Verifies the expected snapshot and returns the exact
    /// on-disk bytes it proved — callers that also need the current
    /// content (e.g. the delete's resource references) never re-read.</summary>
    private byte[] VerifyExpected(string path, SongSnapshot expected)
    {
        var actual = VerifyExpectedRevision(path, expected.RelativePath, expected.Revision);

        // Same bytes implies same content; still re-verify identity so a file
        // whose embedded/derived ID changed is never silently overwritten.
        var current = ChordProCodec.Parse(DecodeUtf8(actual), Path.GetFileName(path));
        if (current.Id != expected.Document.Id)
            throw new LibraryConflictException("The file's song ID changed outside the app.", expected.RelativePath, expected.Revision, expected.Revision);
        return actual;
    }

    /// <summary>Reads <paramref name="path"/> and verifies its content
    /// revision matches what the caller loaded — conflicts instead of
    /// touching a file that was replaced or deleted outside the app.</summary>
    private byte[] VerifyExpectedRevision(string path, string relative, string expectedRevision)
    {
        if (!File.Exists(path))
            throw new LibraryConflictException("The file was deleted outside the app.", relative, expectedRevision, null);
        EnsureNoReparsePoints(path);

        byte[] actual;
        try
        {
            actual = File.ReadAllBytes(path);
        }
        catch (FileNotFoundException)
        {
            throw new LibraryConflictException("The file was deleted outside the app.", relative, expectedRevision, null);
        }
        catch (DirectoryNotFoundException)
        {
            throw new LibraryConflictException("The file was deleted outside the app.", relative, expectedRevision, null);
        }

        var actualRevision = RevisionOf(actual);
        if (!string.Equals(actualRevision, expectedRevision, StringComparison.Ordinal))
            throw new LibraryConflictException("The file changed outside the app since it was opened.", relative, expectedRevision, actualRevision);
        return actual;
    }

    private void WriteAtomic(string target, byte[] bytes, bool overwrite)
    {
        EnsureNoReparsePoints(target);
        var temp = target + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, bytes);
            if (overwrite && File.Exists(target))
                File.Replace(temp, target, destinationBackupFileName: null);
            else
                File.Move(temp, target, overwrite: false);
        }
        catch (IOException) when (!overwrite && File.Exists(target))
        {
            // Only a genuine "target already exists" becomes a conflict — a
            // storage failure (permissions, disk full) must surface as the
            // real IOException, not a bogus conflict.
            throw new LibraryConflictException($"A file already exists at the target path: {target}");
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    /// <summary>
    /// Writes an item's metadata sidecar and main file as one checked unit.
    /// A fresh item claims its canonical sidecar path outright — anything
    /// already there refuses the save before the first write. On update a
    /// valid existing sidecar is re-stamped through
    /// <see cref="SyncItemMetadataCodec.RecordContent"/> (properties kept,
    /// the recorded instant retained when the first-party stamp already
    /// matches the saved bytes — re-saving identical content is not a
    /// change); a malformed, oversized or redirected sidecar is left
    /// byte-untouched rather than rewritten. An imported sidecar
    /// (<paramref name="initialMetadata"/>) travels verbatim when it
    /// carries a complete stamp, else gains a first-party stamp while
    /// keeping its properties. The sidecar lands BEFORE the main file —
    /// a main failure restores the prior sidecar bytes or removes the new
    /// one, best effort, and the original error is the one thrown.
    /// </summary>
    private void SaveItemWithSidecar(
        string target, byte[] bytes, bool overwrite,
        SyncItemKind kind, Guid id, SyncItemMetadata? initialMetadata,
        IReadOnlyList<string>? resources = null)
    {
        var sidecarPath = ResolveRelative(Relative(
            kind == SyncItemKind.Song
                ? LibraryFileLayout.SongsDirectory
                : LibraryFileLayout.SetlistsDirectory,
            SyncItemMetadataCodec.FileName(id)));

        if (!overwrite && (File.Exists(sidecarPath) || IsReparsePoint(sidecarPath)))
            throw new LibraryConflictException($"A file already exists at the target path: {sidecarPath}");

        // The prior sidecar is trusted only when it reads back as valid
        // metadata for THIS item inside the byte bound — every other shape
        // (garbage, foreign, oversized, a link) is left exactly as found.
        byte[]? priorBytes = null;
        SyncItemMetadata? prior = null;
        var leaveSidecar = false;
        if (overwrite && File.Exists(sidecarPath))
        {
            if (IsReparsePoint(sidecarPath)
                || new FileInfo(sidecarPath).Length > SyncItemMetadataCodec.MaxBytes)
            {
                leaveSidecar = true;
            }
            else
            {
                try
                {
                    var raw = File.ReadAllBytes(sidecarPath);
                    prior = SyncItemMetadataCodec.Read(raw, kind, id);
                    priorBytes = raw;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    leaveSidecar = true;
                }
            }
        }

        // Resources come from the actual chart every save — a stale
        // imported or prior declaration is never trusted.
        var declared = resources is { Count: > 0 } ? resources : null;

        byte[]? nextBytes;
        if (leaveSidecar)
        {
            nextBytes = null;
        }
        else if (initialMetadata is { ChangedAtUtc: not null, ContentFingerprint: not null } imported)
        {
            // imported stamp, date and properties travel verbatim — only the
            // resource declaration is rewritten from the chart itself
            nextBytes = SyncItemMetadataCodec.Write(imported with { Resources = declared });
        }
        else
        {
            var stamped = SyncItemMetadataCodec.RecordContent(
                initialMetadata ?? prior ?? new SyncItemMetadata(kind, id, null, null),
                bytes, DateTimeOffset.UtcNow) with { Resources = declared };
            // A matching first-party stamp proves the content did not move —
            // keep the recorded instant instead of fabricating a new one.
            if (prior is { ContentFingerprint: { } fingerprint }
                && SyncItemMetadataCodec.IsContentStamp(fingerprint)
                && string.Equals(fingerprint, stamped.ContentFingerprint, StringComparison.Ordinal))
            {
                stamped = stamped with { ChangedAtUtc = prior.ChangedAtUtc };
            }
            try
            {
                nextBytes = SyncItemMetadataCodec.Write(stamped);
            }
            catch (InvalidDataException)
            {
                nextBytes = null; // over the byte bound — the old sidecar stays untouched
            }
        }
        if (nextBytes is not null && priorBytes is not null
            && nextBytes.AsSpan().SequenceEqual(priorBytes))
            nextBytes = null; // identical bytes — nothing to write

        var wroteSidecar = false;
        try
        {
            if (nextBytes is not null)
            {
                WriteAtomic(sidecarPath, nextBytes, overwrite: priorBytes is not null);
                wroteSidecar = true;
            }
            WriteAtomic(target, bytes, overwrite);
        }
        catch
        {
            if (wroteSidecar)
            {
                try
                {
                    if (priorBytes is not null)
                        WriteAtomic(sidecarPath, priorBytes, overwrite: true);
                    else
                        File.Delete(sidecarPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
    }

    /// <summary>
    /// The deleted chart's exclusive companion files — the referenced
    /// resources no other chart still uses, reduced to real files that
    /// actually exist under Songs/. Derived from the verified on-disk chart
    /// bytes (the expected snapshot's document may be an edited object);
    /// any uncertainty yields no companions, so a shared or unprovable file
    /// is always left behind.
    /// </summary>
    private IReadOnlyList<string>? ExclusiveCompanions(
        string mainPath, byte[] chartBytes, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> referenced;
        try
        {
            referenced = SongResources.ReferencedFiles(
                ChordProCodec.Parse(DecodeUtf8(chartBytes), Path.GetFileName(mainPath)));
        }
        catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException)
        {
            return null; // unreadable chart — no cleanup, delete still proceeds
        }
        if (referenced.Count == 0)
            return null;

        var exclusive = SongResourceCleanup.FindExclusiveSongResources(
            this, mainPath, referenced, cancellationToken);
        if (exclusive.Count == 0)
            return null;

        var paths = new List<string>(exclusive.Count);
        foreach (var leaf in exclusive)
        {
            var companion = ResolveRelative(Relative(LibraryFileLayout.SongsDirectory, leaf));
            try
            {
                // skip missing, redirected, nonregular or oversized payloads
                EnsureNoReparsePoints(companion);
                if (!File.Exists(companion) || IsReparsePoint(companion)
                    || new FileInfo(companion).Length > PortableLibraryFileRules.EntryByteLimit(leaf))
                    continue;
            }
            catch (InvalidOperationException)
            {
                continue;
            }
            paths.Add(companion);
        }
        return paths.Count == 0 ? null : paths;
    }

    /// <summary>Moves an item's main file to Trash together with its
    /// canonical metadata sidecar (whatever bytes it carries — even a
    /// malformed one travels rather than orphaning) and any exclusive
    /// companion files the caller proved safe. The sidecar and companions
    /// move first and are restored in reverse if the chart move fails;
    /// a missing or reparse-point sidecar is simply left alone. With
    /// companions, the whole unit — chart, sidecar and resources under
    /// their original leaf names — lands together in a unique
    /// <c>Trash/&lt;item-id&gt;.&lt;guid&gt;/</c> folder; without them the
    /// flat unique-name convention is unchanged.</summary>
    private void MoveItemToTrash(string mainPath, SyncItemKind kind, Guid id,
        IReadOnlyList<string>? companionPaths = null)
    {
        var sidecarPath = ResolveRelative(Relative(
            kind == SyncItemKind.Song
                ? LibraryFileLayout.SongsDirectory
                : LibraryFileLayout.SetlistsDirectory,
            SyncItemMetadataCodec.FileName(id)));

        string? groupDir = null;
        var ordered = new List<string>();
        if (File.Exists(sidecarPath) && !IsReparsePoint(sidecarPath))
            ordered.Add(sidecarPath);
        if (companionPaths is { Count: > 0 })
        {
            groupDir = Path.Combine(TrashPath, $"{id:D}.{Guid.NewGuid():N}");
            ordered.AddRange(companionPaths);
        }

        string TargetFor(string source) => groupDir is null
            ? UniqueTrashPath(source)
            : Path.Combine(groupDir, Path.GetFileName(source));

        var moved = new List<(string From, string To)>();
        var groupCreated = false;
        try
        {
            if (groupDir is not null)
            {
                EnsureNoReparsePoints(groupDir);
                Directory.CreateDirectory(groupDir);
                groupCreated = true;
            }
            foreach (var source in ordered)
            {
                var target = TargetFor(source);
                File.Move(source, target);
                moved.Add((source, target));
            }
            var chartTarget = TargetFor(mainPath);
            File.Move(mainPath, chartTarget);
            moved.Add((mainPath, chartTarget));
        }
        catch
        {
            for (var i = moved.Count - 1; i >= 0; i--)
            {
                try { File.Move(moved[i].To, moved[i].From); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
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
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
    }

    private string ResolveRelative(string relativePath)
    {
        var full = Path.GetFullPath(Path.Combine(_root, relativePath));
        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Path escapes the library root: {relativePath}", nameof(relativePath));
        return full;
    }

    private static string Relative(string dir, string fileName) => dir + "/" + fileName;

    private static string SetlistRelativePath(Guid id) =>
        Relative(LibraryFileLayout.SetlistsDirectory, $"{id:D}{LibraryFileLayout.SetlistExtension}");

    /// <summary>SHA-256 hex of exact bytes — the content stamp used for
    /// revisions and exchange inventories.</summary>
    internal static string RevisionOf(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    /// <summary>Strict UTF-8 with an optional BOM stripped — shared with the
    /// folder exchange so both sides parse the same way.</summary>
    internal static string DecodeUtf8(byte[] bytes)
    {
        var text = Utf8Strict.GetString(bytes);
        return text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
    }

    private static IEnumerable<string> EnumerateFiles(string dir, string pattern)
        => Directory.Exists(dir) && !IsReparsePoint(dir)
            ? Directory.EnumerateFiles(dir, pattern)
            : Enumerable.Empty<string>();

    /// <summary>Missing-safe reparse-point check on a single path.</summary>
    internal static bool IsReparsePoint(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            return false;
        return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    }

    /// <summary>Rejects <paramref name="path"/> when it or any ancestor is a
    /// reparse point — with a configured boundary the walk stops at the
    /// boundary (inclusive) instead of the filesystem root.</summary>
    internal void EnsureNoReparsePoints(string path)
    {
        var full = Path.GetFullPath(path);

        if (_boundaries is not null)
        {
            var boundary = ContainingBoundary(full)
                ?? throw new InvalidOperationException($"Library path escapes the allowed boundaries: {path}");

            for (var p = full; p is not null; p = Path.GetDirectoryName(p))
            {
                if (IsReparsePoint(p))
                    throw new InvalidOperationException($"Reparse points and symlinks are not allowed in the library path: {p}");
                if (string.Equals(p, boundary, StringComparison.OrdinalIgnoreCase))
                    return; // boundary reached — never check above it
            }
            return;
        }

        for (var p = full; p is not null; p = Path.GetDirectoryName(p))
            if (IsReparsePoint(p))
                throw new InvalidOperationException($"Reparse points and symlinks are not allowed in the library path: {p}");
    }

    /// <summary>The boundary that strictly contains <paramref name="path"/>,
    /// or null when it escapes every configured boundary.</summary>
    private string? ContainingBoundary(string path) =>
        _boundaries?.FirstOrDefault(b => IsInsideBoundary(path, b));

    /// <summary>True when <paramref name="path"/> is strictly inside
    /// <paramref name="boundary"/> — the boundary itself is NOT inside
    /// itself.</summary>
    private static bool IsInsideBoundary(string path, string boundary)
    {
        var relative = Path.GetRelativePath(boundary, path);
        return relative.Length > 0
            && relative != "."
            && !Path.IsPathRooted(relative)
            && !relative.Equals("..", StringComparison.Ordinal)
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    /// <summary>Archive staging inherits the same boundaries.</summary>
    internal FileLibraryRepository CreateStagedRepository(string staging) => new(staging, _boundaries);

    /// <summary>Trash destination that is unique on every delete.</summary>
    private string UniqueTrashPath(string source)
    {
        var name = Path.GetFileNameWithoutExtension(source);
        var ext = Path.GetExtension(source);
        return Path.Combine(TrashPath, $"{name}.{Guid.NewGuid():N}{ext}");
    }

    internal void EnsureInitialized()
    {
        ThrowIfDisposed();
        if (!_initialized)
            throw new InvalidOperationException("Call Initialize() before using the repository.");
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
