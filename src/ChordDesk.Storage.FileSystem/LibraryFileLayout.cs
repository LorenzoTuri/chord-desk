using ChordDesk.Core.Songs;
using ChordDesk.Core.Sync;

namespace ChordDesk.Storage.FileSystem;

/// <summary>On-disk names that define the library folder layout.</summary>
internal static class LibraryFileLayout
{
    public const string SongsDirectory = "Songs";
    public const string SetlistsDirectory = "Setlists";
    public const string TrashDirectory = "Trash";
    public const string SongExtension = ".cho";
    public const string SetlistExtension = ".json";
    public const string ImageExtension = ".png";
    public const string SongPattern = "*" + SongExtension;
    public const string SetlistPattern = "*" + SetlistExtension;
    public const string ImagePattern = "*" + ImageExtension;
    public const string MetadataPattern = "*" + SyncItemMetadataCodec.FileSuffix;
    public const string DeletionPattern = "*" + SongDeletionCodec.FileSuffix;
    public const string AudioPattern = "*" + SongAudioReference.Extension;
    /// <summary>Generated score companions — leaf names only; the shape
    /// check in <see cref="ChordDesk.Core.Songs.ScoreFileReference"/> decides
    /// whether one is real.</summary>
    public const string ScorePattern = "score-*";

    /// <summary>Name-shape detection only — codec/identity checks decide validity.</summary>
    public static bool IsMetadataName(string name) =>
        name.EndsWith(SyncItemMetadataCodec.FileSuffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Name-shape detection only — codec/identity checks decide validity.</summary>
    public static bool IsDeletionName(string name) =>
        name.EndsWith(SongDeletionCodec.FileSuffix, StringComparison.OrdinalIgnoreCase);
}
