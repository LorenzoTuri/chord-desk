using System.IO.Compression;
using System.Xml;

namespace ChordDesk.Core.Songs;

/// <summary>
/// A song's score companion: one Guitar Pro / MusicXML file referenced by the
/// chart's score envelope line (<c>{chorddesk_score_v1 &lt;leaf&gt;}</c>) and
/// stored as a flat <c>Songs/score-*.&lt;ext&gt;</c> file so it travels with
/// archives and folder sync. Names are generated — only the exact
/// <c>score-&lt;song-id:N&gt;-&lt;guid:N&gt;.&lt;ext&gt;</c> lowercase shape is
/// ever trusted, and the embedded song id makes every leaf owned by exactly
/// one chart (the codec rejects envelopes that name another id). Validation
/// is a bounded structure/signature preflight, never a full decode — the
/// alphaTab reader inside the WebView remains the only real parser.
/// </summary>
public static class ScoreFileReference
{
    /// <summary>Hard bound on one score file — read, write and exchange.</summary>
    public const int MaxBytes = 16 * 1024 * 1024;

    /// <summary>Every extension a score companion may carry.</summary>
    private static readonly string[] SupportedExtensions =
        { ".gp3", ".gp4", ".gp5", ".gpx", ".gp", ".musicxml", ".xml", ".mxl" };

    private const string NamePrefix = "score-";

    // alphaTab's Gp3To5Importer ('FICHIER GUITAR PRO ' — trailing space is
    // part of the signature) reads the version as a byte-length-prefixed
    // string capped at 30 bytes: offset 0 is the length, offset 1 the text.
    private const string GuitarProHeader = "FICHIER GUITAR PRO ";

    // Container bounds — a .gp/.mxl ZIP may hold only a handful of members
    // and must stay inside a bounded expanded size so a crafted archive
    // cannot inflate far past the on-disk cap.
    private const int MaxZipEntries = 64;
    private const long MaxZipExpandedBytes = 4L * MaxBytes;
    private const long MaxContainerXmlBytes = 1L * 1024 * 1024;
    private const long MaxXmlCharacters = 64L * 1024 * 1024;

    // .gpx is the Guitar Pro 6 BCFS/BCFZ container parsed by alphaTab's
    // GpxFileSystem: 'BCFZ' carries the declared decompressed size as a
    // little-endian int32 at offset 4, strips a 4-byte prefix, then the
    // filesystem parser ('XN') can only find entries once the data holds a
    // full 4096-sector block — anything smaller can never contain
    // score.gpif. That is the defensible bound without decompressing the
    // proprietary stream.
    private const int GpxMinFilesystemBytes = 4096 + 4;
    private const int BcfzPrefixBytes = 4;

    /// <summary>Case-insensitive membership in the supported extension set.</summary>
    public static bool IsSupportedExtension(string? extension) =>
        extension is not null
        && Array.Exists(SupportedExtensions,
            e => extension.Equals(e, StringComparison.OrdinalIgnoreCase));

    /// <summary>Generated companion name:
    /// <c>score-&lt;song-id:N&gt;-&lt;guid:N&gt;.&lt;ext&gt;</c> — lowercase and
    /// owned by <paramref name="songId"/> from birth. An empty owner id can
    /// never produce a safe name, so it fails here rather than at parse.</summary>
    public static string Create(Guid songId, string extension)
    {
        if (songId == Guid.Empty)
            throw new ArgumentException("A score companion needs a non-empty song id.", nameof(songId));
        ArgumentNullException.ThrowIfNull(extension);
        var normalized = extension.Trim().ToLowerInvariant();
        if (!IsSupportedExtension(normalized))
            throw new ArgumentException($"Unsupported score extension '{extension}'.", nameof(extension));
        return $"{NamePrefix}{songId:N}-{Guid.NewGuid():N}{normalized}";
    }

    /// <summary>
    /// The exact generated name shape, lowercase only:
    /// <c>score-&lt;32 hex&gt;-&lt;32 hex&gt;.&lt;supported ext&gt;</c>. Anything
    /// else — separators, escapes, uppercase, other stems, other suffixes —
    /// is not a score name.
    /// </summary>
    public static bool IsSafeFileName(string? value)
    {
        if (value is null
            || !value.StartsWith(NamePrefix, StringComparison.Ordinal)
            || value != value.ToLowerInvariant())
            return false;
        foreach (var ext in SupportedExtensions)
        {
            if (!value.EndsWith(ext, StringComparison.Ordinal))
                continue;
            if (value.Length != NamePrefix.Length + 32 + 1 + 32 + ext.Length
                || value[NamePrefix.Length + 32] != '-')
                return false;
            return Guid.TryParseExact(value.AsSpan(NamePrefix.Length, 32), "N", out var owner)
                && owner != Guid.Empty
                && Guid.TryParseExact(
                    value.AsSpan(NamePrefix.Length + 33, 32), "N", out _);
        }
        return false;
    }

