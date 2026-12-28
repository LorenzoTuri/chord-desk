using System.Net;
using ChordDesk.App.Features.Sync;
using ChordDesk.Core.Library;
using ChordDesk.Core.Sync;
using ChordDesk.Sync.GoogleDrive.Authentication;

namespace ChordDesk.App.Native.Sync;

/// <summary>
/// "Google Drive" panel: no folder picking or linking — the app searches the
/// one <c>ChordDesk.zip</c> it can access under the signed-in account,
/// downloads it into private scratch on "Preview exchange", shows the
/// reviewed add-only plan, and applies it — including uploading the merged
/// ZIP — only after an explicit confirmation. The preview handle owns the
/// download workspace until it is applied, superseded, cancelled, or the
/// panel unloads.
/// </summary>
internal sealed class GoogleDriveConnectionView : ContentView
{
    private static readonly Thickness ButtonMargin = new(0, 0, 6, 6);

#if WINDOWS
    private const StringComparison PathComparison = StringComparison.OrdinalIgnoreCase;
#else
    private const StringComparison PathComparison = StringComparison.Ordinal;
#endif

    private readonly NativeWorkspaceFeatures _f;
    private readonly Page _dialogOwner;
    private readonly Label _status = new() { FontSize = 13, LineBreakMode = LineBreakMode.WordWrap };
    private readonly VerticalStackLayout _entries = new() { Spacing = 4 };
    private readonly Button _preview = new() { Text = "Preview exchange", Margin = ButtonMargin };
    private readonly Button _apply = new() { Text = "Apply reviewed changes", IsEnabled = false, Margin = ButtonMargin };
    private readonly Button _cancel = new() { Text = "Cancel", IsVisible = false, Margin = ButtonMargin };

    private string? _contextRoot; // library root this panel last agreed to act on
    private IDriveExchangePreview? _plan;
    private string? _planRoot;
    private bool _busy;
    private bool _pendingClear; // unload while busy — dispose the workspace once the run ends
    private CancellationTokenSource? _cts;
    private bool _events;

    public GoogleDriveConnectionView(NativeWorkspaceFeatures features, Page dialogOwner)
    {
        _f = features;
        _dialogOwner = dialogOwner;
        _preview.Clicked += async (_, _) => await RunAsync(PreviewAsync);
        _apply.Clicked += async (_, _) => await RunAsync(ApplyAsync);
        _cancel.Clicked += (_, _) => _cts?.Cancel();
        Loaded += (_, _) => Attach();
        Unloaded += (_, _) => Detach();

        Content = new VerticalStackLayout
        {
            Spacing = 6,
            Children =
            {
                new Label { Text = "Google Drive", FontAttributes = FontAttributes.Bold },
                new Label
                {
                    Text = "Searches the files ChordDesk can access for ChordDesk.zip and exchanges songs and setlists add-only — missing items travel in either direction and conflicting copies are left alone. No song or setlist copy is replaced or deleted; the upload writes a new revision of the same file. If no ZIP is accessible, applying a reviewed preview creates one in My Drive.",
                    FontSize = 12,
                    Opacity = 0.6,
                },
                new FlexLayout
                {
                    Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap,
                    Children = { _preview, _apply, _cancel },
                },
                _entries,
                _status,
            },
        };
    }

    /// <summary>True while a preview/apply runs — the provider selector keys
    /// off this so the user can't switch providers mid-run.</summary>
    public bool IsBusy => _busy;

    public event Action? BusyChanged;

    private void Attach()
    {
        if (_events)
            return;
        _events = true;
        _f.Session.Changed += OnContextChanged;
        RefreshContext();
    }

    private void Detach()
    {
        if (!_events)
            return;
        _events = false;
        _f.Session.Changed -= OnContextChanged;
        _cts?.Cancel();
        // Never dispose the workspace under a live apply — defer it to the
        // moment the busy run finishes instead.
        if (!_busy)
            ClearPlan();
        else
            _pendingClear = true;
    }

    // session watcher events can fire off the UI thread — always marshal
    private void OnContextChanged() => Dispatcher.Dispatch(RefreshContext);

    /// <summary>A changed root or provider retires any live preview — its
    /// workspace is disposed so stale scratch never survives a switch. While
    /// a run is busy the disposal defers to its unwind (never under it); a
    /// held reviewed plan also cancels the run, but a preview already in
    /// flight for a context is left to finish — its stale result guard drops
    /// it anyway.</summary>
    private void RefreshContext()
    {
        var root = _f.Session.IsReady ? _f.Session.RootPath : null;
        if (!string.Equals(_contextRoot, root, PathComparison)
            || _f.SyncSettings.Provider != SyncProvider.GoogleDrive)
        {
            _contextRoot = root;
            if (_busy)
            {
                if (_plan is not null)
                    _cts?.Cancel();
                _pendingClear = true;
            }
            else
            {
                ClearPlan();
            }
            _status.Text = string.Empty; // the last status described the old context
        }
        UpdateButtons();
    }

