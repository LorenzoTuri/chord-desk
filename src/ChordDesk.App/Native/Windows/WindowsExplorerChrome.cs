#if WINDOWS
using Wux = Microsoft.UI.Xaml;
using Wuxc = Microsoft.UI.Xaml.Controls;
using ChordDesk.Core.Setlists;

namespace ChordDesk.App.Native.Windows;

/// <summary>
/// Real WinUI workspace chrome for Windows — a top bar (TabView with one
/// home tab + closable song tabs, and a compact icon-button cluster:
/// New flyout, Import, Refresh) and a left NavigationView (Library /
/// expandable Setlists / Import / Tools / Sync / Settings) whose pane is always
/// open — the host column, not the pane, is what collapses. Each control is
/// a plain FrameworkElement
/// the workspace parents via <see cref="WindowsChromeHost"/>; all behavior
/// is exposed as C# events so no platform object escapes. Windows-only type.
/// </summary>
internal sealed class WindowsExplorerChrome
{
    // WinUI brushes built from the shared hex constants — ToRgb keeps the
    // values in AppPalette only, never duplicated here.
    private static Wux.Media.Brush PaletteBrush(string hex)
    {
        var (r, g, b) = Features.Settings.AppPalette.ToRgb(hex);
        return new Wux.Media.SolidColorBrush(global::Windows.UI.Color.FromArgb(255, r, g, b));
    }

    private static readonly Wux.Media.Brush ChromeBrushLight =
        PaletteBrush(Features.Settings.AppPalette.WindowChromeLight);
    private static readonly Wux.Media.Brush ChromeBrushDark =
        PaletteBrush(Features.Settings.AppPalette.WindowChromeDark);
    private static readonly Wux.Media.Brush NavBrushLight =
        PaletteBrush(Features.Settings.AppPalette.NavigationLight);
    private static readonly Wux.Media.Brush NavBrushDark =
        PaletteBrush(Features.Settings.AppPalette.NavigationDark);

    /// <summary>Tab identity the workspace maps back to its own model.</summary>
    internal sealed record TabItem(object Key, string Title, bool Closable);

    private static readonly object SetlistsParentTag = new();
    private static readonly object LibraryTag = new();
    private static readonly object ImportTag = new();
    private static readonly object ToolsTag = new();
    private static readonly object SyncTag = new();
    private static readonly object SettingsTag = new();

    private readonly Wuxc.TabView _tabs;
    private readonly Wuxc.Grid _topBar;
    private readonly Wuxc.Grid _navFrame;
    private readonly Wuxc.NavigationView _nav;
    private readonly Wuxc.StackPanel _compactNav;
    private readonly Wuxc.NavigationViewItem _navLibrary;
    private readonly Wuxc.NavigationViewItem _navSetlists;
    private readonly Wuxc.NavigationViewItem _navImport;
    private readonly Wuxc.NavigationViewItem _navTools;
    private readonly Wuxc.NavigationViewItem _navSync;
    private readonly Wuxc.NavigationViewItem _navSettings;
    private bool _syncing;

    public Wux.FrameworkElement TopBar => _topBar;
    public Wux.FrameworkElement Nav => _navFrame;

    public const double TopBarHeight = 46;
    public const double PaneWidth = 240;
    public const double CompactPaneWidth = 48;

    public event Action? NewChartRequested;
    public event Action? NewSetlistRequested;
    public event Action? ImportRequested;
    public event Action? ToolsRequested;
    public event Action? SyncRequested;
    public event Action? SettingsRequested;
    public event Action? RefreshRequested;
    public event Action? ToggleSidebarRequested;
    public event Action? LibrarySelected;
    public event Action<Guid>? SetlistSelected;
    public event Action<object>? TabSelectRequested;
    public event Action<object>? TabCloseRequested;
    /// <summary>The "Setlists" parent item itself — the overview pane.</summary>
    public event Action? SetlistsOverviewSelected;

