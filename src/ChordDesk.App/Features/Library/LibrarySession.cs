using ChordDesk.Core.Import;
using ChordDesk.Core.Library;
using ChordDesk.Core.Setlists;
using ChordDesk.Core.Songs;
using ChordDesk.Core.Sync;

namespace ChordDesk.App.Features.Library;

/// <summary>
/// App-wide library session: owns the storage + change monitor, offloads
/// sync IO to a worker, publishes immutable snapshots, and reports
/// status/errors. Storage instances come from <see cref="ILibraryStorageFactory"/>
/// because the runtime root can switch. Root is the stored preference, else
/// the portable default beside the app; an explicit selection is stored only
/// after it opens successfully.
/// </summary>
public sealed class LibrarySession : IDisposable
{
    public const string RootPreferenceKey = "ChordDesk.LibraryRoot";

    /// <summary>
    /// Android-only library root key: the shared <see cref="RootPreferenceKey"/>
    /// is never read on Android (its values predate the opt-in shared-folder
    /// feature and must be ignored as stale).
    /// </summary>
    public const string AndroidRootPreferenceKey = "ChordDesk.AndroidLibraryRoot";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly IPreferences _preferences;
    private readonly ILibraryStorageFactory _storageFactory;
    private readonly IFolderLibraryExchange _folderExchange;
    private readonly IDriveLibraryExchange _driveExchange;
    private ILibraryStorage? _repo;
    private ILibraryChangeMonitor? _watcher;
    private bool _disposed;

    public LibrarySession(
        IPreferences preferences, ILibraryStorageFactory storageFactory,
        IFolderLibraryExchange folderExchange, IDriveLibraryExchange driveExchange)
    {
        _preferences = preferences;
        _storageFactory = storageFactory;
        _folderExchange = folderExchange;
        _driveExchange = driveExchange;
    }

    public LibrarySnapshot Snapshot { get; private set; } =
        new(Array.Empty<SongSummary>(), Array.Empty<Setlist>(), Array.Empty<LibraryIssue>());

    public string RootPath { get; private set; } = string.Empty;
    public bool IsReady { get; private set; }
    public string Status { get; private set; } = "Initializing…";
    public string? InitError { get; private set; }

    /// <summary>Raised after every snapshot/status change; handlers must InvokeAsync to the UI.</summary>
    public event Action? Changed;

#if ANDROID
    /// <summary>Android uses the app-private data path — BaseDirectory is inside the APK.</summary>
    public static string DefaultRoot => Path.Combine(FileSystem.AppDataDirectory, "Data");
#elif WINDOWS
    /// <summary>
    /// Installer builds drop a <c>chorddesk.installed</c> marker beside the
    /// exe: installed default root is the per-user LocalAppData library;
    /// portable builds (no marker) keep data beside the executable. A stored
    /// preference always wins — nothing is moved automatically.
    /// </summary>
    public static string DefaultRoot => File.Exists(Path.Combine(AppContext.BaseDirectory, "chorddesk.installed"))
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChordDesk", "Library")
        : Path.Combine(AppContext.BaseDirectory, "Data");
#else
    /// <summary>Portable default beside the executable.</summary>
    public static string DefaultRoot => Path.Combine(AppContext.BaseDirectory, "Data");
#endif

    public async Task InitializeAsync()
    {
#if ANDROID
        // Stored Android root: the opt-in shared folder the user picked, if
        // any. The app-private default remains the fallback — a revoked
        // All-files grant or a deleted folder must not strand the app.
        var stored = _preferences.Get(AndroidRootPreferenceKey, string.Empty);
        if (string.IsNullOrWhiteSpace(stored))
        {
            await OpenAsync(DefaultRoot);
            return;
        }
        if (!await OpenAsync(stored))
            await OpenAsync(DefaultRoot);
#else
        var root = _preferences.Get(RootPreferenceKey, string.Empty);
#if DEBUG
        // Dev-only escape hatch: CHORDDESK_DEV_LIBRARY_ROOT points a debug
        // build at a throwaway root so save-path smoke tests never touch the
        // user's real library or stored preference. Compiled out of Release.
        var injected = Environment.GetEnvironmentVariable("CHORDDESK_DEV_LIBRARY_ROOT");
        if (!string.IsNullOrWhiteSpace(injected))
            root = injected;
#endif
        if (string.IsNullOrWhiteSpace(root))
            root = DefaultRoot;
        await OpenAsync(root);
#endif
    }

