using ChordDesk.Core.Setlists;
using ChordDesk.Core.Songs;

namespace ChordDesk.Core.Library;

public enum LibraryIssueKind
{
    Unreadable,
    Invalid,
    MissingTitle,
    DuplicateId,
    DuplicateAlias,
    InvalidSetlist,
    ReparsePoint,
}

/// <summary>A file the library could not load cleanly, surfaced for repair.</summary>
public sealed record LibraryIssue(
    LibraryIssueKind Kind,
    string RelativePath,
    string Message);

/// <summary>One immutable view of the whole library at scan time.</summary>
public sealed record LibrarySnapshot(
    IReadOnlyList<SongSummary> Songs,
    IReadOnlyList<Setlist> Setlists,
    IReadOnlyList<LibraryIssue> Issues);
