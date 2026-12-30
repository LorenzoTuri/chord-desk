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
    private readonly Scores.NativeScoreView _score = new() { IsVisible = false };

    private readonly Button _pagePrev = new() { Text = "◀" };
    private readonly Button _pageNext = new() { Text = "▶" };
    private readonly Button _songPrev = new() { Text = "⏮ Prev" };
    private readonly Button _songNext = new() { Text = "Next ⏭" };
    private readonly Button _autoButton = new() { Text = "Auto" };
    private readonly Button _liveButton = new() { Text = "Live" };
    private readonly Button _toolsButton = new() { Text = "Tools" };
    private readonly Button _scoreActions = new() { Text = "Score options", IsVisible = false };
    private readonly Button _livePrev = new() { Text = "◀" };
    private readonly Button _liveNext = new() { Text = "▶" };
#if WINDOWS
    private readonly View _chartActions; // Windows action cluster — hidden for score songs
#endif
    private CancellationTokenSource? _scoreLoadCts;
    private int _scoreLoadSerial;
    private bool _scoreMode;
    private readonly HorizontalStackLayout _toolbar = new() { Spacing = 6, Padding = new Thickness(8, 4) };
    private readonly View _toolbarChrome; // the whole top row — hidden in Live
    private readonly HorizontalStackLayout _liveBar = new() { Spacing = 6, Padding = new Thickness(8, 4), IsVisible = false };
    private readonly ScrollView _toolsScroll;
    private readonly Layout _tools;
    private Label? _audioNote;
    private bool _openingAudio;
#if WINDOWS
    private readonly HorizontalStackLayout _toolsRow = new() { Spacing = 8 };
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
    private bool _simplify;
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
    public event Action? ScoreOptionsRequested;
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
        _toolsButton.Clicked += (_, _) => ToggleTools();
        _scoreActions.Clicked += (_, _) => ScoreOptionsRequested?.Invoke();
        _liveButton.Clicked += (_, _) => SetLive(true);
        _toolbar.Children.Add(back);
        _toolbar.Children.Add(_songPrev);
        _toolbar.Children.Add(_songNext);
        _toolbar.Children.Add(_pagePrev);
        _toolbar.Children.Add(_pageNext);
        _toolbar.Children.Add(_autoButton);
        _toolbar.Children.Add(_toolsButton);
        _toolbar.Children.Add(_scoreActions);
        _toolbar.Children.Add(_liveButton);

#if WINDOWS
        // desktop: one compact row under the toolbar, scrolled
        // horizontally at narrow width; mobile keeps stacked groups
        _tools = new VerticalStackLayout
        {
            Spacing = 2,
            Padding = new Thickness(8, 2),
            Children = { _toolsRow },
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
            MaximumHeightRequest = 54, // one compact row + scrollbar room
#else
            MaximumHeightRequest = 280,
#endif
        };

        var liveBack = new Button { Text = "◀" };
        liveBack.Clicked += (_, _) => { SetLive(false); BackRequested?.Invoke(); };
        var liveExit = new Button { Text = "Exit" };
        liveExit.Clicked += (_, _) => SetLive(false);
        _livePrev.Clicked += (_, _) => _ = StepPageAsync(-1);
        _liveNext.Clicked += (_, _) => _ = StepPageAsync(1);
        _liveBar.Children.Add(liveBack);
        _liveBar.Children.Add(_livePrev);
        _liveBar.Children.Add(_liveNext);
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
#if WINDOWS
        // top row: toolbar left (scrolls when clipped), actions right
        var edit = NativeActionButtons.Edit();
        edit.Clicked += (_, _) => EditRequested?.Invoke();
        var print = NativeActionButtons.Print();
        print.Clicked += (_, _) => PrintRequested?.Invoke();
        var del = NativeActionButtons.Delete();
        del.Clicked += (_, _) => DeleteRequested?.Invoke();
        var actions = new HorizontalStackLayout { Spacing = 6, Padding = new Thickness(8, 4) };
        actions.Children.Add(edit);
        actions.Children.Add(print);
        actions.Children.Add(del);
        var topRow = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto),
            },
        };
        topRow.Add(new ScrollView { Orientation = ScrollOrientation.Horizontal, Content = _toolbar }, 0, 0);
        topRow.Add(actions, 1, 0);
        _toolbarChrome = topRow;
        _chartActions = actions;
