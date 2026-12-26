namespace ChordDesk.Core.Songs;

/// <summary>Lookup failure with a user-facing reason (manual entry stays available).</summary>
public sealed class MetadataLookupException : Exception
{
    public MetadataLookupException(string message) : base(message) { }
    public MetadataLookupException(string message, Exception inner) : base(message, inner) { }
}
