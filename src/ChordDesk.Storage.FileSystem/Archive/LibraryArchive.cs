using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ChordDesk.Core.Library;
using ChordDesk.Core.Songs;
using ChordDesk.Core.Sync;
using ChordDesk.Storage.FileSystem.Repositories;

namespace ChordDesk.Storage.FileSystem.Archive;

/// <summary>
/// Single-file library transfer. Archives contain exactly `library.json`,
/// flat `Songs/*.cho`, safe-named `Songs/*.png`, `<guid>.metadata.json`
/// sidecars, `<guid>.deleted.json` deletion tombstones, referenced
/// `Songs/audio-*.mp3` and `Songs/score-*` companions, and
/// `Setlists/*.json` — no Trash, settings or temp state. Export takes an
/// inventory, hashes each source file before and
/// after writing under the repository's mutation gate and aborts if the
/// file set or any byte changed mid-export. Restore extracts to a sibling
/// staging directory — counting every zip entry, rejecting symlinks,
/// traversal, duplicates (case- and normalization-insensitive) and
/// platform-unsafe names, bounding actual streamed bytes — then validates
/// with a staged repository (version, UTF-8, titles, IDs, setlist schema —
/// only missing song references survive, as warnings) and swaps directories
/// inside the same gate with a journal + uniquely-named rollback sibling
/// for crash recovery.
/// </summary>
public static class LibraryArchive
{
    // Limits and name rules live in PortableLibraryFileRules, shared with
    // the folder exchange — the archive's public constants stay as aliases.
    public const int MaxEntries = PortableLibraryFileRules.MaxFiles;
    public const long MaxSheetBytes = PortableLibraryFileRules.MaxSheetBytes;
    public const long MaxExpandedBytes = PortableLibraryFileRules.MaxTotalBytes;

    private static readonly char[] TrimChars = { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };

    /// <summary>A sidecar synthesized for the archive only — it never lands
    /// in the live library: saves and deletes are untouched.</summary>
    private sealed record ExportSidecar(string Relative, byte[] Bytes);

    // ---- export ----------------------------------------------------------

    public static Task ExportAsync(FileLibraryRepository repo, Stream destination, CancellationToken cancellationToken = default) =>
        Task.Run(() => Export(repo, destination, cancellationToken), cancellationToken);

    private static void Export(FileLibraryRepository repo, Stream destination, CancellationToken cancellationToken)
    {
        lock (repo.MutationGate) // our own writes can't interleave mid-export
        {
            repo.EnsureNoReparsePoints(repo.Root);
            var files = Inventory(repo, out var sourceBytes, cancellationToken);

            // Hash every source up front so a change before or during the
            // write is caught — the streamed hash must match what we hashed.
            var initial = HashAll(repo, files, cancellationToken);

            // Each unambiguous song's canonical resource list, keyed by its
            // sidecar's archive-relative path — a real sidecar lacking or
            // carrying a stale list gets enriched INSIDE the archive only
            // (date, fingerprint and properties preserved; the local file
            // is never touched). Charts are re-read through the bounded
            // verified bytes — never through the sidecar's own claims.
            var songResources = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
            var ambiguousResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var chartPath in files.Where(p =>
                p.EndsWith(LibraryFileLayout.SongExtension, StringComparison.OrdinalIgnoreCase)
                && Path.GetDirectoryName(p)!.Equals(repo.SongsPath, StringComparison.OrdinalIgnoreCase)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var chartBytes = File.ReadAllBytes(chartPath);
                    // bytes changed since the inventory hash — skip the
                    // enrichment source; the write loop's own hash check
                    // still aborts the export on the same drift
                    if (!string.Equals(FileLibraryRepository.RevisionOf(chartBytes), initial[chartPath], StringComparison.Ordinal))
                        continue;
                    var document = ChordProCodec.Parse(
                        FileLibraryRepository.DecodeUtf8(chartBytes), Path.GetFileName(chartPath));
                    if (document.Id == Guid.Empty)
                        continue;
                    var key = (LibraryFileLayout.SongsDirectory + "/" + SyncItemMetadataCodec.FileName(document.Id))
                        .Normalize(NormalizationForm.FormC);
                    if (!songResources.TryAdd(key, SongResources.ReferencedFiles(document)))
                        ambiguousResources.Add(key); // a second chart claims the id — skip both
                }
                catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException
                    or IOException or UnauthorizedAccessException)
                {
                    // unreadable chart — no enrichment source for its id
                }
            }
            foreach (var key in ambiguousResources)
                songResources.Remove(key);

            // Existing sidecars travel as-is; songs/setlists WITHOUT one get
            // a generated sidecar inside the archive only (first-party stamp
            // + the file's mtime as a best-effort instant), so every
            // exchanged item carries its portable identity and change note.
            // The generated names share one collision namespace with the
            // real entries — an occupied path keeps its physical file.
            var archivedPaths = new HashSet<string>(
                files.Select(p => EntryName(repo.Root, p).Normalize(NormalizationForm.FormC)),
                StringComparer.OrdinalIgnoreCase);
            var generated = new List<ExportSidecar>();
            var generatedBytes = 0L;

