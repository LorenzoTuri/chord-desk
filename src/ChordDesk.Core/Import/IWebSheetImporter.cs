namespace ChordDesk.Core.Import;

/// <summary>
/// Optional web import entry point. Implementations enforce host policy
/// before any fetch, return editable drafts or user-facing reasons, and
/// never write to the library — the editor owns the save.
/// </summary>
public interface IWebSheetImporter
{
    Task<ImportOutcome> ImportAsync(Uri uri, CancellationToken cancellationToken = default);
}