    public WindowsExplorerChrome()
    {
        _tabs = new Wuxc.TabView
        {
            IsAddTabButtonVisible = true,
            CanReorderTabs = false,
            TabWidthMode = Wuxc.TabViewWidthMode.SizeToContent,
            VerticalAlignment = Wux.VerticalAlignment.Stretch,
        };
        _tabs.AddTabButtonClick += (_, _) => NewChartRequested?.Invoke();
        _tabs.TabCloseRequested += (_, e) =>
        {
            if (e.Tab.Tag is { } key)
                TabCloseRequested?.Invoke(key);
        };
        _tabs.SelectionChanged += (_, _) =>
        {
            if (_syncing)
                return;
            if (_tabs.SelectedItem is Wuxc.TabViewItem { Tag: { } key })
                TabSelectRequested?.Invoke(key);
        };

        // same-row command cluster right of the tabs — icon-only with
        // tooltips, no CommandBar overflow chrome
        var newButton = CompactButton(Wuxc.Symbol.Add, "New");
        var newFlyout = new Wuxc.MenuFlyout();
        newFlyout.Items.Add(FlyoutItem("New chart", () => NewChartRequested?.Invoke()));
        newFlyout.Items.Add(FlyoutItem("New setlist", () => NewSetlistRequested?.Invoke()));
        newButton.Flyout = newFlyout;

        var buttons = new Wuxc.StackPanel
        {
            Orientation = Wuxc.Orientation.Horizontal,
            VerticalAlignment = Wux.VerticalAlignment.Center,
            Spacing = 2,
            Margin = new Wux.Thickness(4, 0, 8, 0),
        };
        buttons.Children.Add(newButton);
        buttons.Children.Add(CompactButton(Wuxc.Symbol.Refresh, "Refresh", () => RefreshRequested?.Invoke()));

        // hamburger lives in the same row — the app title stays one row up
        // (a MAUI Window.TitleBar assignment crashes unpackaged, see App).
        // A rail-cell button keeps it on the same centerline as the compact
        // sidebar below — the fixed first column puts the icon at x=24.
        var paneButton = RailButton(Wuxc.Symbol.GlobalNavigationButton, "Toggle sidebar",
            () => ToggleSidebarRequested?.Invoke());
        paneButton.VerticalAlignment = Wux.VerticalAlignment.Center;

        _topBar = new Wuxc.Grid();
        _topBar.ColumnDefinitions.Add(new Wuxc.ColumnDefinition { Width = new Wux.GridLength(CompactPaneWidth) });
        _topBar.ColumnDefinitions.Add(new Wuxc.ColumnDefinition { Width = new Wux.GridLength(1, Wux.GridUnitType.Star) });
        _topBar.ColumnDefinitions.Add(new Wuxc.ColumnDefinition { Width = Wux.GridLength.Auto });
        Wuxc.Grid.SetColumn(paneButton, 0);
        Wuxc.Grid.SetColumn(_tabs, 1);
        Wuxc.Grid.SetColumn(buttons, 2);
        _topBar.Children.Add(paneButton);
        _topBar.Children.Add(_tabs);
        _topBar.Children.Add(buttons);

        _navLibrary = NavItem("Library", Wuxc.Symbol.Library, LibraryTag);
        _navSetlists = NavItem("Setlists", Wuxc.Symbol.List, SetlistsParentTag);
        _navImport = NavItem("Import", Wuxc.Symbol.Download, ImportTag);
        _navTools = NavItem("Tools", Wuxc.Symbol.Repair, ToolsTag);
        _navSync = NavItem("Sync", Wuxc.Symbol.Sync, SyncTag);
        _navSettings = NavItem("Settings", Wuxc.Symbol.Setting, SettingsTag);
        _nav = new Wuxc.NavigationView
        {
            // Left (not LeftCompact): the pane is always fully open and the
            // MAUI host column supplies the collapse — compact rails render
            // blank inside a pane-only host
            PaneDisplayMode = Wuxc.NavigationViewPaneDisplayMode.Left,
            IsPaneOpen = true,
            IsPaneToggleButtonVisible = false,
            IsSettingsVisible = false,
            IsBackButtonVisible = Wuxc.NavigationViewBackButtonVisible.Collapsed,
            OpenPaneLength = PaneWidth,
        };
        // the parent also selects — it opens the setlists overview while its
        // children stay reachable in the expanded group
        _nav.MenuItems.Add(_navLibrary);
        _nav.MenuItems.Add(_navSetlists);
        _nav.MenuItems.Add(_navImport);
        _nav.MenuItems.Add(_navTools);
        _nav.MenuItems.Add(_navSync);
        _nav.MenuItems.Add(_navSettings);
        _nav.SelectionChanged += OnNavSelectionChanged;
        _nav.SelectedItem = _navLibrary;
        _navSetlists.IsExpanded = true;

        // explicit compact rail — a pane-only host renders LeftCompact
        // blank, so the collapsed sidebar is a real StackPanel of the same
        // destinations, toggled by SetSidebarExpanded. RailButtons center
        // each 40dp cell inside the fixed-width rail.
        _compactNav = new Wuxc.StackPanel
        {
            Orientation = Wuxc.Orientation.Vertical,
            Spacing = 2,
            Width = CompactPaneWidth,
            HorizontalAlignment = Wux.HorizontalAlignment.Center,
            Padding = new Wux.Thickness(0, 4, 0, 4),
            Visibility = Wux.Visibility.Collapsed,
        };
        _compactNav.Children.Add(RailButton(Wuxc.Symbol.Library, "Library", () => LibrarySelected?.Invoke()));
        _compactNav.Children.Add(RailButton(Wuxc.Symbol.List, "Setlists", () => SetlistsOverviewSelected?.Invoke()));
        _compactNav.Children.Add(RailButton(Wuxc.Symbol.Download, "Import", () => ImportRequested?.Invoke()));
        _compactNav.Children.Add(RailButton(Wuxc.Symbol.Repair, "Tools", () => ToolsRequested?.Invoke()));
        _compactNav.Children.Add(RailButton(Wuxc.Symbol.Sync, "Sync", () => SyncRequested?.Invoke()));
        _compactNav.Children.Add(RailButton(Wuxc.Symbol.Setting, "Settings", () => SettingsRequested?.Invoke()));

        _navFrame = new Wuxc.Grid();
        _navFrame.Children.Add(_nav);
        _navFrame.Children.Add(_compactNav);
        ApplyTheme(Application.Current?.RequestedTheme ?? AppTheme.Light);
    }

