using ChordDesk.Core.Songs;

namespace ChordDesk.App.Features.Printing;

/// <summary>
/// Immutable snapshot of what the print view renders: the chart exactly as
/// loaded in the reader plus the reader's temporary display settings. Captured
/// once when entering /print so later reader or library changes can't alter
/// the output. Transpose/CapoOverride apply only when the user ticks
/// "Include current transpose/capo" on the print view. ReturnPath is the
/// internally constructed reader URL (chart + setlist/entry query) the print
/// view's Back link restores.
/// </summary>
public sealed record PrintRequest(SongSnapshot Song, int Transpose, int? CapoOverride, bool PreferFlats, string? ReturnPath);
