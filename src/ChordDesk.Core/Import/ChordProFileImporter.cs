using System.IO.Compression;
using System.Text;
using ChordDesk.Core.Sync;

namespace ChordDesk.Core.Import;

/// <summary>One picked file: a display name plus a lazy stream opener —
/// the platform picker object is never held after staging.</summary>
public sealed record ChordProFileInput(string Name, Func<Task<Stream>> OpenReadAsync);

/// <summary>One converted chart plus where it came from —
/// <see cref="Source"/> is a picker filename or "archive.zip:entry/path".</summary>
public sealed record ChordProFileDraft(string Source, ImportDraft Draft);

/// <summary>Everything that converted, plus authored notices for what did not.</summary>
public sealed record ChordProFileImportResult(
    IReadOnlyList<ChordProFileDraft> Drafts,
    IReadOnlyList<string> Notices);

/// <summary>
/// Bounded multi-file ChordPro reader: ordinary chart files and ZIPs of
/// charts (nested paths inside the archive are fine — nothing is ever
/// extracted to disk). Every limit counts bytes actually read, so a lying
/// or non-seekable stream can't bypass them. Failures become per-source
/// notices; good files are unaffected by a bad sibling. No writes, ever.
/// </summary>
public static class ChordProFileImporter
{
    private const int MaxInputs = 100;
    private const int MaxDrafts = 100;
    private const int MaxZipEntries = 1024;
    private const long MaxChartBytes = 2L * 1024 * 1024;
    private const long MaxZipBytes = 32L * 1024 * 1024;
    private const long MaxTotalZipBytes = 64L * 1024 * 1024;
    private const long MaxTotalChartBytes = 24L * 1024 * 1024;
    private const long MaxTotalSidecarBytes = MaxDrafts * SyncItemMetadataCodec.MaxBytes;
    private const int CopyBuffer = 81920;