#else
        _toolbarChrome = _toolbar;
#endif
        grid.Add(_toolbarChrome, 0, 0);
        grid.Add(_toolsScroll, 0, 1);
#if !WINDOWS
        grid.Add(_sectionsScroll, 0, 2); // Windows: the workspace hosts the strip
#endif
        grid.Add(_web, 0, 3);
        grid.Add(_score, 0, 3); // overlaps _web — only one visible at a time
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
        _scoreMode = song.Document.ScoreFile is not null;
        _chart = _scoreMode
            ? new SheetChart(null, null, Array.Empty<SheetSection>())
            : SheetParser.ForDocument(song.Document, song.Images);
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
            _simplify = view.Simplify;
            _toolsOpen = view.ToolsOpen;
            if (_toolsOpen && !_scoreMode)
                BuildTools();
            _toolsScroll.IsVisible = !_live && !_scoreMode && _toolsOpen;
        }
        _loaded = false;
        RebuildSectionChips();
        if (_scoreMode)
        {
            _ = LoadScoreAsync(song);
        }
        else
        {
            CancelScoreLoad();
            _ = RebuildAsync(keepPosition: false);
        }
        RefreshChrome();
    }

    /// <summary>The current song renders through the score reader.</summary>
    public bool IsScoreMode => _scoreMode;

    /// <summary>Print is offered for scores only when the platform surface
    /// can actually print the score WebView.</summary>
    public bool CanPrintScore => _scoreMode;

    /// <summary>Prints the score via the platform print UI; false when the
    /// engine surface isn't up yet.</summary>
    public bool PrintScore() => _scoreMode && _score.TryPrint();

    private void CancelScoreLoad()
    {
        _scoreLoadSerial++;
        var cts = _scoreLoadCts;
        _scoreLoadCts = null;
        cts?.Cancel();
        cts?.Dispose();
        _ = _score.PauseAsync();
    }

    /// <summary>Fetches the referenced score companion through the session
    /// and hands the bounded bytes to the WebView reader — superseded or
    /// timed-out loads just stop reporting; only the latest load paints.
    /// </summary>
    private async Task LoadScoreAsync(SongSnapshot song)
    {
        CancelScoreLoad();
        var serial = _scoreLoadSerial;
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        _scoreLoadCts = cts;
        try
        {
            var payload = await _f.Session.OpenSongScoreAsync(song.Document.Id, cts.Token);
            if (serial != _scoreLoadSerial || cts.IsCancellationRequested)
                return;
            if (payload is null)
            {
                ShowError("The referenced score file is missing or invalid — check the library or replace it.");
                return;
            }
            await _score.LoadAsync(payload, song.Document.Id, cts.Token);
        }
        catch (OperationCanceledException)
        {
            if (serial == _scoreLoadSerial)
                ShowError("The score took too long to load — reopen the song to retry.");
        }
        catch (Exception ex)
        {
            if (serial == _scoreLoadSerial)
                ShowError($"Could not load the score: {ex.Message}");
        }
        finally
        {
            if (serial == _scoreLoadSerial)
            {
                _scoreLoadCts = null;
                cts.Dispose();
            }
        }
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

    /// <summary>Pause auto-scroll and release the screen while offscreen;
    /// an active reader always keeps the display awake — auto-scroll and
    /// Live are never restarted from a navigation. KeepScreenOn is only
    /// cleared when this reader set it, so pausing a background reader can't
    /// steal the foreground one's keep-awake. Simplify is shared with the
    /// editor preview, so activation re-reads it and rebuilds only on a
    /// real change.</summary>
    public async Task SetActive(bool active)
    {
        if (active)
        {
            DeviceDisplay.Current.KeepScreenOn = true;
            _screenOnApplied = true;
            ApplyReaderTheme(); // may have missed a switch while inactive
            if (_song is not null && !_scoreMode)
            {
                var view = _f.Preferences.GetSongView(_song.Document.Id);
                if (view.Simplify != _simplify)
                {
                    _simplify = view.Simplify;
                    if (_toolsOpen)
                        BuildTools();
                    _ = RebuildAsync(keepPosition: true);
                }
            }
            return;
        }
        _autoRunning = false;
        _chordOverlay.IsVisible = false; // a hidden reader keeps no popup
        if (_scoreMode)
            _ = _score.PauseAsync(); // playback never resumes offscreen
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
        // KeepAwake is a legacy field — the reader always keeps the screen on
        _f.Preferences.SetSongView(_song.Document.Id, new SongReaderViewState(
            _preferredPages, _fontScale, _naming, _continuous,
            _capoOverride, _preferFlats, KeepAwake: true, _toolsOpen, _simplify));
    }

    private string BuildHtml()
    {
        var doc = _song!.Document;
        return ReaderEngine.BuildHtml(
            _chart, doc.Metadata.Title, doc.Metadata.Artist,
            PrintHtmlBuilder.MetaLine(doc.Metadata, EffectiveCapo, _transpose,
                includePlayingDetails: false),
            _transpose, _preferFlats, _naming,
            _fontScale, _preferredPages, _continuous,
            dark: CurrentDark, subtitle: doc.Metadata.Subtitle, simplify: _simplify,
            tone: doc.Metadata.Key, capo: EffectiveCapo);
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
        if (_scoreMode)
            return; // score songs have no chord tools — Score options instead
        _toolsOpen = !_toolsOpen;
        _toolsScroll.IsVisible = !_live && _toolsOpen;
        if (_toolsOpen)
            BuildTools();
        SaveViewState();
    }

    private void SetLive(bool on)
    {
        _live = on;
        _toolbarChrome.IsVisible = !on;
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
        if (_scoreMode)
        {
            // score surface replaces the chart engine: no page stepping,
            // auto-scroll, chord tools or chart actions — back, setlist
            // stepping, Live and Score options stay
            _pagePrev.IsVisible = _pageNext.IsVisible = false;
            _livePrev.IsVisible = _liveNext.IsVisible = false;
            _autoButton.IsVisible = false;
            _toolsButton.IsVisible = false;
            _toolsScroll.IsVisible = false;
            _sectionsScroll.IsVisible = false;
#if WINDOWS
            _chartActions.IsVisible = false;
#endif
            _web.IsVisible = false;
            _score.IsVisible = true;
            _scoreActions.IsVisible = true;
            _songPrev.IsVisible = _songNext.IsVisible = _entries is not null;
            _songPrev.IsEnabled = AvailableIndex(-1) is not null;
            _songNext.IsEnabled = AvailableIndex(1) is not null;

            var scoreBits = new List<string> { ScoreKindLabel(_song!.Document.ScoreFile!) };
            if (_entries is not null)
                scoreBits.Add($"Song {_entryIndex + 1} of {_entries.Count}");
            _status.Text = string.Join("  ·  ", scoreBits);
            return;
        }

        _scoreActions.IsVisible = false;
        _score.IsVisible = false;
        _web.IsVisible = true;
        _autoButton.IsVisible = true;
        _toolsButton.IsVisible = true;
        _livePrev.IsVisible = _liveNext.IsVisible = true;
#if WINDOWS
        _chartActions.IsVisible = true;
#endif
        _toolsScroll.IsVisible = !_live && _toolsOpen;
        _sectionsScroll.IsVisible = !_live && _sectionsRow.Children.Count > 0;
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

    /// <summary>Display name for the score companion's container kind.</summary>
    private static string ScoreKindLabel(string leaf) =>
        Path.GetExtension(leaf) switch
        {
            ".musicxml" or ".xml" or ".mxl" => "MusicXML score",
            _ => "Guitar Pro score",
        };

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
        _toolsRow.Children.Clear();
#else
        _tools.Children.Clear();
#endif

        // pages: 0 = continuous scrolling, 1..3 = pages per spread
        var pages = new HorizontalStackLayout { Spacing = 6 };
        pages.Children.Add(new Label { Text = "Pages", VerticalTextAlignment = TextAlignment.Center });
        var selected = _continuous ? 0 : _preferredPages;
        for (var n = 0; n <= ReaderSettings.MaxPages; n++)
        {
            var count = n;
            var b = new Button { Text = n.ToString(), FontAttributes = selected == n ? FontAttributes.Bold : FontAttributes.None };
            SemanticProperties.SetDescription(b, n == 0 ? "Continuous scrolling" : $"{n} pages");
            ToolTipProperties.SetText(b, n == 0 ? "Continuous scrolling" : $"Show {n} pages");
            b.Clicked += (_, _) =>
            {
                var wasContinuous = _continuous;
                _continuous = count == 0;
                if (!_continuous)
                    _preferredPages = count;
                SaveViewState();
                if (wasContinuous != _continuous)
                    _ = RebuildAsync(keepPosition: true);
                else if (!_continuous)
                    _ = EvalAsync($"chordDesk.setPreferred({count})");
                BuildTools();
            };
            pages.Children.Add(b);
        }
        AddToolGroup(pages);

#if !WINDOWS
        // audio attachments play in the device's own player — only slots
        // the chart actually references get a button; on Windows the group
        // is appended last so it never precedes the basic controls
        if (AudioGroup() is { } audioGroup)
            AddToolGroup(audioGroup);
#endif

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

        // chart row: transpose / capo — side-by-side equal columns on
        // Android, compact horizontal groups on Windows. The center value
        // doubles as the reset; capo always shows the fret number (0, not
        // "None").
#if WINDOWS
        var tr = new HorizontalStackLayout { Spacing = 6 };
        var trLabel = new Label { Text = "Transpose", VerticalTextAlignment = TextAlignment.Center };
        SemanticProperties.SetHint(trLabel, TransposeHint);
        tr.Children.Add(trLabel);
        tr.Children.Add(StepperButton("♭", "Transpose down a semitone", () => TransposeBy(-1)));
        tr.Children.Add(ValueButton(FmtOffset(_transpose), $"Transpose {FmtOffset(_transpose)}",
            _transpose != 0 ? () => SetTranspose(0) : null));
        tr.Children.Add(StepperButton("♯", "Transpose up a semitone", () => TransposeBy(1)));
        AddToolGroup(tr);

        var cp = new HorizontalStackLayout { Spacing = 6 };
        cp.Children.Add(new Label { Text = "Capo", VerticalTextAlignment = TextAlignment.Center });
        cp.Children.Add(StepperButton("−", "Capo down", () => CapoBy(-1)));
        cp.Children.Add(ValueButton(EffectiveCapo.ToString(), $"Capo fret {EffectiveCapo}",
            _capoOverride is not null ? () => SetCapoOverride(null) : null));
        cp.Children.Add(StepperButton("+", "Capo up", () => CapoBy(1)));
        AddToolGroup(cp);
#else
        var pair = new Grid
        {
            ColumnSpacing = 8,
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Star),
            },
        };
        pair.Add(StepperColumn("Transpose", TransposeHint,
            "♭", "Transpose down a semitone", () => TransposeBy(-1),
            FmtOffset(_transpose), $"Transpose {FmtOffset(_transpose)}",
            _transpose != 0 ? () => SetTranspose(0) : null,
            "♯", "Transpose up a semitone", () => TransposeBy(1)), 0, 0);
        pair.Add(StepperColumn("Capo", null,
            "−", "Capo down", () => CapoBy(-1),
            EffectiveCapo.ToString(), $"Capo fret {EffectiveCapo}",
            _capoOverride is not null ? () => SetCapoOverride(null) : null,
            "+", "Capo up", () => CapoBy(1)), 1, 0);
        _tools.Children.Add(pair);
