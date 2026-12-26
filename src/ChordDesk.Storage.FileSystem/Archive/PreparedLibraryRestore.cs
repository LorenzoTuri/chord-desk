using ChordDesk.Core.Library;

namespace ChordDesk.Storage.FileSystem.Archive;

/// <summary>
/// A validated archive extracted to a sibling staging directory, ready to
/// swap in via <see cref="LibraryArchive.ApplyRestoreAsync"/>. Holds the
/// preview numbers the confirmation UI shows. Disposing without applying
/// deletes the staging directory; after a successful apply it is a no-op.
/// </summary>
public sealed class PreparedLibraryRestore : IPreparedLibraryRestore
{
    private readonly string _stagingLockPath;
    private bool _applied;

    internal PreparedLibraryRestore(
        string stagingDirectory,
        string stagingLockPath,
        int songCount,
        int setlistCount,
        IReadOnlyList<string> warnings)
    {
        StagingDirectory = stagingDirectory;
        _stagingLockPath = stagingLockPath;
        SongCount = songCount;
        SetlistCount = setlistCount;
        Warnings = warnings;
    }

    internal string StagingDirectory { get; }

    public int SongCount { get; }
    public int SetlistCount { get; }

    /// <summary>Non-fatal notes to show before confirming (e.g. setlists referencing songs the archive lacks).</summary>
    public IReadOnlyList<string> Warnings { get; }

    /// <summary>Called by ApplyRestoreAsync after the staging dir became the live root.</summary>
    internal void MarkApplied() => _applied = true;

    public void Dispose()
    {
        if (_applied)
            return;
        try
        {
            if (Directory.Exists(StagingDirectory))
                Directory.Delete(StagingDirectory, recursive: true);
        }
        catch (IOException) { }
        try
        {
            if (File.Exists(_stagingLockPath))
                File.Delete(_stagingLockPath);
        }
        catch (IOException) { }
    }
}
