using System.Text;
using ChordDesk.App.Features.Settings;
using ChordDesk.App.Native.Sheets;
using ChordDesk.Core.Library;
using ChordDesk.Core.Songs;
using ChordDesk.Core.Sync;

namespace ChordDesk.App.Native.Songs;

/// <summary>
/// Native chart editor (a workspace task): typed entries for the common
/// metadata, editable rows for legacy/custom fields, raw multiline body,
/// debounced autosave (saved charts only, always on), conflict handling
/// with explicit Reload / Save-as-copy, and a dirty-edit close guard.
/// Unknown headers and unmapped fields are preserved verbatim through
/// <c>document with { … }</c> — nothing is silently dropped.
/// </summary>
internal sealed class SongEditorView : WorkspaceTaskView
{
    private const int AutosaveDelayMs = 1500;

    private readonly NativeWorkspaceFeatures _f;
    private readonly EditorActionMenu _menu;
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    private SongDocument _doc;
    private SongSnapshot? _expected;
    private bool _isNew;
    private SyncItemMetadata? _initialMetadata;
    private bool _dirty;
    private int _editGen;
    private bool _writeInProgress;
    private bool _populating;
    private bool _closing;
    private string? _conflict;
    private CancellationTokenSource? _autosaveCts;
    /// <summary>PNG bytes pasted but not yet persisted, by generated leaf name.</summary>
    private readonly Dictionary<string, byte[]> _pendingImages = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>MP3 bytes attached but not yet persisted, by generated leaf name.</summary>
    private readonly Dictionary<string, byte[]> _pendingAudio = new(StringComparer.OrdinalIgnoreCase);
    private string? _originalAudio;
    private string? _recordedAudio;
    private Label? _audioOriginalState;
    private Label? _audioRecordedState;
#if WINDOWS
    private Microsoft.UI.Xaml.Controls.TextBox? _nativeBody;
#endif

    private readonly Entry _title, _artist, _album, _year, _tempo, _duration, _tags, _sourceUrl;
    private readonly Entry _subtitle, _notes, _copyright;
    // reader-controlled display values — mirrors, never edited here (not
    // Field() entries: their Text changes must not mark the draft dirty)
    private readonly Entry _capoView = new() { IsReadOnly = true };
    private readonly Entry _transposeView = new() { IsReadOnly = true };
    private CheckBox? _simplifyBox;
    private bool _simplify;
    private readonly Editor _body;
    private readonly Label _status = new() { IsVisible = false, FontSize = 12, Padding = new Thickness(10, 0, 10, 4) };
    private readonly Label _warnings = new() { IsVisible = false, FontSize = 12 };
    private readonly Label _durationError = new() { IsVisible = false, FontSize = 11 };
    private readonly Button _reload = new() { Text = "Reload from disk", IsVisible = false };
    private readonly Button _saveCopy = NativeActionButtons.SaveCopy();
    private readonly Button _insertChord = new() { Text = "Chord", FontSize = 13, Padding = new Thickness(8, 2) };
    private readonly Button _insertBlock = new() { Text = "Block", FontSize = 13, Padding = new Thickness(8, 2) };
    private readonly Button _previewToggle = new() { Text = "Preview", FontSize = 13, Padding = new Thickness(8, 2) };
    private bool _insertInProgress;
    private bool _bodyHasFocused;
    private readonly VerticalStackLayout _fieldRows = new() { Spacing = 4 };
    private readonly List<FieldRow> _rows = new();

    // title/body live in the source column; every other field sits in the
    // collapsed "Song details" panel underneath them
    private readonly VerticalStackLayout _details = new() { Spacing = 6, IsVisible = false };
    private readonly Button _detailsButton = new() { Text = "Song details", FontSize = 13 };
    private readonly ScrollView _sourceScroll;
    private readonly Grid _work;
    private Grid _editorLayout = null!; // the outer toolbar/work/footer grid
    private View _toolbar = null!;
    private View _footer = null!;
    private StrumPatternEditor? _strumEditor;
    private readonly ContentView _previewHost = new() { IsVisible = false }; // inactive WebView never loads
    private WebView? _preview;
    private Action? _refreshPreview;
    private IDispatcherTimer? _previewTimer;
    private bool _previewEnabled;
    private bool _sourceVisible = true;
    private bool _previewColumnVisible;

    private sealed class FieldRow
    {
        public string? Origin; // legacy directive origin — never user-edited
        public string? Name;   // custom-field name
        public required Entry NameInput;
        public required Entry ValueInput;
    }

    /// <summary>The chart id this editor owns — the workspace dedups by it.</summary>
    public Guid SongId => _doc.Id;

    /// <summary>Raised once — after a new/imported chart's first successful
    /// commit — so the caller can retire the draft's source state. The
    /// handler clears only on success: a failed or cancelled first save
    /// leaves it armed for a later retry.</summary>
    public event Action? FirstSaved;