    private static readonly UTF8Encoding StrictUtf8 =
        new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static async Task<ChordProFileImportResult> ReadAsync(
        IEnumerable<ChordProFileInput> inputs, CancellationToken cancellationToken = default)
    {
        var drafts = new List<ChordProFileDraft>();
        var notices = new NoticeBag();
        var counters = new Counters();

        // Materialize once: the first MaxInputs drive BOTH the read loop and
        // loose-sidecar lookup — a .json past the cap is never a companion.
        var materialized = inputs.Take(MaxInputs + 1).ToList();
        var usable = materialized.Count > MaxInputs
            ? materialized.GetRange(0, MaxInputs)
            : materialized;
        if (materialized.Count > MaxInputs)
            notices.Add($"Only the first {MaxInputs} selected files were read — the rest were ignored.");
        var loose = LooseSidecars(usable);

        foreach (var input in usable)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (drafts.Count >= MaxDrafts)
            {
                notices.Add($"Only the first {MaxDrafts} charts were kept — the rest were ignored.");
                break;
            }

            var ext = ExtensionOf(input.Name);
            try
            {
                bool stop;
                if (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                    stop = await ReadArchiveAsync(input, drafts, notices, counters, cancellationToken);
                else if (IsChartExtension(ext))
                {
                    // sidecar aliases key off the leaf, not the display name
                    var normalized = input.Name.Replace('\\', '/');
                    var leaf = normalized[(normalized.LastIndexOf('/') + 1)..];
                    stop = await ReadChartInputAsync(
                        input, input.Name, leaf, loose, drafts, notices, counters, cancellationToken);
                }
                else if (ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
                    stop = false; // companion candidate only — never opened as a chart
                else
                    stop = AddNotice(notices,
                        $"{input.Name}: unsupported file type — expected .cho, .chopro, .pro, .crd or .zip.");
                if (stop)
                    break;
            }
            catch (Exception ex) when (IsGraceful(ex))
            {
                notices.Add($"{input.Name}: could not be read.");
            }
        }
        return new ChordProFileImportResult(drafts, notices.Done());
    }

    private static bool AddNotice(NoticeBag notices, string text)
    {
        notices.Add(text);
        return false;
    }

    private static bool IsChartExtension(string ext) =>
        ext.Equals(".cho", StringComparison.OrdinalIgnoreCase)
        || ext.Equals(".chopro", StringComparison.OrdinalIgnoreCase)
        || ext.Equals(".pro", StringComparison.OrdinalIgnoreCase)
        || ext.Equals(".crd", StringComparison.OrdinalIgnoreCase);

    /// <summary>Extension from the last segment only — picker names are
    /// leaves, archive names use '/' separators on every platform.</summary>
    private static string ExtensionOf(string name)
    {
        var leaf = name[(name.LastIndexOf('/') + 1)..];
        var dot = leaf.LastIndexOf('.');
        return dot <= 0 ? string.Empty : leaf[dot..];
    }

    private static bool IsGraceful(Exception ex) =>
        ex is IOException or InvalidDataException or DecoderFallbackException
            or UnauthorizedAccessException or NotSupportedException or ArgumentException;

    /// <summary>One ordinary chart file: bounded read, strict UTF-8,
    /// fresh-ID draft — plus its loose companion sidecar when unambiguous.
    /// True means the whole selection must stop.</summary>
    private static async Task<bool> ReadChartInputAsync(
        ChordProFileInput input, string source, string leaf,
        IReadOnlyDictionary<string, List<SidecarSource>> sidecars,
        List<ChordProFileDraft> drafts, NoticeBag notices, Counters counters,
        CancellationToken cancellationToken)
    {
        await using var stream = await input.OpenReadAsync();
        var read = await ReadBoundedAsync(stream, MaxChartBytes, counters, BoundedKind.Chart, cancellationToken);
        if (read.BudgetExceeded)
        {
            notices.Add($"{source}: the selection's chart byte limit was reached — remaining files were not read.");
            return true;
        }
        if (read.OverLimit)
        {
            notices.Add($"{source}: chart is larger than the 2 MiB limit.");
            return false;
        }
        if (await DecodeDraftAsync(read.Bytes!, source, leaf, "", sidecars, counters, notices, cancellationToken) is { } draft)
            drafts.Add(draft);
        return false;
    }

    /// <summary>One ZIP: buffered to memory under the compressed cap, then
    /// each VALIDATED chart entry is read — never extracted, and nested
    /// archives, images, setlists and link/escaping entries are ignored.</summary>
    private static async Task<bool> ReadArchiveAsync(
        ChordProFileInput input, List<ChordProFileDraft> drafts, NoticeBag notices,
        Counters counters, CancellationToken cancellationToken)
    {
        await using var stream = await input.OpenReadAsync();
        var buffered = await ReadBoundedAsync(stream, MaxZipBytes, counters, BoundedKind.Archive, cancellationToken);
        if (buffered.BudgetExceeded)
        {
            notices.Add($"{input.Name}: the selection's archive byte limit was reached — remaining files were not read.");
            return true;
        }
        if (buffered.OverLimit)
        {
            notices.Add($"{input.Name}: archive is larger than the 32 MiB limit.");
            return false;
        }

        ZipArchive zip;
        using var data = new MemoryStream(buffered.Bytes!, writable: false);
        try
        {
            zip = new ZipArchive(data, ZipArchiveMode.Read);
        }
        catch (InvalidDataException)
        {
            notices.Add($"{input.Name}: not a readable ZIP archive.");
            return false;
        }

        using (zip)
        {
            if (zip.Entries.Count > MaxZipEntries)
            {
                notices.Add($"{input.Name}: has more than {MaxZipEntries} entries — not read.");
                return false;
            }

            var candidates = 0;
            var archiveSidecars = ArchiveSidecars(zip);
            foreach (var entry in zip.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (drafts.Count >= MaxDrafts)
                {
                    notices.Add($"Only the first {MaxDrafts} charts were kept — the rest were ignored.");
                    return true;
                }

                var normalized = entry.FullName.Replace('\\', '/');
                if (normalized.EndsWith('/'))
                    continue; // plain directory marker
                if (IsLink(entry) || !ValidEntryName(normalized))
                    continue; // links and escaping/absolute names are ignored, not opened
                var leaf = normalized[(normalized.LastIndexOf('/') + 1)..];
                if (!IsChartExtension(ExtensionOf(leaf)))
                    continue; // nested archives, images, setlists, sidecars — cleanly ignored
                candidates++;

                var source = $"{input.Name}:{normalized}";
                // a sidecar may only pair within the chart's own directory
                var scopePrefix = normalized[..(normalized.LastIndexOf('/') + 1)];
                try
                {
                    if (entry.Length > MaxChartBytes)
                    {
                        notices.Add($"{source}: chart is larger than the 2 MiB limit.");
                        continue;
                    }
                    byte[] bytes;
                    await using (var entryStream = entry.Open())
                    {
                        var read = await ReadBoundedAsync(
                            entryStream, MaxChartBytes, counters, BoundedKind.Chart, cancellationToken);
                        if (read.BudgetExceeded)
                        {
                            notices.Add($"{source}: the selection's chart byte limit was reached — remaining files were not read.");
                            return true;
                        }
                        if (read.OverLimit)
                        {
                            notices.Add($"{source}: chart is larger than the 2 MiB limit.");
                            continue;
                        }
                        if (read.Bytes!.LongLength != entry.Length)
                        {
                            notices.Add($"{source}: the entry is truncated inside the archive — skipped.");
                            continue;
                        }
                        bytes = read.Bytes;
                    }
                    if (await DecodeDraftAsync(
                        bytes, source, leaf, scopePrefix, archiveSidecars, counters, notices,
                        cancellationToken) is { } draft)
                        drafts.Add(draft);
                }
                catch (Exception ex) when (IsGraceful(ex))
                {
                    notices.Add($"{source}: could not be read.");
                }
            }
            if (candidates == 0)
                notices.Add($"{input.Name}: no readable charts inside.");
        }
        return false;
    }

    /// <summary>ZIP-entry safety before any open: separators normalized,
    /// absolute/drive paths, empty segments, dot segments and control
    /// characters rejected — nothing can escape the archive root.</summary>
    private static bool ValidEntryName(string name)
    {
        if (name.Length == 0 || name[0] == '/')
            return false;
        if (name.Length >= 2 && name[1] == ':')
            return false; // drive-qualified
        foreach (var c in name)
            if (char.IsControl(c))
                return false;
        var start = 0;
        while (start < name.Length)
        {
            var slash = name.IndexOf('/', start);
            var end = slash < 0 ? name.Length : slash;
            var length = end - start;
            if (length == 0)
                return false; // empty segment ("a//b" or trailing handled earlier)
            if (name.AsSpan(start, length) is "." or "..")
                return false;
            if (slash < 0)
                break;
            start = slash + 1;
        }
        return true;
    }

    private static bool IsLink(ZipArchiveEntry entry) =>
        (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0
        || ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000;

    /// <summary>Strict UTF-8 (optional BOM) → a fresh-ID draft via the
    /// shared parser — then one unambiguous companion sidecar is attached
    /// to it. Binary and blank content become notices.</summary>
    private static async Task<ChordProFileDraft?> DecodeDraftAsync(
        byte[] bytes, string source, string leaf, string scopePrefix,
        IReadOnlyDictionary<string, List<SidecarSource>> sidecars,
        Counters counters, NoticeBag notices, CancellationToken cancellationToken)
    {
        var offset = bytes is [0xEF, 0xBB, 0xBF, ..] ? 3 : 0;
        string text;
        try
        {
            text = StrictUtf8.GetString(bytes, offset, bytes.Length - offset);
        }
        catch (DecoderFallbackException)
        {
            notices.Add($"{source}: not readable UTF-8 text.");
            return null;
        }
        if (text.Contains('\0'))
        {
            notices.Add($"{source}: not a text chart.");
            return null;
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            notices.Add($"{source}: the file is empty.");
            return null;
        }

        var draft = PasteSheetImporter.FromChordPro(text, leaf, out var originalId);
        if (await MatchSidecarAsync(
                originalId, leaf, scopePrefix, source, sidecars, counters, notices,
                cancellationToken) is { } metadata)
        {
            // the draft owns a fresh identity — the sidecar follows it,
            // but never the original's content stamp or timestamp
            var rebound = metadata with
            {
                ItemId = draft.Document.Id,
                ChangedAtUtc = null,
                ContentFingerprint = null,
            };
            try
            {
                // canonical encoding escapes non-ASCII — a sidecar under the
                // input cap can land over it; refuse it now, not at save time
                _ = SyncItemMetadataCodec.Write(rebound);
                draft = draft with { SongMetadataSidecar = rebound };
            }
            catch (InvalidDataException)
            {
                notices.Add($"{source}: metadata exceeds the storage limit after normalization — skipped.");
            }
        }
        return new ChordProFileDraft(source, draft);
    }

    // ---- companion sidecars (*.metadata.json / <stem>.json) ---------------

    /// <summary>One sidecar candidate: a lazy opener plus the declared size
    /// (ZIP entries only — picker streams carry no trustworthy length).</summary>
    private sealed record SidecarSource(
        Func<Task<Stream>> OpenReadAsync, long? Length = null);

    /// <summary>Loose picker scope: every .json in the same selection,
    /// keyed by leaf name — order-independent, never opened until paired.</summary>
    private static Dictionary<string, List<SidecarSource>> LooseSidecars(
        IEnumerable<ChordProFileInput> inputs)
    {
        var map = new Dictionary<string, List<SidecarSource>>(StringComparer.OrdinalIgnoreCase);
        foreach (var input in inputs)
        {
            if (!ExtensionOf(input.Name).Equals(".json", StringComparison.OrdinalIgnoreCase))
                continue;
            var normalized = input.Name.Replace('\\', '/');
            var name = normalized[(normalized.LastIndexOf('/') + 1)..]; // leaf key
            if (!map.TryGetValue(name, out var list))
                map[name] = list = new();
            list.Add(new SidecarSource(input.OpenReadAsync));
        }
        return map;
    }

    /// <summary>Archive scope: validated .json entries of THIS archive only,
    /// keyed by normalized full path — the chart's directory prefix later
    /// limits pairing to same-folder siblings.</summary>
    private static Dictionary<string, List<SidecarSource>> ArchiveSidecars(ZipArchive zip)
    {
        var map = new Dictionary<string, List<SidecarSource>>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            var normalized = entry.FullName.Replace('\\', '/');
            if (normalized.EndsWith('/'))
                continue;
            if (IsLink(entry) || !ValidEntryName(normalized))
                continue;
            var leaf = normalized[(normalized.LastIndexOf('/') + 1)..];
            if (!ExtensionOf(leaf).Equals(".json", StringComparison.OrdinalIgnoreCase))
                continue;
            var captured = entry; // entry.Open() is valid only while the archive is alive
            if (!map.TryGetValue(normalized, out var list))
                map[normalized] = list = new();
            list.Add(new SidecarSource(
                () => Task.FromResult<Stream>(captured.Open()), captured.Length));
        }
        return map;
    }

    /// <summary>Finds the one unambiguous companion for a converted chart:
    /// the canonical <c>{id}.metadata.json</c>, <c>{stem}.metadata.json</c>
    /// or <c>{stem}.json</c> under the same scope. More than one eligible
    /// file is ambiguous — nothing is read or guessed.</summary>
    private static async Task<SyncItemMetadata?> MatchSidecarAsync(
        Guid originalId, string leaf, string scopePrefix, string source,
        IReadOnlyDictionary<string, List<SidecarSource>> sidecars,
        Counters counters, NoticeBag notices, CancellationToken cancellationToken)
    {
        var dot = leaf.LastIndexOf('.');
        var stem = dot < 0 ? leaf : leaf[..dot];
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            scopePrefix + $"{originalId:D}{SyncItemMetadataCodec.FileSuffix}",
            scopePrefix + stem + SyncItemMetadataCodec.FileSuffix,
            scopePrefix + stem + ".json",
        };
        var eligible = new List<SidecarSource>();
        foreach (var key in keys)
            if (sidecars.TryGetValue(key, out var found))
                eligible.AddRange(found);
        if (eligible.Count == 0)
            return null;
        if (eligible.Count > 1)
        {
            notices.Add($"{source}: more than one matching metadata file — none imported.");
            return null;
        }
        return await ReadSidecarAsync(
            eligible[0], originalId, source, counters, notices, cancellationToken);
    }