    /// <summary>True when <paramref name="leaf"/> is a safe score name owned
    /// by <paramref name="songId"/> — the id embedded in the name itself.</summary>
    public static bool BelongsTo(string? leaf, Guid songId) =>
        leaf is not null
        && IsSafeFileName(leaf)
        && Guid.ParseExact(leaf.AsSpan(NamePrefix.Length, 32), "N") == songId;

    /// <summary>
    /// Bounded preflight of one payload: non-empty, under the byte cap, the
    /// leaf carries the exact safe shape, and the bytes match the container
    /// signature their extension demands — GP3–5 carry the
    /// length-prefixed <c>FICHIER GUITAR PRO</c> version string,
    /// <c>.gpx</c> the BCFS/BCFZ container with a plausible declared size,
    /// <c>.gp</c> a ZIP holding <c>score.gpif</c>, <c>.mxl</c> a ZIP
    /// whose <c>META-INF/container.xml</c> resolves a MusicXML rootfile
    /// inside the archive, and plain <c>.musicxml</c>/<c>.xml</c> parses to a
    /// <c>score-partwise</c>/<c>score-timewise</c> root (DTD ignored, no
    /// external resolution). Throws <see cref="InvalidDataException"/> on any
    /// failure — callers refuse, never partially accept.
    /// </summary>
    public static void Validate(string leaf, byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (!IsSafeFileName(leaf))
            throw new InvalidDataException($"'{leaf}' is not a generated score file name.");
        if (bytes.Length == 0)
            throw new InvalidDataException($"The score file '{leaf}' is empty.");
        if (bytes.Length > MaxBytes)
            throw new InvalidDataException($"The score file '{leaf}' exceeds the 16 MiB limit.");

        var extension = ExtensionOf(leaf);
        switch (extension)
        {
            case ".gp3":
            case ".gp4":
            case ".gp5":
                ValidateGp3To5(leaf, bytes);
                return;
            case ".gpx":
                ValidateGpx(leaf, bytes);
                return;
            case ".gp":
                ValidateGpZip(leaf, bytes);
                return;
            case ".mxl":
                ValidateMxl(leaf, bytes);
                return;
            default: // .musicxml / .xml
                RequireXmlRoot(bytes, leaf, "score-partwise", "score-timewise");
                return;
        }
    }

    /// <summary>The canonical lowercase extension of a safe leaf.</summary>
    internal static string ExtensionOf(string leaf)
    {
        var dot = leaf.LastIndexOf('.');
        return dot < 0 ? string.Empty : leaf[dot..];
    }

    private static bool StartsWithAscii(byte[] bytes, string prefix) =>
        AsciiAt(bytes, 0, prefix);

    private static bool AsciiAt(byte[] bytes, int offset, string text)
    {
        if (bytes.Length - offset < text.Length)
            return false;
        for (var i = 0; i < text.Length; i++)
            if (bytes[offset + i] != (byte)text[i])
                return false;
        return true;
    }

    /// <summary>The member's leaf — the segment after the last
    /// <c>'/'</c>, matching alphaTab's <c>fileName</c> derivation; a
    /// trailing-slash directory placeholder reports its whole name.</summary>
    private static string ZipLeafName(string fullName)
    {
        var slash = fullName.LastIndexOf('/');
        return slash < 0 || slash == fullName.Length - 1
            ? fullName
            : fullName[(slash + 1)..];
    }

    /// <summary>GP3–5: the version string is a byte-length-prefixed Pascal
    /// string — <c>bytes[0]</c> is the declared length and
    /// <c>bytes[1..]</c> must begin with <c>FICHIER GUITAR PRO </c> exactly
    /// as alphaTab's <c>gpReadStringByteLength</c> check demands.</summary>
    private static void ValidateGp3To5(string leaf, byte[] bytes)
    {
        var declared = bytes[0];
        if (declared < GuitarProHeader.Length
            || bytes.Length < 1 + declared
            || !AsciiAt(bytes, 1, GuitarProHeader))
            throw new InvalidDataException(
                $"The score file '{leaf}' does not carry the Guitar Pro version signature.");
    }

