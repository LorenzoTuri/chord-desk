#if WINDOWS
using ChordDesk.App.Features.Library;
using ChordDesk.App.Features.Printing;
using ChordDesk.App.Features.Settings;
using ChordDesk.App.Native.Import;
using ChordDesk.App.Native.Library;
using ChordDesk.App.Native.Printing;
using ChordDesk.App.Native.Setlists;
using ChordDesk.App.Native.Settings;
using ChordDesk.App.Native.Sheets;
using ChordDesk.App.Native.Songs;
using ChordDesk.App.Native.Sync;
using ChordDesk.App.Native.Tools;
using ChordDesk.Core.Setlists;
using ChordDesk.Core.Songs;

namespace ChordDesk.App.Native.Windows;

/// <summary>
/// Persistent Explorer-style workspace: a real WinUI TabView + command
/// cluster on one top row and a left NavigationView hosted via
/// <see cref="WindowsChromeHost"/>; the right pane is the only MAUI area —
/// home destinations (Library / Setlist / Import / Tools / Sync / Settings)
/// are swapped in place without navigation, and song tabs own their reader
/// views. A thin MAUI status row at the bottom shows the current location.
/// Task surfaces (editors, print, confirms) remain modal pages with sticky
/// close rows. The top bar's hamburger toggles the sidebar — the nav pane
/// itself stays open; the host column supplies the collapse.
/// </summary>
internal sealed class WorkspacePage : ContentPage
{
    private enum HomeLocation { Library, Setlists, Setlist, Import, Tools, Sync, Settings }
    private static readonly object HomeKey = new();
    private static readonly Color ChromeColor = Color.FromArgb(AppPalette.WindowChromeLight);
    private static readonly Color ChromeColorDark = Color.FromArgb(AppPalette.WindowChromeDark);
    private static readonly Color ContentColor = Color.FromArgb(AppPalette.WorkspaceLight);
    private static readonly Color ContentColorDark = Color.FromArgb(AppPalette.WorkspaceDark);
    private static readonly Color SeparatorColor = Color.FromArgb(AppPalette.BorderLight);
    private static readonly Color SeparatorColorDark = Color.FromArgb(AppPalette.BorderDark);

    private sealed class SongTab
    {
        public required Guid SongId;
        public required string Title;
        public SongSnapshot? Snapshot;
        public NativeReaderView? Reader;
        public IReadOnlyList<SetlistEntry>? Entries;
        public int EntryIndex;
        public string? Error;
        public bool Missing;
        public bool Loading;
        public bool Stale;
    }

    /// <summary>A workspace task tab — the view keeps its own draft state and
    /// close guard; Origin is the tab to return to (HomeKey, a SongTab, or a
    /// parent TaskTab for nested tasks).</summary>
    private sealed class TaskTab
    {
        public required WorkspaceTaskView View;
        public required object Origin;
        public bool Closing;
    }

    private readonly NativeWorkspaceFeatures _f;
    private readonly LibrarySession _session;
    private readonly WindowsExplorerChrome _chrome = new();
    private readonly WindowsChromeHost _tabsHost;
    private readonly WindowsChromeHost _navHost;
    private readonly Grid _content = new();
    private readonly RowDefinition _tabsRow = new(new GridLength(WindowsExplorerChrome.TopBarHeight));
    private readonly RowDefinition _tabSepRow = new(new GridLength(1));
    private readonly RowDefinition _crumbSepRow = new(new GridLength(1));
    private readonly RowDefinition _crumbRow = new(new GridLength(24));
    private readonly ColumnDefinition _navColumn = new(new GridLength(WindowsExplorerChrome.PaneWidth));
    private readonly ColumnDefinition _navSepColumn = new(new GridLength(1));
    private readonly BoxView _tabSep = new() { Color = SeparatorColor };
    private readonly BoxView _navSep = new() { Color = SeparatorColor };
    private readonly BoxView _crumbSep = new() { Color = SeparatorColor };
    private readonly Label _crumb = new()
    {
        FontSize = 11.5,
        Opacity = 0.75,
        VerticalTextAlignment = TextAlignment.Center,
        LineBreakMode = LineBreakMode.TailTruncation,
        MaxLines = 1,
        Margin = new Thickness(14, 0),
    };

    /// <summary>Hosts the active reader's section-chip strip in the bottom
    /// status bar — reparented per selection, detached for Home/tasks.</summary>
    private readonly ContentView _sectionHost = new()
    {
        VerticalOptions = LayoutOptions.Center,
        MaximumWidthRequest = 720,
        Margin = new Thickness(0, 0, 10, 0),
    };
    private readonly LibraryBrowserView _browser = new();
    private NativeImportView? _importView;
    private NativeToolsView? _toolsView;
    private NativeSyncView? _syncView;
    private NativeSettingsView? _settingsView;

