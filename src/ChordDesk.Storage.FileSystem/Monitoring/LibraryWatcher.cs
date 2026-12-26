using ChordDesk.Core.Library;
using ChordDesk.Storage.FileSystem.Repositories;

namespace ChordDesk.Storage.FileSystem.Monitoring;

/// <summary>
/// Watches Songs/ and Setlists/ for external create/change/rename/delete and
/// publishes a fresh immutable snapshot per change burst.
///
/// FileSystemWatcher subscriptions are created on Windows only; everywhere
/// the public <see cref="RequestRefresh"/> seam is the same entry point used
/// by watcher events, buffer overflow, resume/activation, tests, and explicit
/// refreshes. Refreshes are serialized and debounced; a scan failure retries
/// with a small bounded backoff before surfacing through
/// <see cref="RefreshFailed"/>. Call <see cref="Rebind"/> after an archive
/// swap changes the watched directories.
/// </summary>
public sealed class LibraryWatcher : ILibraryChangeMonitor
{
    private static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(400);
    private const int MaxScanAttempts = 3;

    private readonly ILibraryRepository _repository;
    private readonly string _songsPath;
    private readonly string _setlistsPath;
    private readonly TimeSpan _debounce;
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private readonly object _scheduleLock = new();

    private CancellationTokenSource? _debounceCts;
    private FileSystemWatcher? _songsWatcher;
    private FileSystemWatcher? _setlistsWatcher;
    private int _pending;
    private bool _disposed;

    public LibraryWatcher(FileLibraryRepository repository, TimeSpan? debounce = null)
        : this(repository, repository.SongsPath, repository.SetlistsPath, debounce)
    {
    }

    public LibraryWatcher(ILibraryRepository repository, string songsPath, string setlistsPath, TimeSpan? debounce = null)
    {
        _repository = repository;
        _songsPath = songsPath;
        _setlistsPath = setlistsPath;
        _debounce = debounce ?? DefaultDebounce;
    }

    /// <summary>Raised with each freshly scanned immutable snapshot.</summary>
    public event Action<LibrarySnapshot>? SnapshotPublished;

    /// <summary>Raised when a refresh fails after all bounded retries.</summary>
    public event Action<Exception>? RefreshFailed;

    /// <summary>Begin watching. On non-Windows hosts only RequestRefresh() drives refreshes.</summary>
    public void Start() => Rebind();

    /// <summary>(Re)build the watcher subscriptions, e.g. after an archive restore swap.</summary>
    public void Rebind()
    {
        lock (_scheduleLock)
        {
            DisposeWatchers();
            if (!OperatingSystem.IsWindows())
                return;

            _songsWatcher = CreateWatcher(_songsPath, LibraryFileLayout.SongPattern);
            _setlistsWatcher = CreateWatcher(_setlistsPath, LibraryFileLayout.SetlistPattern);
        }
    }

    /// <summary>
    /// Queue a refresh. Calls inside the debounce window coalesce into one
    /// scan; calls made during a scan queue a follow-up scan.
    /// </summary>
    public void RequestRefresh()
    {
        if (_disposed)
            return;

        Interlocked.Increment(ref _pending);
        CancellationToken token;
        lock (_scheduleLock)
        {
            _debounceCts?.Cancel();
            _debounceCts = new CancellationTokenSource();
            token = _debounceCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_debounce, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return; // a newer request owns the timer
            }

            await DrainAsync().ConfigureAwait(false);
        });
    }

    private async Task DrainAsync()
    {
        await _scanGate.WaitAsync().ConfigureAwait(false);
        try
        {
            while (true)
            {
                Interlocked.Exchange(ref _pending, 0);
                var attempts = 0;
                while (true)
                {
                    try
                    {
                        var snapshot = await _repository.ScanAsync().ConfigureAwait(false);
                        SnapshotPublished?.Invoke(snapshot);
                        break;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        attempts++;
                        if (attempts >= MaxScanAttempts)
                        {
                            RefreshFailed?.Invoke(ex);
                            break;
                        }

                        await Task.Delay(TimeSpan.FromMilliseconds(200 * attempts)).ConfigureAwait(false);
                    }
                }

                if (Volatile.Read(ref _pending) == 0)
                    return;
            }
        }
        finally
        {
            _scanGate.Release();
        }
    }

    private FileSystemWatcher? CreateWatcher(string path, string filter)
    {
        if (!Directory.Exists(path))
            return null;

        var watcher = new FileSystemWatcher(path, filter)
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime,
            IncludeSubdirectories = false,
            EnableRaisingEvents = false,
        };
        watcher.Created += OnFsEvent;
        watcher.Changed += OnFsEvent;
        watcher.Deleted += OnFsEvent;
        watcher.Renamed += OnFsEvent;
        watcher.Error += OnFsError;
        watcher.EnableRaisingEvents = true;
        return watcher;
    }

    private void OnFsEvent(object sender, FileSystemEventArgs e) => RequestRefresh();

    private void OnFsError(object sender, ErrorEventArgs e) => RequestRefresh(); // overflow → reconcile via full scan

    private void DisposeWatchers()
    {
        foreach (var watcher in new[] { _songsWatcher, _setlistsWatcher })
        {
            if (watcher is null)
                continue;
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
        }

        _songsWatcher = null;
        _setlistsWatcher = null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        lock (_scheduleLock)
        {
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            DisposeWatchers();
        }
    }
}