    public SongEditorView(NativeWorkspaceFeatures features, SongDocument document, SongSnapshot? expected,
        IReadOnlyList<string>? warnings = null, WorkspaceTaskHost? host = null,
        SyncItemMetadata? initialMetadata = null)
        : base(host)
    {
        _f = features;
        _doc = document;
        _expected = expected;
        _isNew = expected is null;
        _initialMetadata = initialMetadata;
        Title = _isNew ? "New chart" : "Edit chart";

        _title = Field("Title");
        _artist = Field("Artist");
        _album = Field("Album");
        _year = Field("Year");
        _tempo = Field("Tempo");
        _duration = Field("Duration (m:ss)");
        _tags = Field("Tags (comma-separated)");
        _sourceUrl = Field("Source URL");
        _subtitle = Field("Subtitle (second header line)");
        _notes = Field("Notes (one line)");
        _copyright = Field("Copyright");

        _body = new Editor { AutoSize = EditorAutoSizeOption.TextChanges, MinimumHeightRequest = 200, FontFamily = "monospace" };
        _body.TextChanged += (_, _) => MarkDirty();
        _body.Focused += (_, _) => _bodyHasFocused = true;
#if WINDOWS
        _body.HandlerChanged += OnBodyHandlerChanged;
        _body.HandlerChanging += OnBodyHandlerChanging;
#endif

        var save = NativeActionButtons.Save();
        save.Clicked += async (_, _) => await SaveAsync(asCopy: false);
        _menu = new EditorActionMenu(() => DialogOwner, "Chart actions", ChartMenuItems);
        _reload.Clicked += async (_, _) => await ReloadAsync();
        _saveCopy.IsVisible = false;
        _saveCopy.Clicked += async (_, _) => await SaveAsync(asCopy: true);
        var close = new Button { Text = "Close", IsVisible = !IsTabbed };
        close.Clicked += async (_, _) => await CloseTaskAsync();
        var addField = new Button { Text = "+ field" };
        addField.Clicked += (_, _) => AddFieldRow(new FieldRow
        {
            NameInput = new Entry { Placeholder = "field name", WidthRequest = 130 },
            ValueInput = new Entry { Placeholder = "value" },
        });

        // compact icon-first insert bar pinned above the workspace — the
        // body helpers plus the rendered-preview toggle stay reachable
        // wherever the form is scrolled to
        SemanticProperties.SetDescription(_insertChord, "Insert a chord at the cursor");
        SemanticProperties.SetDescription(_insertBlock, "Insert a ChordPro block");
        SemanticProperties.SetDescription(_previewToggle, "Toggle the rendered chart preview");
        _insertChord.ImageSource = ImageSource.FromFile("editor_chord.png");
        _insertBlock.ImageSource = ImageSource.FromFile("editor_block.png");
        _previewToggle.ImageSource = ImageSource.FromFile("editor_preview.png");
        _insertChord.ContentLayout = _insertBlock.ContentLayout = _previewToggle.ContentLayout
            = new Button.ButtonContentLayout(Button.ButtonContentLayout.ImagePosition.Left, 4);
        ToolTipProperties.SetText(_insertChord, "Insert a chord at the cursor");
        ToolTipProperties.SetText(_insertBlock, "Insert a ChordPro block");
        ToolTipProperties.SetText(_previewToggle, "Show the rendered chart");
#if ANDROID
        _insertChord.MinimumHeightRequest = _insertBlock.MinimumHeightRequest
            = _previewToggle.MinimumHeightRequest = 48;
#else
        _insertChord.MinimumHeightRequest = _insertBlock.MinimumHeightRequest
            = _previewToggle.MinimumHeightRequest = 36;
#endif
        _insertChord.Clicked += async (_, _) => await InsertChordAsync();
        _insertBlock.Clicked += async (_, _) => await InsertBlockAsync();
        _previewToggle.Clicked += (_, _) => TogglePreview();
        var toolbar = new HorizontalStackLayout
        {
            Spacing = 4,
            Padding = new Thickness(8, 3),
            Children = { _insertChord, _insertBlock, _previewToggle },
        };

        _detailsButton.Clicked += (_, _) =>
        {
            _details.IsVisible = !_details.IsVisible;
            if (_details.IsVisible)
                RefreshReaderValues(); // the reader may have moved them
        };
        // everything that is not title or body lives in the collapsed
        // "Song details" panel — typed fields keep their existing bindings
        var detailsChildren = new List<View>
        {
            // reader-set display values, read-only here (capo override or
            // the chart's own capo; the remembered transpose)
            new Grid { ColumnSpacing = 8, ColumnDefinitions = { new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star) },
                Children = { Labeled("Capo", _capoView), Labeled("Transpose", _transposeView) } },
            Labeled("Artist", _artist),
            new Grid { ColumnSpacing = 8, ColumnDefinitions = { new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star) },
                Children = { Labeled("Album", _album), Labeled("Year", _year) } },
            new Grid { ColumnSpacing = 8, ColumnDefinitions = { new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star) },
                Children = { Labeled("Tempo", _tempo), Labeled("Duration", _duration) } },
            _durationError,
            new Grid { ColumnSpacing = 8, ColumnDefinitions = { new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star) },
                Children = { Labeled("Tags", _tags), Labeled("Subtitle", _subtitle) } },
            new Grid { ColumnSpacing = 8, ColumnDefinitions = { new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star) },
                Children = { Labeled("Notes", _notes), Labeled("Copyright", _copyright) } },
            Labeled("Source URL", _sourceUrl),
            new Label { Text = "Audio", FontSize = 12, FontAttributes = FontAttributes.Bold, Opacity = 0.7 },
            AudioSlotRow(original: true),
            AudioSlotRow(original: false),
            new Label { Text = "Additional fields", FontSize = 12, FontAttributes = FontAttributes.Bold, Opacity = 0.7 },
            _fieldRows,
            addField,
        };
        foreach (var child in detailsChildren)
            _details.Children.Add(child);
        // positions inside the paired-field grids
        foreach (var g in _details.Children.OfType<Grid>())
            if (g.Children.Count > 1)
                Grid.SetColumn((View)g.Children[1], 1);

        // the editable source keeps its own scroll — title first, the body
        // editor second, warnings/conflict beside them, details last
        _sourceScroll = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Spacing = 6,
                Padding = 12,
                Children =
                {
                    Labeled("Title *", _title),
                    new Label { Text = "Body (ChordPro)", FontSize = 12, FontAttributes = FontAttributes.Bold, Opacity = 0.7 },
                    _body,
                    _warnings, _reload, _saveCopy,
                    _detailsButton,
                    _details,
                },
            },
        };

        // two columns: source + preview. Width decides whether the preview
        // sits beside the source or takes its place — see ApplyPreviewLayout.
        _work = new Grid
        {
            ColumnDefinitions = { new ColumnDefinition(GridLength.Star), new ColumnDefinition(new GridLength(0)) },
        };
        _work.Add(_sourceScroll, 0, 0);
        _work.Add(_previewHost, 1, 0);
        _work.SizeChanged += (_, _) => ApplyPreviewLayout();
        Unloaded += (_, _) => _previewTimer?.Stop();
        Loaded += (_, _) =>
        {
            RefreshReaderValues(); // a reader session may have moved them
            if (_previewEnabled)
                SchedulePreviewRefresh();
        };

        // sticky footer — Save stays primary, the rest lives in the menu,
        // Close is mobile-only (task tabs close via the tab strip); save
        // feedback sits right above it so it's never scrolled out of view
        var buttons = new Grid
        {
            Padding = new Thickness(10, 6),
            ColumnSpacing = 8,
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto),
            },
        };
        buttons.Add(save, 0, 0);
        buttons.Add(_menu.Button, 1, 0);
        buttons.Add(close, 3, 0);
#if ANDROID
        save.MinimumHeightRequest = _menu.Button.MinimumHeightRequest
            = close.MinimumHeightRequest = 48;
