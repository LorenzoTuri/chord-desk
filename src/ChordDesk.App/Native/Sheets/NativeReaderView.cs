using System.Text.Json;
using ChordDesk.App.Features.Reader;
using ChordDesk.App.Features.Printing;
using ChordDesk.App.Features.Sheets;
using ChordDesk.App.Features.Library;
using ChordDesk.App.Features.Settings;
using ChordDesk.App.Native.Tools;
using ChordDesk.Core.Chords;
using ChordDesk.Core.Setlists;
using ChordDesk.Core.Songs;

namespace ChordDesk.App.Native.Sheets;

/// <summary>
/// Shared native reader: the production reader.js engine inside a locked-down
/// WebView plus native chrome — toolbar, collapsed tools, section chips,
/// status line, chord-diagram overlay and a Live mode that hides chrome.
/// All engine interaction goes through the exported chordDesk API; engine
/// callbacks arrive as cancelled sentinel navigations. Hosts wire
/// Back/Edit/Print/Delete/setlist-step events and drive SetActive +
/// ReloadIfChangedAsync across tab switches and page lifecycle.
/// </summary>
internal sealed class NativeReaderView : ContentView
{
    private const string TransposeHint = "Transpose is remembered for this song and only changes how chords are shown — the stored chart is untouched.";
    private static readonly double[] ContinuousSpeeds = { 30, ReaderSettings.DefaultScrollSpeed, 80, 120, 180, 260 };
    private static readonly int[] PagedSeconds = { 3, 4, ReaderSettings.DefaultPagedSeconds, 8, 10, 12 };

    private readonly NativeWorkspaceFeatures _f;
    private readonly WebView _web = new();