    /// <summary>The context a long-running action started under — after any
    /// await the root and provider must still match for the result to count.</summary>
    private bool ContextCurrent(string? root)
        => _f.Session.IsReady
           && _f.SyncSettings.Provider == SyncProvider.GoogleDrive
           && string.Equals(_f.Session.RootPath, root, PathComparison);

    private void Show(string text) => _status.Text = text;

    private void ClearPlan()
    {
        _plan?.Dispose(); // deletes the private download workspace
        _plan = null;
        _planRoot = null;
        _pendingClear = false;
        _entries.Children.Clear();
    }

    private void UpdateButtons()
    {
        var ready = !_busy && _f.Session.IsReady
            && _f.SyncSettings.Provider == SyncProvider.GoogleDrive;
        _preview.IsEnabled = ready;
        _apply.IsEnabled = ready && _plan is { } plan
            && plan.Entries.Any(e => e.Direction != FolderExchangeDirection.Conflict)
            && string.Equals(_planRoot, _contextRoot, PathComparison);
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (_busy)
            return;
        _busy = true;
        BusyChanged?.Invoke();
        UpdateButtons();
        _cancel.IsVisible = true;
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        _cts = cts;
        try
        {
            await action(cts.Token);
        }
        catch (OperationCanceledException)
        {
            Show(cts.IsCancellationRequested
                ? "Request cancelled or timed out — run Preview exchange again."
                : "Google sign-in was cancelled or did not complete.");
        }
        // Authored guidance and stale/unsafe exchange refusals may display —
        // provider internals never do.
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException
            or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or LibraryConflictException or DriveConnectionSetupException)
        {
            Show(ex.Message);
        }
        // 401 means the grant itself was rejected — the session cache drops
        // it and any shown plan is stale.
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            ClearPlan();
            Show("Google rejected this session — run Preview exchange again to sign in.");
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
        {
            Show("Google rejected the request. Confirm the Drive API is enabled in the Google Cloud project, your account is listed as a test user on the OAuth consent screen, and this app is registered as the desktop/Android OAuth client.");
        }
        catch (HttpRequestException)
        {
            Show("Could not reach Google Drive — check the internet connection and run Preview exchange again.");
        }
        finally
        {
            _cts = null;
            _busy = false;
            _cancel.IsVisible = false;
            if (_pendingClear)
                ClearPlan(); // unload arrived mid-run — the workspace goes now
            RefreshContext();
            BusyChanged?.Invoke();
        }
    }

    /// <summary>Downloads + unpacks the remote ZIP and freezes the plan.
    /// Any earlier preview's workspace is disposed BEFORE the fresh
    /// download starts.</summary>
    private async Task PreviewAsync(CancellationToken cancellationToken)
    {
        RefreshContext();
        if (!_f.Session.IsReady || _f.SyncSettings.Provider != SyncProvider.GoogleDrive)
            return;
        var root = _f.Session.RootPath;
        ClearPlan(); // superseded previews release their workspace first

        var plan = await _f.Session.PreviewDriveExchangeAsync(root, cancellationToken);
        if (!_events || cancellationToken.IsCancellationRequested || !ContextCurrent(root))
        {
            plan.Dispose(); // detached, cancelled, or stale context — never keep it
            if (_events && !cancellationToken.IsCancellationRequested)
                Show("The library changed while previewing — run Preview exchange again.");
            return;
        }
        _plan = plan;
        _planRoot = root;
        RenderPlan(plan);

        var toDrive = plan.Entries.Count(e => e.Direction
            is FolderExchangeDirection.ToSharedFolder
            or FolderExchangeDirection.DeleteOnSharedFolder
            or FolderExchangeDirection.RecordDeletionOnSharedFolder);
        var adds = plan.Entries.Count(e => e.Direction != FolderExchangeDirection.Conflict);
        var conflicts = plan.Entries.Count(e => e.Direction == FolderExchangeDirection.Conflict);
        // "applying creates it" only shows when the plan would actually upload
        var remote = plan.ArchiveExists
            ? "Found ChordDesk.zip on Drive"
            : toDrive > 0
                ? "No ChordDesk.zip is accessible — applying creates it in My Drive"
                : "No ChordDesk.zip is accessible";
        var account = string.IsNullOrWhiteSpace(plan.AccountDisplayName)
            ? ""
            : $" ({plan.AccountDisplayName})";
        Show(adds == 0 && conflicts == 0
            ? $"{remote}{account} — nothing new to exchange."
            : $"{remote}{account} — {adds} item(s) to add, {conflicts} conflict(s) kept as-is.");
    }

    private void RenderPlan(IDriveExchangePreview plan)
    {
        _entries.Children.Clear();
        var markers = new List<string>();
        foreach (var entry in plan.Entries)
        {
            var kind = entry.Direction switch
            {
                FolderExchangeDirection.ToSharedFolder => "SEND TO DRIVE",
                FolderExchangeDirection.ToDevice => "ADD TO DEVICE",
                FolderExchangeDirection.DeleteOnSharedFolder => "REMOVE FROM DRIVE",
                FolderExchangeDirection.DeleteOnDevice => "REMOVE FROM DEVICE",
                FolderExchangeDirection.RecordDeletionOnSharedFolder => "SEND DELETION TO DRIVE",
                FolderExchangeDirection.RecordDeletionOnDevice => "RECORD DELETION ON DEVICE",
                _ => "CONFLICT",
            };
            var text = $"{kind} — {entry.Name}"
                + (entry.Warning is { } warning ? $" ({warning})" : "");
            if (entry.Direction is FolderExchangeDirection.RecordDeletionOnSharedFolder
                or FolderExchangeDirection.RecordDeletionOnDevice)
            {
                markers.Add(text); // bookkeeping only — grouped at the bottom
                continue;
            }
            _entries.Children.Add(new Label
            {
                Text = text,
                FontSize = 13,
                LineBreakMode = LineBreakMode.WordWrap,
                FontAttributes = entry.Direction == FolderExchangeDirection.Conflict
                    ? FontAttributes.Italic
                    : FontAttributes.None,
            });
        }
        DeletionRecordPreview.Append(_entries, markers);
    }

    private async Task ApplyAsync(CancellationToken cancellationToken)
    {
        RefreshContext();
        var plan = _plan;
        if (plan is null)
            return;
        if (!ContextCurrent(_planRoot))
        {
            ClearPlan();
            Show("The library changed since the preview — run Preview exchange again.");
            return;
        }

        var toDrive = plan.Entries.Count(e => e.Direction
            is FolderExchangeDirection.ToSharedFolder
            or FolderExchangeDirection.DeleteOnSharedFolder
            or FolderExchangeDirection.RecordDeletionOnSharedFolder);
        var toDevice = plan.Entries.Count(e => e.Direction
            is FolderExchangeDirection.ToDevice
            or FolderExchangeDirection.DeleteOnDevice
            or FolderExchangeDirection.RecordDeletionOnDevice);
        var delDevice = plan.Entries.Count(e => e.Direction == FolderExchangeDirection.DeleteOnDevice);
        var conflicts = plan.Entries.Count(e => e.Direction == FolderExchangeDirection.Conflict);
        var confirmed = await _dialogOwner.DisplayAlertAsync(
            "Apply Drive exchange?",
            $"Apply {toDevice} change(s) to this device"
            + (delDevice > 0 ? $" — {delDevice} outdated copy(ies) move to Trash with their exclusive attachments (shared files stay)" : "") + "."
            + (toDrive > 0
                ? plan.ArchiveExists
                    ? $" Upload the merged ChordDesk.zip with {toDrive} change(s) — including deletions — as a new revision of the same Drive file."
                    : $" Create ChordDesk.zip in My Drive with {toDrive} change(s)."
                : "")
            + (conflicts > 0 ? $" {conflicts} conflict(s) stay untouched on both sides." : "")
            + " Nothing is overwritten; removals land in Trash, never a permanent delete.",
            "Apply", "Cancel");
        if (!confirmed)
            return;
        cancellationToken.ThrowIfCancellationRequested();
        if (!ContextCurrent(_planRoot))
        {
            ClearPlan();
            Show("The library changed — run Preview exchange again.");
            return;
        }

        try
        {
            var result = await _f.Session.ApplyDriveExchangeAsync(_planRoot!, plan, cancellationToken);
            // Directional counts come from the reviewed plan — the result's
            // total counts both directions of the staged merge.
            if (result.Uploaded)
                Show($"Applied {toDevice} change(s) to this device; sent {toDrive} change(s) to Drive.");
            else if (result.UploadWarning is { } warning)
                Show(warning); // provider text already says what landed locally
            else
                Show($"Applied {toDevice} change(s) to this device.");
        }
        finally
        {
            ClearPlan(); // applied or failed, the plan — and its workspace — is stale
        }
    }
}