#endif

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
        var simp = new Button { Text = _simplify ? "Simplify ✓" : "Simplify" };
        SemanticProperties.SetDescription(simp, "Simplify chords to the bare root");
        ToolTipProperties.SetText(simp, "Simplify chords to the bare root — the stored chart is untouched");
        simp.Clicked += (_, _) =>
        {
            _simplify = !_simplify;
            SaveViewState();
            _ = RebuildAsync(keepPosition: true);
            BuildTools();
        };
        nm.Children.Add(simp);
        AddToolGroup(nm);

#if WINDOWS
        // audio rides last on desktop — after Pages, Font/Auto, Transpose,
        // Capo and the naming controls, never ahead of them
        if (AudioGroup() is { } audioGroup)
            AddToolGroup(audioGroup);
#endif

#if !WINDOWS
        // the long explanation stays inline in the stacked mobile layout;
        // on Windows it is the Transpose label's semantic hint instead
        _tools.Children.Add(new Label
        {
            Text = TransposeHint,
            FontSize = 11, Opacity = 0.65,
        });

        // actions ride the last tools row on mobile; on Windows they are
        // pinned to the right of the top toolbar row instead
        var actions = new HorizontalStackLayout { Spacing = 6 };
        var edit = NativeActionButtons.Edit();
        edit.Clicked += (_, _) => EditRequested?.Invoke();
        var print = NativeActionButtons.Print();
        print.Clicked += (_, _) => PrintRequested?.Invoke();
        var del = NativeActionButtons.Delete();
        del.Clicked += (_, _) => DeleteRequested?.Invoke();
        actions.Children.Add(edit);
        actions.Children.Add(print);
        actions.Children.Add(del);
        _tools.Children.Add(actions);