    private readonly Button _pagePrev = new() { Text = "◀" };
    private readonly Button _pageNext = new() { Text = "▶" };
    private readonly Button _songPrev = new() { Text = "⏮ Prev" };
    private readonly Button _songNext = new() { Text = "Next ⏭" };
    private readonly Button _autoButton = new() { Text = "Auto" };
    private readonly Button _liveButton = new() { Text = "Live" };
    private readonly HorizontalStackLayout _toolbar = new() { Spacing = 6, Padding = new Thickness(8, 4) };
    private readonly HorizontalStackLayout _liveBar = new() { Spacing = 6, Padding = new Thickness(8, 4), IsVisible = false };
    private readonly ScrollView _toolsScroll;
    private readonly Layout _tools;
#if WINDOWS
    private readonly HorizontalStackLayout _toolsViewRow = new() { Spacing = 10 };
    private readonly HorizontalStackLayout _toolsChartRow = new() { Spacing = 10 };
#endif
    private readonly HorizontalStackLayout _sectionsRow = new() { Spacing = 4, Padding = new Thickness(8, 0) };
    private readonly ScrollView _sectionsScroll;
    private readonly Label _status = new() { FontSize = 11, Opacity = 0.75, Padding = new Thickness(8, 3) };
    private readonly Grid _chordOverlay = new() { IsVisible = false };
    private readonly BoxView _overlayBackdrop = new() { Color = Color.FromArgb(AppPalette.ReaderOverlay) };
    private readonly Border _chordCard = new()
    {
        Padding = new Thickness(14),
        StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 10 },
        StrokeThickness = 1,
        VerticalOptions = LayoutOptions.Center,
        HorizontalOptions = LayoutOptions.Center,
        MaximumWidthRequest = 520,
        MinimumWidthRequest = 280,
        MaximumHeightRequest = 480,
    };
    private readonly Label _error = new() { IsVisible = false, TextColor = Color.FromArgb(AppPalette.DangerInk), Padding = new Thickness(8, 2) };

    private IReadOnlyList<GuitarVoicing> _voicings = Array.Empty<GuitarVoicing>();
    private int _voicingIndex;
    private GuitarTuning? _voicingTuning;
    private string _voicingToken = string.Empty;

    private SongSnapshot? _song;
    private SheetChart _chart = new(null, null, Array.Empty<SheetSection>());
    private IReadOnlyList<SetlistEntry>? _entries;
    private int _entryIndex;

    private int _transpose;
    private int? _capoOverride;
    private bool _preferFlats;
    private ChordNaming _naming;
    private bool _continuous;
    private bool _live;
    private bool _toolsOpen;
    private bool _autoRunning;
    private bool _keepAwake;
    private bool _screenOnApplied;
    private int _preferredPages = ReaderSettings.DefaultPages;
    private double _fontScale = ReaderSettings.DefaultFontScale;
    private bool _loaded;
    private int _pendingStart;
    private int _reloadSerial;
    private Application? _themeApp; // RequestedThemeChanged is subscribed only while Loaded

    private int _start, _visible, _pageCount;

    public event Action? BackRequested;
    public event Action? EditRequested;
    public event Action? PrintRequested;
    public event Action? DeleteRequested;
    public event Action<int>? SongStepRequested;
    public event Action<bool>? LiveChanged;

    public SongSnapshot? Snapshot => _song;
    public int Transpose => _transpose;
    public int? CapoOverride => _capoOverride;
    public bool PreferFlats => _preferFlats;
    public int EntryIndex => _entryIndex;
    public IReadOnlyList<SetlistEntry>? Entries => _entries;

    public NativeReaderView(NativeWorkspaceFeatures features)
    {
        _f = features;
        _naming = features.Preferences.ChordNaming;

        _chordCard.SetAppThemeColor(BackgroundColorProperty, Colors.White, Color.FromArgb(AppPalette.PaperDark));
        _chordCard.SetAppTheme<Brush>(Border.StrokeProperty,
            new SolidColorBrush(Color.FromArgb(AppPalette.BorderLight)),
            new SolidColorBrush(Color.FromArgb(AppPalette.BorderDark)));
        Loaded += (_, _) => AttachTheme();
        Unloaded += (_, _) => DetachTheme();

        _web.Navigating += OnWebNavigating;
        _web.Navigated += OnWebNavigated;

        var back = new Button { Text = "◀" };
        back.Clicked += (_, _) =>
        {
            if (!DismissChordOverlay())
                BackRequested?.Invoke();
        };
        _pagePrev.Clicked += (_, _) => _ = StepPageAsync(-1);
        _pageNext.Clicked += (_, _) => _ = StepPageAsync(1);
        _songPrev.Clicked += (_, _) => StepSong(-1);
        _songNext.Clicked += (_, _) => StepSong(1);
        _autoButton.Clicked += (_, _) => _ = ToggleAutoAsync();
        var tools = new Button { Text = "Tools" };
        tools.Clicked += (_, _) => ToggleTools();
        _liveButton.Clicked += (_, _) => SetLive(true);
        _toolbar.Children.Add(back);
        _toolbar.Children.Add(_songPrev);
        _toolbar.Children.Add(_songNext);
        _toolbar.Children.Add(_pagePrev);
        _toolbar.Children.Add(_pageNext);
        _toolbar.Children.Add(_autoButton);
        _toolbar.Children.Add(tools);
        _toolbar.Children.Add(_liveButton);

#if WINDOWS
        // desktop: two compact rows directly under the toolbar (view
        // controls above, chart controls below) — one horizontal scroller
        // carries both at narrow width; mobile keeps stacked groups
        _tools = new VerticalStackLayout
        {
            Spacing = 2,
            Padding = new Thickness(8, 2),
            Children = { _toolsViewRow, _toolsChartRow },
        };
#else
        _tools = new VerticalStackLayout { Spacing = 8, Padding = new Thickness(8, 4) };
#endif
        BuildTools();

        _sectionsScroll = new ScrollView { Orientation = ScrollOrientation.Horizontal, Content = _sectionsRow, IsVisible = false };
        _toolsScroll = new ScrollView
        {
            Content = _tools,
            IsVisible = false,
#if WINDOWS
            Orientation = ScrollOrientation.Horizontal,
            MaximumHeightRequest = 96, // two compact rows
#else
            MaximumHeightRequest = 280,
#endif
        };

        var liveBack = new Button { Text = "◀" };
        liveBack.Clicked += (_, _) => { SetLive(false); BackRequested?.Invoke(); };
        var liveExit = new Button { Text = "Exit" };
        liveExit.Clicked += (_, _) => SetLive(false);
        var livePrev = new Button { Text = "◀" };
        livePrev.Clicked += (_, _) => _ = StepPageAsync(-1);
        var liveNext = new Button { Text = "▶" };
        liveNext.Clicked += (_, _) => _ = StepPageAsync(1);
        _liveBar.Children.Add(liveBack);
        _liveBar.Children.Add(livePrev);
        _liveBar.Children.Add(liveNext);
        _liveBar.Children.Add(liveExit);

        // dimmed full-fill backdrop: tapping it dismisses; the card has no
        // gesture so taps inside never close the popup
        var backdrop = new TapGestureRecognizer();
        backdrop.Tapped += (_, _) => CloseChord();
        _overlayBackdrop.GestureRecognizers.Add(backdrop);
        _chordOverlay.Children.Add(_overlayBackdrop);
        _chordOverlay.Children.Add(_chordCard);
        _chordOverlay.ZIndex = 10;

        var grid = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto), // toolbar
                new RowDefinition(GridLength.Auto), // tools
                new RowDefinition(GridLength.Auto), // sections (Android only)
                new RowDefinition(GridLength.Star), // webview
                new RowDefinition(GridLength.Auto), // status
            },
        };
        grid.Add(_toolbar, 0, 0);
        grid.Add(_toolsScroll, 0, 1);