    /// <summary>Open an explicitly chosen root; persisted only when it opens cleanly.</summary>
    public async Task<bool> ChangeRootAsync(string path)
    {
        var full = Path.GetFullPath(path);
        if (IsReady && string.Equals(full, RootPath, StringComparison.OrdinalIgnoreCase))
        {
            await RefreshAsync();
            return true;
        }

        // Initialize the new root BEFORE closing the current library, so a
        // failed switch never strands the app with no repository open.
        ILibraryStorage? repo = null;
        try
        {
            repo = _storageFactory.Create(full); // can reject out-of-boundary roots
            await Task.Run(repo.Initialize);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            repo?.Dispose();
            InitError = $"Cannot open library at {full}: {ex.Message}";
            Notify();
            return false;
        }

        // Narrow critical section: only the reference swap runs under the gate.
        var watcher = repo.CreateMonitor();
        await _gate.WaitAsync();
        try
        {
            CloseRepository();
            _repo = repo;
            RootPath = full;
            InitError = null;
            IsReady = true;
            Status = $"Library: {full}";

            // Scope publication to this repository instance: a snapshot drained
            // late from a previous root's watcher can never overwrite the new
            // library's state.
            var owner = repo;
            watcher.SnapshotPublished += s => PublishIfCurrent(owner, s);
            watcher.RefreshFailed += OnRefreshFailed;
            _watcher = watcher;
            watcher.Start();
        }
        finally
        {
            _gate.Release();
        }

#if ANDROID
        _preferences.Set(AndroidRootPreferenceKey, path);
#else
        _preferences.Set(RootPreferenceKey, path);
#endif
        await RefreshAsync();
        return true;
    }

    private async Task<bool> OpenAsync(string root)
    {
        var full = Path.GetFullPath(root);
        ILibraryStorage? repo = null;
        try
        {
            repo = _storageFactory.Create(full); // can reject out-of-boundary roots
            await Task.Run(repo.Initialize);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            repo?.Dispose();
            IsReady = false;
            InitError = $"Cannot open library at {full}: {ex.Message}";
            Status = InitError;
            RootPath = full;
            Notify();
            return false;
        }

        _repo = repo;
        RootPath = full;
        InitError = null;
        IsReady = true;
        Status = $"Library: {full}";

        var owner = repo;
        var watcher = repo.CreateMonitor();
        watcher.SnapshotPublished += s => PublishIfCurrent(owner, s);
        watcher.RefreshFailed += OnRefreshFailed;
        _watcher = watcher;
        watcher.Start();

        await RefreshAsync();
        return true;
    }

