namespace ChordDesk.Core.Library;

/// <summary>
/// One opened library root: the repository contract plus the lifecycle and
/// archive operations that only make sense on a concrete storage instance.
/// The runtime root can switch, so instances come from
/// <see cref="ILibraryStorageFactory"/> — never a DI singleton.
/// </summary>
public interface ILibraryStorage : ILibraryRepository, IDisposable
{
    /// <summary>Create the root layout and take the instance lock.</summary>
    void Initialize();

    /// <summary>A change monitor bound to this storage instance.</summary>
    ILibraryChangeMonitor CreateMonitor();

    /// <summary>Write the complete library as an archive to <paramref name="destination"/>.</summary>
    Task ExportArchiveAsync(Stream destination, CancellationToken cancellationToken = default);

    /// <summary>Extract + validate an archive to a staging sibling; returns the preview.</summary>
    Task<IPreparedLibraryRestore> PrepareRestoreAsync(Stream archive, CancellationToken cancellationToken = default);

    /// <summary>Swap in a prepared archive; the old library stays beside the root as rollback.</summary>
    Task ApplyRestoreAsync(IPreparedLibraryRestore prepared, CancellationToken cancellationToken = default);
}
