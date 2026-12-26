namespace ChordDesk.Core.Library;

/// <summary>Watches a storage instance for external changes and republishes scans.</summary>
public interface ILibraryChangeMonitor : IDisposable
{
    /// <summary>Raised with each freshly scanned immutable snapshot.</summary>
    event Action<LibrarySnapshot>? SnapshotPublished;

    /// <summary>Raised when a watch-triggered refresh failed.</summary>
    event Action<Exception>? RefreshFailed;

    /// <summary>Attach the underlying watchers.</summary>
    void Start();

    /// <summary>Ask for a debounced re-scan (app activation, resume).</summary>
    void RequestRefresh();
}