    /// <summary>Re-scan now (activation/resume/manual refresh all land here).</summary>
    public async Task RefreshAsync()
    {
        var repo = _repo;
        if (repo is null || _disposed)
            return;
        try
        {
            var snapshot = await Task.Run(() => repo.ScanAsync());
            PublishIfCurrent(repo, snapshot);
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_repo, repo))
            {
                Status = $"Refresh failed: {ex.Message}";
                Notify();
            }
        }
    }

    /// <summary>Trigger the debounced watcher refresh (app activation, resume).</summary>
    public void NotifyPossiblyChanged() => _watcher?.RequestRefresh();

    public Task<SongSnapshot?> OpenSongAsync(Guid id)
    {
        var repo = _repo;
        return repo is null
            ? Task.FromResult<SongSnapshot?>(null)
            : Task.Run(() => repo.OpenSongAsync(id));
    }

    public Task<SongSnapshot> SaveSongAsync(
        SongDocument document,
        SongSnapshot? expected,
        IReadOnlyDictionary<string, byte[]>? attachments = null,
        SyncItemMetadata? initialMetadata = null) =>
        MutateAsync(repo => repo.SaveSongAsync(
            document, expected, attachments: attachments, initialMetadata: initialMetadata));

    public Task DeleteSongAsync(SongSnapshot expected) =>
        MutateAsync(repo => repo.DeleteSongAsync(expected));

    /// <summary>Opens a read-only stream for a referenced audio attachment —
    /// null when closed, missing or unreferenced. The caller owns the
    /// returned stream.</summary>
    public Task<Stream?> OpenSongAudioAsync(Guid songId, string fileName)
    {
        var repo = _repo;
        return repo is null
            ? Task.FromResult<Stream?>(null)
            : Task.Run(() => repo.OpenSongAudioAsync(songId, fileName));
    }

    /// <summary>Returns the bounded, validated bytes of the score companion
    /// the CURRENT chart references — null when closed, absent or
    /// unprovable.</summary>
    public Task<byte[]?> OpenSongScoreAsync(Guid songId, CancellationToken cancellationToken = default)
    {
        var repo = _repo;
        return repo is null
            ? Task.FromResult<byte[]?>(null)
            : Task.Run(() => repo.OpenSongScoreAsync(songId, cancellationToken), cancellationToken);
    }

    /// <summary>Saves a setlist. Pass the loaded setlist's
    /// <see cref="Setlist.Revision"/> for an optimistic update; null is a
    /// create-only write. Returns the setlist carrying its new revision.</summary>
    public Task<Setlist> SaveSetlistAsync(Setlist setlist) =>
        MutateAsync(repo => repo.SaveSetlistAsync(setlist));

    /// <summary>Deletes a setlist — requires the revision the caller loaded,
    /// so a stale editor can't delete a file that changed outside.</summary>
    public Task DeleteSetlistAsync(Setlist expected) =>
        MutateAsync(repo => repo.DeleteSetlistAsync(expected));

    // ---- archive transfer -------------------------------------------------

    /// <summary>
    /// Stage a complete library export to a temp zip. The caller feeds the
    /// file to the save picker and deletes it afterwards — the archive is
    /// fully written before any picker is shown.
    /// </summary>
    public async Task<string> ExportArchiveAsync()
    {
        var repo = _repo ?? throw new InvalidOperationException("The library is not open.");
        var temp = Path.Combine(Path.GetTempPath(), $"chorddesk-export-{Guid.NewGuid():N}.zip");
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await repo.ExportArchiveAsync(stream);
            return temp;
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { }
            throw;
        }
    }

    /// <summary>Extract + validate an archive to a staging sibling; returns the preview for confirmation.</summary>
    public Task<IPreparedLibraryRestore> PrepareRestoreAsync(Stream archive)
    {
        var repo = _repo ?? throw new InvalidOperationException("The library is not open.");
        return repo.PrepareRestoreAsync(archive);
    }

    /// <summary>
    /// Swap in a prepared archive under the session gate: monitor torn down
    /// and rebound, snapshot invalidated, then a fresh scan is published.
    /// The old library stays beside the root as a rollback.
    /// </summary>
    public async Task ApplyRestoreAsync(IPreparedLibraryRestore prepared)
    {
        var repo = _repo ?? throw new InvalidOperationException("The library is not open.");
        await _gate.WaitAsync();
        try
        {
            _watcher?.Dispose();
            _watcher = null;

            await repo.ApplyRestoreAsync(prepared);

            Snapshot = new LibrarySnapshot(
                Array.Empty<SongSummary>(), Array.Empty<Setlist>(), Array.Empty<LibraryIssue>());

            var watcher = repo.CreateMonitor();
            var owner = repo;
            watcher.SnapshotPublished += s => PublishIfCurrent(owner, s);
            watcher.RefreshFailed += OnRefreshFailed;
            _watcher = watcher;
            watcher.Start();
        }
        finally
        {
            _gate.Release();
        }

        await RefreshAsync();
    }

    // ---- import save -----------------------------------------------------

