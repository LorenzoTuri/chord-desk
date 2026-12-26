namespace ChordDesk.Core.Songs;

/// <summary>
/// How chord names are spelled in the reader. <see cref="Original"/> keeps
/// the source spelling (transpose still applies); <see cref="English"/> and
/// <see cref="Italian"/> additionally re-label the root and slash-bass note
/// names — chord qualities are never translated.
/// </summary>
public enum ChordNaming
{
    Original = 0,
    English = 1,
    Italian = 2,
}
