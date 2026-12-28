using ChordDesk.App.Features.Sync;
using ChordDesk.Core.Sync;

namespace ChordDesk.App.Native.Sync;

/// <summary>
/// "Shared folder" panel: the native folder picker chooses the parent of
/// the managed "ChordDesk Sync" folder (stored per library root),
/// "Preview exchange" renders the read-only plan, and "Apply reviewed
/// changes" runs it only after an explicit confirmation. A separate line
/// shows the foreground automatic check; it never copies anything itself.
/// </summary>
internal sealed class FolderExchangeView : ContentView
{
    private static readonly Thickness ButtonMargin = new(0, 0, 6, 6);

#if WINDOWS
    private const StringComparison PathComparison = StringComparison.OrdinalIgnoreCase;
#else
    private const StringComparison PathComparison = StringComparison.Ordinal;
#endif

    private readonly NativeWorkspaceFeatures _f;
    private readonly Page _dialogOwner;
    private readonly Label _location = new() { FontSize = 13, LineBreakMode = LineBreakMode.WordWrap };
    private readonly Label _auto = new() { FontSize = 12, Opacity = 0.7, LineBreakMode = LineBreakMode.WordWrap };
    private readonly Label _status = new() { FontSize = 13, LineBreakMode = LineBreakMode.WordWrap };
    private readonly VerticalStackLayout _entries = new() { Spacing = 4 };
    private readonly Button _select = new() { Text = "Select location", Margin = ButtonMargin };
    private readonly Button _preview = new() { Text = "Preview exchange", IsEnabled = false, Margin = ButtonMargin };
    private readonly Button _apply = new() { Text = "Apply reviewed changes", IsEnabled = false, Margin = ButtonMargin };

    private string? _contextRoot; // root the stored parent was read for
    private string? _parent;      // configured shared-folder parent for that root
    private IFolderExchangePreview? _plan;
    private string? _planRoot;
    private string? _planParent;
    private bool _busy;
    private bool _events;

    public FolderExchangeView(NativeWorkspaceFeatures features, Page dialogOwner)
    {
        _f = features;
        _dialogOwner = dialogOwner;
        _select.Clicked += async (_, _) => await RunAsync(SelectLocationAsync);
        _preview.Clicked += async (_, _) => await RunAsync(PreviewAsync);
        _apply.Clicked += async (_, _) => await RunAsync(ApplyAsync);
        Loaded += (_, _) => Attach();
        Unloaded += (_, _) => Detach();

        Content = new VerticalStackLayout
        {
            Spacing = 6,
            Children =
            {
                new Label { Text = "Shared folder", FontAttributes = FontAttributes.Bold },
                new Label
                {
                    Text = "Exchange songs and setlists through a shared folder or portable drive — the app uses a \"ChordDesk Sync\" folder inside the location you pick. While the app is in the foreground it checks about once a minute; nothing is copied until you apply a reviewed preview.",
                    FontSize = 12,
                    Opacity = 0.6,
                },
                _location,
                _auto,
                new FlexLayout
                {
                    Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap,
                    Children = { _select, _preview, _apply },
                },
                _entries,
                _status,
            },
        };
        RefreshContext();
        if (!_f.Folder.IsSupported)
            Show("Folder picking is not supported on this device.");
    }

    /// <summary>True while a manual pick/preview/apply runs — the provider
    /// selector keys off this so the user can't switch providers mid-run.</summary>
    public bool IsBusy => _busy;

    public event Action? BusyChanged;

    private void Attach()
    {
        if (_events)
            return;
        _events = true;
        _f.Session.Changed += OnContextChanged;
        _f.FolderMonitor.Changed += OnContextChanged;
        RefreshContext();
    }

    private void Detach()
    {
        if (!_events)
            return;
        _events = false;
        _f.Session.Changed -= OnContextChanged;
        _f.FolderMonitor.Changed -= OnContextChanged;
    }

    // session watcher events can fire off the UI thread — always marshal
    private void OnContextChanged() => Dispatcher.Dispatch(RefreshContext);