    private readonly List<SongTab> _songTabs = new();
    private readonly List<TaskTab> _taskTabs = new();
    private object _selectedTab = HomeKey;
    private HomeLocation _home = HomeLocation.Library;
    private Guid? _homeSetlistId;
    private bool _isVisible;
    private bool _live;
    private bool _sidebarExpanded = true;
    private WorkspaceTaskHost? _taskHost;

    public WorkspacePage(NativeWorkspaceFeatures features)
    {
        _f = features;
        _session = features.Session;
        Title = "ChordDesk";

        _tabsHost = new WindowsChromeHost(_chrome.TopBar);
        _navHost = new WindowsChromeHost(_chrome.Nav) { WidthRequest = WindowsExplorerChrome.PaneWidth };

        // every hardcoded shell surface follows the live theme — the WinUI
        // chrome above and the MAUI chrome below share the same palette pair
        _content.SetAppThemeColor(BackgroundColorProperty, ContentColor, ContentColorDark);
        foreach (var sep in new[] { _tabSep, _navSep, _crumbSep })
            sep.SetAppThemeColor(BoxView.ColorProperty, SeparatorColor, SeparatorColorDark);

        // accelerators — the title-bar button and nav are the primary
        // surfaces; menus stay as keyboard access if they render
        var file = new MenuBarItem { Text = "File" };
        file.Add(Menu("Library", () => SelectHome(HomeLocation.Library, null)));
        file.Add(Menu("New chart", () => OpenDraftEditorAsync(null)));
        file.Add(Menu("Import…", () => SelectHome(HomeLocation.Import, null)));
        file.Add(Menu("Refresh", () => _ = _session.RefreshAsync()));
        var view = new MenuBarItem { Text = "View" };
        view.Add(Menu("Toggle sidebar", ToggleSidebar));
        view.Add(Menu("Tools", () => SelectHome(HomeLocation.Tools, null)));
        view.Add(Menu("Sync", () => SelectHome(HomeLocation.Sync, null)));
        view.Add(Menu("Settings", () => SelectHome(HomeLocation.Settings, null)));
        MenuBarItems.Add(file);
        MenuBarItems.Add(view);

        // tabs row spans everything; below: nav | hairline | content;
        // a 1px + 24px status row sits at the bottom
        var outer = new Grid();
        outer.SetAppThemeColor(BackgroundColorProperty, ChromeColor, ChromeColorDark);
        outer.RowDefinitions.Add(_tabsRow);
        outer.RowDefinitions.Add(_tabSepRow);
        outer.RowDefinitions.Add(new RowDefinition(GridLength.Star));
        outer.RowDefinitions.Add(_crumbSepRow);
        outer.RowDefinitions.Add(_crumbRow);
        outer.ColumnDefinitions.Add(_navColumn);
        outer.ColumnDefinitions.Add(_navSepColumn);
        outer.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

        outer.Add(_tabsHost, 0, 0);
        Grid.SetColumnSpan(_tabsHost, 3);
        outer.Add(_tabSep, 0, 1);
        Grid.SetColumnSpan(_tabSep, 3);
        outer.Add(_navHost, 0, 2);
        outer.Add(_navSep, 1, 2);
        outer.Add(_content, 2, 2);
        outer.Add(_crumbSep, 0, 3);
        Grid.SetColumnSpan(_crumbSep, 3);

        // breadcrumb left, active reader's section chips right
        var statusBar = new Grid { ColumnSpacing = 8 };
        statusBar.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        statusBar.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        statusBar.Add(_crumb, 0, 0);
        statusBar.Add(_sectionHost, 1, 0);
        outer.Add(statusBar, 0, 4);
        Grid.SetColumnSpan(statusBar, 3);
        Content = outer;

        // chrome events → workspace
        _chrome.NewChartRequested += () => OpenDraftEditorAsync(null);
        _chrome.NewSetlistRequested += () => OpenSetlistEditorTask(null, HomeKey);
        _chrome.ImportRequested += () => SelectHome(HomeLocation.Import, null);
        _chrome.ToolsRequested += () => SelectHome(HomeLocation.Tools, null);
        _chrome.SyncRequested += () => SelectHome(HomeLocation.Sync, null);
        _chrome.SettingsRequested += () => SelectHome(HomeLocation.Settings, null);
        _chrome.RefreshRequested += () => _ = _session.RefreshAsync();
        _chrome.ToggleSidebarRequested += ToggleSidebar;
        _chrome.LibrarySelected += () => SelectHome(HomeLocation.Library, null);
        _chrome.SetlistsOverviewSelected += () => SelectHome(HomeLocation.Setlists, null);
        _chrome.SetlistSelected += id => SelectHome(HomeLocation.Setlist, id);
        _chrome.TabSelectRequested += OnChromeTabSelected;
        _chrome.TabCloseRequested += OnChromeTabClosed;

        _browser.SongOpened += id => OpenSong(id);
        _browser.SongEditRequested += id => _ = EditLibrarySongAsync(id);
        _browser.SongDeleteRequested += id => _ = DeleteLibrarySongAsync(id);

        PopulateNav();
        SyncTabs();
        ShowHomeContent();
    }

