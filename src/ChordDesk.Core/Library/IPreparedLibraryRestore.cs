namespace ChordDesk.Core.Library;

/// <summary>
/// A validated archive staged by a storage provider, ready to apply. The
/// preview counts feed the confirmation UI; disposing without applying
/// cleans up the staging. Providers only accept handles they prepared.
/// </summary>
public interface IPreparedLibraryRestore : IDisposable
{
    int SongCount { get; }

    int SetlistCount { get; }

    IReadOnlyList<string> Warnings { get; }
}