    /// <summary>Re-reads the active root + its stored location: a changed
    /// context retires any preview, and the automatic-check line always
    /// reflects the current root/parent pair.</summary>
    private void RefreshContext()
    {
        var root = _f.Session.IsReady ? _f.Session.RootPath : null;
        var parent = root is null ? null : _f.SyncSettings.GetFolder(root);
        if (!string.Equals(_contextRoot, root, PathComparison)
            || !string.Equals(_parent, parent, PathComparison))
        {
            _contextRoot = root;
            _parent = parent;
            ClearPlan(); // different root or location — an old preview is stale
            _status.Text = string.Empty; // the last status described the old context
        }

        _location.Text = parent is null
            ? "No location selected for this library."
            : $"Location: {parent}";

        var auto = root is null ? null : _f.FolderMonitor.StatusFor(root, parent);
        _auto.Text = auto ?? "";
        _auto.IsVisible = auto is not null;
        UpdateButtons();
    }

    private void Show(string text) => _status.Text = text;

    private void ClearPlan()
    {
        _plan = null;
        _planRoot = null;
        _planParent = null;
        _entries.Children.Clear();
    }

    private void UpdateButtons()
    {
        var provider = _f.SyncSettings.Provider == SyncProvider.SharedFolder;
        var configured = !_busy && _f.Session.IsReady && provider && _parent is not null;
        _select.IsEnabled = !_busy && _f.Folder.IsSupported && _f.Session.IsReady && provider;
        _preview.IsEnabled = configured;
        _apply.IsEnabled = configured && _plan is not null
            && _plan.Entries.Any(e => e.Direction != FolderExchangeDirection.Conflict)
            && string.Equals(_planRoot, _contextRoot, PathComparison)
            && string.Equals(_planParent, _parent, PathComparison);
    }