    /// <summary>Sidebar toggle — the hamburger lives in the WinUI top bar
    /// (the NavigationView's own pane button is hidden; a MAUI TitleBar
    /// assignment crashes unpackaged with WinRT 0x80070057). Collapsing
    /// shrinks to the 48-wide icon rail instead of hiding outright.</summary>
    internal void ToggleSidebar()
    {
        _sidebarExpanded = !_sidebarExpanded;
        ApplyChromeLayout();
    }

    // ---- task tabs ----

    /// <summary>
    /// One host shared by every task: Open's origin is whichever tab is
    /// active when the child opens (the invoking task's own tab), Close
    /// routes to the guarded tab-close path.
    /// </summary>
    private WorkspaceTaskHost TaskHost => _taskHost ??= new WorkspaceTaskHost(
        this,
        child => OpenTask(child, _selectedTab),
        child => _ = CloseTaskByViewAsync(child));

    private TaskTab? TaskTabFor(WorkspaceTaskView view) =>
        _taskTabs.FirstOrDefault(t => ReferenceEquals(t.View, view));

    private void OpenTask(WorkspaceTaskView view, object origin)
    {
        var task = new TaskTab { View = view, Origin = origin };
        view.TitleChanged += OnTaskTitleChanged;
        _taskTabs.Add(task);
        SelectTab(task);
    }

    private void OnTaskTitleChanged() => SyncTabs();

    /// <summary>
    /// Chart/setlist editors dedup by the document id they own — two editors
    /// of one chart could overwrite each other, so an existing tab is
    /// re-selected instead. New drafts carry fresh ids and never collide.
    /// </summary>
    private void OpenEditorTask(ChordDesk.Core.Import.ImportDraft? draft, SongSnapshot? expected,
        IReadOnlyList<string>? warnings, object origin, Action? onSaved = null)
    {
        var document = draft?.Document ?? expected?.Document
            ?? new SongDocument(Guid.NewGuid(), new SongMetadata(), string.Empty, Array.Empty<string>());
        var existing = _taskTabs.FirstOrDefault(
            t => t.View is SongEditorView e && e.SongId == document.Id);
        if (existing is not null)
        {
            SelectTab(existing);
            return;
        }
        var editor = new SongEditorView(_f, document, expected, warnings, TaskHost,
            draft?.SongMetadataSidecar);
        editor.FirstSaved += onSaved; // no-op when null — import clears its inputs on first commit
        OpenTask(editor, origin);
    }

    private Task CloseTaskByViewAsync(WorkspaceTaskView view)
    {
        var task = TaskTabFor(view);
        return task is null ? Task.CompletedTask : CloseTaskTabAsync(task);
    }

    /// <summary>
    /// Guarded task close: the view's CanCloseAsync decides; a confirmed
    /// close removes the tab and returns to its origin (or Home when the
    /// origin itself is gone). Non-selected tasks close in place.
    /// </summary>
    private async Task CloseTaskTabAsync(TaskTab task)
    {
        if (task.Closing)
            return; // double-click guard — one close at a time
        task.Closing = true;
        bool canClose;
        try
        {
            canClose = await task.View.CanCloseAsync();
        }
        catch
        {
            canClose = false; // a failing guard never discards work
        }
        finally
        {
            task.Closing = false;
        }
        if (!canClose || !_taskTabs.Contains(task))
            return;

        _taskTabs.Remove(task);
        task.View.TitleChanged -= OnTaskTitleChanged;
        task.View.OnClosed();

        if (!ReferenceEquals(_selectedTab, task))
        {
            SyncTabs();
            return;
        }
        var next = task.Origin switch
        {
            SongTab st when _songTabs.Contains(st) => st,
            TaskTab tt when _taskTabs.Contains(tt) => (object)tt,
            _ => HomeKey,
        };
        SelectTab(next);
    }