            using (var zip = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var path in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var relative = EntryName(repo.Root, path);
                    var leaf = Path.GetFileName(path);
                    var limit = PortableLibraryFileRules.EntryByteLimit(leaf);
                    repo.EnsureNoReparsePoints(path);
                    using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

                    // An MP3 or score file is validated BEFORE its entry
                    // exists — the exact bytes matching the captured
                    // inventory hash must also pass the same check restore
                    // applies, or the whole export aborts rather than
                    // shipping a rejectable ZIP.
                    byte[]? audioBytes = null;
                    if (leaf.EndsWith(SongAudioReference.Extension, StringComparison.OrdinalIgnoreCase))
                    {
                        using var capture = new MemoryStream();
                        var captured = CopyHashing(source, capture, limit, path, cancellationToken);
                        if (!string.Equals(captured, initial[path], StringComparison.Ordinal))
                            throw new IOException($"Library file '{path}' changed during export — the archive was aborted.");
                        audioBytes = capture.ToArray();
                        if (!SongAudioReference.IsUsable(audioBytes))
                            throw new InvalidDataException(
                                $"Audio attachment '{leaf}' is not a valid MP3.");
                    }
                    byte[]? scoreBytes = null;
                    if (ScoreFileReference.IsSafeFileName(leaf))
                    {
                        using var capture = new MemoryStream();
                        var captured = CopyHashing(source, capture, limit, path, cancellationToken);
                        if (!string.Equals(captured, initial[path], StringComparison.Ordinal))
                            throw new IOException($"Library file '{path}' changed during export — the archive was aborted.");
                        scoreBytes = capture.ToArray();
                        ScoreFileReference.Validate(leaf, scoreBytes);
                    }

                    var entry = zip.CreateEntry(relative, CompressionLevel.Optimal);
                    entry.LastWriteTime = File.GetLastWriteTimeUtc(path);
                    using var sink = entry.Open();

                    if (audioBytes is not null)
                    {
                        sink.Write(audioBytes, 0, audioBytes.Length);
                    }
                    else if (scoreBytes is not null)
                    {
                        sink.Write(scoreBytes, 0, scoreBytes.Length);
                    }
                    else if (relative.StartsWith(LibraryFileLayout.SongsDirectory + "/", StringComparison.OrdinalIgnoreCase)
                        && leaf.EndsWith(SyncItemMetadataCodec.FileSuffix, StringComparison.OrdinalIgnoreCase)
                        && songResources.TryGetValue(relative.Normalize(NormalizationForm.FormC), out var wanted))
                    {
                        // A real song sidecar: copy its exact bytes — unless a
                        // valid read shows the resource list missing or stale,
                        // then the archive gets the same sidecar with the
                        // canonical list (date/stamp/properties preserved,
                        // the local file untouched).
                        using var capture = new MemoryStream();
                        var captured = CopyHashing(source, capture, limit, path, cancellationToken);
                        if (!string.Equals(captured, initial[path], StringComparison.Ordinal))
                            throw new IOException($"Library file '{path}' changed during export — the archive was aborted.");
                        var raw = capture.ToArray();
                        var enriched = raw;
                        var stem = leaf[..^SyncItemMetadataCodec.FileSuffix.Length];
                        if (Guid.TryParseExact(stem, "D", out var sidecarId))
                        {
                            SyncItemMetadata? meta = null;
                            try
                            {
                                meta = SyncItemMetadataCodec.Read(raw, SyncItemKind.Song, sidecarId);
                            }
                            catch (Exception ex) when (ex is InvalidDataException or JsonException
                                or ArgumentException)
                            {
                                // malformed/wrong-id sidecar — raw copy, as before
                            }
                            var declared = meta?.Resources ?? (IReadOnlyList<string>)Array.Empty<string>();
                            if (meta is not null && !declared.SequenceEqual(wanted, StringComparer.OrdinalIgnoreCase))
                            {
                                // an over-bound rewrite refuses the export —
                                // the same bound synthesized sidecars hold
                                enriched = SyncItemMetadataCodec.Write(meta with
                                {
                                    Resources = wanted.Count > 0 ? wanted : null,
                                });
                                generatedBytes += enriched.Length - raw.Length;
                                if (sourceBytes + generatedBytes > MaxExpandedBytes)
                                    throw new IOException("The library exceeds the 100 MiB export limit.");
                            }
                        }
                        sink.Write(enriched, 0, enriched.Length);
                    }
                    else if (SidecarCandidateKind(relative, leaf) is { } candidateKind)
                    {
                        // Songs/setlists capture their bounded bytes so the
                        // exact exported content also feeds sidecar
                        // synthesis — never a second read of the source.
                        using var capture = new MemoryStream();
                        var captured = CopyHashing(source, capture, limit, path, cancellationToken);
                        if (!string.Equals(captured, initial[path], StringComparison.Ordinal))
                            throw new IOException($"Library file '{path}' changed during export — the archive was aborted.");
                        capture.Position = 0;
                        capture.CopyTo(sink);
                        QueueExportSidecar(candidateKind, capture.ToArray(), leaf,
                            entry.LastWriteTime.ToUniversalTime(), archivedPaths,
                            generated, files.Count, sourceBytes, ref generatedBytes);
                    }
                    else
                    {
                        var written = CopyHashing(source, sink, limit, path, cancellationToken);
                        if (!string.Equals(written, initial[path], StringComparison.Ordinal))
                            throw new IOException($"Library file '{path}' changed during export — the archive was aborted.");
                    }
                }

