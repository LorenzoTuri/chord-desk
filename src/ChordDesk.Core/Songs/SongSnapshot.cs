namespace ChordDesk.Core.Songs;

/// <summary>
/// A song as opened from the library: the document, its repository-relative
/// path, a content revision used for safe save/conflict checks, and — for
/// charts referencing PNG files — the image bytes for every valid relative
/// <c>{image: src="…"}</c> leaf name (missing or malformed files are
/// skipped, never fatal).
/// </summary>
public sealed record SongSnapshot(
    SongDocument Document,
    string RelativePath,
    string Revision,
    IReadOnlyDictionary<string, byte[]>? Images = null);