    /// <summary>Expanded shows the full NavigationView; collapsed swaps in the
    /// compact icon rail — the host column narrows to <see cref="CompactPaneWidth"/>.</summary>
    public void SetSidebarExpanded(bool expanded)
    {
        _nav.Visibility = expanded ? Wux.Visibility.Visible : Wux.Visibility.Collapsed;
        _compactNav.Visibility = expanded ? Wux.Visibility.Collapsed : Wux.Visibility.Visible;
    }

    /// <summary>Switches the WinUI chrome between its light and dark
    /// palettes — the controls stay; only their element theme and panel
    /// brushes move.</summary>
    public void ApplyTheme(AppTheme theme)
    {
        var element = theme == AppTheme.Dark ? Wux.ElementTheme.Dark : Wux.ElementTheme.Light;
        _topBar.RequestedTheme = element;
        _tabs.RequestedTheme = element;
        _nav.RequestedTheme = element;
        _navFrame.RequestedTheme = element; // the compact rail lives here
        var chrome = theme == AppTheme.Dark ? ChromeBrushDark : ChromeBrushLight;
        _topBar.Background = chrome;
        _tabs.Background = chrome;
        var navBrush = theme == AppTheme.Dark ? NavBrushDark : NavBrushLight;
        _nav.Background = navBrush;
        _navFrame.Background = navBrush; // the compact rail shows the frame
    }

    private static Wuxc.NavigationViewItem NavItem(string text, Wuxc.Symbol icon, object tag) =>
        new()
        {
            Content = text,
            Icon = new Wuxc.SymbolIcon(icon),
            Tag = tag,
            MinHeight = 42,
            Margin = new Wux.Thickness(6, 3, 6, 3),
            FontSize = 15,
        };

    /// <summary>A fixed 40×40 rail cell — a real <see cref="Wuxc.Button"/>
    /// (the AppBarButton template is made for a CommandBar and offsets the
    /// glyph outside one), centered inside <see cref="CompactPaneWidth"/>.</summary>
    private static Wuxc.Button RailButton(Wuxc.Symbol icon, string label, Action action)
    {
        var b = new Wuxc.Button
        {
            Content = new Wuxc.SymbolIcon(icon),
            Width = 40,
            Height = 40,
            MinWidth = 0,
            Padding = new Wux.Thickness(0),
            HorizontalAlignment = Wux.HorizontalAlignment.Center,
            HorizontalContentAlignment = Wux.HorizontalAlignment.Center,
            VerticalContentAlignment = Wux.VerticalAlignment.Center,
        };
        Wuxc.ToolTipService.SetToolTip(b, label);
        Wux.Automation.AutomationProperties.SetName(b, label);
        b.Click += (_, _) => action();
        return b;
    }

    private static Wuxc.AppBarButton CompactButton(Wuxc.Symbol icon, string label, Action? action = null)
    {
        var b = new Wuxc.AppBarButton
        {
            Icon = new Wuxc.SymbolIcon(icon),
            Label = label,
            LabelPosition = Wuxc.CommandBarLabelPosition.Collapsed,
        };
        Wuxc.ToolTipService.SetToolTip(b, label);
        Wux.Automation.AutomationProperties.SetName(b, label);
        if (action is not null)
            b.Click += (_, _) => action();
        return b;
    }

    private static Wuxc.MenuFlyoutItem FlyoutItem(string text, Action action)
    {
        var i = new Wuxc.MenuFlyoutItem { Text = text };
        i.Click += (_, _) => action();
        return i;
    }