#endif
        var outer = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Star),
                new RowDefinition(GridLength.Auto),
            },
        };
        var footer = new Border
        {
            Content = new VerticalStackLayout { Children = { _status, buttons } },
        };
        _editorLayout = outer;
        _toolbar = toolbar;
        _footer = footer;
        outer.Add(toolbar, 0, 0);
        outer.Add(_work, 0, 1);
        outer.Add(footer, 0, 2);
        Content = outer;

        ApplyDoc(document, expected, warnings);
        _dirty = _isNew || (warnings?.Count > 0);
    }

    private Entry Field(string placeholder)
    {
        var e = new Entry { Placeholder = placeholder };
        e.TextChanged += (_, _) => MarkDirty();
        return e;
    }

    private static View Labeled(string label, View input) =>
        new VerticalStackLayout { Spacing = 0, Children = { new Label { Text = label, FontSize = 11, Opacity = 0.6 }, input } };

    private void ApplyDoc(SongDocument doc, SongSnapshot? expected, IReadOnlyList<string>? warnings)
    {
        _populating = true;
        try
        {
            _doc = doc;
            _expected = expected;
            _pendingImages.Clear();
            _pendingAudio.Clear();
            _originalAudio = doc.Metadata.OriginalAudio;
            _recordedAudio = doc.Metadata.RecordedAudio;
            var m = doc.Metadata;
            _title.Text = m.Title ?? string.Empty;
            _artist.Text = m.Artist; _album.Text = m.Album; _year.Text = m.Year;
            _tempo.Text = m.Tempo; _sourceUrl.Text = m.SourceUrl;
            _duration.Text = m.DurationSeconds is { } d ? SongDuration.Format(d) : null;
            _tags.Text = string.Join(", ", m.Tags);
            _subtitle.Text = m.Subtitle;
            _notes.Text = m.Notes; _copyright.Text = m.Copyright;
            _body.Text = doc.Body;

            _rows.Clear();
            _fieldRows.Children.Clear();
            foreach (var v in m.Credits) AddLegacyRow("credits", v);
            foreach (var v in m.Composers) AddLegacyRow("composer", v);
            foreach (var v in m.Lyricists) AddLegacyRow("lyricist", v);
            foreach (var v in m.Arrangers) AddLegacyRow("arranger", v);
            foreach (var cf in m.CustomFields) AddFieldRow(new FieldRow
            {
                Name = cf.Name,
                NameInput = new Entry { Text = cf.Name, WidthRequest = 130 },
                ValueInput = new Entry { Text = cf.Value },
            });

            _conflict = null;
            _durationError.IsVisible = false;
            _warnings.Text = warnings is { Count: > 0 }
                ? "Imported draft — review before saving:\n• " + string.Join("\n• ", warnings)
                : null;
            _warnings.IsVisible = warnings is { Count: > 0 };
        }
        finally
        {
            _populating = false;
        }
        RefreshAudioRows();
        UpdateChrome();
        RefreshReaderValues();
        // a reload/new doc is the one non-typing content change — refresh
        // the open preview now rather than through the keystroke timer
        if (_previewEnabled)
            _refreshPreview?.Invoke();
    }

    /// <summary>Read-only mirrors of the reader-controlled display values:
    /// the capo override (or the chart's own capo), the remembered
    /// transpose and the shared Simplify flag. Re-read on load and when the
    /// details panel opens so a reader change shows on return.</summary>
    private void RefreshReaderValues()
    {
        var view = _f.Preferences.GetSongView(_doc.Id);
        _capoView.Text = (view.CapoOverride ?? _doc.Metadata.Capo ?? 0).ToString();
        var transpose = _f.Preferences.GetTranspose(_doc.Id);
        _transposeView.Text = transpose > 0 ? $"+{transpose}" : transpose.ToString();
        _simplify = view.Simplify;
        if (_simplifyBox is not null)
            _simplifyBox.IsChecked = _simplify;
    }

    private void AddLegacyRow(string origin, string value) => AddFieldRow(new FieldRow
    {
        Origin = origin,
        NameInput = new Entry { Text = origin, IsEnabled = false, WidthRequest = 130 },
        ValueInput = new Entry { Text = value },
    });

    private void AddFieldRow(FieldRow row)
    {
        row.ValueInput.TextChanged += (_, _) => MarkDirty();
        row.NameInput.TextChanged += (_, _) => MarkDirty();
        var remove = new Button { Text = "✕", WidthRequest = 34 };
        var line = new HorizontalStackLayout { Spacing = 4, Children = { row.NameInput, row.ValueInput, remove } };
        row.ValueInput.HorizontalOptions = LayoutOptions.Fill;
        remove.Clicked += (_, _) =>
        {
            _rows.Remove(row);
            _fieldRows.Children.Remove(line);
            MarkDirty();
        };
        _rows.Add(row);
        _fieldRows.Children.Add(line);
    }

    // ---- document build / validation ----

    private bool TryDuration(out int? seconds)
    {
        seconds = null;
        if (string.IsNullOrWhiteSpace(_duration.Text))
        {
            _durationError.IsVisible = false;
            return true;
        }
        if (SongDuration.TryParse(_duration.Text, out var parsed))
        {
            seconds = parsed;
            _durationError.IsVisible = false;
            return true;
        }
        _durationError.Text = "Use seconds or m:ss (e.g. 3:45).";
        _durationError.IsVisible = true;
        return false;
    }

    private SongDocument BuildDocument()
    {
        _ = TryDuration(out var duration); // lenient for preview; save re-validates
        // Key/Tuning/Capo/SortTitle/SortArtist/TimeSignature are not edited
        // here — the `with` keeps whatever the document already carries
        var m = _doc.Metadata with
        {
            Title = _title.Text,
            Artist = _artist.Text, Album = _album.Text, Year = _year.Text,
            Tempo = _tempo.Text, SourceUrl = _sourceUrl.Text,
            DurationSeconds = duration,
            Tags = Split(_tags.Text),
            Subtitle = _subtitle.Text,
            Copyright = _copyright.Text,
            Notes = _notes.Text,
            Credits = LegacyValues("credits"),
            Composers = LegacyValues("composer"),
            Lyricists = LegacyValues("lyricist"),
            Arrangers = LegacyValues("arranger"),
            OriginalAudio = _originalAudio,
            RecordedAudio = _recordedAudio,
            // user-typed pairs stay custom even when named like a typed field
            CustomFields = _rows.Where(r => r.Origin is null && r.NameInput.Text?.Trim().Length > 0)
                .Select(r => new CustomSongField(r.NameInput.Text!.Trim(), r.ValueInput.Text ?? string.Empty))
                .ToList(),
        };
        // persist LF-normalized — WinUI's TextBox reports CR delimiters
        return _doc with { Metadata = m, Body = _body.Text?.ReplaceLineEndings("\n") ?? string.Empty };
        // UnknownHeader rides along untouched — preserved verbatim.
    }

    private List<string> LegacyValues(string origin) =>
        _rows.Where(r => r.Origin == origin).Select(r => r.ValueInput.Text?.Trim())
            .Where(v => !string.IsNullOrEmpty(v)).Cast<string>().ToList();

    private static List<string> Split(string? csv) =>
        (csv ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    // ---- pending images (relative PNGs written alongside the chart) ----

    /// <summary>
    /// Pending payloads the current body actually references — the only
    /// attachments a save may write. Unreferenced leftovers stay pending
    /// rather than silently becoming orphan files.
    /// </summary>
    private IReadOnlyDictionary<string, byte[]>? ReferencedPendingImages()
    {
        if (_pendingImages.Count == 0)
            return null;
        var referenced = ChordProImageReference.FindRelativePaths(_body.Text);
        if (referenced.Count == 0)
            return null;
        var wanted = new HashSet<string>(referenced, StringComparer.OrdinalIgnoreCase);
        return _pendingImages.Where(kv => wanted.Contains(kv.Key))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Drops pending entries the save result now carries as persisted images.
    /// Anything the body no longer references — or that arrived mid-write —
    /// stays pending for the next pass.
    /// </summary>
    private void PrunePersistedImages()
    {
        if (_pendingImages.Count == 0 || _expected?.Images is not { } persisted)
            return;
        foreach (var name in _pendingImages.Keys.Where(persisted.ContainsKey).ToList())
            _pendingImages.Remove(name);
    }

    /// <summary>
    /// The combined attachments a save may write — referenced pending images
    /// plus referenced pending audio. Returning null means "no payloads".
    /// </summary>
    private IReadOnlyDictionary<string, byte[]>? PendingAttachments()
    {
        var merged = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        if (ReferencedPendingImages() is { } images)
            foreach (var (name, bytes) in images)
                merged[name] = bytes;
        foreach (var name in new[] { _originalAudio, _recordedAudio })
            if (name is not null && _pendingAudio.TryGetValue(name, out var mp3))
                merged[name] = mp3;
        return merged.Count == 0 ? null : merged;
    }

    /// <summary>
    /// Drops pending audio the saved document still references — the
    /// repository wrote or verified those bytes, so keeping them pending
    /// would only re-validate identical content on every later save.
    /// </summary>
    private void PrunePersistedAudio()
    {
        if (_pendingAudio.Count == 0 || _expected is null)
            return;
        var persisted = SongAudioReference.ReferencedFiles(_expected.Document.Metadata);
        foreach (var name in _pendingAudio.Keys
                     .Where(k => persisted.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList())
            _pendingAudio.Remove(name);
    }

    /// <summary>Saved images overlaid with pending ones — preview needs both.</summary>
    private IReadOnlyDictionary<string, byte[]>? MergedImages()
    {
        if (_pendingImages.Count == 0)
            return _expected?.Images;
        var merged = _expected?.Images is { } persisted
            ? new Dictionary<string, byte[]>(persisted, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, png) in _pendingImages)
            merged[name] = png;
        return merged;
    }

    // ---- save / conflict / reload (repo ops serialized through _ioLock) ----

    /// <summary>Shared save validation — manual and autosave must agree.</summary>
    private string? ValidationError() =>
        string.IsNullOrWhiteSpace(_title.Text) ? "Add a title first."
        : !TryDuration(out _) ? "Fix the highlighted field first."
        : null;

    private async Task SaveAsync(bool asCopy)
    {
        if (_writeInProgress) return;
        CancelAutosave();
        await _ioLock.WaitAsync();
        _writeInProgress = true;
        try
        {
            if (ValidationError() is { } invalid)
            {
                SetStatus(invalid);
                return;
            }
            var gen = _editGen;
            var wasNew = _isNew;
            var document = BuildDocument();
            if (asCopy) document = document with { Id = Guid.NewGuid() };
            // an imported sidecar rides the FIRST create — rebound to the
            // id being saved, then dropped so later saves never resend it
            var saved = await _f.Session.SaveSongAsync(
                document, _isNew || asCopy ? null : _expected,
                attachments: PendingAttachments(),
                initialMetadata: _initialMetadata is { } metadata
                    ? metadata with { ItemId = document.Id } : null);
            _expected = saved;
            _initialMetadata = null;
            _doc = saved.Document;
            PrunePersistedImages();
            PrunePersistedAudio();
            _isNew = false;
            if (wasNew)
            {
                var firstSaved = FirstSaved;
                FirstSaved = null;
                firstSaved?.Invoke();
            }
            _conflict = null;
            Title = "Edit chart";
            if (gen == _editGen)
            {
                _dirty = false;
                SetStatus($"Saved to {saved.RelativePath}");
            }
            else
            {
                // edits landed mid-write stay dirty
                SetStatus($"Saved to {saved.RelativePath} — newer edits still unsaved.");
                ArmAutosave();
            }
        }
        catch (LibraryConflictException ex)
        {
            _conflict = $"The file changed outside the app ({ex.Message}). Reload it or save your version as a new chart.";
            SetStatus(_conflict);
        }
        catch (Exception ex)
        {
            SetStatus($"Save failed: {ex.Message}");
        }
        finally
        {
            _writeInProgress = false;
            _ioLock.Release();
        }
        UpdateChrome();
    }

    private async Task ReloadAsync()
    {
        // Only after an explicit confirm — never auto-discard edits.
        if (_dirty && !await DialogOwner.DisplayAlertAsync("Discard edits?", "Reloading drops your unsaved changes.", "Reload", "Cancel"))
            return;
        if (_writeInProgress) return;
        CancelAutosave();
        await _ioLock.WaitAsync();
        _writeInProgress = true;
        try
        {
            var fresh = await _f.Session.OpenSongAsync(_doc.Id);
            if (fresh is null)
            {
                _conflict = "The file no longer exists — Save as copy keeps your version.";
                SetStatus(_conflict);
                return;
            }
            _isNew = false;
            _dirty = false;
            _editGen = 0;
            ApplyDoc(fresh.Document, fresh, null);
            SetStatus("Reloaded.");
        }
        catch (Exception ex)
        {
            SetStatus($"Reload failed: {ex.Message}");
        }
        finally
        {
            _writeInProgress = false;
            _ioLock.Release();
        }
        UpdateChrome();
    }

    // ---- autosave (opt-in, saved charts only, serialized writes) ----

    private void MarkDirty()
    {
        if (_populating) return;
        _dirty = true;
        _editGen++;
        ArmAutosave();
        SchedulePreviewRefresh();
    }

    // autosave is always on for persisted charts — new/import drafts still
    // need one explicit Save first, and a conflict parks it until resolved
    private bool CanAutosave() =>
        !_closing && !_isNew && _conflict is null && _dirty;

    private void ArmAutosave()
    {
        CancelAutosave();
        if (!CanAutosave()) return;
        _autosaveCts = new CancellationTokenSource();
        _ = DebouncedAutosaveAsync(_autosaveCts.Token);
    }

    private void CancelAutosave()
    {
        _autosaveCts?.Cancel();
        _autosaveCts?.Dispose();
        _autosaveCts = null;
    }

    private async Task DebouncedAutosaveAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(AutosaveDelayMs, token);
        }
        catch (OperationCanceledException) { return; }
        Dispatcher.Dispatch(() => _ = AutosaveAsync(token));
    }

    private async Task AutosaveAsync(CancellationToken token)
    {
        if (!CanAutosave() || _writeInProgress) return;
        try
        {
            await _ioLock.WaitAsync(token);
        }
        catch (OperationCanceledException) { return; }
        _writeInProgress = true;
        try
        {
            if (!CanAutosave()) return; // re-validate under the lock
            if (ValidationError() is { } invalid)
            {
                // same contract as a manual save — an invalid draft keeps its
                // dirty flag so the fix still autosaves afterwards
                SetStatus($"Autosave paused — {invalid}");
                return;
            }
            var gen = _editGen;
            var saved = await _f.Session.SaveSongAsync(BuildDocument(), _expected, attachments: PendingAttachments());
            _expected = saved;
            _doc = saved.Document;
            PrunePersistedImages();
            PrunePersistedAudio();
            if (gen == _editGen)
            {
                _dirty = false;
                SetStatus($"Autosaved to {saved.RelativePath}");
            }
            else
            {
                // an edit landed mid-write — keep it dirty and let autosave
                // take another pass instead of silently dropping it
                ArmAutosave();
            }
        }
        catch (LibraryConflictException)
        {
            _conflict = "Autosave stopped — the file changed outside the app. Reload or Save as copy.";
            SetStatus(_conflict);
        }
        catch (Exception ex)
        {
            SetStatus($"Autosave failed: {ex.Message}");
        }
        finally
        {
            _writeInProgress = false;
            _ioLock.Release();
        }
        UpdateChrome();
    }

    // ---- insert bar (+ Chord / + Block) ----

    /// <summary>Body text and selection captured in ONE representation —
    /// native offsets must never index the MAUI copy. The newline is the
    /// convention each control reports (WinUI is CR-delimited) so inserted
    /// lines match the text they join when no break exists yet.</summary>
    private readonly record struct BodySelection(string Source, int Start, int Length, string Newline);

    private BodySelection CaptureBodySelection()
    {
#if WINDOWS
        if (_nativeBody is { } box)
            return new BodySelection(box.Text, box.SelectionStart, box.SelectionLength, "\r");
#endif
#if ANDROID
        if (_body.Handler?.PlatformView is global::Android.Widget.EditText edit
            && edit.SelectionStart >= 0 && edit.SelectionEnd >= 0)
        {
            return new BodySelection(edit.Text?.ToString() ?? string.Empty,
                Math.Min(edit.SelectionStart, edit.SelectionEnd),
                Math.Abs(edit.SelectionEnd - edit.SelectionStart), "\n");
        }
#endif
        var text = _body.Text ?? string.Empty;
        return new BodySelection(text,
            Math.Clamp(_body.CursorPosition, 0, text.Length),
            Math.Max(0, _body.SelectionLength), "\n");
    }

    /// <summary>A caretless first use appends instead of inserting at the
    /// editor's default 0 position.</summary>
    private BodySelection CaretOrEnd(BodySelection sel) =>
        !_bodyHasFocused && sel.Length == 0
            ? new BodySelection(sel.Source, sel.Source.Length, 0, sel.Newline)
            : sel;

    private async Task InsertChordAsync()
    {
        if (_insertInProgress || _closing || !_sourceVisible || _strumEditor is not null)
            return;
        var sel = CaptureBodySelection(); // before any dialog steals focus
        _insertInProgress = true;
        UpdateInsertButtons();
        try
        {
            var token = await DialogOwner.DisplayPromptAsync(
                "Insert chord", "Enter a chord, such as Am or G/B.",
                accept: "Insert", cancel: "Cancel", maxLength: 32, initialValue: "Am");
            if (token is null)
                return; // cancelled — no edit, no status

            var s = CaretOrEnd(sel);
            ChordProEditorEdit edit;
            try
            {
                edit = ChordProEditorInsert.Chord(s.Source, s.Start, token);
            }
            catch (ArgumentException)
            {
                SetStatus("That isn't a recognized chord — try Am, G/B or F#m7.");
                return;
            }
            ApplyBodyEdit(s, edit);
        }
        finally
        {
            _insertInProgress = false;
            UpdateInsertButtons();
        }
    }

    private async Task InsertBlockAsync()
    {
        if (_insertInProgress || _closing || !_sourceVisible || _strumEditor is not null)
            return;
        var sel = CaptureBodySelection();
        _insertInProgress = true;
        UpdateInsertButtons();
        try
        {
            var choice = await DialogOwner.DisplayActionSheetAsync(
                "Insert ChordPro block", "Cancel", null,
                "Verse", "Chorus", "Bridge", "Tab", "Chord grid",
                "Strumming pattern…",
                "Section…", "Comment…", "Italic comment…", "Boxed comment…",
                "Highlight…", "Image…");
            ChordProEditorBlock kind;
            string? label = null;
            switch (choice)
            {
                case "Verse": kind = ChordProEditorBlock.Verse; break;
                case "Chorus": kind = ChordProEditorBlock.Chorus; break;
                case "Bridge": kind = ChordProEditorBlock.Bridge; break;
                case "Tab": kind = ChordProEditorBlock.Tab; break;
                case "Chord grid": kind = ChordProEditorBlock.Grid; break;
                case "Strumming pattern…":
                    ShowStrumEditor(CaretOrEnd(sel));
                    return;
                case "Section…":
                    kind = ChordProEditorBlock.Section;
                    label = await DialogOwner.DisplayPromptAsync(
                        "Section name", "Name the section, such as Intro or Solo.",
                        accept: "Insert", cancel: "Cancel", maxLength: 100, initialValue: "");
                    break;
                case "Comment…":
                    kind = ChordProEditorBlock.Comment;
                    label = await CommentPromptAsync();
                    break;
                case "Italic comment…":
                    kind = ChordProEditorBlock.CommentItalic;
                    label = await CommentPromptAsync();
                    break;
                case "Boxed comment…":
                    kind = ChordProEditorBlock.CommentBox;
                    label = await CommentPromptAsync();
                    break;
                case "Highlight…":
                    kind = ChordProEditorBlock.Highlight;
                    label = await CommentPromptAsync();
                    break;
                case "Image…":
                    await InsertImageAsync(CaretOrEnd(sel));
                    return;
                default: return; // Cancel or sheet dismissed
            }
            if (choice.EndsWith('…') && label is null)
                return;

            var s = CaretOrEnd(sel);
            ChordProEditorEdit edit;
            try
            {
                edit = ChordProEditorInsert.Block(s.Source, s.Start, s.Length, kind, label, s.Newline);
            }
            catch (ArgumentException)
            {
                SetStatus("The name can't be empty or contain braces or line breaks.");
                return;
            }
            ApplyBodyEdit(s, edit);
        }
        finally
        {
            _insertInProgress = false;
            UpdateInsertButtons();
        }
    }

    /// <summary>
    /// The strum builder replaces the work area in place — the toolbar and
    /// footer are hidden while it is open so nothing else can write the
    /// body underneath it. Cancel never produces an edit; Add/Update and
    /// Remove close the panel first, then apply through the normal
    /// body-edit path (stale-source guard, undo, autosave, preview).
    /// </summary>
    private void ShowStrumEditor(BodySelection sel)
    {
        if (_strumEditor is not null)
            return;
        var strokes = ChordProStrumPattern.Read(sel.Source, out var unsupported);
        if (unsupported)
        {
            SetStatus("This chart has a strumming pattern the builder can't " +
                "open — it was written for a different layout. Edit it in the body source.");
            return;
        }
        var editor = new StrumPatternEditor(strokes,
            apply: pattern =>
            {
                CloseStrumEditor();
                ApplyStrumEdit(sel, pattern);
            },
            remove: () =>
            {
                CloseStrumEditor();
                ApplyStrumEdit(sel, Array.Empty<StrumStroke>());
            },
            cancel: CloseStrumEditor);
        _strumEditor = editor;
        _work.IsVisible = false;
        _toolbar.IsVisible = false;
        _footer.IsVisible = false;
        _editorLayout.Add(editor, 0, 1);
    }

    private void CloseStrumEditor()
    {
        if (_strumEditor is null)
            return;
        _editorLayout.Remove(_strumEditor);
        _strumEditor = null;
        _work.IsVisible = true;
        _toolbar.IsVisible = true;
        _footer.IsVisible = true;
        UpdateInsertButtons();
        _body.Focus();
    }

    private void ApplyStrumEdit(BodySelection sel, IReadOnlyList<StrumStroke> strokes)
    {
        ChordProEditorEdit edit;
        try
        {
            edit = ChordProStrumPattern.Apply(sel.Source, strokes, sel.Newline);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException)
        {
            SetStatus("The strumming pattern can't be rewritten — edit it in the body source.");
            return;
        }
        ApplyBodyEdit(sel, edit);
    }

    /// <summary>Back closes the strum builder before the task itself.</summary>
    public override bool OnBackRequested()
    {
        if (_strumEditor is not null)
        {
            CloseStrumEditor();
            return true;
        }
        return base.OnBackRequested();
    }

    /// <summary>Single source of truth for the insert buttons: an open
    /// prompt disables them, and so does a narrow preview that has taken
    /// over the source column — layout alone never re-enables mid-prompt.</summary>
    private void UpdateInsertButtons()
    {
        var enabled = !_insertInProgress && _sourceVisible;
        _insertChord.IsEnabled = enabled;
        _insertBlock.IsEnabled = enabled;
    }

    private Task<string?> CommentPromptAsync() => DialogOwner.DisplayPromptAsync(
        "Comment", "Text of the comment line.",
        accept: "Insert", cancel: "Cancel", maxLength: 100, initialValue: "");

    /// <summary>
    /// <c>+ Block → Image…</c>: pick a PNG through the platform file picker,
    /// bound the read to <see cref="ChordProInlineImage.MaxImageBytes"/> + 1,
    /// re-validate through Core, then insert a relative
    /// <c>{image: src="…"}</c> directive at a COLLAPSED caret — a text
    /// selection is kept, never deleted. The pending bytes are registered
    /// before the splice so an autosave between them can't persist a
    /// directive without its file; a failed apply drops the entry again.
    /// </summary>
    private async Task InsertImageAsync(BodySelection sel)
    {
        FileResult? file;
        try
        {
            file = await FilePicker.Default.PickAsync(new PickOptions
            {
                PickerTitle = "Choose a PNG image",
                FileTypes = new FilePickerFileType(new Dictionary<DevicePlatform, IEnumerable<string>>
                {
                    [DevicePlatform.WinUI] = new[] { ".png" },
                    [DevicePlatform.Android] = new[] { "image/png" },
                }),
            });
        }
        catch (Exception ex)
        {
            SetStatus($"Couldn't open the image: {ex.Message}");
            return;
        }
        if (file is null)
            return; // picker cancelled

        var png = new byte[ChordProInlineImage.MaxImageBytes + 1];
        int size;
        try
        {
            await using var stream = await file.OpenReadAsync();
            size = 0;
            while (size < png.Length)
            {
                var n = await stream.ReadAsync(png.AsMemory(size));
                if (n == 0) break;
                size += n;
            }
        }
        catch (Exception ex)
        {
            SetStatus($"Couldn't read the image: {ex.Message}");
            return;
        }
        if (size > ChordProInlineImage.MaxImageBytes
            || !ChordProInlineImage.TryCreatePng(png.AsSpan(0, size), out var image) || image is null)
        {
            SetStatus("That image can't be used — pick a PNG under 384 KB, up to 2048 × 2048.");
            return;
        }

        if (RenderableImageCount(sel.Source) >= ChordProImageReference.MaxImagesPerChart)
        {
            SetStatus($"A chart can show at most {ChordProImageReference.MaxImagesPerChart} images.");
            return;
        }
        var name = ChordProImageReference.NewImageFileName();
        var (updated, caret) = ChordProImageReference.InsertDirective(
            sel.Source, sel.Start, selectionLength: 0, name, sel.Newline);
        if (Encoding.UTF8.GetByteCount(updated) > ChordProInlineImage.MaxChartUtf8Bytes)
        {
            SetStatus("The chart is too large to add this image (2 MB limit).");
            return;
        }
        // a caret inside a TAB/grid block lands the directive inside the
        // notation — where it would be literal text, never an attachment
        if (!ChordProImageReference.FindRelativePaths(updated).Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            SetStatus("Place the image outside a tab or chord grid.");
            return;
        }

        _pendingImages[name] = png.AsSpan(0, size).ToArray();
        if (ApplyBodyEdit(sel, new ChordProEditorEdit(updated, caret)))
        {
            SetStatus($"Image added ({image.Width} × {image.Height}) — it saves beside the chart as {name}.");
        }
        else
        {
            _pendingImages.Remove(name);
        }
    }

    /// <summary>
    /// One audio slot row — the slot label, an Attached/Not attached state,
    /// and Choose MP3 / Remove actions. Filenames are generated, so the row
    /// never shows a picked path.
    /// </summary>
    private View AudioSlotRow(bool original)
    {
        var state = new Label
        {
            Text = "Not attached",
            FontSize = 12,
            Opacity = 0.75,
            VerticalTextAlignment = TextAlignment.Center,
        };
        if (original) _audioOriginalState = state; else _audioRecordedState = state;
        var choose = new Button
        {
            Text = "Choose MP3",
            FontSize = 12,
            Padding = new Thickness(10, 0),
            HeightRequest = 32,
        };
        SemanticProperties.SetDescription(choose, $"Choose {(original ? "original" : "recorded")} audio");
        choose.Clicked += (_, _) => _ = PickAudioAsync(original);
        var remove = new Button
        {
            Text = "Remove",
            FontSize = 12,
            Padding = new Thickness(10, 0),
            HeightRequest = 32,
        };
        SemanticProperties.SetDescription(remove, $"Remove {(original ? "original" : "recorded")} audio reference");
        remove.Clicked += (_, _) => RemoveAudio(original);
        return new HorizontalStackLayout
        {
            Spacing = 8,
            Children =
            {
                new Label
                {
                    Text = original ? "Original" : "Recorded",
                    WidthRequest = 64,
                    FontSize = 12,
                    VerticalTextAlignment = TextAlignment.Center,
                },
                state, choose, remove,
            },
        };
    }

    private void RefreshAudioRows()
    {
        if (_audioOriginalState is not null)
            _audioOriginalState.Text = _originalAudio is not null ? "Attached" : "Not attached";
        if (_audioRecordedState is not null)
            _audioRecordedState.Text = _recordedAudio is not null ? "Attached" : "Not attached";
    }

    /// <summary>
    /// Pick an MP3 into a slot: bounded read, format check, then a generated
    /// leaf name — the picked path never survives in the library. Removing
    /// or replacing only changes the reference; the old file stays on disk.
    /// </summary>
    private async Task PickAudioAsync(bool original)
    {
        FileResult? file;
        try
        {
            file = await FilePicker.Default.PickAsync(new PickOptions
            {
                PickerTitle = "Choose an MP3",
                FileTypes = new FilePickerFileType(new Dictionary<DevicePlatform, IEnumerable<string>>
                {
                    [DevicePlatform.WinUI] = new[] { ".mp3" },
                    [DevicePlatform.Android] = new[] { "audio/mpeg" },
                }),
            });
        }
        catch (Exception ex)
        {
            SetStatus($"Couldn't open the audio: {ex.Message}");
            return;
        }
        if (file is null)
            return;

        var buffer = new byte[SongAudioReference.MaxBytes + 1];
        int size;
        try
        {
            await using var stream = await file.OpenReadAsync();
            size = 0;
            while (size < buffer.Length)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(size));
                if (n == 0) break;
                size += n;
            }
        }
        catch (Exception ex)
        {
            SetStatus($"Couldn't read the audio: {ex.Message}");
            return;
        }
        if (size > SongAudioReference.MaxBytes || !SongAudioReference.IsUsable(buffer.AsSpan(0, size)))
        {
            SetStatus("That file can't be used — pick an MP3 up to 25 MB.");
            return;
        }

        var name = SongAudioReference.NewFileName();
        _pendingAudio[name] = buffer.AsSpan(0, size).ToArray();
        // drop a replaced slot's own pending payload — unreferenced pending
        // bytes can never become files anyway
        var previous = original ? _originalAudio : _recordedAudio;
        if (previous is not null && !string.Equals(previous, name, StringComparison.OrdinalIgnoreCase))
            _pendingAudio.Remove(previous);
        if (original) _originalAudio = name; else _recordedAudio = name;
        RefreshAudioRows();
        MarkDirty();
        SetStatus($"{(original ? "Original" : "Recorded")} audio attached — it saves beside the chart.");
    }

    private void RemoveAudio(bool original)
    {
        var current = original ? _originalAudio : _recordedAudio;
        if (current is null)
            return;
        _pendingAudio.Remove(current);
        if (original) _originalAudio = null; else _recordedAudio = null;
        RefreshAudioRows();
        MarkDirty();
        SetStatus("Audio reference removed — the file itself stays in the library.");
    }

    /// <summary>
    /// Apply a Core splice only when the body still matches the captured
    /// source in the SAME representation — a chart that moved while the
    /// dialog was up aborts instead of splicing into stale offsets. The
    /// resulting Text assignment drives TextChanged → dirty → autosave;
    /// no forced save, no undo workaround. Returns false when nothing was
    /// applied so callers can roll back side effects (pending images).
    /// </summary>
    private bool ApplyBodyEdit(BodySelection sel, ChordProEditorEdit edit)
    {
        if (_body.Handler is null)
        {
            SetStatus("The editor detached — try the insert again.");
            return false;
        }
        static void Stale(SongEditorView self) =>
            self.SetStatus("The chart changed while inserting — try it again.");
#if WINDOWS
        if (sel.Newline == "\r")
        {
            // captured against the native WinUI TextBox — apply there only
            if (_nativeBody is not { } box)
            {
                SetStatus("The editor detached — try the insert again.");
                return false;
            }
            if (!string.Equals(sel.Source, box.Text, StringComparison.Ordinal))
            {
                Stale(this);
                return false;
            }
            box.Text = edit.Text;
            _body.Focus();
            box.Select(Math.Min(edit.CursorPosition, edit.Text.Length), 0);
            return true;
        }
#endif
#if ANDROID
        if (_body.Handler?.PlatformView is global::Android.Widget.EditText edit2)
        {
            if (!string.Equals(sel.Source, edit2.Text?.ToString() ?? string.Empty, StringComparison.Ordinal))
            {
                Stale(this);
                return false;
            }
            _body.Text = edit.Text;
            _body.Focus();
            // clamp against the live native length after the mutation
            edit2.SetSelection(Math.Min(edit.CursorPosition, edit2.Text?.Length ?? 0));
            return true;
        }
#endif
        if (!string.Equals(sel.Source, _body.Text ?? string.Empty, StringComparison.Ordinal))
        {
            Stale(this);
            return false;
        }
        _body.Text = edit.Text;
        _body.Focus();
        _body.SelectionLength = 0;
        _body.CursorPosition = Math.Min(edit.CursorPosition, edit.Text.Length);
        return true;
    }

    /// <summary>Anchored <c>{image: …}</c> lines that would render — relative refs or legacy data URIs.</summary>
    private static int RenderableImageCount(string? body)
    {
        if (string.IsNullOrEmpty(body))
            return 0;
        var count = 0;
        var notation = ChordProNotationKind.None;
        foreach (var raw in body.ReplaceLineEndings("\n").Split('\n'))
        {
            var t = raw.Trim();
            // literal `{image:…}` text inside a notation block is TAB/grid
            // content — never a renderable attachment
            if (notation != ChordProNotationKind.None)
            {
                if (ChordProNotation.IsEnd(t, notation))
                    notation = ChordProNotationKind.None;
                continue;
            }
            if (ChordProNotation.TryStart(t, out notation, out _))
                continue;
            if (ChordProImageReference.TrySplitJoinedDirective(t, out _, out var joined) && joined is not null)
                t = joined;
            if (t.StartsWith("{image:", StringComparison.OrdinalIgnoreCase) && t.EndsWith('}'))
            {
                var value = t[7..^1].Trim();
                if (ChordProImageReference.TryGetRelativePath(value, out _)
                    || ChordProInlineImage.TryParse(value, out _))
                    count++;
            }
        }
        return count;
    }

    // ---- in-place preview (rendered, never editable) ----

    /// <summary>The live snapshot the preview re-renders from — pending
    /// images ride along just like the saved ones.</summary>
    private SongSnapshot PreviewSnapshot() =>
        new(BuildDocument(), string.Empty, string.Empty, MergedImages());

    /// <summary>Live reader view settings read on every preview render —
    /// transpose, capo override, flat spelling and Simplify all mirror the
    /// reader's saved view for this chart.</summary>
    private (int Transpose, int? Capo, bool PreferFlats, bool Simplify) PreviewViewSettings()
    {
        var view = _f.Preferences.GetSongView(_doc.Id);
        return (_f.Preferences.GetTranspose(_doc.Id), view.CapoOverride, view.PreferFlats, view.Simplify);
    }

    /// <summary>The shared reader-view flag — persists immediately without
    /// touching the draft's dirty state, then re-renders the preview.</summary>
    private void SetSimplify(bool on)
    {
        var view = _f.Preferences.GetSongView(_doc.Id);
        if (view.Simplify == on)
            return;
        _f.Preferences.SetSongView(_doc.Id, view with { Simplify = on });
        _simplify = on;
        _refreshPreview?.Invoke();
    }

    /// <summary>
    /// Preview toggle: the WebView is created lazily on first use and lives
    /// in the second column of <see cref="_work"/>. The 900 px rule
    /// decides the layout — wide shows source and rendered side by side,
    /// narrow swaps the source column for the preview. Off is source alone.
    /// </summary>
    private void TogglePreview()
    {
        _previewEnabled = !_previewEnabled;
        var created = _previewEnabled && _preview is null;
        if (created)
        {
            _preview = NativeSheetPreview.Create(PreviewSnapshot, out _refreshPreview, PreviewViewSettings);
            // compact Simplify check is the pane's first row — the saved
            // flag is shared with the reader, so one toggle drives both
            _simplifyBox = new CheckBox
            {
                IsChecked = _simplify,
                WidthRequest = 36,
                MinimumWidthRequest = 0,
                HorizontalOptions = LayoutOptions.Start,
                VerticalOptions = LayoutOptions.Center,
            };
            SemanticProperties.SetDescription(_simplifyBox, "Simplify chords to the bare root");
            ToolTipProperties.SetText(_simplifyBox, "Show bare chord roots — shared with the reader's view");
            _simplifyBox.CheckedChanged += (_, e) => SetSimplify(e.Value);
            var head = new Grid
            {
                ColumnSpacing = 6,
                Padding = new Thickness(8, 2),
                ColumnDefinitions =
                {
                    new ColumnDefinition(new GridLength(36)),
                    new ColumnDefinition(GridLength.Star),
                },
            };
            head.Add(_simplifyBox, 0, 0);
            head.Add(new Label
            {
                Text = "Simplify",
                FontSize = 12,
                VerticalTextAlignment = TextAlignment.Center,
                LineBreakMode = LineBreakMode.WordWrap,
            }, 1, 0);
            // thin themed rail between source and rendered — palette, not a new color
            var rail = new BoxView { WidthRequest = 1 };
            rail.SetAppThemeColor(VisualElement.BackgroundColorProperty,
                Color.FromArgb(AppPalette.DividerLight), Color.FromArgb(AppPalette.DividerDark));
            var column = new Grid
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition(new GridLength(1)),
                    new ColumnDefinition(GridLength.Star),
                },
            };
            column.Add(rail, 0, 0);
            // Star row gives the WebView real height — a stack layout would
            // collapse it to zero
            var pane = new Grid
            {
                RowDefinitions =
                {
                    new RowDefinition(GridLength.Auto),
                    new RowDefinition(GridLength.Star),
                },
            };
            pane.Add(head, 0, 0);
            pane.Add(_preview, 0, 1);
            column.Add(pane, 1, 0);
            _previewHost.Content = column;
        }
        ApplyPreviewLayout();
        // first Create already rendered the current snapshot — only a
        // re-enabled preview needs the explicit refresh
        if (_previewEnabled && !created)
            _refreshPreview?.Invoke();
        UpdateInsertButtons();
    }

    /// <summary>Width-driven layout — runs on every size change but only
    /// mutates the column definitions when the visible state actually
    /// changed, so it can't feed a layout loop.</summary>
    private void ApplyPreviewLayout()
    {
        var sourceVisible = !_previewEnabled || _work.Width >= 900;
        var previewVisible = _previewEnabled;
        if (sourceVisible == _sourceVisible && previewVisible == _previewColumnVisible)
            return;
        _sourceVisible = sourceVisible;
        _previewColumnVisible = previewVisible;
        _work.ColumnDefinitions[0].Width = sourceVisible ? GridLength.Star : new GridLength(0);
        _work.ColumnDefinitions[1].Width = previewVisible ? GridLength.Star : new GridLength(0);
        // hidden AND unfocusable — zero width alone still leaves the source
        // fields reachable by keyboard/accessibility on a preview-only view
        _sourceScroll.IsVisible = sourceVisible;
        _previewHost.IsVisible = previewVisible;

        // a preview-only narrow view flips the toggle's icon+label to the
        // way back to the source
        var sourceHidden = !sourceVisible;
        _previewToggle.Text = sourceHidden ? "Source" : "Preview";
        _previewToggle.ImageSource = ImageSource.FromFile(
            sourceHidden ? "editor_source.png" : "editor_preview.png");
        ToolTipProperties.SetText(_previewToggle,
            sourceHidden ? "Back to the editable source"
                : previewVisible ? "Hide the rendered chart" : "Show the rendered chart");
        UpdateInsertButtons();
    }

    /// <summary>Coalesce keystrokes into one HTML rebuild ~250 ms out — a
    /// closed preview never starts the timer and a scheduled one is reused.</summary>
    private void SchedulePreviewRefresh()
    {
        if (!_previewEnabled || _refreshPreview is null || _previewTimer is { IsRunning: true })
            return;
        var timer = Dispatcher.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(250);
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            _previewTimer = null;
            if (_previewEnabled)
                _refreshPreview?.Invoke();
        };
        _previewTimer = timer;
        timer.Start();
    }

    /// <summary>Closed tasks leave no timer ticking behind.</summary>
    public override void OnClosed()
    {
        _previewTimer?.Stop();
        _previewTimer = null;
        base.OnClosed();
    }

    // ---- metadata lookup ----

    private async Task ShowLookupAsync()
    {
        var page = new MetadataLookupView(_f, _title.Text?.Trim() ?? string.Empty, _artist.Text,
            new Dictionary<string, string?>
            {
                ["Title"] = _title.Text,
                ["Artist"] = _artist.Text,
                ["Album"] = _album.Text,
                ["Year"] = _year.Text,
                ["Duration"] = _duration.Text,
            }, TaskHost);
        page.Applied += fields =>
        {
            if (fields.TryGetValue("Title", out var v)) _title.Text = v;
            if (fields.TryGetValue("Artist", out v)) _artist.Text = v;
            if (fields.TryGetValue("Album", out v)) _album.Text = v;
            if (fields.TryGetValue("Year", out v)) _year.Text = v;
            if (fields.TryGetValue("Duration", out v)) _duration.Text = v;
            MarkDirty();
            SetStatus("Applied lookup fields — review and press Save to keep them.");
        };
        await OpenTaskAsync(page);
    }

    // ---- dirty guard + close ----

    /// <summary>
    /// Close guard: never during a write (a save in flight or one queued on
    /// the io lock), never mid insert prompt, and never while a confirm is
    /// already up; dirty edits ask first, and only an accepted close
    /// cancels the autosave queue.
    /// </summary>
    public override async Task<bool> CanCloseAsync()
    {
        if (_closing || _writeInProgress || _ioLock.CurrentCount == 0 || _insertInProgress)
            return false;
        _closing = true;
        try
        {
            if (_dirty && !await DialogOwner.DisplayAlertAsync(
                    "Unsaved changes", "Discard your edits?", "Discard", "Keep editing"))
                return false;
            CancelAutosave();
            return true;
        }
        finally
        {
            _closing = false;
        }
    }

    private void SetStatus(string? text)
    {
        _status.Text = text;
        _status.IsVisible = text is not null;
    }

    // ---- action menu ----

    /// <summary>Conflict recovery goes first when it applies; disk-only
    /// actions hide for drafts that have never been saved.</summary>
    private IReadOnlyList<EditorActionMenu.Item> ChartMenuItems()
    {
        var items = new List<EditorActionMenu.Item>();
        if (_conflict is not null)
            items.Add(new("Save as copy", () => SaveAsync(asCopy: true), Icon: "action_save.png"));
        // the preview lives in-place beside the source — the menu toggles
        // the same panel the toolbar button does
        items.Add(new(_previewEnabled ? "Hide preview" : "Show preview",
            () => { TogglePreview(); return Task.CompletedTask; }, Icon: "editor_preview.png"));
        items.Add(new("Find recording info…", ShowLookupAsync));
        if (!_isNew)
            items.Add(new("Reload from disk", ReloadAsync));
        return items;
    }