    /// <summary>Guitar Pro 6 (<c>.gpx</c>): a <c>BCFS</c>/<c>BCFZ</c>
    /// signature. <c>BCFZ</c> names its decompressed length as a
    /// little-endian int32 at offset 4 — bounded above by our byte cap and
    /// below by the minimum the filesystem parser can ever resolve;
    /// <c>BCFS</c> holds the filesystem verbatim after the header.</summary>
    private static void ValidateGpx(string leaf, byte[] bytes)
    {
        if (bytes.Length < 8)
            throw new InvalidDataException(
                $"The score file '{leaf}' is too short to be a Guitar Pro 6 container.");
        if (StartsWithAscii(bytes, "BCFZ"))
        {
            var declared = System.Buffers.Binary.BinaryPrimitives
                .ReadInt32LittleEndian(bytes.AsSpan(4, 4));
            if (declared < BcfzPrefixBytes + GpxMinFilesystemBytes || declared > MaxBytes)
                throw new InvalidDataException(
                    $"The score file '{leaf}' declares an impossible expanded size.");
        }
        else if (StartsWithAscii(bytes, "BCFS"))
        {
            if (bytes.Length - 4 < GpxMinFilesystemBytes)
                throw new InvalidDataException(
                    $"The score file '{leaf}' is too short to hold a Guitar Pro 6 filesystem.");
        }
        else
        {
            throw new InvalidDataException(
                $"The score file '{leaf}' does not carry the BCFS/BCFZ signature.");
        }
    }

    /// <summary>GP7 (<c>.gp</c>): a bounded ZIP that must contain a readable
    /// <c>score.gpif</c> member whose root element is <c>GPIF</c>. alphaTab
    /// matches the member by its leaf name (e.g. <c>Content/score.gpif</c>),
    /// so this checks the last path segment the same way.</summary>
    private static void ValidateGpZip(string leaf, byte[] bytes)
    {
        using var zip = OpenBoundedZip(leaf, bytes);
        var gpif = zip.Entries.FirstOrDefault(e =>
            ZipLeafName(e.FullName).Equals("score.gpif", StringComparison.Ordinal));
        if (gpif is null)
            throw new InvalidDataException(
                $"The score file '{leaf}' has no score.gpif entry — not a Guitar Pro 7/8 file.");
        RequireXmlRoot(ReadEntry(gpif, MaxZipExpandedBytes, leaf), leaf, "GPIF");
    }

    /// <summary>Compressed MusicXML (<c>.mxl</c>): a bounded ZIP that must
    /// carry a well-formed <c>META-INF/container.xml</c> naming an inner
    /// rootfile; the rootfile must resolve inside the archive and parse to a
    /// MusicXML root element.</summary>
    private static void ValidateMxl(string leaf, byte[] bytes)
    {
        using var zip = OpenBoundedZip(leaf, bytes);
        var container = zip.Entries.FirstOrDefault(e =>
            e.FullName.Equals("META-INF/container.xml", StringComparison.Ordinal));
        if (container is null)
            throw new InvalidDataException(
                $"The score file '{leaf}' has no META-INF/container.xml — not a compressed MusicXML file.");

        var rootfilePath = ReadContainerRootfile(ReadEntry(container, MaxContainerXmlBytes, leaf), leaf);
        var rootfile = zip.Entries.FirstOrDefault(e =>
            e.FullName.Equals(rootfilePath, StringComparison.Ordinal));
        if (rootfile is null)
            throw new InvalidDataException(
                $"The score file '{leaf}' names rootfile '{rootfilePath}' that is not in the archive.");
        RequireXmlRoot(ReadEntry(rootfile, MaxZipExpandedBytes, leaf), leaf,
            "score-partwise", "score-timewise");
    }

