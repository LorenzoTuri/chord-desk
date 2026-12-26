namespace ChordDesk.Core.Setlists;

/// <summary>One ordered performance list entry; repeats get distinct IDs.</summary>
public sealed record SetlistEntry(Guid Id, Guid SongId);

/// <summary>A named ordered setlist persisted as one JSON file.</summary>
public sealed record Setlist(Guid Id, string Name, IReadOnlyList<SetlistEntry> Entries)
{
    /// <summary>Opaque content revision supplied by the repository; not part of the on-disk setlist.</summary>
    public string? Revision { get; init; }
}