    private static MenuFlyoutItem Menu(string text, Action action)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Clicked += (_, _) => action();
        return item;
    }

    // ---- home destinations ----

    /// <summary>
    /// Swaps the right pane between the fixed home destinations — the home
    /// tab stays selected and the chrome stays put. Library is always one
    /// nav click away.
    /// </summary>
    private void SelectHome(HomeLocation location, Guid? setlistId)
    {
        if (_home == HomeLocation.Import && location != HomeLocation.Import)
            _importView?.CancelPending(); // a late fetch must not steal the pane
        PauseLeaving(HomeKey);
        _home = location;
        _homeSetlistId = setlistId;
        _selectedTab = HomeKey;
        SyncTabs();
        _chrome.SelectTab(HomeKey);
        SyncNavSelection();
        ShowHomeContent();
    }

    private void SyncNavSelection()
    {
        switch (_home)
        {
            case HomeLocation.Library: _chrome.SelectNav("library"); break;
            case HomeLocation.Setlists: _chrome.SelectNav("setlists"); break;
            case HomeLocation.Import: _chrome.SelectNav("import"); break;
            case HomeLocation.Tools: _chrome.SelectNav("tools"); break;
            case HomeLocation.Sync: _chrome.SelectNav("sync"); break;
            case HomeLocation.Settings: _chrome.SelectNav("settings"); break;
            case HomeLocation.Setlist:
                _chrome.SyncSetlists(_session.Snapshot.Setlists, _homeSetlistId);
                break;
        }
    }

    private void ShowHomeContent()
    {
        _sectionHost.Content = null;
        _content.Children.Clear();
        switch (_home)
        {
            case HomeLocation.Library:
                _content.Children.Add(_browser);
                _crumb.Text = "Library";
                break;
            case HomeLocation.Setlists:
                _content.Children.Add(SetlistsOverviewView());
                _crumb.Text = "Setlists";
                break;
            case HomeLocation.Setlist:
                var setlist = _homeSetlistId is { } id
                    ? _session.Snapshot.Setlists.FirstOrDefault(s => s.Id == id)
                    : null;
                _content.Children.Add(setlist is null
                    ? MissingLabel("That setlist is no longer in the library.")
                    : SetlistEntriesView(setlist));
                _crumb.Text = setlist is null ? "Setlists" : $"Setlists  ›  {setlist.Name}";
                break;
            case HomeLocation.Import:
                _importView ??= new NativeImportView(_f,
                    (draft, saved) => OpenDraftEditorAsync(draft, saved), this,
                    scoreDraft => OpenScoreDraftTask(scoreDraft, HomeKey));
                _content.Children.Add(_importView);
                _crumb.Text = "Import";
                break;
            case HomeLocation.Tools:
                _toolsView ??= new NativeToolsView(_f);
                _content.Children.Add(_toolsView);
                _crumb.Text = "Tools";
                break;
            case HomeLocation.Sync:
                _syncView ??= new NativeSyncView(_f, this);
                _content.Children.Add(_syncView);
                _crumb.Text = "Sync";
                break;
            case HomeLocation.Settings:
                _settingsView ??= new NativeSettingsView(_f, this);
                _content.Children.Add(_settingsView);
                _crumb.Text = "Settings";
                break;
        }
    }

    /// <summary>The "Setlists" parent destination — every setlist as a row
    /// that opens on tap, with Edit/Delete icon actions beside it.</summary>
    private View SetlistsOverviewView()
    {
        var list = new VerticalStackLayout { Spacing = 0 };
        if (_session.Snapshot.Setlists.Count == 0)
            list.Children.Add(MissingLabel("No setlists yet."));
        foreach (var setlist in _session.Snapshot.Setlists)
        {
            var captured = setlist;
            var edit = NativeActionButtons.IconOnly(NativeActionButtons.Edit(), $"Edit {setlist.Name}");
            edit.Clicked += (_, _) => OpenSetlistEditorTask(captured, HomeKey);
            var delete = NativeActionButtons.IconOnly(NativeActionButtons.Delete(), $"Delete {setlist.Name}");
            delete.Clicked += async (_, _) => await DeleteSetlistAsync(captured);
            var row = new NativeListRow(new HorizontalStackLayout
            {
                Spacing = 2,
                VerticalOptions = LayoutOptions.Center,
                Children = { edit, delete },
            })
            {
                Title = setlist.Name,
                Subtitle = $"{setlist.Entries.Count} song(s)",
            };
            SemanticProperties.SetDescription(row, $"Open {setlist.Name}");
            var tap = new TapGestureRecognizer();
            tap.Tapped += (_, _) => SelectHome(HomeLocation.Setlist, captured.Id);
            row.GestureRecognizers.Add(tap);
            list.Children.Add(row);
        }
        return new ScrollView { Content = list };
    }

    private async Task DeleteSetlistAsync(Setlist setlist)
    {
        if (!await DisplayAlertAsync("Delete setlist?",
            $"Delete “{setlist.Name}”? The file moves to Trash.", "Delete", "Cancel"))
            return;
        try
        {
            await _session.DeleteSetlistAsync(setlist);
            if (_home == HomeLocation.Setlist && _homeSetlistId == setlist.Id)
                SelectHome(HomeLocation.Setlists, null); // the deleted setlist's pane is gone
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Delete failed", ex.Message, "OK");
        }
    }

    private View SetlistEntriesView(Setlist setlist)
    {
        var byId = _session.Snapshot.Songs.ToDictionary(s => s.Id);
        var list = new VerticalStackLayout { Spacing = 0 };

        var edit = NativeActionButtons.IconOnly(NativeActionButtons.Edit(), "Edit setlist");
        edit.Clicked += (_, _) => OpenSetlistEditorTask(setlist, HomeKey);
        var delete = NativeActionButtons.IconOnly(NativeActionButtons.Delete(), "Delete setlist");
        delete.Clicked += async (_, _) => await DeleteSetlistAsync(setlist);
        var actions = new HorizontalStackLayout
        {
            Spacing = 2,
            Margin = new Thickness(8, 8, 0, 0),
            VerticalOptions = LayoutOptions.Start,
            Children = { edit, delete },
        };
        var head = new Grid
        {
            Padding = new Thickness(14, 6),
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto),
            },
        };
        head.Add(new Label { Text = setlist.Name, FontSize = 18, FontAttributes = FontAttributes.Bold, Margin = new Thickness(0, 10, 0, 4), VerticalOptions = LayoutOptions.Center }, 0, 0);
        head.Add(actions, 1, 0);
        list.Children.Add(head);
        if (setlist.Entries.Count == 0)
            list.Children.Add(MissingLabel("This setlist is empty."));

        // stored order, repeats included; unknown ids shown as missing
        var entries = setlist.Entries;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var index = i; // occurrence index — repeats stay distinct
            if (byId.TryGetValue(entry.SongId, out var song))
            {
                var row = new NativeListRow { Title = song.Title, Subtitle = song.Artist ?? string.Empty };
                SemanticProperties.SetDescription(row, $"Open {song.Title}");
                var tap = new TapGestureRecognizer();
                var songId = song.Id;
                tap.Tapped += (_, _) => OpenSong(songId, entries, index);
                row.GestureRecognizers.Add(tap);
                list.Children.Add(row);
            }
            else
            {
                var missing = new NativeListRow
                {
                    Title = "Missing song",
                    Subtitle = "It is no longer in the library.",
                    Opacity = 0.55,
                };
                list.Children.Add(missing);
            }
        }
        return new ScrollView { Content = list };
    }

    private static Label MissingLabel(string text) =>
        new() { Text = text, Opacity = 0.6, HorizontalTextAlignment = TextAlignment.Center, Margin = new Thickness(24) };

    // ---- session wiring ----

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _isVisible = true;
        _session.Changed += OnSessionChanged;
        if (Application.Current is { } application)
        {
            application.RequestedThemeChanged += OnWorkspaceThemeChanged;
            _chrome.ApplyTheme(application.RequestedTheme); // refresh on return
        }
        RefreshSnapshot(); // re-read the snapshot on activation — paints immediately

        // return from a modal task page: resume the visible reader and pick
        // up any save the editor made
        if (_selectedTab is SongTab tab && tab.Reader is not null)
        {
            _ = tab.Reader.SetActive(true);
            _ = RefreshSelectedTabAsync(tab);
        }
    }

    private async Task RefreshSelectedTabAsync(SongTab tab)
    {
        if (tab.Reader is null)
            return;
        await tab.Reader.ReloadIfChangedAsync();
        tab.Snapshot = tab.Reader.Snapshot ?? tab.Snapshot;
        tab.Stale = false;
    }

    protected override void OnDisappearing()
    {
        _session.Changed -= OnSessionChanged;
        if (Application.Current is { } application)
            application.RequestedThemeChanged -= OnWorkspaceThemeChanged;
        _isVisible = false;
        if (_selectedTab is SongTab tab)
            _ = tab.Reader?.SetActive(false);
        base.OnDisappearing();
    }

    private void OnWorkspaceThemeChanged(object? sender, AppThemeChangedEventArgs e) =>
        _chrome.ApplyTheme(e.RequestedTheme);

    // Session.Changed fires from watcher workers — marshal to the UI thread
    // and drop callbacks that arrive after the page detached.
    private void OnSessionChanged() =>
        Dispatcher.Dispatch(() => { if (_isVisible) RefreshSnapshot(); });

    private void RefreshSnapshot()
    {
        _browser.SetSongs(_session.Snapshot.Songs);
        PopulateNav();
        foreach (var t in _songTabs)
            t.Stale = true;
        // only the visible home destination re-renders — an in-use Import,
        // Tools or Settings view is never swapped out
        if (_selectedTab is SongTab tab)
            _ = RefreshSelectedTabAsync(tab);
        if (_selectedTab == HomeKey && _home is HomeLocation.Library or HomeLocation.Setlists or HomeLocation.Setlist)
            ShowHomeContent();
    }

    private void PopulateNav() =>
        _chrome.SyncSetlists(_session.Snapshot.Setlists,
            _home == HomeLocation.Setlist ? _homeSetlistId : null);

    // ---- tabs ----

    private void SyncTabs()
    {
        var items = new List<WindowsExplorerChrome.TabItem> { new(HomeKey, "Library", Closable: false) };
        foreach (var tab in _songTabs)
            items.Add(new WindowsExplorerChrome.TabItem(tab, tab.Title, Closable: true));
        foreach (var task in _taskTabs)
            items.Add(new WindowsExplorerChrome.TabItem(task, task.View.Title, Closable: true));
        _chrome.SyncTabs(items, _selectedTab);
    }

    private void OnChromeTabSelected(object key)
    {
        PauseLeaving(key);
        _selectedTab = key;
        ShowSelectedContent();
    }

    private void OnChromeTabClosed(object key)
    {
        if (key is SongTab tab)
            CloseSongTab(tab);
        else if (key is TaskTab task)
            _ = CloseTaskTabAsync(task);
    }

    private void OpenSong(Guid songId, IReadOnlyList<SetlistEntry>? entries = null, int entryIndex = 0)
    {
        var tab = _songTabs.FirstOrDefault(t => t.SongId == songId);
        if (tab is null)
        {
            var title = _session.Snapshot.Songs.FirstOrDefault(s => s.Id == songId)?.Title ?? "Song";
            tab = new SongTab { SongId = songId, Title = title };
            _songTabs.Add(tab);
        }
        tab.Entries = entries;
        tab.EntryIndex = entryIndex;
        SelectTab(tab);
    }

    private void SelectTab(object key)
    {
        PauseLeaving(key);
        _selectedTab = key;
        SyncTabs();
        _chrome.SelectTab(key);
        ShowSelectedContent();
    }

    /// <summary>Pause the reader being left — task tabs don't own readers.</summary>
    private void PauseLeaving(object key)
    {
        if (_selectedTab is SongTab leaving && !ReferenceEquals(leaving, key))
            _ = leaving.Reader?.SetActive(false);
    }

    private void ShowSelectedContent()
    {
        switch (_selectedTab)
        {
            case SongTab tab:
                ShowSongContent(tab);
                _crumb.Text = tab.Title;
                break;
            case TaskTab task:
                _sectionHost.Content = null;
                _content.Children.Clear();
                _content.Children.Add(task.View);
                _crumb.Text = task.View.Title;
                break;
            default:
                ShowHomeContent();
                break;
        }
    }

    /// <summary>The section strip belongs to the reader; the status bar only
    /// borrows it — swapped by reference so a reader keeps its own chips.</summary>
    private void ShowSectionStrip(NativeReaderView? reader)
    {
        var strip = reader?.SectionNavigation;
        if (!ReferenceEquals(_sectionHost.Content, strip))
            _sectionHost.Content = strip;
    }

    private void CloseSongTab(SongTab tab)
    {
        var index = _songTabs.IndexOf(tab);
        _songTabs.Remove(tab);
        _ = tab.Reader?.SetActive(false);

        if (ReferenceEquals(_selectedTab, tab))
        {
            var next = index > 0 ? (object)_songTabs[index - 1] : HomeKey;
            SelectTab(next);
        }
        else
        {
            SyncTabs();
        }
    }

    private void ShowSongContent(SongTab tab)
    {
        _content.Children.Clear();
        if (tab.Reader is not null && !tab.Stale)
        {
            tab.Reader.SetSetlist(tab.Entries, tab.EntryIndex);
            _content.Children.Add(tab.Reader);
            ShowSectionStrip(tab.Reader);
            _ = tab.Reader.SetActive(true);
            _ = RefreshSelectedTabAsync(tab); // revision check on return from a task
            return;
        }
        ShowSectionStrip(null);
        if (tab.Missing && !tab.Stale)
        {
            _content.Children.Add(MissingLabel("That song is no longer in the library."));
            return;
        }
        if (tab.Error is not null && !tab.Stale)
        {
            _content.Children.Add(MissingLabel($"Could not open the song: {tab.Error}"));
            return;
        }

        _content.Children.Add(new ActivityIndicator { IsRunning = true });
        _ = EnsureSongLoadedAsync(tab);
    }

    /// <summary>One reader per tab: engine callbacks, chrome and setlist
    /// stepping are wired back into the workspace.</summary>
    private NativeReaderView CreateReader(SongTab tab)
    {
        var reader = new NativeReaderView(_f);
        reader.SetSetlist(tab.Entries, tab.EntryIndex);
        reader.BackRequested += () => SelectHome(HomeLocation.Library, null);
        reader.EditRequested += () =>
        {
            if (tab.Snapshot is null)
                return;
            if (tab.Snapshot.Document.ScoreFile is not null)
                OpenScoreTask(tab.Snapshot, tab);
            else
                OpenEditorTask(null, tab.Snapshot, null, tab);
        };
        reader.ScoreOptionsRequested += () =>
        {
            if (tab.Snapshot is null)
                return;
            _ = ScoreActions.ShowAsync(this, _f, reader, tab.Snapshot,
                (snapshot, pick) => OpenScoreTask(snapshot, tab, pick),
                () => DeleteSongAsync(tab));
        };
        reader.PrintRequested += () =>
        {
            if (tab.Snapshot is null)
                return;
            var request = new PrintRequest(tab.Snapshot, reader.Transpose, reader.CapoOverride, reader.PreferFlats, null);
            OpenTask(new PrintTaskView(_f, request, TaskHost), tab);
        };
        reader.DeleteRequested += async () => await DeleteSongAsync(tab);
        reader.SongStepRequested += delta => StepSetlistSong(tab, delta);
        reader.LiveChanged += SetLive;
        return reader;
    }

    /// <summary>Prev/Next inside a setlist opens the neighbouring occurrence —
    /// repeat entries stay distinct; an already-open song's tab is reused and
    /// its context updated to the new index.</summary>
    private void StepSetlistSong(SongTab tab, int delta)
    {
        if (tab.Entries is null || tab.Reader is null)
            return;
        var index = tab.Reader.EntryIndex;
        var entry = tab.Entries[index];
        OpenSong(entry.SongId, tab.Entries, index);
    }

    /// <summary>Live mode: collapse the whole chrome (top bar, sidebar and
    /// status row); leaving restores the sidebar's previous open state.</summary>
    private void SetLive(bool live)
    {
        _live = live;
        ApplyChromeLayout();
    }

    /// <summary>Deterministic chrome geometry — the nav column is 240 wide,
    /// a 48-wide compact rail, or gone only in live mode; nothing is driven
    /// by pane events.</summary>
    private void ApplyChromeLayout()
    {
        var nav = !_live;
        var pane = _sidebarExpanded ? WindowsExplorerChrome.PaneWidth : WindowsExplorerChrome.CompactPaneWidth;
        _tabsRow.Height = new GridLength(_live ? 0 : WindowsExplorerChrome.TopBarHeight);
        _tabSepRow.Height = _crumbSepRow.Height = new GridLength(_live ? 0 : 1);
        _crumbRow.Height = new GridLength(_live ? 0 : 24);
        _navColumn.Width = new GridLength(nav ? pane : 0);
        _navSepColumn.Width = new GridLength(nav ? 1 : 0);
        _tabsHost.IsVisible = !_live;
        _navHost.IsVisible = nav;
        _navHost.WidthRequest = nav ? pane : 0;
        _navSep.IsVisible = nav;
        _tabSep.IsVisible = _crumbSep.IsVisible = _crumb.IsVisible
            = _sectionHost.IsVisible = !_live;
        _chrome.SetSidebarExpanded(_sidebarExpanded);
    }

    // ---- task opens ----

    private void OpenDraftEditorAsync(ChordDesk.Core.Import.ImportDraft? draft, Action? onSaved = null) =>
        OpenEditorTask(draft, expected: null, draft?.Warnings, HomeKey, onSaved);

    /// <summary>Score editors dedup by song id like chart editors — two
    /// open tasks on one song could overwrite each other's saves.</summary>
    private void OpenScoreTask(SongSnapshot snapshot, object origin, bool pickOnOpen = false)
    {
        var existing = _taskTabs.FirstOrDefault(
            t => t.View is Songs.ScoreEditorView e && e.SongId == snapshot.Document.Id);
        if (existing is not null)
        {
            SelectTab(existing);
            return;
        }
        OpenTask(new Songs.ScoreEditorView(_f, null, snapshot, TaskHost, pickOnOpen: pickOnOpen), origin);
    }

    /// <summary>A staged score draft (import/pick) opens its own editor tab —
    /// fresh ids never collide.</summary>
    private void OpenScoreDraftTask(ScoreDraft draft, object origin, Action? onSaved = null) =>
        OpenTask(new Songs.ScoreEditorView(_f, draft, null, TaskHost, onSaved), origin);

    /// <summary>Setlist editors dedup by id for the same reason chart
    /// editors do — two drafts of one setlist would overwrite each other.</summary>
    private void OpenSetlistEditorTask(Setlist? setlist, object origin)
    {
        if (setlist is not null)
        {
            var existing = _taskTabs.FirstOrDefault(
                t => t.View is SetlistEditorView e && e.SetlistId == setlist.Id);
            if (existing is not null)
            {
                SelectTab(existing);
                return;
            }
        }
        OpenTask(new SetlistEditorView(_f, setlist, TaskHost), origin);
    }

    /// <summary>Library-row edit — loads the live document so the editor's
    /// concurrency token is the on-disk state, not the list snapshot.</summary>
    private async Task EditLibrarySongAsync(Guid songId)
    {
        try
        {
            var snapshot = await _session.OpenSongAsync(songId);
            if (snapshot is null)
                return;
            if (snapshot.Document.ScoreFile is not null)
                OpenScoreTask(snapshot, HomeKey);
            else
                OpenEditorTask(null, snapshot, null, HomeKey);
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Open failed", ex.Message, "OK");
        }
    }

    private async Task DeleteLibrarySongAsync(Guid songId)
    {
        SongSnapshot? snapshot;
        try
        {
            snapshot = await _session.OpenSongAsync(songId);
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Delete failed", ex.Message, "OK");
            return;
        }
        if (snapshot is null)
            return;
        var title = snapshot.Document.Metadata.Title;
        if (!await DisplayAlertAsync("Delete song?",
            $"Delete “{title}”? The file moves to Trash.", "Delete", "Cancel"))
            return;
        try
        {
            await _session.DeleteSongAsync(snapshot);
            if (_songTabs.FirstOrDefault(t => t.SongId == songId) is { } open)
                CloseSongTab(open);
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Delete failed", ex.Message, "OK");
        }
    }

    private async Task DeleteSongAsync(SongTab tab)
    {
        if (tab.Snapshot is null)
            return;
        if (!await DisplayAlertAsync("Delete song?",
            $"Delete “{tab.Title}”? The file moves to Trash.", "Delete", "Cancel"))
            return;
        try
        {
            await _session.DeleteSongAsync(tab.Snapshot);
            CloseSongTab(tab);
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Delete failed", ex.Message, "OK");
        }
    }

    private async Task EnsureSongLoadedAsync(SongTab tab)
    {
        if (tab.Loading)
            return; // no duplicate async opens
        tab.Loading = true;
        try
        {
            var previousRevision = tab.Snapshot?.Revision;
            var song = await _session.OpenSongAsync(tab.SongId);
            tab.Snapshot = song;
            tab.Missing = song is null;
            tab.Error = null;
            tab.Stale = false;
            if (song is not null)
            {
                if (tab.Reader is null)
                {
                    tab.Reader = CreateReader(tab);
                    tab.Reader.SetSong(song);
                }
                else if (song.Revision != previousRevision)
                {
                    tab.Reader.SetSong(song);
                }
            }
        }
        catch (Exception ex)
        {
            tab.Error = ex.Message;
            tab.Stale = false;
        }
        finally
        {
            tab.Loading = false;
        }

        // superseded selections keep the loaded model but never touch the UI
        if (ReferenceEquals(_selectedTab, tab))
            ShowSongContent(tab);
    }
}
#endif