#if WINDOWS
    // ---- native paste: claim bitmap clipboards, leave text paste alone ----

    /// <summary>
    /// Pastes the clipboard bitmap as a relative
    /// <c>{image: src="image-…​.png"}</c> directive on its own physical line —
    /// the PNG bytes stay pending until save, when they land as a sibling
    /// file in <c>Songs/</c> under the generated name. Source text AND
    /// selection are captured from the same native <see cref="Microsoft.UI.Xaml.Controls.TextBox"/>
    /// before the async decode; if the chart moved underneath, the paste is
    /// abandoned rather than spliced into stale offsets. WinUI text is
    /// CR-delimited, so the native text/selection is never mixed with the
    /// MAUI Editor's view of it. The clipboard service pre-bounds source
    /// dimensions and PNG size; Core re-validates before anything is kept.
    /// </summary>
    private async Task InsertClipboardImageAsync(Microsoft.UI.Xaml.Controls.TextBox box)
    {
        var source = box.Text;
        var start = box.SelectionStart;
        var length = box.SelectionLength;

        byte[]? png;
        try
        {
            png = await _f.Clipboard.ReadPngAsync();
        }
        catch (Exception ex)
        {
            SetStatus($"Couldn't read the clipboard image: {ex.Message}");
            return;
        }

        if (!ReferenceEquals(_nativeBody, box))
            return; // the editor detached while the bitmap decoded
        if (!string.Equals(source, box.Text, StringComparison.Ordinal))
        {
            SetStatus("The chart changed while reading the image. Paste again.");
            return;
        }

        if (png is null)
        {
            SetStatus("No usable image on the clipboard — copy a PNG and try again.");
            return;
        }
        if (!ChordProInlineImage.TryCreatePng(png, out var image) || image is null)
        {
            SetStatus("Clipboard image is too large — images must be PNG under 384 KB, up to 2048 × 2048.");
            return;
        }
        if (RenderableImageCount(source) >= ChordProImageReference.MaxImagesPerChart)
        {
            SetStatus($"A chart can show at most {ChordProImageReference.MaxImagesPerChart} images.");
            return;
        }

        var name = ChordProImageReference.NewImageFileName();
        var (updated, caret) = ChordProImageReference.InsertDirective(source, start, length, name, "\r");
        if (Encoding.UTF8.GetByteCount(updated) > ChordProInlineImage.MaxChartUtf8Bytes)
        {
            SetStatus("The chart is too large to add this image (2 MB limit).");
            return;
        }

        _pendingImages[name] = png;
        box.Text = updated;   // the native change drives the MAUI binding → dirty → autosave
        box.Select(caret, 0); // caret lands at the end of the directive
        SetStatus($"Image added ({image.Width} × {image.Height}) — it saves beside the chart as {name}.");
    }

    private void OnBodyHandlerChanged(object? sender, EventArgs e)
    {
        if (_body.Handler?.PlatformView is not Microsoft.UI.Xaml.Controls.TextBox box)
            return;
        _nativeBody = box;
        // Paste gestures reach us two ways: the key chord (claimed only for
        // a bitmap clipboard, text keeps the default) and the context menu.
        box.PreviewKeyDown += OnNativeBodyPreviewKeyDown;
        // WinUI greys the stock Paste item unless the clipboard holds text —
        // a custom flyout keeps image paste reachable via right-click too.
        box.ContextFlyout = BuildBodyFlyout();
    }

    private void OnBodyHandlerChanging(object? sender, HandlerChangingEventArgs e)
    {
        if (_nativeBody is null)
            return;
        _nativeBody.PreviewKeyDown -= OnNativeBodyPreviewKeyDown;
        _nativeBody.ContextFlyout = null;
        _nativeBody = null;
    }

    // This WinUI TextBox exposes no Paste event — PreviewKeyDown sees the
    // paste chords (Ctrl+V, Shift+Insert) before the control acts on them.
    private void OnNativeBodyPreviewKeyDown(
        object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        var key = e.Key;
        var isPaste = key == global::Windows.System.VirtualKey.V && IsKeyDown(global::Windows.System.VirtualKey.Control)
            || key == global::Windows.System.VirtualKey.Insert && IsKeyDown(global::Windows.System.VirtualKey.Shift);
        if (!isPaste || !ClipboardHoldsBitmap())
            return; // non-bitmap clipboards keep the default text paste
        e.Handled = true;
        var box = (Microsoft.UI.Xaml.Controls.TextBox)sender;
        _ = InsertClipboardImageAsync(box);
    }

    // GetKeyStateForCurrentThread returns Windows.UI.Core.CoreVirtualKeyStates
    // in this projection — a bitwise mask, not HasFlag (HasFlag throws when
    // the boxed enum type differs from the declared one).
    private static bool IsKeyDown(global::Windows.System.VirtualKey key) =>
        (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)
            & global::Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;

    private static bool ClipboardHoldsBitmap()
    {
        try
        {
            return global::Windows.ApplicationModel.DataTransfer.Clipboard.GetContent()
                ?.Contains(global::Windows.ApplicationModel.DataTransfer.StandardDataFormats.Bitmap) == true;
        }
        catch (Exception)
        {
            return false; // busy/unavailable clipboard — leave paste alone
        }
    }

    private Microsoft.UI.Xaml.Controls.MenuFlyout BuildBodyFlyout()
    {
        var cut = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem { Text = "Cut" };
        var copy = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem { Text = "Copy" };
        var paste = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem { Text = "Paste" };
        var selectAll = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem { Text = "Select all" };

        cut.Click += (_, _) =>
        {
            var box = _nativeBody;
            if (box is null || box.SelectionLength == 0)
                return;
            SetClipboardText(box.Text.Substring(box.SelectionStart, box.SelectionLength));
            var start = box.SelectionStart;
            box.Text = box.Text.Remove(start, box.SelectionLength);
            box.SelectionStart = start;
        };
        copy.Click += (_, _) =>
        {
            var box = _nativeBody;
            if (box is not null && box.SelectionLength > 0)
                SetClipboardText(box.Text.Substring(box.SelectionStart, box.SelectionLength));
        };
        selectAll.Click += (_, _) => _nativeBody?.SelectAll();
        paste.Click += async (_, _) => await PasteFromFlyoutAsync();

        var flyout = new Microsoft.UI.Xaml.Controls.MenuFlyout();
        flyout.Items.Add(cut);
        flyout.Items.Add(copy);
        flyout.Items.Add(paste);
        flyout.Items.Add(selectAll);
        flyout.Opening += (_, _) =>
        {
            var box = _nativeBody;
            cut.IsEnabled = copy.IsEnabled = box is { SelectionLength: > 0 };
            paste.IsEnabled = ClipboardPasteAvailable();
            selectAll.IsEnabled = box is not null && box.Text.Length > 0;
        };
        return flyout;
    }

    private static void SetClipboardText(string text)
    {
        var package = new global::Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(text);
        global::Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
    }

    private static bool ClipboardPasteAvailable()
    {
        try
        {
            var content = global::Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
            return content is not null
                && (content.Contains(global::Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text)
                    || content.Contains(global::Windows.ApplicationModel.DataTransfer.StandardDataFormats.Bitmap));
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Context-menu Paste — bitmaps route to image insert, text splices at the selection.</summary>
    private async Task PasteFromFlyoutAsync()
    {
        var box = _nativeBody;
        if (box is null)
            return;

        if (ClipboardHoldsBitmap())
        {
            await InsertClipboardImageAsync(box);
            return;
        }

        var start = box.SelectionStart;
        var length = box.SelectionLength;
        try
        {
            var content = global::Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
            if (content?.Contains(global::Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text) != true)
                return;
            var text = await content.GetTextAsync();
            if (string.IsNullOrEmpty(text))
                return;
            box.Text = box.Text.Remove(start, length).Insert(start, text);
            box.SelectionStart = start + text.Length;
        }
        catch (Exception)
        {
            SetStatus("Couldn't read the clipboard.");
        }
    }
#endif

    private void UpdateChrome()
    {
        _reload.IsVisible = _conflict is not null;
        _saveCopy.IsVisible = _conflict is not null;
        _menu.Sync();
    }
}