#endif
    }

    /// <summary>Adds a tool group — on Windows a thin themed divider
    /// separates it from the previous group in the single scrolling row;
    /// Android stacks groups without dividers.</summary>
    private void AddToolGroup(View group)
    {
#if WINDOWS
        if (_toolsRow.Children.Count > 0)
        {
            var separator = new BoxView
            {
                WidthRequest = 1,
                Margin = new Thickness(0, 4),
                VerticalOptions = LayoutOptions.Fill,
            };
            separator.SetAppThemeColor(BoxView.ColorProperty,
                Color.FromArgb(AppPalette.DividerLight), Color.FromArgb(AppPalette.DividerDark));
            _toolsRow.Children.Add(separator);
        }
        _toolsRow.Children.Add(group);
#else
        _tools.Children.Add(group);
#endif
    }

    /// <summary>
    /// The Audio tool group — one button per referenced slot, opening the
    /// OS player. Null when the chart has no audio references.
    /// </summary>
    private View? AudioGroup()
    {
        var m = _song?.Document.Metadata;
        if (m?.OriginalAudio is null && m?.RecordedAudio is null)
            return null;
        var box = new VerticalStackLayout { Spacing = 4 };
        var row = new HorizontalStackLayout { Spacing = 6 };
        row.Children.Add(new Label { Text = "Audio", VerticalTextAlignment = TextAlignment.Center });
        if (m?.OriginalAudio is not null)
            row.Children.Add(AudioButton("Play Original ▶", "Play original audio in the device player", original: true));
        if (m?.RecordedAudio is not null)
            row.Children.Add(AudioButton("Play Recorded ▶", "Play recorded audio in the device player", original: false));
        box.Children.Add(row);
        _audioNote = new Label { FontSize = 11, Opacity = 0.7, MaximumWidthRequest = 480 };
        box.Children.Add(_audioNote);
        return box;
    }

    private Button AudioButton(string text, string description, bool original)
    {
        var b = new Button { Text = text };
        SemanticProperties.SetDescription(b, description);
        ToolTipProperties.SetText(b, description);
        b.Clicked += (_, _) => _ = PlayAudioAsync(original);
        return b;
    }

    /// <summary>
    /// Copies the referenced attachment into the app cache under its
    /// immutable leaf name — atomically replacing any stale copy — and hands
    /// it to the OS player via the Launcher. The library file itself is
    /// never passed out; failures surface as a short note in the group.
    /// </summary>
    private async Task PlayAudioAsync(bool original)
    {
        var name = original
            ? _song?.Document.Metadata.OriginalAudio
            : _song?.Document.Metadata.RecordedAudio;
        if (name is null || _song is null || _openingAudio)
            return; // rapid double-taps fold into the in-flight open
        _openingAudio = true;
        var dir = Path.Combine(FileSystem.Current.CacheDirectory, "audio");
        var tmp = Path.Combine(dir, $"{name}.{Guid.NewGuid():N}.tmp");
        var tmpOwned = false;
        try
        {
            await using var stream = await _f.Session.OpenSongAudioAsync(_song.Document.Id, name);
            if (stream is null)
            {
                ShowAudioStatus("Couldn't open the audio — reopen the chart and try again.");
                return;
            }
            Directory.CreateDirectory(dir);
            var target = Path.Combine(dir, name);
            // bounded copy — the stream is never trusted to stop at the cap
            using (var outFile = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                tmpOwned = true;
                var buffer = new byte[81920];
                long total = 0;
                int n;
                while ((n = await stream.ReadAsync(buffer, 0, buffer.Length)) > 0)
                {
                    total += n;
                    if (total > SongAudioReference.MaxBytes)
                        throw new InvalidDataException("The audio file exceeds the 25 MB limit.");
                    await outFile.WriteAsync(buffer, 0, n);
                }
            }
            File.Move(tmp, target, overwrite: true);
            tmpOwned = false; // it became the cache entry — not ours to clean
            var opened = await Launcher.Default.OpenAsync(
                new OpenFileRequest("Play recording", new ReadOnlyFile(target, "audio/mpeg")));
            ShowAudioStatus(opened ? null : "No app on this device can play MP3 audio.");
        }
        catch (Exception ex)
        {
            ShowAudioStatus($"Couldn't play the audio — {ex.Message}");
        }
        finally
        {
            _openingAudio = false;
            if (tmpOwned)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private void ShowAudioStatus(string? text)
    {
        if (_audioNote is not null)
            _audioNote.Text = text;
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

    /// <summary>Compact stepper — small min-width so transpose/capo pairs
    /// fit beside each other on a phone.</summary>
    private static Button StepperButton(string text, string name, Action act)
    {
        var b = new Button { Text = text, Padding = new Thickness(6, 0), MinimumWidthRequest = 40, MinimumHeightRequest = 36 };
        SemanticProperties.SetDescription(b, name);
        b.Clicked += (_, _) => act();
        return b;
    }

    /// <summary>The stepper's center value — reads as ink, and tapping it
    /// resets when <paramref name="reset"/> is supplied (semantics + tooltip
    /// announce the affordance, no separate Reset button).</summary>
    private static Button ValueButton(string text, string name, Action? reset)
    {
        var b = new Button
        {
            Text = text,
            Padding = new Thickness(2, 0),
            WidthRequest = 36,
            BackgroundColor = Colors.Transparent,
            BorderWidth = 0,
        };
        b.SetAppThemeColor(Button.TextColorProperty,
            Color.FromArgb(AppPalette.InkLight), Color.FromArgb(AppPalette.InkDark));
        SemanticProperties.SetDescription(b, name);
        if (reset is not null)
        {
            SemanticProperties.SetHint(b, "Activates reset");
            ToolTipProperties.SetText(b, "Reset");
            b.Clicked += (_, _) => reset();
        }
        return b;
    }

    /// <summary>One column of the Android transpose/capo pair — header over
    /// centered −/value/+ controls.</summary>
    private static VerticalStackLayout StepperColumn(
        string header, string? hint,
        string downText, string downName, Action onDown,
        string valueText, string valueName, Action? onReset,
        string upText, string upName, Action onUp)
    {
        var head = new Label { Text = header, FontSize = 11, Opacity = 0.7, HorizontalTextAlignment = TextAlignment.Center };
        if (hint is not null)
            SemanticProperties.SetHint(head, hint);
        var controls = new HorizontalStackLayout { Spacing = 4, HorizontalOptions = LayoutOptions.Center };
        controls.Children.Add(StepperButton(downText, downName, onDown));
        controls.Children.Add(ValueButton(valueText, valueName, onReset));
        controls.Children.Add(StepperButton(upText, upName, onUp));
        return new VerticalStackLayout { Spacing = 2, Children = { head, controls } };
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

    private void CapoBy(int delta) =>
        SetCapoOverride(Math.Clamp(EffectiveCapo + delta, ReaderSettings.MinCapo, ReaderSettings.MaxCapo));

    /// <summary>null clears the override — the chart's own capo shows again.</summary>
    private void SetCapoOverride(int? value)
    {
        _capoOverride = value;
        SaveViewState();
        BuildTools(); // refresh the fret label immediately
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