                foreach (var sidecar in generated.OrderBy(s => s.Relative, StringComparer.Ordinal))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = zip.CreateEntry(sidecar.Relative, CompressionLevel.Optimal);
                    using var sink = entry.Open();
                    sink.Write(sidecar.Bytes, 0, sidecar.Bytes.Length);
                }
            }

            // Re-inventory + re-hash under the same lock: a file added,
            // removed or modified while the archive streamed aborts the
            // export rather than shipping a mixed snapshot. The physical
            // file set is the only truth — generated sidecars don't exist.
            var after = Inventory(repo, out _, cancellationToken);
            if (after.Count != files.Count || !after.SequenceEqual(files, StringComparer.OrdinalIgnoreCase))
                throw new IOException("The library file set changed during export — the archive was aborted.");
            var final = HashAll(repo, after, cancellationToken);
            foreach (var path in files)
            {
                if (!string.Equals(final[path], initial[path], StringComparison.Ordinal))
                    throw new IOException($"Library file '{path}' changed during export — the archive was aborted.");
            }
        }
    }

    /// <summary>Which item kind may claim a generated sidecar — only the
    /// real item files; existing sidecars, images and the marker don't.</summary>
    private static SyncItemKind? SidecarCandidateKind(string relative, string leaf)
    {
        if (relative.StartsWith(LibraryFileLayout.SongsDirectory + "/", StringComparison.OrdinalIgnoreCase)
            && leaf.EndsWith(LibraryFileLayout.SongExtension, StringComparison.OrdinalIgnoreCase))
            return SyncItemKind.Song;
        if (relative.StartsWith(LibraryFileLayout.SetlistsDirectory + "/", StringComparison.OrdinalIgnoreCase)
            && leaf.EndsWith(LibraryFileLayout.SetlistExtension, StringComparison.OrdinalIgnoreCase)
            && !LibraryFileLayout.IsMetadataName(leaf))
            return SyncItemKind.Setlist;
        return null;
    }

    /// <summary>
    /// Parse the captured export bytes and queue a generated
    /// <see cref="SyncItemMetadataCodec.Write"/> sidecar under the item's
    /// canonical name — only when the item parses cleanly with a usable
    /// identity (nonblank song title, valid setlist) and the path is free.
    /// The generated sidecar stamps a first-party fingerprint of the
    /// exported bytes paired with <paramref name="changedAtUtc"/> — the
    /// legacy file mtime, a best-effort estimate of the last change that
    /// is never used for conflict decisions. Content that fails to parse
    /// exports raw, exactly as before — no metadata is invented for it.
    /// <paramref name="sourceBytes"/> plus the queued bytes keep the whole
    /// archive inside the expanded limit, and the file count inside
    /// <see cref="MaxEntries"/>.
    /// </summary>
    private static void QueueExportSidecar(
        SyncItemKind kind, byte[] bytes, string leaf, DateTimeOffset changedAtUtc,
        HashSet<string> archivedPaths, List<ExportSidecar> generated,
        int fileCount, long sourceBytes, ref long generatedBytes)
    {
        Guid id;
        IReadOnlyList<string>? resources = null;
        try
        {
            if (kind == SyncItemKind.Song)
            {
                // Embedded id wins; a legacy file name derives it — the same
                // rule the repository and the folder exchange apply.
                var document = ChordProCodec.Parse(FileLibraryRepository.DecodeUtf8(bytes), leaf);
                if (string.IsNullOrWhiteSpace(document.Metadata.Title))
                    return; // unsaveable on the other side — no stub for it
                id = document.Id;
                resources = SongResources.ReferencedFiles(document);
            }
            else
            {
                id = FileLibraryRepository.ParseSetlist(bytes, leaf).Id;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException or JsonException)
        {
            return; // invalid content still exports as the raw file it is
        }
        if (id == Guid.Empty)
            return;

        var relativeSidecar = (kind == SyncItemKind.Song
                ? LibraryFileLayout.SongsDirectory
                : LibraryFileLayout.SetlistsDirectory)
            + "/" + SyncItemMetadataCodec.FileName(id);
        if (!archivedPaths.Add(relativeSidecar.Normalize(NormalizationForm.FormC)))
            return; // a real sidecar (or an earlier twin id) owns the path

        var sidecarBytes = SyncItemMetadataCodec.Write(
            SyncItemMetadataCodec.RecordContent(
                new SyncItemMetadata(kind, id, null, null,
                    Resources: resources is { Count: > 0 } ? resources : null),
                bytes, changedAtUtc));
        generatedBytes += sidecarBytes.Length;
        if (fileCount + generated.Count + 1 > MaxEntries)
            throw new IOException($"The library has more than {MaxEntries} files — too large to export.");
        if (sourceBytes + generatedBytes > MaxExpandedBytes)
            throw new IOException("The library exceeds the 100 MiB export limit.");
        generated.Add(new ExportSidecar(relativeSidecar, sidecarBytes));
    }

    /// <summary>
    /// The exact flat file set allowed in an archive, sorted deterministically.
    /// Reparse points (directory or file) and files over the size limits are
    /// rejected up front — redirected paths are never opened.
    /// </summary>
    private static List<string> Inventory(FileLibraryRepository repo, out long totalBytes, CancellationToken cancellationToken)
    {
        var files = new List<string>();
        var marker = Path.Combine(repo.Root, "library.json");
        if (File.Exists(marker))
            files.Add(marker);
        files.AddRange(EnumerateFlat(repo.SongsPath, LibraryFileLayout.SongPattern));
        files.AddRange(EnumerateFlat(repo.SetlistsPath, LibraryFileLayout.SetlistPattern));
        // Sync sidecars travel beside their items — Setlists/*.json already
        // matches them; Songs needs its own metadata pattern. Deletion
        // tombstones travel too — a deleted song's marker must survive the
        // trip so older copies elsewhere stay deleted.
        files.AddRange(EnumerateFlat(repo.SongsPath, LibraryFileLayout.MetadataPattern));
        files.AddRange(EnumerateFlat(repo.SongsPath, LibraryFileLayout.DeletionPattern));
        // Chart images travel with their charts — only safe flat leaf names
        // (anything else is skipped on export, same rule as on restore).
        files.AddRange(EnumerateFlat(repo.SongsPath, LibraryFileLayout.ImagePattern)
            .Where(p => ChordProImageReference.IsSafeFileName(Path.GetFileName(p))));

        if (files.Count > MaxEntries)
            throw new IOException($"The library has more than {MaxEntries} files — too large to export.");

        long total = 0;
        foreach (var path in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            repo.EnsureNoReparsePoints(path);
            var length = new FileInfo(path).Length;
            var limit = PortableLibraryFileRules.EntryByteLimit(Path.GetFileName(path));
            if (length > limit)
                throw new IOException($"Library file '{path}' exceeds the {FormatLimit(limit)} limit.");
            total += length;
            if (total > MaxExpandedBytes)
                throw new IOException("The library exceeds the 100 MiB export limit.");
        }

        // MP3 attachments travel only when a live chart references them —
        // orphaned or deleted-chart audio is never exported. The charts in
        // `files` were already reparse-checked and size-capped above; the
        // found MP3s run the same per-file and aggregate caps.
        var chartPaths = files.Where(p =>
            p.EndsWith(LibraryFileLayout.SongExtension, StringComparison.OrdinalIgnoreCase)
            && Path.GetDirectoryName(p)!.Equals(repo.SongsPath, StringComparison.OrdinalIgnoreCase));
        var audioRefs = PortableLibraryFileRules.FindReferencedAudioFiles(chartPaths, cancellationToken);
        foreach (var name in audioRefs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var audio = Path.Combine(repo.SongsPath, name);
            if (!File.Exists(audio))
                continue; // referenced but absent — the chart still travels
            repo.EnsureNoReparsePoints(audio);
            var length = new FileInfo(audio).Length;
            var limit = PortableLibraryFileRules.EntryByteLimit(name);
            if (length > limit)
                throw new IOException($"Library file '{audio}' exceeds the {FormatLimit(limit)} limit.");
            total += length;
            if (total > MaxExpandedBytes)
                throw new IOException("The library exceeds the 100 MiB export limit.");
            files.Add(audio);
        }

        // Score companions travel only when a live chart references them —
        // but unlike optional audio a REFERENCED score file is part of the
        // song's content: exporting the chart without it would ship a song
        // that silently lost its score, so a missing companion fails the
        // whole export.
        var scoreRefs = PortableLibraryFileRules.FindReferencedScoreFiles(chartPaths, cancellationToken);
        foreach (var name in scoreRefs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var score = Path.Combine(repo.SongsPath, name);
            if (!File.Exists(score))
                throw new InvalidDataException(
                    $"Score attachment '{name}' is referenced by a chart but missing — fix the library before exporting.");
            repo.EnsureNoReparsePoints(score);
            var length = new FileInfo(score).Length;
            var limit = PortableLibraryFileRules.EntryByteLimit(name);
            if (length > limit)
                throw new IOException($"Library file '{score}' exceeds the {FormatLimit(limit)} limit.");
            total += length;
            if (total > MaxExpandedBytes)
                throw new IOException("The library exceeds the 100 MiB export limit.");
            files.Add(score);
        }
        if (files.Count > MaxEntries)
            throw new IOException($"The library has more than {MaxEntries} files — too large to export.");

        files.Sort(StringComparer.OrdinalIgnoreCase);
        totalBytes = total;
        return files;
    }

    private static Dictionary<string, string> HashAll(FileLibraryRepository repo, IReadOnlyList<string> files, CancellationToken cancellationToken)
    {
        var hashes = new Dictionary<string, string>(files.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var path in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            repo.EnsureNoReparsePoints(path);
            using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            hashes[path] = CopyHashing(source, Stream.Null, PortableLibraryFileRules.EntryByteLimit(Path.GetFileName(path)), path, cancellationToken);
        }
        return hashes;
    }

    private static IEnumerable<string> EnumerateFlat(string dir, string pattern)
    {
        if (!Directory.Exists(dir))
            return Enumerable.Empty<string>();
        if (FileLibraryRepository.IsReparsePoint(dir))
            throw new IOException($"Library directory '{dir}' is a reparse point — refusing to export through it.");
        return Directory.EnumerateFiles(dir, pattern);
    }

    private static string EntryName(string root, string path) =>
        Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/')
            .Replace(Path.AltDirectorySeparatorChar, '/');

    // ---- restore: prepare -------------------------------------------------

    public static Task<PreparedLibraryRestore> PrepareRestoreAsync(
        FileLibraryRepository repo,
        Stream archive,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => Prepare(repo, archive, cancellationToken), cancellationToken);

    private static PreparedLibraryRestore Prepare(FileLibraryRepository repo, Stream archive, CancellationToken cancellationToken)
    {
        var trimmed = repo.Root.TrimEnd(TrimChars);
        var parent = Path.GetDirectoryName(trimmed)
            ?? throw new InvalidOperationException("Library root has no parent directory.");
        var staging = Path.Combine(parent, Path.GetFileName(trimmed) + ".restore-" + Guid.NewGuid().ToString("N"));

        repo.EnsureNoReparsePoints(staging); // staging must stay inside the same boundary
        Directory.CreateDirectory(staging);
        try
        {
            // Validate + extract while the zip is open — entry streams die
            // with the archive.
            using (var zip = OpenArchive(archive))
            {
                var entries = ReadValidatedEntries(zip, cancellationToken);
                var expanded = 0L;
                foreach (var (entry, relative) in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var target = Path.Combine(staging, relative.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    using var source = entry.Open();
                    using var sink = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    // Bound actual bytes — the declared length is untrusted.
                    var written = CopyBounded(source, sink, PortableLibraryFileRules.EntryByteLimit(Path.GetFileName(relative)), relative, ref expanded, cancellationToken);
                    if (written != entry.Length)
                        throw new InvalidDataException(
                            $"Archive entry '{entry.FullName}' declared {entry.Length} bytes but streamed {written} — rejected.");
                }
            }

            // Extracted PNGs must be structurally PNG — the archive shape
            // guarantees the name, this guarantees the payload.
            var stagedSongs = Path.Combine(staging, LibraryFileLayout.SongsDirectory);
            if (Directory.Exists(stagedSongs))
            {
                foreach (var png in Directory.EnumerateFiles(stagedSongs, LibraryFileLayout.ImagePattern))
                {
                    var head = new byte[33];
                    int read;
                    using (var stream = new FileStream(png, FileMode.Open, FileAccess.Read, FileShare.Read))
                        read = stream.Read(head, 0, head.Length);
                    if (!ChordProInlineImage.HasPngStructure(head.AsSpan(0, read)))
                        throw new InvalidDataException(
                            $"Archive image 'Songs/{Path.GetFileName(png)}' is not a PNG file — rejected.");
                }
                // Extracted MP3s must pass the bounded format check — the
                // archive shape guarantees the name, this the payload.
                foreach (var mp3 in Directory.EnumerateFiles(stagedSongs, LibraryFileLayout.AudioPattern))
                {
                    if (!SongAudioReference.IsUsable(File.ReadAllBytes(mp3)))
                        throw new InvalidDataException(
                            $"Archive audio 'Songs/{Path.GetFileName(mp3)}' is not an MP3 file — rejected.");
                }
                // Extracted score companions must pass the bounded score
                // preflight — the archive shape guarantees the leaf, this
                // the container signature and inner XML structure.
                foreach (var score in Directory.EnumerateFiles(stagedSongs, LibraryFileLayout.ScorePattern))
                {
                    var leaf = Path.GetFileName(score);
                    if (!ScoreFileReference.IsSafeFileName(leaf))
                        continue; // entry-name gate already rejected bad shapes
                    try
                    {
                        ScoreFileReference.Validate(leaf, FileLibraryRepository.ReadBoundedScore(score));
                    }
                    catch (InvalidDataException ex)
                    {
                        throw new InvalidDataException(
                            $"Archive score 'Songs/{leaf}' failed validation — rejected: {ex.Message}", ex);
                    }
                }
            }

            // Validate by scanning the staged copy with a real repository:
            // marker version, UTF-8, titles, IDs, setlist schema all surface
            // as issues — anything at all rejects the restore.
            LibrarySnapshot snapshot;
            using (var staged = repo.CreateStagedRepository(staging))
            {
                staged.Initialize();
                snapshot = staged.ScanAsync(cancellationToken).GetAwaiter().GetResult();
            }
            // The staged instance's lock sits beside the staging dir — drop it.
            var stagingLock = staging + ".lock";
            if (File.Exists(stagingLock))
                File.Delete(stagingLock);

            if (snapshot.Issues.Count > 0)
            {
                var first = snapshot.Issues[0];
                throw new InvalidDataException(
                    $"Archive validation failed: {first.RelativePath} — {first.Message} ({snapshot.Issues.Count} issue(s) total).");
            }

            var songIds = snapshot.Songs.Select(s => s.Id).ToHashSet();
            var setlistIds = snapshot.Setlists.Select(s => s.Id).ToHashSet();
            // A referenced score companion must actually be in the archive —
            // the scan already rejected a missing one as an issue, this is
            // the explicit belt so no staged restore ships a score-less song.
            foreach (var song in snapshot.Songs)
            {
                if (song.ScoreFile is { } leaf
                    && !File.Exists(Path.Combine(stagedSongs, leaf)))
                    throw new InvalidDataException(
                        $"Song \"{song.Title}\" references score file '{leaf}' that is not in the archive — rejected.");
            }
            // Sidecar files must belong to a staged item and parse as the
            // matching kind — orphaned or mismatched metadata rejects.
            ValidateMetadata(staging, LibraryFileLayout.SongsDirectory, SyncItemKind.Song, songIds, cancellationToken);
            ValidateMetadata(staging, LibraryFileLayout.SetlistsDirectory, SyncItemKind.Setlist, setlistIds, cancellationToken);
            ValidateDeletions(staging, cancellationToken);

            var warnings = new List<string>();
            foreach (var setlist in snapshot.Setlists)
            {
                var missing = setlist.Entries.Count(e => !songIds.Contains(e.SongId));
                if (missing > 0)
                    warnings.Add($"Setlist \"{setlist.Name}\" references {missing} song(s) not in the archive — kept as unresolved entries.");
            }

            return new PreparedLibraryRestore(staging, stagingLock, snapshot.Songs.Count, snapshot.Setlists.Count, warnings);
        }
        catch
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
            catch (IOException) { }
            try { if (File.Exists(staging + ".lock")) File.Delete(staging + ".lock"); }
            catch (IOException) { }
            throw;
        }
    }

    private static ZipArchive OpenArchive(Stream archive)
    {
        try
        {
            return new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"The file is not a readable library archive: {ex.Message}", ex);
        }
    }

    private static List<(ZipArchiveEntry Entry, string Relative)> ReadValidatedEntries(
        ZipArchive zip, CancellationToken cancellationToken)
    {
        // Count every entry — directory placeholders included — before
        // trusting any, so a flooded archive dies on the count alone.
        if (zip.Entries.Count > MaxEntries)
            throw new InvalidDataException($"Archive has more than {MaxEntries} entries.");

        var files = new List<(ZipArchiveEntry, string)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var expanded = 0L;
        var hasMarker = false;

        foreach (var entry in zip.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Symlinks are rejected before the directory-entry skip: a
            // link entry is never silently ignored.
            if (IsSymlink(entry))
                throw new InvalidDataException($"Archive entry '{entry.FullName}' is a symbolic link — not allowed.");

            if (entry.FullName.EndsWith('/'))
            {
                // Only our two container dirs may appear as placeholders —
                // anything else (incl. traversal-named dirs) is illegal.
                var dirName = entry.FullName.TrimEnd('/');
                if (dirName.Equals(LibraryFileLayout.SongsDirectory, StringComparison.OrdinalIgnoreCase)
                    || dirName.Equals(LibraryFileLayout.SetlistsDirectory, StringComparison.OrdinalIgnoreCase))
                    continue;
                throw new InvalidDataException($"Illegal directory entry '{entry.FullName}' in archive.");
            }

            var relative = ValidateEntryName(entry.FullName);
            // NFC + case-insensitive: names that collide on a real file
            // system must not both extract.
            if (!seen.Add(relative.Normalize(NormalizationForm.FormC)))
                throw new InvalidDataException($"Archive contains duplicate path '{relative}'.");
            var entryLimit = PortableLibraryFileRules.EntryByteLimit(Path.GetFileName(entry.FullName));
            if (entry.Length > entryLimit)
                throw new InvalidDataException($"Entry '{entry.FullName}' exceeds the {FormatLimit(entryLimit)} limit.");
            expanded += entry.Length;
            if (expanded > MaxExpandedBytes)
                throw new InvalidDataException("Archive expands past the 100 MiB limit.");

            if (relative.Equals("library.json", StringComparison.OrdinalIgnoreCase))
                hasMarker = true;
            files.Add((entry, relative));
        }

        if (!hasMarker)
            throw new InvalidDataException("The archive has no library.json marker — not a ChordDesk library.");
        return files;
    }

    /// <summary>
    /// Map an entry name to an allowed relative path — marker at top level or
    /// one flat file under Songs/ or Setlists/. Anything else (traversal,
    /// absolute paths, aliases, nesting, wrong extensions, platform-unsafe
    /// file names) is rejected.
    /// </summary>
    private static string ValidateEntryName(string fullName)
    {
        if (fullName.IndexOfAny(new[] { '\\', ':' }) >= 0 || fullName.StartsWith('/'))
            throw new InvalidDataException($"Illegal archive path '{fullName}'.");

        var parts = fullName.Split('/');
        if (parts.Any(p => p.Length == 0 || p is "." or ".."))
            throw new InvalidDataException($"Illegal archive path '{fullName}'.");

        if (parts.Length == 1)
        {
            if (parts[0].Equals("library.json", StringComparison.OrdinalIgnoreCase))
                return "library.json";
            throw new InvalidDataException($"Unexpected top-level file '{fullName}' in archive.");
        }

        if (parts.Length != 2)
            throw new InvalidDataException($"Nested paths are not allowed in the archive: '{fullName}'.");

        var dir = parts[0];
        var name = parts[1];
        PortableLibraryFileRules.ValidateFileName(name, fullName);

        // MP3 attachments are the only *.mp3 allowed anywhere — under Songs/
        // with the generated leaf shape only, canonically rebound.
        if (name.EndsWith(SongAudioReference.Extension, StringComparison.OrdinalIgnoreCase))
        {
            if (!dir.Equals(LibraryFileLayout.SongsDirectory, StringComparison.OrdinalIgnoreCase)
                || !SongAudioReference.IsSafeFileName(name))
                throw new InvalidDataException($"Audio attachment '{fullName}' must be 'Songs/audio-<guid>.mp3'.");
            var audioId = Guid.ParseExact(name.AsSpan("audio-".Length, 32), "N");
            return LibraryFileLayout.SongsDirectory + $"/audio-{audioId:N}.mp3";
        }
        // Score companions are the only score-* leaves allowed anywhere —
        // under Songs/ with the exact generated lowercase shape only.
        if (name.StartsWith("score-", StringComparison.OrdinalIgnoreCase))
        {
            if (!dir.Equals(LibraryFileLayout.SongsDirectory, StringComparison.OrdinalIgnoreCase)
                || !ScoreFileReference.IsSafeFileName(name))
                throw new InvalidDataException($"Score companion '{fullName}' must be 'Songs/score-<guid>-<guid>.<ext>'.");
            return LibraryFileLayout.SongsDirectory + "/" + name;
        }
        // Sync sidecars are the only *.json allowed under Songs/ and the only
        // non-setlist *.json under Setlists/ — the stem must be the item GUID.
        if (LibraryFileLayout.IsDeletionName(name))
        {
            if (!dir.Equals(LibraryFileLayout.SongsDirectory, StringComparison.OrdinalIgnoreCase)
                || !SongDeletionCodec.TryGetId(name, out var deletedId))
                throw new InvalidDataException($"Deletion tombstone name '{fullName}' must be 'Songs/<guid>{SongDeletionCodec.FileSuffix}'.");
            return LibraryFileLayout.SongsDirectory + "/" + SongDeletionCodec.FileName(deletedId);
        }
        if (LibraryFileLayout.IsMetadataName(name)
            && (dir.Equals(LibraryFileLayout.SongsDirectory, StringComparison.OrdinalIgnoreCase)
                || dir.Equals(LibraryFileLayout.SetlistsDirectory, StringComparison.OrdinalIgnoreCase)))
        {
            var id = MetadataId(name);
            var container = dir.Equals(LibraryFileLayout.SongsDirectory, StringComparison.OrdinalIgnoreCase)
                ? LibraryFileLayout.SongsDirectory
                : LibraryFileLayout.SetlistsDirectory;
            return container + "/" + SyncItemMetadataCodec.FileName(id);
        }
        if (dir.Equals(LibraryFileLayout.SongsDirectory, StringComparison.OrdinalIgnoreCase) && name.EndsWith(LibraryFileLayout.SongExtension, StringComparison.OrdinalIgnoreCase))
            return LibraryFileLayout.SongsDirectory + "/" + name;
        if (dir.Equals(LibraryFileLayout.SongsDirectory, StringComparison.OrdinalIgnoreCase) && name.EndsWith(LibraryFileLayout.ImageExtension, StringComparison.OrdinalIgnoreCase)
            && ChordProImageReference.IsSafeFileName(name))
            return LibraryFileLayout.SongsDirectory + "/" + name;
        if (dir.Equals(LibraryFileLayout.SetlistsDirectory, StringComparison.OrdinalIgnoreCase) && name.EndsWith(LibraryFileLayout.SetlistExtension, StringComparison.OrdinalIgnoreCase))
            return LibraryFileLayout.SetlistsDirectory + "/" + name;
        throw new InvalidDataException($"Unexpected archive path '{fullName}' — only library.json, Songs/*.cho, flat Songs/*.png, Songs/audio-<guid>.mp3, Songs/score-<guid>-<guid>.<ext>, Songs/<guid>.deleted.json, Songs|Setlists/<guid>.metadata.json and Setlists/*.json are allowed.");
    }

    /// <summary>Human-readable limit for error messages (whole MiB or KiB).</summary>
    private static string FormatLimit(long bytes) =>
        bytes % (1024 * 1024) == 0 ? $"{bytes / (1024 * 1024)} MiB" : $"{bytes / 1024} KiB";

    /// <summary>The item id carried by a `<guid>.metadata.json` file name.</summary>
    private static Guid MetadataId(string name)
    {
        var stem = name[..^SyncItemMetadataCodec.FileSuffix.Length];
        if (!Guid.TryParseExact(stem, "D", out var id) || id == Guid.Empty)
            throw new InvalidDataException($"Metadata sidecar name '{name}' must be '<guid>{SyncItemMetadataCodec.FileSuffix}'.");
        return id;
    }

    private static void ValidateMetadata(
        string staging, string directory, SyncItemKind kind, HashSet<Guid> knownIds, CancellationToken cancellationToken)
    {
        var dir = Path.Combine(staging, directory);
        if (!Directory.Exists(dir))
            return;
        foreach (var path in Directory.EnumerateFiles(dir, LibraryFileLayout.MetadataPattern))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = MetadataId(Path.GetFileName(path));
            if (!knownIds.Contains(id))
                throw new InvalidDataException($"Metadata sidecar '{Path.GetFileName(path)}' has no matching item.");
            _ = SyncItemMetadataCodec.Read(File.ReadAllBytes(path), kind, id);
        }
    }

    /// <summary>Every staged tombstone must parse as its own song id —
    /// a marker is legal with or without a matching chart, but malformed
    /// deletion JSON refuses the whole archive.</summary>
    private static void ValidateDeletions(string staging, CancellationToken cancellationToken)
    {
        var dir = Path.Combine(staging, LibraryFileLayout.SongsDirectory);
        if (!Directory.Exists(dir))
            return;
        foreach (var path in Directory.EnumerateFiles(dir, LibraryFileLayout.DeletionPattern))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if (!SongDeletionCodec.TryGetId(name, out var id))
                throw new InvalidDataException($"Deletion tombstone '{name}' must be '<guid>{SongDeletionCodec.FileSuffix}'.");
            _ = SongDeletionCodec.Read(File.ReadAllBytes(path), id);
        }
    }

    private static bool IsSymlink(ZipArchiveEntry entry)
    {
        // Unix mode bits live in the high 16 bits of ExternalAttributes.
        var mode = (entry.ExternalAttributes >> 16) & 0xF000;
        return mode == 0xA000; // S_IFLNK
    }

    /// <summary>
    /// Copy at most <paramref name="maxBytes"/> from source to sink,
    /// returning the SHA-256 of the bytes written. Throws past the cap.
    /// </summary>
    private static string CopyHashing(Stream source, Stream sink, long maxBytes, string name, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        int n;
        while ((n = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            total += n;
            if (total > maxBytes)
                throw new InvalidDataException($"'{name}' expanded beyond its {FormatLimit(maxBytes)} limit while copying.");
            sink.Write(buffer, 0, n);
            hash.AppendData(buffer, 0, n);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>
    /// Copy at most <paramref name="maxBytes"/> per entry while accumulating
    /// the archive-wide total — bounded actual bytes, never the declared
    /// length. Returns the count actually written.
    /// </summary>
    private static long CopyBounded(Stream source, Stream sink, long maxBytes, string name,
        ref long total, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        long written = 0;
        int n;
        while ((n = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            written += n;
            if (written > maxBytes)
                throw new InvalidDataException($"Archive entry '{name}' expanded beyond its {FormatLimit(maxBytes)} limit.");
            total += n;
            if (total > MaxExpandedBytes)
                throw new InvalidDataException("Archive expands past the 100 MiB limit.");
            sink.Write(buffer, 0, n);
        }
        return written;
    }

    // ---- restore: apply ---------------------------------------------------

    public static Task ApplyRestoreAsync(
        FileLibraryRepository repo,
        PreparedLibraryRestore prepared,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => Apply(repo, prepared, cancellationToken), cancellationToken);

    private static void Apply(FileLibraryRepository repo, PreparedLibraryRestore prepared, CancellationToken cancellationToken)
    {
        var trimmed = repo.Root.TrimEnd(TrimChars);
        var parent = Path.GetDirectoryName(trimmed)
            ?? throw new InvalidOperationException("Library root has no parent directory.");
        var rootName = Path.GetFileName(trimmed);
        var rollback = Path.Combine(parent, rootName + ".rollback-" + Guid.NewGuid().ToString("N"));
        var journal = trimmed + ".restore-journal";

        // The staging directory must still be the deterministic sibling the
        // prepare step created — a redirected or renamed path is refused.
        var stagingFull = Path.GetFullPath(prepared.StagingDirectory);
        var stagingTrimmed = stagingFull.TrimEnd(TrimChars);
        if (!string.Equals(Path.GetDirectoryName(stagingTrimmed), parent, StringComparison.OrdinalIgnoreCase)
            || !FileLibraryRepository.IsStagingName(Path.GetFileName(stagingTrimmed), rootName))
            throw new InvalidOperationException(
                $"Staging directory '{prepared.StagingDirectory}' does not match the expected sibling naming — refusing to apply.");

        lock (repo.MutationGate) // scans + mutations excluded across the swap
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Reparse-point rejection BEFORE any write: none of the journal,
            // rollback target, live root or staging tree may be redirected.
            repo.EnsureNoReparsePoints(repo.Root);
            if (FileLibraryRepository.IsReparsePoint(journal)
                || FileLibraryRepository.IsReparsePoint(rollback)
                || FileLibraryRepository.IsReparsePoint(stagingFull))
                throw new InvalidDataException("A restore path is a reparse point — refusing to apply.");

            // Journal BEFORE the first rename; recovery derives paths from
            // deterministic sibling naming, never from the journal's content.
            File.WriteAllText(journal,
                JsonSerializer.Serialize(new { phase = "swap", rollback = Path.GetFileName(rollback) }) + "\n");
            try
            {
                Directory.Move(repo.Root, rollback);
                Directory.Move(prepared.StagingDirectory, repo.Root);
            }
            catch
            {
                // Half-swapped: put the rollback back if the live root is gone.
                if (!Directory.Exists(repo.Root) && Directory.Exists(rollback))
                    Directory.Move(rollback, repo.Root);
                if (Directory.Exists(repo.Root))
                    File.Delete(journal);
                throw;
            }

            File.Delete(journal); // swap complete — rollback stays as the manual escape hatch
            repo.NoteReplacedRoot();
            prepared.MarkApplied();
        }
    }
}