    /// <summary>The context a long-running action started under — after
    /// any await, the root, the stored location and the provider must all
    /// still match for the result to count.</summary>
    private bool ContextCurrent(string? root, string? parent)
        => _f.Session.IsReady
           && _f.SyncSettings.Provider == SyncProvider.SharedFolder
           && string.Equals(_f.Session.RootPath, root, PathComparison)
           && string.Equals(_f.SyncSettings.GetFolder(root ?? string.Empty), parent, PathComparison);

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (_busy)
            return;
        _busy = true;
        _f.FolderMonitor.SetManualBusy(true);
        BusyChanged?.Invoke();
        UpdateButtons();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            await action(cts.Token);
        }
        catch (OperationCanceledException)
        {
            Show("Cancelled. If an exchange was in progress, run Preview exchange again to check for additions.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException
            or UnauthorizedAccessException or ArgumentException or NotSupportedException or ChordDesk.Core.Library.LibraryConflictException)
        {
            Show(ex.Message);
        }
        finally
        {
            _busy = false;
            _f.FolderMonitor.SetManualBusy(false);
            RefreshContext();
            BusyChanged?.Invoke();
        }
    }

    /// <summary>The platform picker returns the parent directory directly —
    /// the result is stored for the library that was active when picking
    /// started, and only if that library still is.</summary>
    private async Task SelectLocationAsync(CancellationToken cancellationToken)
    {
        var root = _f.Session.IsReady ? _f.Session.RootPath : null;
        var picked = await _f.Folder.PickFolderAsync();
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(picked))
        {
            Show("No folder selected.");
            return;
        }
        if (root is null || !_f.Session.IsReady
            || _f.SyncSettings.Provider != SyncProvider.SharedFolder
            || !string.Equals(root, _f.Session.RootPath, PathComparison))
        {
            Show("The library or provider changed while picking — select the location again.");
            return;
        }

        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(picked));
        _f.SyncSettings.SetFolder(root, parent);
        RefreshContext();
        Show($"Location set: {parent} — use Preview exchange to review.");
        _f.FolderMonitor.ConfigurationChanged(); // re-check under the new location
    }

    /// <summary>Side-effect-free plan against the stored parent's
    /// "ChordDesk Sync" folder. Any earlier plan is cleared up front so a
    /// failed scan cannot leave a stale Apply.</summary>
    private async Task PreviewAsync(CancellationToken cancellationToken)
    {
        RefreshContext();
        if (!_f.Session.IsReady || _parent is null
            || _f.SyncSettings.Provider != SyncProvider.SharedFolder)
            return;
        ClearPlan();
        var root = _f.Session.RootPath;
        var parent = _parent;
        var plan = await _f.Session.PreviewFolderExchangeAsync(parent, cancellationToken);
        if (!ContextCurrent(root, parent))
        {
            Show("The library or location changed while previewing — run Preview exchange again.");
            return; // plan discarded — it was computed against a different context
        }
        _plan = plan;
        _planRoot = root;
        _planParent = parent;
        RenderPlan(plan);
        var changes = plan.Entries.Count(e => e.Direction != FolderExchangeDirection.Conflict);
        var conflicts = plan.Entries.Count(e => e.Direction == FolderExchangeDirection.Conflict);
        Show(changes == 0 && conflicts == 0
            ? $"{plan.DestinationPath} — nothing new to exchange."
            : $"{plan.DestinationPath} — {changes} change(s) staged, {conflicts} conflict(s) kept as-is.");
    }

    private void RenderPlan(IFolderExchangePreview plan)
    {
        _entries.Children.Clear();
        var markers = new List<string>();
        foreach (var entry in plan.Entries)
        {
            var kind = entry.Direction switch
            {
                FolderExchangeDirection.ToSharedFolder => "ADD TO SHARED",
                FolderExchangeDirection.ToDevice => "ADD TO DEVICE",
                FolderExchangeDirection.DeleteOnSharedFolder => "REMOVE FROM SHARED FOLDER",
                FolderExchangeDirection.DeleteOnDevice => "REMOVE FROM DEVICE",
                FolderExchangeDirection.RecordDeletionOnSharedFolder => "SEND DELETION TO SHARED FOLDER",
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
        if (!ContextCurrent(_planRoot, _planParent))
        {
            ClearPlan();
            Show("The library or location changed since the preview — run Preview exchange again.");
            return;
        }

        var toShared = plan.Entries.Count(e => e.Direction == FolderExchangeDirection.ToSharedFolder);
        var toDevice = plan.Entries.Count(e => e.Direction == FolderExchangeDirection.ToDevice);
        var delShared = plan.Entries.Count(e => e.Direction == FolderExchangeDirection.DeleteOnSharedFolder);
        var delDevice = plan.Entries.Count(e => e.Direction == FolderExchangeDirection.DeleteOnDevice);
        var recShared = plan.Entries.Count(e => e.Direction == FolderExchangeDirection.RecordDeletionOnSharedFolder);
        var recDevice = plan.Entries.Count(e => e.Direction == FolderExchangeDirection.RecordDeletionOnDevice);
        var conflicts = plan.Entries.Count(e => e.Direction == FolderExchangeDirection.Conflict);
        var message =
            (toShared + toDevice > 0
                ? $"Add {toShared} item(s) to {plan.DestinationPath} and {toDevice} item(s) to this device. " : "")
            + (delShared + delDevice > 0
                ? $"Move {delShared + delDevice} outdated copy(ies) to Trash — {delShared} in the shared folder, {delDevice} on this device. Exclusive attachments go along; files other charts still use stay. " : "")
            + (recShared + recDevice > 0
                ? $"Record {recShared + recDevice} deletion marker(s) — {recShared} in the shared folder, {recDevice} on this device. " : "")
            + (conflicts > 0 ? $"{conflicts} conflict(s) stay untouched on both sides. " : "")
            + "Nothing is overwritten or permanently deleted — removals land in Trash.";
        var confirmed = await _dialogOwner.DisplayAlertAsync(
            "Apply folder exchange?", message, "Apply", "Cancel");
        if (!confirmed)
            return;
        cancellationToken.ThrowIfCancellationRequested();
        if (!ContextCurrent(_planRoot, _planParent))
        {
            ClearPlan();
            Show("The library or location changed — run Preview exchange again.");
            return;
        }

        try
        {
            var written = await _f.Session.ApplyFolderExchangeAsync(plan, cancellationToken);
            Show($"Applied — {written} change(s). Run Preview exchange again to continue.");
        }
        finally
        {
            ClearPlan(); // applied or failed, the plan is stale afterwards
            _f.FolderMonitor.ConfigurationChanged(); // rescan what actually landed
        }
    }
}