    /// <summary>Bounded read + schema/id validation of the one matched
    /// sidecar. Any failure skips the sidecar only — the chart survives.</summary>
    private static async Task<SyncItemMetadata?> ReadSidecarAsync(
        SidecarSource source, Guid originalId, string chartSource,
        Counters counters, NoticeBag notices, CancellationToken cancellationToken)
    {
        if (counters.SidecarBudgetExceeded)
            return null;
        try
        {
            if (source.Length > SyncItemMetadataCodec.MaxBytes)
            {
                notices.Add($"{chartSource}: metadata file is larger than the {SyncItemMetadataCodec.MaxBytes / 1024} KiB limit — skipped.");
                return null;
            }
            byte[] bytes;
            await using (var stream = await source.OpenReadAsync())
            {
                var read = await ReadBoundedAsync(
                    stream, SyncItemMetadataCodec.MaxBytes, counters, BoundedKind.Sidecar, cancellationToken);
                if (read.BudgetExceeded)
                {
                    notices.Add($"{chartSource}: the selection's metadata byte limit was reached — remaining metadata files skipped.");
                    return null;
                }
                if (read.OverLimit)
                {
                    notices.Add($"{chartSource}: metadata file is larger than the {SyncItemMetadataCodec.MaxBytes / 1024} KiB limit — skipped.");
                    return null;
                }
                if (source.Length is { } declared && read.Bytes!.LongLength != declared)
                {
                    notices.Add($"{chartSource}: metadata file is truncated inside the archive — skipped.");
                    return null;
                }
                bytes = read.Bytes!;
            }
            return SyncItemMetadataCodec.Read(bytes, SyncItemKind.Song, originalId);
        }
        catch (Exception ex) when (IsGraceful(ex))
        {
            notices.Add($"{chartSource}: metadata file is not valid song metadata — skipped.");
            return null;
        }
    }

