namespace ChordDesk.Core.Library;

/// <summary>
/// The library changed underneath an open document: the expected revision or
/// identity no longer matches, or a create would clobber an existing file.
/// Callers should offer reload/discard or Save as New, never silently overwrite.
/// </summary>
public sealed class LibraryConflictException : Exception
{
    public LibraryConflictException(string message) : base(message)
    {
    }

    public LibraryConflictException(string message, string relativePath, string? expectedRevision, string? actualRevision)
        : base(message)
    {
        RelativePath = relativePath;
        ExpectedRevision = expectedRevision;
        ActualRevision = actualRevision;
    }

    public string? RelativePath { get; }

    public string? ExpectedRevision { get; }

    public string? ActualRevision { get; }
}
