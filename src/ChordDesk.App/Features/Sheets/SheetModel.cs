using ChordDesk.Core.Songs;

namespace ChordDesk.App.Features.Sheets;

/// <summary>A chord name anchored to the lyric fragment it sits above.</summary>
public sealed record SheetUnit(string? Chord, string Lyric);

/// <summary>
/// One rendered source line as a sequence of wrapping chord/lyric units.
/// Id is a stable block id used as a pagination anchor.
/// </summary>
/// <param name="Units">Chord/lyric units — notation lines keep the raw
/// source as a single unit instead.</param>
/// <param name="Id">Stable pagination anchor.</param>
/// <param name="ChordOnly">Aligned chord row with no lyrics.</param>
/// <param name="Comment">Comment directive line.</param>
/// <param name="Image">Resolved PNG for a relative image directive.</param>
/// <param name="Notation">Notation environment this line belongs to.</param>
/// <param name="Literal">Raw notation source preserved verbatim.</param>
/// <param name="GridBeats">Beat count from a grid <c>shape=</c> argument —
/// minimum width only, never truncates.</param>
/// <param name="CommentStyle"><c>"italic"</c> / <c>"box"</c> /
/// <c>"highlight"</c> for styled comments.</param>
/// <param name="ImageCaption">Optional caption on a relative image.</param>
public sealed record SheetLine(
    IReadOnlyList<SheetUnit> Units,
    string Id,
    bool ChordOnly = false,
    bool Comment = false,
    ChordProInlineImage? Image = null,
    ChordProNotationKind Notation = ChordProNotationKind.None,
    string? Literal = null,
    int GridBeats = 0,
    string? CommentStyle = null,
    string? ImageCaption = null);

public sealed record SheetSection(string Title, IReadOnlyList<SheetLine> Lines, string Id);

public sealed record SheetChart(string? Title, string? Artist, IReadOnlyList<SheetSection> Sections);
