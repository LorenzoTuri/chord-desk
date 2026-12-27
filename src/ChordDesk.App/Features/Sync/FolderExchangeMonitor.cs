using System.Diagnostics;
using ChordDesk.App.Features.Library;
using ChordDesk.Core.Sync;
using Microsoft.Maui.Dispatching;

namespace ChordDesk.App.Features.Sync;

/// <summary>
/// Foreground-only automatic checks for the shared-folder provider: while
/// the app window is in the foreground it previews the configured exchange
/// about once a minute, so the Sync page can report waiting items even
/// before it is opened. Every check is the same read-only preview the user
/// runs manually — copying still requires the reviewed Preview + Apply
/// flow, and no OS background task is ever scheduled.
/// </summary>
public sealed class FolderExchangeMonitor
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(30);

#if WINDOWS
    private const StringComparison PathComparison = StringComparison.OrdinalIgnoreCase;
#else
    private const StringComparison PathComparison = StringComparison.Ordinal;
#endif

    private readonly LibrarySession _session;
    private readonly SyncPreferences _settings;
    private IDispatcherTimer? _timer;
    private CancellationTokenSource? _check;
    private bool _cancelRequested;
    private bool _foreground;
    private bool _manualBusy;
    private bool _checkAgain;
    private string? _statusRoot;
    private string? _statusParent;

    public FolderExchangeMonitor(LibrarySession session, SyncPreferences settings)
    {
        _session = session;
        _settings = settings;
    }

    /// <summary>Raised on the UI thread when <see cref="Status"/> changes.</summary>
    public event Action? Changed;

    /// <summary>The last recorded check result — scoped to
    /// <see cref="_statusRoot"/>/<see cref="_statusParent"/>; read it
    /// through <see cref="StatusFor"/>.</summary>
    public string? Status { get; private set; }

    /// <summary>The status for one context only — a result computed for a
    /// different root or location is never reported as current.</summary>
    public string? StatusFor(string root, string? parent)
        => Status is not null
           && string.Equals(_statusRoot, root, PathComparison)
           && string.Equals(_statusParent, parent, PathComparison)
            ? Status
            : null;

    /// <summary>App lifecycle hook: the timer exists only while the window
    /// is in the foreground; backgrounding stops it and cancels any
    /// in-flight check.</summary>
    public void SetForeground(IDispatcher dispatcher, bool active)
    {
        if (active)
        {
            var transitioned = !_foreground;
            _foreground = true;
            if (_timer is null)
            {
                _timer = dispatcher.CreateTimer();
                _timer.Interval = CheckInterval;
                _timer.IsRepeating = true;
                _timer.Tick += (_, _) => RequestCheck();
            }
            if (!_timer.IsRunning)
                _timer.Start();
            if (transitioned)
            {
                // a resume while a previous cancel is still unwinding
                // re-runs once that check's finally drains the flag
                _checkAgain = true;
                TryPendingCheck();
            }
            return;
        }

        _foreground = false;
        _checkAgain = false;
        _timer?.Stop();
        CancelCheck();
    }

    /// <summary>Provider, library root or stored location changed: drop the
    /// old status and re-check under the new context when eligible. An
    /// in-flight check is cancelled and re-requested exactly once.</summary>
    public void ConfigurationChanged()
    {
        Status = null;
        _statusRoot = null;
        _statusParent = null;
        Changed?.Invoke();
        _checkAgain = true; // the live context changed — one recheck, even mid-busy
        CancelCheck();
        TryPendingCheck();
    }

    /// <summary>A manual preview/apply owns the pipeline — background
    /// checks must not interleave with the review the user is running.
    /// Releasing it drains a recheck that was requested mid-run.</summary>
    public void SetManualBusy(bool busy)
    {
        if (_manualBusy == busy)
            return;
        _manualBusy = busy;
        if (busy)
            CancelCheck(); // a pending _checkAgain survives — it belongs to a newer context
        else
            TryPendingCheck();
    }

    /// <summary>UI-dispatcher entry only (window lifecycle, timer tick,
    /// configuration change). Overlapping checks are refused.</summary>
    public void RequestCheck()
    {
        if (_check is not null || !_foreground || _manualBusy
            || _settings.Provider != SyncProvider.SharedFolder
            || !_session.IsReady)
            return;
        var root = _session.RootPath;
        var parent = _settings.GetFolder(root);
        if (string.IsNullOrEmpty(parent))
            return;
        var cts = new CancellationTokenSource(CheckTimeout);
        _cancelRequested = false;
        _check = cts;
        _ = CheckAsync(root, parent, cts);
    }

    /// <summary>Flags and cancels the in-flight check — <see cref="_check"/>
    /// stays set until the task's own finally, so no new check can queue
    /// behind it while it unwinds.</summary>
    private void CancelCheck()
    {
        if (_check is { } check && !_cancelRequested)
        {
            _cancelRequested = true;
            check.Cancel();
        }
    }

    /// <summary>Runs a recheck that was requested while one was in flight
    /// or a manual run held the pipeline — once, and only when a fresh
    /// check is actually allowed to start.</summary>
    private void TryPendingCheck()
    {
        if (!_checkAgain || !_foreground || _manualBusy || _check is not null)
            return;
        _checkAgain = false;
        RequestCheck();
    }

    private async Task CheckAsync(string root, string parent, CancellationTokenSource cts)
    {
        string? status = null;
        try
        {
            var plan = await _session.PreviewFolderExchangeAsync(parent, cts.Token);
            cts.Token.ThrowIfCancellationRequested(); // a late cancel must not publish
            var changes = plan.Entries.Count(e => e.Direction != FolderExchangeDirection.Conflict);
            var conflicts = plan.Entries.Count - changes;
            // the plan itself is dropped — only the counts survive
            status = changes == 0 && conflicts == 0
                ? "Automatic check: nothing new to exchange."
                : $"Automatic check: {changes} change(s) and {conflicts} conflict(s). Use Preview exchange to review.";
        }
        catch (OperationCanceledException)
        {
            // intentional cancels flag _cancelRequested first — only the
            // timeout still counts as a reportable outcome
            if (!_cancelRequested)
                status = "Automatic check timed out. You can try Preview exchange.";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException
            or UnauthorizedAccessException or InvalidOperationException
            or NotSupportedException or ArgumentException)
        {
            status = "Automatic check couldn't read the library or shared folder. Check the location, then try Preview exchange.";
        }
        catch (Exception ex)
        {
            // unexpected — keep it out of the status line, name only to log
            Debug.WriteLine(ex.GetType().Name);
            status = "Automatic check couldn't read the library or shared folder. Check the location, then try Preview exchange.";
        }
        finally
        {
            var intentionallyCancelled = _cancelRequested;
            if (ReferenceEquals(_check, cts))
                _check = null;
            _cancelRequested = false;
            cts.Dispose();

            // Record only while the result still describes the live context:
            // foreground, same provider/root/location, no manual run in
            // progress and no intentional cancel.
            if (!intentionallyCancelled && status is not null && _foreground && !_manualBusy
                && _session.IsReady
                && _settings.Provider == SyncProvider.SharedFolder
                && string.Equals(_session.RootPath, root, PathComparison)
                && string.Equals(_settings.GetFolder(root), parent, PathComparison))
            {
                Status = status;
                _statusRoot = root;
                _statusParent = parent;
                Changed?.Invoke();
            }

            TryPendingCheck();
        }
    }
}