    private void OnNavSelectionChanged(Wuxc.NavigationView sender, Wuxc.NavigationViewSelectionChangedEventArgs e)
    {
        if (_syncing)
            return;
        switch ((e.SelectedItem as Wuxc.NavigationViewItem)?.Tag)
        {
            case { } t when ReferenceEquals(t, LibraryTag): LibrarySelected?.Invoke(); break;
            case { } t when ReferenceEquals(t, SetlistsParentTag): SetlistsOverviewSelected?.Invoke(); break;
            case { } t when ReferenceEquals(t, ImportTag): ImportRequested?.Invoke(); break;
            case { } t when ReferenceEquals(t, ToolsTag): ToolsRequested?.Invoke(); break;
            case { } t when ReferenceEquals(t, SyncTag): SyncRequested?.Invoke(); break;
            case { } t when ReferenceEquals(t, SettingsTag): SettingsRequested?.Invoke(); break;
            case Guid id: SetlistSelected?.Invoke(id); break;
        }
    }

    // ---- tabs ----

    /// <summary>Replaces tab headers to match the workspace model; selection
    /// follows <paramref name="selectedKey"/> without firing select events.</summary>
    public void SyncTabs(IReadOnlyList<TabItem> tabs, object? selectedKey)
    {
        _syncing = true;
        try
        {
            _tabs.TabItems.Clear();
            Wuxc.TabViewItem? selected = null;
            foreach (var t in tabs)
            {
                var item = new Wuxc.TabViewItem
                {
                    Header = t.Title,
                    IsClosable = t.Closable,
                    Tag = t.Key,
                    IconSource = new Wuxc.SymbolIconSource { Symbol = t.Closable ? Wuxc.Symbol.Document : Wuxc.Symbol.Home },
                };
                _tabs.TabItems.Add(item);
                if (selectedKey is not null && ReferenceEquals(t.Key, selectedKey))
                    selected = item;
            }
            _tabs.SelectedItem = selected ?? _tabs.TabItems.FirstOrDefault() as Wuxc.TabViewItem;
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>Programmatic selection — never raises TabSelectRequested.</summary>
    public void SelectTab(object key)
    {
        _syncing = true;
        try
        {
            var match = _tabs.TabItems.OfType<Wuxc.TabViewItem>().FirstOrDefault(i => ReferenceEquals(i.Tag, key));
            if (match is not null)
                _tabs.SelectedItem = match;
        }
        finally
        {
            _syncing = false;
        }
    }

    // ---- nav ----

    /// <summary>Re-syncs the expandable setlist items: unchanged ids+names
    /// keep their existing item objects (a rebuild mid-hover drops visual
    /// state), and expansion only happens for a selected child.</summary>
    public void SyncSetlists(IReadOnlyList<Setlist> setlists, Guid? selectedId)
    {
        _syncing = true;
        try
        {
            var items = _navSetlists.MenuItems.OfType<Wuxc.NavigationViewItem>().ToList();
            var unchanged = items.Count == setlists.Count
                && items.Zip(setlists, (item, s) =>
                    item.Tag is Guid id && id == s.Id
                    && Equals(item.Content?.ToString(), s.Name))
                    .All(match => match);
            if (!unchanged)
            {
                _navSetlists.MenuItems.Clear();
                items.Clear();
                foreach (var setlist in setlists)
                {
                    var item = NavItem(setlist.Name, Wuxc.Symbol.Audio, setlist.Id);
                    _navSetlists.MenuItems.Add(item);
                    items.Add(item);
                }
            }

            var selected = items.FirstOrDefault(i => i.Tag is Guid id && id == selectedId);
            if (selected is not null)
            {
                _nav.SelectedItem = selected;
                _navSetlists.IsExpanded = true;
            }
            else if (_nav.SelectedItem is Wuxc.NavigationViewItem current
                     && current.Tag is Guid tag && !setlists.Any(s => s.Id == tag))
            {
                _nav.SelectedItem = _navLibrary; // the selected setlist vanished
            }
            // non-setlist selections are untouched by the sync
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>Selects one of the fixed destinations (or none) without
    /// raising nav events.</summary>
    public void SelectNav(string destination)
    {
        _syncing = true;
        try
        {
            _nav.SelectedItem = destination switch
            {
                "library" => _navLibrary,
                "setlists" => _navSetlists,
                "import" => _navImport,
                "tools" => _navTools,
                "sync" => _navSync,
                "settings" => _navSettings,
                _ => null,
            };
        }
        finally
        {
            _syncing = false;
        }
    }
}
#endif