#if !WINDOWS
        grid.Add(_sectionsScroll, 0, 2); // Windows: the workspace hosts the strip
#endif
        grid.Add(_web, 0, 3);
        grid.Add(_status, 0, 4);
        Grid.SetRowSpan(_liveBar, 5);
        _liveBar.VerticalOptions = LayoutOptions.Start;
        grid.Add(_liveBar, 0, 0);
        grid.Add(_error, 0, 4);

        // the overlay sits above the whole reader without row spans
        var overlayHost = new Grid();
        overlayHost.Children.Add(grid);
        overlayHost.Children.Add(_chordOverlay);
        Content = overlayHost;
    }

    /// <summary>
    /// The section-chip strip — on Windows the workspace reparents it into
    /// its bottom status bar; on Android it lives inside this view.
    /// </summary>
    public View SectionNavigation => _sectionsScroll;

    /// <summary>Dismisses the chord popup — returns true when it was open.</summary>
    public bool DismissChordOverlay()
    {
        if (!_chordOverlay.IsVisible)
            return false;
        CloseChord();
        return true;
    }

    // ---- loading ----

    public void SetSong(SongSnapshot song)
    {
        var isNewSong = _song?.Document.Id != song.Document.Id;
        _song = song;
        _chart = SheetParser.ForDocument(song.Document, song.Images);
        _transpose = _f.Preferences.GetTranspose(song.Document.Id);
        if (isNewSong)
        {
            // a different chart gets its own saved view (globals are only
            // the defaults); a revision change keeps the live state
            var view = _f.Preferences.GetSongView(song.Document.Id);
            _preferredPages = view.PreferredPages;
            _fontScale = view.FontSize;
            _naming = view.Naming;
            _continuous = view.Continuous;
            _capoOverride = view.CapoOverride;
            _preferFlats = view.PreferFlats;
            _keepAwake = view.KeepAwake;
            _toolsOpen = view.ToolsOpen;
            if (_toolsOpen)
                BuildTools();
            _toolsScroll.IsVisible = !_live && _toolsOpen;
        }
        _loaded = false;
        RebuildSectionChips();
        _ = RebuildAsync(keepPosition: false);
        RefreshChrome();
    }

    public void SetSetlist(IReadOnlyList<SetlistEntry>? entries, int index)
    {
        _entries = entries;
        _entryIndex = index;
        RefreshChrome();
    }

    /// <summary>Re-reads the on-disk revision; reloads only when it changed.</summary>
    public async Task ReloadIfChangedAsync()
    {
        if (_song is null)
            return;
        var serial = ++_reloadSerial;
        try
        {
            var fresh = await _f.Session.OpenSongAsync(_song.Document.Id);
            if (serial != _reloadSerial)
                return;
            if (fresh is null)
            {
                ShowError("The file is missing, unreadable or in conflict — reload the library.");
                return;
            }
            if (fresh.Revision != _song.Revision)
                SetSong(fresh);
        }
        catch (Exception ex)
        {
            ShowError($"Could not reload the chart: {ex.Message}");
        }
    }

    /// <summary>Pause auto-scroll and release keep-awake while offscreen;
    /// re-activation only restores the saved keep-awake flag — auto-scroll
    /// and Live are never restarted from a navigation. KeepScreenOn is only
    /// cleared when this reader set it, so pausing a background reader can't
    /// steal the foreground one's keep-awake.</summary>
    public async Task SetActive(bool active)
    {
        if (active)
        {
            DeviceDisplay.Current.KeepScreenOn = _keepAwake;
            _screenOnApplied = _keepAwake;
            ApplyReaderTheme(); // may have missed a switch while inactive
            return;
        }
        _autoRunning = false;
        _chordOverlay.IsVisible = false; // a hidden reader keeps no popup
        if (_screenOnApplied)
        {
            _screenOnApplied = false;
            DeviceDisplay.Current.KeepScreenOn = false;
        }
        await EvalAsync("chordDesk.stopAuto()");
        RefreshChrome();
    }

    /// <summary>Snapshot every view choice against the chart id — each
    /// mutation calls this after changing its fields.</summary>
    private void SaveViewState()
    {
        if (_song is null)
            return;
        _f.Preferences.SetSongView(_song.Document.Id, new SongReaderViewState(
            _preferredPages, _fontScale, _naming, _continuous,
            _capoOverride, _preferFlats, _keepAwake, _toolsOpen));
    }

    private string BuildHtml()
    {
        var doc = _song!.Document;
        return ReaderEngine.BuildHtml(
            _chart, doc.Metadata.Title, doc.Metadata.Artist,
            PrintHtmlBuilder.MetaLine(doc.Metadata, EffectiveCapo, _transpose),
            _transpose, _preferFlats, _naming,
            _fontScale, _preferredPages, _continuous,
            dark: CurrentDark, subtitle: doc.Metadata.Subtitle);
    }

    private static bool CurrentDark => Application.Current?.RequestedTheme == AppTheme.Dark;

    /// <summary>Flips the loaded document's theme attribute — one eval, no
    /// rebuild, so page and scroll position survive the switch.</summary>
    private void ApplyReaderTheme()
    {
        if (_loaded)
            _ = EvalAsync(ReaderEngine.ThemeScript(CurrentDark));
    }

    private void AttachTheme()
    {
        if (_themeApp is not null)
            return; // Loaded can fire again after an Unloaded no-op
        _themeApp = Application.Current;
        if (_themeApp is null)
            return;
        _themeApp.RequestedThemeChanged += OnReaderThemeChanged;
        ApplyReaderTheme();
    }

    private void DetachTheme()
    {
        if (_themeApp is null)
            return;
        _themeApp.RequestedThemeChanged -= OnReaderThemeChanged;
        _themeApp = null;
    }

    private void OnReaderThemeChanged(object? sender, AppThemeChangedEventArgs e)
    {
        ApplyReaderTheme();
        if (_chordOverlay.IsVisible)
            ShowVoicing(); // rerender the fretboard in the new palette
    }

    private int EffectiveCapo => _capoOverride ?? _song?.Document.Metadata.Capo ?? 0;

    private async Task RebuildAsync(bool keepPosition)
    {
        _autoRunning = false;
        if (keepPosition && _loaded && _song is not null)
        {
            var raw = await EvalAsync("window.chordDeskState ? chordDeskState.layout[0] : 0");
            _pendingStart = int.TryParse(raw, out var n) ? n : 0;
        }
        else
        {
            _pendingStart = 0;
        }
        _loaded = false; // position capture is done above — gate evals until Navigated
        if (_song is not null)
            _web.Source = new HtmlWebViewSource { Html = BuildHtml() };
        RefreshChrome();
    }

    // ---- WebView gating ----

    private void OnWebNavigating(object? sender, WebNavigatingEventArgs e)
    {
        var url = e.Url ?? string.Empty;
        if (url.StartsWith(ReaderEngine.ChordSentinel, StringComparison.Ordinal))
        {
            e.Cancel = true;
            var token = Uri.UnescapeDataString(url[ReaderEngine.ChordSentinel.Length..]);
            if (token.Length <= 64 && ChordTransposer.IsChordToken(token))
                ShowChord(token);
            return;
        }
        if (url.StartsWith(ReaderEngine.EventSentinel, StringComparison.Ordinal))
        {
            e.Cancel = true;
            HandleEngineEvent(url[ReaderEngine.EventSentinel.Length..]);
            return;
        }
        // generated local documents only — never remote content
        if (url.StartsWith("about:", StringComparison.Ordinal) ||
            url.StartsWith("data:", StringComparison.Ordinal) ||
            url.StartsWith("file:///android_asset/", StringComparison.Ordinal)) // default MAUI Android origin
            return;
        e.Cancel = true;
    }

    private void OnWebNavigated(object? sender, WebNavigatedEventArgs e)
    {
        if (e.Result != WebNavigationResult.Success)
        {
            ShowError("The chart failed to render.");
            return;
        }
        _loaded = true;
        ApplyReaderTheme(); // the theme may have moved between BuildHtml and here
        if (_pendingStart > 0)
        {
            var start = _pendingStart;
            _pendingStart = 0;
            _ = EvalAsync($"chordDesk.step({start})");
        }
        else
        {
            _ = EvalAsync("chordDesk.resetPosition()");
        }
    }

    private void HandleEngineEvent(string path)
    {
        if (path.StartsWith(ReaderEngine.LayoutEvent, StringComparison.Ordinal))
        {
            var parts = path[ReaderEngine.LayoutEvent.Length..].Split('/');
            if (parts.Length == 3 &&
                int.TryParse(parts[0], out var s) &&
                int.TryParse(parts[1], out var v) &&
                int.TryParse(parts[2], out var c))
            {
                _start = s; _visible = v; _pageCount = c;
                RefreshChrome();
            }
        }
        else if (path == ReaderEngine.AutoStoppedEvent)
        {
            _autoRunning = false;
            RefreshChrome();
        }
    }

    private async Task<string?> EvalAsync(string script)
    {
        try
        {
            return await _web.EvaluateJavaScriptAsync(script);
        }
        catch (Exception ex)
        {
            ShowError($"Reader engine unavailable: {ex.Message}");
            return null;
        }
    }

    // ---- chrome ----

    private void ToggleTools()
    {
        _toolsOpen = !_toolsOpen;
        _toolsScroll.IsVisible = !_live && _toolsOpen;
        if (_toolsOpen)
            BuildTools();
        SaveViewState();
    }

    private void SetLive(bool on)
    {
        _live = on;
        _toolbar.IsVisible = !on;
        _toolsScroll.IsVisible = !on && _toolsOpen;
        _sectionsScroll.IsVisible = !on && _sectionsRow.Children.Count > 0;
        _status.IsVisible = !on;
        _liveBar.IsVisible = on;
        LiveChanged?.Invoke(on);
    }

    private void ShowError(string message)
    {
        _error.Text = message;
        _error.IsVisible = true;
    }

    private bool CanStepPage(int delta) =>
        !_continuous && _pageCount > 0 && (delta > 0 ? _start < Math.Max(0, _pageCount - _visible) : _start > 0);

    private async Task StepPageAsync(int delta)
    {
        _autoRunning = false;
        await EvalAsync($"chordDesk.step({delta})");
        RefreshChrome();
    }

    private int? AvailableIndex(int delta)
    {
        if (_entries is null)
            return null;
        for (var i = _entryIndex + delta; i >= 0 && i < _entries.Count; i += delta)
        {
            if (_f.Session.Snapshot.Songs.Any(s => s.Id == _entries[i].SongId))
                return i;
        }
        return null;
    }

    private void StepSong(int delta)
    {
        if (AvailableIndex(delta) is int next)
        {
            _entryIndex = next;
            SongStepRequested?.Invoke(delta);
            return;
        }
        ShowError(delta > 0 ? "No further charts in this setlist." : "No earlier charts in this setlist.");
    }

    private void RefreshChrome()
    {
        _pagePrev.IsVisible = _pageNext.IsVisible = !_continuous;
        _pagePrev.IsEnabled = CanStepPage(-1);
        _pageNext.IsEnabled = CanStepPage(1);
        _songPrev.IsVisible = _songNext.IsVisible = _entries is not null;
        _songPrev.IsEnabled = AvailableIndex(-1) is not null;
        _songNext.IsEnabled = AvailableIndex(1) is not null;
        _autoButton.Text = _autoRunning ? "Pause" : "Auto";

        var doc = _song?.Document;
        var bits = new List<string>();
        if (doc is not null)
        {
            bits.Add(_continuous
                ? "Continuous"
                : $"Pages {(_pageCount == 0 ? 0 : _start + 1)}–{Math.Min(_start + _visible, _pageCount)} of {_pageCount} · showing {_visible}");
            var meta = PrintHtmlBuilder.MetaLine(doc.Metadata, EffectiveCapo, _transpose);
            if (meta is not null)
                bits.Add(meta);
        }
        if (_entries is not null)
            bits.Add($"Song {_entryIndex + 1} of {_entries.Count}");
        _status.Text = string.Join("  ·  ", bits);
    }

    private void RebuildSectionChips()
    {
        _sectionsRow.Children.Clear();
        foreach (var section in _chart.Sections.Where(s => !string.IsNullOrWhiteSpace(s.Title)))
        {
            var bid = JsonSerializer.Serialize(section.Id + "-h");
            var chip = new Button
            {
                Text = section.Title,
#if WINDOWS
                FontSize = 11,
                Padding = new Thickness(8, 0),
                HeightRequest = 24, // compact chips ride the workspace status bar
#else
                FontSize = 12,
                Padding = new Thickness(10, 4),
#endif
            };
            chip.Clicked += (_, _) =>
            {
                _autoRunning = false;
                _ = EvalAsync($"chordDesk.jumpToBlock({bid})");
                RefreshChrome();
            };
            _sectionsRow.Children.Add(chip);
        }
        _sectionsScroll.IsVisible = !_live && _sectionsRow.Children.Count > 0;
    }

    // ---- tools panel ----

    private void BuildTools()
    {
#if WINDOWS
        _toolsViewRow.Children.Clear();
        _toolsChartRow.Children.Clear();
#else
        _tools.Children.Clear();
#endif
        var prefs = _f.Preferences;

        // view row: pages / mode+awake / font+auto
        var pages = new HorizontalStackLayout { Spacing = 6 };
        pages.Children.Add(new Label { Text = "Pages", VerticalTextAlignment = TextAlignment.Center });
        for (var n = ReaderSettings.MinPages; n <= ReaderSettings.MaxPages; n++)
        {
            var count = n;
            var b = new Button { Text = n.ToString(), FontAttributes = _preferredPages == n ? FontAttributes.Bold : FontAttributes.None };
            b.Clicked += (_, _) =>
            {
                _preferredPages = count;
                SaveViewState();
                _ = EvalAsync($"chordDesk.setPreferred({count})");
                BuildTools();
            };
            pages.Children.Add(b);
        }
        AddToolGroup(pages);

        // mode
        var mode = new HorizontalStackLayout { Spacing = 6 };
        mode.Children.Add(new Label { Text = "Mode", VerticalTextAlignment = TextAlignment.Center });
        var modeBtn = new Button { Text = _continuous ? "Continuous" : "Paged" };
        modeBtn.Clicked += (_, _) =>
        {
            _continuous = !_continuous;
            SaveViewState();
            _ = RebuildAsync(keepPosition: false);
            BuildTools();
        };
        mode.Children.Add(modeBtn);
        var awake = new Button { Text = _keepAwake ? "Awake ✓" : "Awake" };
        awake.Clicked += (_, _) =>
        {
            _keepAwake = !_keepAwake;
            DeviceDisplay.Current.KeepScreenOn = _keepAwake;
            _screenOnApplied = _keepAwake;
            SaveViewState();
            BuildTools();
        };
        mode.Children.Add(new Label { Text = "Screen", VerticalTextAlignment = TextAlignment.Center });
        mode.Children.Add(awake);
        AddToolGroup(mode);

        // font + auto speed
        var row = new HorizontalStackLayout { Spacing = 6 };
        row.Children.Add(new Label { Text = "Font", VerticalTextAlignment = TextAlignment.Center });
        var smaller = new Button { Text = "A−" };
        smaller.Clicked += (_, _) => BumpFont(-0.1);
        var larger = new Button { Text = "A+" };
        larger.Clicked += (_, _) => BumpFont(0.1);
        row.Children.Add(smaller);
        row.Children.Add(larger);
        row.Children.Add(new Label { Text = "Auto", VerticalTextAlignment = TextAlignment.Center });
        row.Children.Add(SpeedPicker());
        AddToolGroup(row);

        // chart row: transpose / capo / naming / spelling / actions
        var tr = new HorizontalStackLayout { Spacing = 6 };
        var trLabel = new Label { Text = "Transpose", VerticalTextAlignment = TextAlignment.Center };
        SemanticProperties.SetHint(trLabel, TransposeHint);
        tr.Children.Add(trLabel);
        var flat = new Button { Text = "♭" };
        flat.Clicked += (_, _) => TransposeBy(-1);
        var sharp = new Button { Text = "♯" };
        sharp.Clicked += (_, _) => TransposeBy(1);
        tr.Children.Add(flat);
        tr.Children.Add(new Label { Text = FmtOffset(_transpose), VerticalTextAlignment = TextAlignment.Center });
        tr.Children.Add(sharp);
        if (_transpose != 0)
        {
            var reset = new Button { Text = "Reset" };
            reset.Clicked += (_, _) => SetTranspose(0);
            tr.Children.Add(reset);
        }
        AddToolGroup(tr, chartRow: true);

        var cp = new HorizontalStackLayout { Spacing = 6 };
        cp.Children.Add(new Label { Text = "Capo", VerticalTextAlignment = TextAlignment.Center });
        var cDown = new Button { Text = "−" };
        cDown.Clicked += (_, _) => CapoBy(-1);
        var cUp = new Button { Text = "+" };
        cUp.Clicked += (_, _) => CapoBy(1);
        cp.Children.Add(cDown);
        cp.Children.Add(new Label { Text = EffectiveCapo > 0 ? EffectiveCapo.ToString() : "None", VerticalTextAlignment = TextAlignment.Center });
        cp.Children.Add(cUp);
        AddToolGroup(cp, chartRow: true);

        var nm = new HorizontalStackLayout { Spacing = 6 };
        nm.Children.Add(new Label { Text = "Chord names", VerticalTextAlignment = TextAlignment.Center });
        var namingPicker = new Picker { WidthRequest = 130 };
        namingPicker.Items.Add("As written");
        namingPicker.Items.Add("C D E");
        namingPicker.Items.Add("Do Re Mi");
        namingPicker.SelectedIndex = _naming switch
        {
            ChordNaming.English => 1,
            ChordNaming.Italian => 2,
            _ => 0,
        };
        namingPicker.SelectedIndexChanged += (_, _) =>
        {
            _naming = namingPicker.SelectedIndex switch
            {
                1 => ChordNaming.English,
                2 => ChordNaming.Italian,
                _ => ChordNaming.Original,
            };
            SaveViewState();
            _ = RebuildAsync(keepPosition: true);
        };
        nm.Children.Add(namingPicker);
        var spell = new Button { Text = _preferFlats ? "♭ ✓" : "♭" };
        spell.Clicked += (_, _) =>
        {
            _preferFlats = !_preferFlats;
            SaveViewState();
            _ = RebuildAsync(keepPosition: true);
            BuildTools();
        };
        nm.Children.Add(spell);
        AddToolGroup(nm, chartRow: true);

        // actions
        var actions = new HorizontalStackLayout { Spacing = 6 };
        var edit = new Button { Text = "Edit" };
        edit.Clicked += (_, _) => EditRequested?.Invoke();
        var print = new Button { Text = "Print" };
        print.Clicked += (_, _) => PrintRequested?.Invoke();
        var del = NativeActionButtons.Delete();
        del.Clicked += (_, _) => DeleteRequested?.Invoke();
        actions.Children.Add(edit);
        actions.Children.Add(print);
        actions.Children.Add(del);
        AddToolGroup(actions, chartRow: true);

#if !WINDOWS
        // the long explanation stays inline in the stacked mobile layout;
        // on Windows it is the Transpose label's semantic hint instead
        _tools.Children.Add(new Label
        {
            Text = TransposeHint,
            FontSize = 11, Opacity = 0.65,
        });
#endif
    }

    /// <summary>Adds a tool group — on Windows view controls go to the top
    /// row and chart controls (<paramref name="chartRow"/>) to the second;
    /// each row is separated by thin strokes and both scroll as one strip.</summary>
    private void AddToolGroup(View group, bool chartRow = false)
    {
#if WINDOWS
        var row = chartRow ? _toolsChartRow : _toolsViewRow;
        if (row.Children.Count > 0)
        {
            var separator = new BoxView
            {
                WidthRequest = 1,
                Margin = new Thickness(0, 4),
                VerticalOptions = LayoutOptions.Fill,
            };
            separator.SetAppThemeColor(BoxView.ColorProperty,
                Color.FromArgb(AppPalette.DividerLight), Color.FromArgb(AppPalette.DividerDark));
            row.Children.Add(separator);
        }
        row.Children.Add(group);
#else
        _tools.Children.Add(group);
#endif
    }

    private Picker SpeedPicker()
    {
        var prefs = _f.Preferences;
        var songId = _song?.Document.Id;
        var picker = new Picker { WidthRequest = 110 };
        var customIndex = -1; // a saved non-preset value gets its own item so the picker tells the truth
        if (_continuous)
        {
            var current = songId is Guid id ? prefs.GetScrollSpeed(id) : prefs.ScrollSpeed;
            foreach (var px in ContinuousSpeeds)
                picker.Items.Add($"{px:0} px/s");
            var idx = Array.FindIndex(ContinuousSpeeds, v => Math.Abs(v - current) < 0.001);
            if (idx < 0)
            {
                customIndex = picker.Items.Count;
                picker.Items.Add($"{current:0} px/s");
                idx = customIndex;
            }
            picker.SelectedIndex = idx;
        }
        else
        {
            var current = songId is Guid id ? prefs.GetPagedIntervalMs(id) : prefs.PagedIntervalMs;
            foreach (var s in PagedSeconds)
                picker.Items.Add($"{s} s");
            var idx = Array.FindIndex(PagedSeconds, v => v * 1000 == current);
            if (idx < 0)
            {
                customIndex = picker.Items.Count;
                picker.Items.Add($"{current / 1000.0:0.#} s");
                idx = customIndex;
            }
            picker.SelectedIndex = idx;
        }
        picker.SelectedIndexChanged += (_, _) =>
        {
            if (picker.SelectedIndex < 0 || picker.SelectedIndex == customIndex || songId is not Guid id)
                return; // the custom item already equals the stored value
            if (_continuous)
                prefs.SetScrollSpeed(id, ContinuousSpeeds[picker.SelectedIndex]);
            else
                prefs.SetPagedIntervalMs(id, PagedSeconds[picker.SelectedIndex] * 1000);
        };
        return picker;
    }

    private void BumpFont(double delta)
    {
        _fontScale = Math.Clamp(_fontScale + delta, ReaderSettings.MinFontScale, ReaderSettings.MaxFontScale);
        SaveViewState();
        _ = RebuildAsync(keepPosition: true);
    }

    private void TransposeBy(int delta) => SetTranspose(Math.Clamp(_transpose + delta, -ReaderSettings.MaxTranspose, ReaderSettings.MaxTranspose));

    private void SetTranspose(int value)
    {
        _transpose = value;
        if (_song is not null)
            _f.Preferences.SetTranspose(_song.Document.Id, value);
        BuildTools(); // refresh the value label + Reset visibility immediately
        _ = RebuildAsync(keepPosition: true);
    }

    private void CapoBy(int delta)
    {
        _capoOverride = Math.Clamp(EffectiveCapo + delta, ReaderSettings.MinCapo, ReaderSettings.MaxCapo);
        SaveViewState();
        BuildTools(); // refresh the "None"/fret label immediately
        _ = RebuildAsync(keepPosition: true);
    }

    private static string FmtOffset(int n) => n > 0 ? $"+{n}" : n.ToString();

    private async Task ToggleAutoAsync()
    {
        if (_autoRunning)
        {
            _autoRunning = false;
            await EvalAsync("chordDesk.stopAuto()");
        }
        else if (_continuous)
        {
            var px = _song is { } s ? _f.Preferences.GetScrollSpeed(s.Document.Id) : _f.Preferences.ScrollSpeed;
            _autoRunning = true;
            await EvalAsync($"chordDesk.startContinuousAuto(document.querySelector('.sheet-scroll'), {px.ToString("0", System.Globalization.CultureInfo.InvariantCulture)})");
        }
        else
        {
            var ms = _song is { } s ? _f.Preferences.GetPagedIntervalMs(s.Document.Id) : _f.Preferences.PagedIntervalMs;
            _autoRunning = true;
            await EvalAsync($"chordDesk.startPagedAuto({ms})");
        }
        RefreshChrome();
    }

    // ---- chord popup ----

    private void ShowChord(string token)
    {
        _voicingToken = token;
        _voicingTuning = GuitarTuning.TryResolve(_song?.Document.Metadata.Tuning);
        _voicings = _voicingTuning is null
            ? Array.Empty<GuitarVoicing>()
            : GuitarDiagramLookup.FindVariations(token, _voicingTuning);
        _voicingIndex = 0;
        ShowVoicing();
        _chordOverlay.IsVisible = true;
    }

    /// <summary>Renders the card for the current voicing — one shape at a
    /// time, stepped through with Prev/Next.</summary>
    private void ShowVoicing()
    {
        var box = new VerticalStackLayout { Spacing = 8 };

        var head = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Auto),
            },
        };
        head.Add(new Label { Text = _voicingToken, FontAttributes = FontAttributes.Bold, FontSize = 18, VerticalTextAlignment = TextAlignment.Center }, 0, 0);
        if (_voicingTuning is not null)
            head.Add(new Label { Text = _voicingTuning.Name, FontSize = 11, Opacity = 0.6, VerticalTextAlignment = TextAlignment.Center, HorizontalTextAlignment = TextAlignment.End }, 1, 0);
        var close = new Button { Text = "✕", WidthRequest = 32, HeightRequest = 32, Padding = new Thickness(0) };
        close.Clicked += (_, _) => CloseChord();
        head.Add(close, 2, 0);
        box.Children.Add(head);

        if (_voicingTuning is null)
        {
            box.Children.Add(new Label
            {
                Text = $"Tuning “{_song?.Document.Metadata.Tuning}” is not one ChordDesk can diagram — pick a supported tuning in Tools.",
            });
        }
        else if (_voicings.Count == 0)
        {
            box.Children.Add(new Label
            {
                Text = $"No supported shape for “{_voicingToken}” in this tuning. Supported: major, minor, 7, m7, maj7, sus2, sus4, dim, aug, 5, add9.",
            });
        }
        else
        {
            var voicing = _voicings[_voicingIndex];
            var board = new GraphicsView
            {
                Drawable = new FretboardDrawable(voicing, dark: CurrentDark),
                WidthRequest = 190,
                HeightRequest = 190,
                HorizontalOptions = LayoutOptions.Center,
            };
            SemanticProperties.SetDescription(board,
                $"Voicing {_voicingIndex + 1}, frets low string to high string: {DescribeFrets(voicing)}");
            box.Children.Add(board);

            if (_voicings.Count > 1)
            {
                var stepper = new HorizontalStackLayout { Spacing = 12, HorizontalOptions = LayoutOptions.Center };
                var prev = new Button { Text = "◀ Prev", IsEnabled = _voicingIndex > 0 };
                prev.Clicked += (_, _) => { _voicingIndex--; ShowVoicing(); };
                var next = new Button { Text = "Next ▶", IsEnabled = _voicingIndex < _voicings.Count - 1 };
                next.Clicked += (_, _) => { _voicingIndex++; ShowVoicing(); };
                stepper.Children.Add(prev);
                stepper.Children.Add(new Label
                {
                    Text = $"Voicing {_voicingIndex + 1} of {_voicings.Count}",
                    FontSize = 12, Opacity = 0.7, VerticalTextAlignment = TextAlignment.Center,
                });
                stepper.Children.Add(next);
                box.Children.Add(stepper);
            }
        }

        _chordCard.Content = new ScrollView { Content = box };
    }

    private static string DescribeFrets(GuitarVoicing voicing)
    {
        var names = new[] { "E", "A", "D", "G", "B", "e" };
        return string.Join(", ", voicing.Frets.Select((f, i) =>
            $"{names[Math.Min(i, names.Length - 1)]} {(f < 0 ? "muted" : f == 0 ? "open" : $"fret {f}")}"));
    }

    private void CloseChord() => _chordOverlay.IsVisible = false;
}