#if WINDOWS
    private const StringComparison RootComparison = StringComparison.OrdinalIgnoreCase;
#else
    private const StringComparison RootComparison = StringComparison.Ordinal;
#endif

    /// <summary>
    /// Create-only batch save for staged import drafts under the session
    /// gate, off the UI thread. A wrong root is refused before the gate so
    /// nothing — not even a refresh — runs for a foreign batch. Inside,
    /// each draft saves with <c>expected: null</c> (fresh GUID name,
    /// never clobbers); its imported sidecar, when present, is created
    /// beside the new chart. The first failure stops the batch and returns
    /// the IDs already saved plus an authored reason. The library
    /// refreshes once afterwards even on a partial run.
    /// </summary>
    public async Task<ImportedSongSaveResult> SaveImportedSongsAsync(
        string expectedRoot, IReadOnlyList<ImportDraft> drafts,
        CancellationToken cancellationToken = default)
    {
        if (!IsReady || !RootMatches(expectedRoot))
            return new ImportedSongSaveResult(Array.Empty<Guid>(),
                "The library changed since these charts were chosen — stage them again.");
        try
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                var repo = _repo;
                if (repo is null || !IsReady || !RootMatches(expectedRoot))
                    return new ImportedSongSaveResult(Array.Empty<Guid>(),
                        "The library changed since these charts were chosen — stage them again.");
                return await Task.Run(async () =>
                {
                    var saved = new List<Guid>();
                    string? failure = null;
                    foreach (var draft in drafts)
                    {
                        var document = draft.Document;
                        try
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            await repo.SaveSongAsync(document, expected: null, cancellationToken: cancellationToken,
                                initialMetadata: draft.SongMetadataSidecar);
                            saved.Add(document.Id);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            // partial saves are real — report them rather than
                            // leaving the caller to re-save duplicates blindly
                            failure = "Save cancelled. Any charts already saved were kept.";
                            break;
                        }
                        catch (Exception ex) when (ex is IOException or InvalidDataException
                            or InvalidOperationException or UnauthorizedAccessException or ArgumentException
                            or LibraryConflictException or NotSupportedException)
                        {
                            failure = $"Stopped before saving \"{document.Metadata.Title ?? "(untitled)"}\". Check that the library is writable and try the remaining charts again.";
                            break; // earlier saves stay saved; the rest are retried by the user
                        }
                    }
                    return new ImportedSongSaveResult(saved, failure);
                }, cancellationToken);
            }
            finally
            {
                _gate.Release();
            }
        }
        finally
        {
            await RefreshAsync(); // never replaces the original exception — it propagates above
        }
    }

    private bool RootMatches(string root)
        => IsReady
           && !string.IsNullOrWhiteSpace(root)
           && string.Equals(RootPath, Path.GetFullPath(root), RootComparison);

    // ---- folder exchange --------------------------------------------------

    /// <summary>
    /// Side-effect-free preview of an add-only exchange with the managed
    /// "ChordDesk Sync" folder inside a chosen parent. The session gate pins
    /// the active repository for the whole call, so a root switch can never
    /// interleave mid-inventory.
    /// </summary>
    public async Task<IFolderExchangePreview> PreviewFolderExchangeAsync(
        string selectedParent, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var repo = _repo ?? throw new InvalidOperationException("The library is not open.");
            return await _folderExchange.PreviewFolderExchangeAsync(repo, selectedParent, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Applies a previewed exchange under the session gate — the preview's
    /// owner identity keeps it bound to the active repository — then
    /// refreshes the snapshot. The refresh runs even when the exchange fails
    /// partway: partial additions are real files the scan must see.
    /// </summary>
    public async Task<int> ApplyFolderExchangeAsync(
        IFolderExchangePreview preview, CancellationToken cancellationToken = default)
    {
        try
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                var repo = _repo ?? throw new InvalidOperationException("The library is not open.");
                return await _folderExchange.ApplyFolderExchangeAsync(repo, preview, cancellationToken);
            }
            finally
            {
                _gate.Release();
            }
        }
        finally
        {
            await RefreshAsync(); // never replaces the original exception — it propagates above
        }
    }

    // ---- Drive archive exchange -------------------------------------------

    /// <summary>
    /// Downloads the accessible <c>ChordDesk.zip</c> into private app-data
    /// scratch and freezes the reviewed plan — under the session gate so a
    /// root switch can never interleave, and only when the active root still
    /// matches the one the caller saw. The returned handle owns the
    /// workspace until disposed.
    /// </summary>
    public async Task<IDriveExchangePreview> PreviewDriveExchangeAsync(
        string expectedRoot, CancellationToken cancellationToken = default)
    {
        if (!RootMatches(expectedRoot))
            throw new InvalidOperationException(
                "The library changed since the panel was opened — run Preview exchange again.");
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var repo = _repo ?? throw new InvalidOperationException("The library is not open.");
            if (!RootMatches(expectedRoot))
                throw new InvalidOperationException(
                    "The library changed while the preview was prepared — run Preview exchange again.");
            return await _driveExchange.PreviewAsync(
                repo, FileSystem.AppDataDirectory, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Applies a reviewed Drive exchange under the session gate — the
    /// preview's owner binding keeps it tied to the active repository —
    /// then refreshes the snapshot even on a partial run: additions already
    /// made are real files the scan must see.
    /// </summary>
    public async Task<DriveExchangeResult> ApplyDriveExchangeAsync(
        string expectedRoot, IDriveExchangePreview preview, CancellationToken cancellationToken = default)
    {
        if (!RootMatches(expectedRoot))
            throw new InvalidOperationException(
                "The library changed since the preview — run Preview exchange again.");
        try
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                var repo = _repo ?? throw new InvalidOperationException("The library is not open.");
                if (!RootMatches(expectedRoot))
                    throw new InvalidOperationException(
                        "The library changed since the preview — run Preview exchange again.");
                return await _driveExchange.ApplyAsync(repo, preview, cancellationToken);
            }
            finally
            {
                _gate.Release();
            }
        }
        finally
        {
            await RefreshAsync(); // never replaces the original exception — it propagates above
        }
    }

    private async Task<T> MutateAsync<T>(Func<ILibraryRepository, Task<T>> op)
    {
        var repo = _repo ?? throw new InvalidOperationException("The library is not open.");
        var result = await Task.Run(() => op(repo));
        if (ReferenceEquals(_repo, repo))
            await RefreshAsync();
        return result;
    }

    private async Task MutateAsync(Func<ILibraryRepository, Task> op)
    {
        var repo = _repo ?? throw new InvalidOperationException("The library is not open.");
        await Task.Run(() => op(repo));
        if (ReferenceEquals(_repo, repo))
            await RefreshAsync();
    }

    private void PublishIfCurrent(ILibraryStorage owner, LibrarySnapshot snapshot)
    {
        if (ReferenceEquals(_repo, owner))
            Publish(snapshot, null);
    }

    private void OnRefreshFailed(Exception ex)
    {
        Status = $"Library watch refresh failed: {ex.Message}";
        Notify();
    }

    private void Publish(LibrarySnapshot snapshot, string? status)
    {
        Snapshot = snapshot;
        if (status is not null)
            Status = status;
        else if (IsReady)
            Status = snapshot.Issues.Count > 0
                ? $"Library: {RootPath} — {snapshot.Issues.Count} item(s) need attention"
                : $"Library: {RootPath}";
        Notify();
    }

    private void Notify()
    {
        if (!_disposed)
            Changed?.Invoke();
    }

    private void CloseRepository()
    {
        _watcher?.Dispose();
        _watcher = null;
        _repo?.Dispose();
        _repo = null;
    }

    public void Dispose()
    {
        _disposed = true;
        CloseRepository();
        _gate.Dispose();
    }
}

/// <summary>
/// Result of a create-only import batch: the document IDs that actually
/// saved plus an authored reason when the batch stopped early — partial
/// saves are real and stay saved.
/// </summary>
public sealed record ImportedSongSaveResult(IReadOnlyList<Guid> SavedIds, string? Failure);