    /// <summary>Opens a payload as a ZIP with entry-count and aggregate
    /// declared-size bounds, rejecting traversal-shaped member names.</summary>
    private static ZipArchive OpenBoundedZip(string leaf, byte[] bytes)
    {
        ZipArchive zip;
        try
        {
            zip = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException($"The score file '{leaf}' is not a readable ZIP: {ex.Message}", ex);
        }
        try
        {
            if (zip.Entries.Count > MaxZipEntries)
                throw new InvalidDataException(
                    $"The score file '{leaf}' has more than {MaxZipEntries} ZIP entries.");
            long declared = 0;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in zip.Entries)
            {
                CheckZipEntryName(entry.FullName, leaf);
                if (!seen.Add(entry.FullName.TrimEnd('/')))
                    throw new InvalidDataException(
                        $"The score file '{leaf}' repeats ZIP member '{entry.FullName}'.");
                declared += entry.Length;
                if (declared > MaxZipExpandedBytes)
                    throw new InvalidDataException(
                        $"The score file '{leaf}' expands past the {MaxZipExpandedBytes / (1024 * 1024)} MiB limit.");
            }
            return zip;
        }
        catch
        {
            zip.Dispose();
            throw;
        }
    }

    /// <summary>Flat-in-archive safety: no separators, escapes, device or
    /// traversal segments anywhere in a member name. A trailing-slash
    /// directory placeholder is legal but still validated — one slash is
    /// trimmed and the rest passes the same checks.</summary>
    private static void CheckZipEntryName(string fullName, string leaf)
    {
        var name = fullName.EndsWith('/') ? fullName[..^1] : fullName;
        if (name.Length == 0 || name.IndexOfAny(new[] { '\\', ':' }) >= 0 || name.StartsWith('/'))
            throw new InvalidDataException($"Illegal member '{fullName}' inside '{leaf}'.");
        foreach (var part in name.Split('/'))
        {
            if (part.Length == 0 || part is "." or "..")
                throw new InvalidDataException($"Illegal member '{fullName}' inside '{leaf}'.");
        }
    }

    /// <summary>Reads one ZIP member fully under a hard byte cap: the
    /// declared length must fit the cap AND the actual streamed bytes must
    /// match it exactly — a shorter or longer stream is a corrupt archive,
    /// not a payload.</summary>
    private static byte[] ReadEntry(ZipArchiveEntry entry, long limit, string leaf)
    {
        if (entry.Length > limit)
            throw new InvalidDataException(
                $"Member '{entry.FullName}' inside '{leaf}' exceeds the expanded limit.");
        using var source = entry.Open();
        using var memory = new MemoryStream(entry.Length <= int.MaxValue ? (int)entry.Length : 81920);
        var buffer = new byte[81920];
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            memory.Write(buffer, 0, read);
            if (memory.Length > limit)
                throw new InvalidDataException(
                    $"Member '{entry.FullName}' inside '{leaf}' inflated past the limit while reading.");
        }
        if (memory.Length != entry.Length)
            throw new InvalidDataException(
                $"Member '{entry.FullName}' inside '{leaf}' does not match its declared length.");
        return memory.ToArray();
    }

    /// <summary>The <c>rootfile full-path</c> of a MusicXML container —
    /// parsed as XML (no DTD, no external resolution); the returned path
    /// must be a safe relative path that can only resolve inside the ZIP.</summary>
    private static string ReadContainerRootfile(byte[] containerXml, string leaf)
    {
        string? rootfile = null;
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(containerXml, writable: false), SafeXmlSettings());
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "rootfile")
                    continue;
                rootfile = reader.GetAttribute("full-path");
                break;
            }
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException(
                $"The score file '{leaf}' has an unreadable META-INF/container.xml: {ex.Message}", ex);
        }
        if (string.IsNullOrWhiteSpace(rootfile)
            || rootfile.IndexOfAny(new[] { '\\', ':' }) >= 0 || rootfile.StartsWith('/')
            || rootfile.Split('/').Any(p => p.Length == 0 || p is "." or ".."))
            throw new InvalidDataException(
                $"The score file '{leaf}' names an unsafe container rootfile '{rootfile}'.");
        return rootfile;
    }

    /// <summary>Bounded, hardened XML parse to the first element, which must
    /// be one of <paramref name="allowedRoots"/>. The DTD is ignored (plain
    /// MusicXML ships a harmless DOCTYPE) and no external entity or resolver
    /// is ever consulted.</summary>
    private static void RequireXmlRoot(byte[] bytes, string leaf, params string[] allowedRoots)
    {
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(bytes, writable: false), SafeXmlSettings());
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element)
                    continue;
                foreach (var root in allowedRoots)
                    if (reader.LocalName == root)
                        return;
                throw new InvalidDataException(
                    $"The score file '{leaf}' has unexpected XML root '{reader.LocalName}'.");
            }
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException(
                $"The score file '{leaf}' is not readable XML: {ex.Message}", ex);
        }
        throw new InvalidDataException($"The score file '{leaf}' contains no XML element.");
    }

    private static XmlReaderSettings SafeXmlSettings() => new()
    {
        DtdProcessing = DtdProcessing.Ignore,
        XmlResolver = null,
        MaxCharactersInDocument = MaxXmlCharacters,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
    };
}