    private sealed record ReadOutcome(byte[]? Bytes, bool OverLimit, bool BudgetExceeded);

    /// <summary>Copies a stream under a per-item limit — safe for
    /// non-seekable sources — while charging every byte actually read
    /// (including bytes from files that later fail) to the selection-wide
    /// budget of its kind.</summary>
    private static async Task<ReadOutcome> ReadBoundedAsync(
        Stream stream, long limit, Counters counters, BoundedKind kind, CancellationToken cancellationToken)
    {
        var buffer = new byte[CopyBuffer];
        using var sink = new MemoryStream();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
            if (read <= 0)
                break;
            sink.Write(buffer, 0, read);
            if (Charge(counters, kind, read))
                return new ReadOutcome(null, false, true);
            if (sink.Length > limit)
                return new ReadOutcome(null, true, false);
        }
        return new ReadOutcome(sink.ToArray(), false, false);
    }

    /// <summary>Charges actual bytes to the selection budget for
    /// <paramref name="kind"/>; true means that budget is exhausted.</summary>
    private static bool Charge(Counters counters, BoundedKind kind, long bytes)
    {
        switch (kind)
        {
            case BoundedKind.Chart:
                counters.ChartBytes += bytes;
                return counters.ChartBytes > MaxTotalChartBytes;
            case BoundedKind.Archive:
                counters.ZipBytes += bytes;
                return counters.ZipBytes > MaxTotalZipBytes;
            default:
                counters.SidecarBytes += bytes;
                if (counters.SidecarBytes > MaxTotalSidecarBytes)
                    counters.SidecarBudgetExceeded = true;
                return counters.SidecarBudgetExceeded;
        }
    }

    private enum BoundedKind { Chart, Archive, Sidecar }

    private sealed class Counters
    {
        public long ChartBytes;
        public long ZipBytes;
        public long SidecarBytes;
        public bool SidecarBudgetExceeded;
    }

    /// <summary>Caps notice detail at a fixed number of entries — the rest
    /// collapse into one authored count line.</summary>
    private sealed class NoticeBag
    {
        private const int Cap = 12;
        private readonly List<string> _items = new();
        private int _suppressed;

        public void Add(string text)
        {
            if (_items.Count < Cap)
                _items.Add(text);
            else
                _suppressed++;
        }

        public IReadOnlyList<string> Done()
        {
            if (_suppressed > 0)
                _items.Add($"...and {_suppressed} more notice(s).");
            return _items;
        }
    }
}
