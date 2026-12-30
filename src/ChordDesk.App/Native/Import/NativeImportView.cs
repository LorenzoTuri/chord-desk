using ChordDesk.App.Features.Settings;
using ChordDesk.App.Native.Songs;
using ChordDesk.Core.Import;
using ChordDesk.Core.Songs;
using Microsoft.Maui.Controls.Shapes;

namespace ChordDesk.App.Native.Import;

/// <summary>
/// Native import page: URL fetch (IWebSheetImporter — host policy, Ultimate
/// Guitar paste-only rule included), pasted text (PasteSheetImporter), or
/// local files via the MAUI multi-picker — .cho/.chopro/.pro/.crd charts,
/// their *.metadata.json companions, and ZIPs of charts (text only;
/// archive images and setlists are not
/// imported). A single chart still lands straight in the editor; multi
/// selections stage a reviewable list whose titled drafts can be saved
/// create-only after an explicit confirmation. Nothing is written to the
/// library until then.
/// </summary>
internal sealed class NativeImportView : ContentView
{
#if WINDOWS
    private const StringComparison RootComparison = StringComparison.OrdinalIgnoreCase;
#else
    private const StringComparison RootComparison = StringComparison.Ordinal;
#endif

    private readonly NativeWorkspaceFeatures _f;
    private readonly Action<ImportDraft, Action> _openDraft;
    private readonly Action<ScoreDraft>? _openScore;
    private readonly Page _dialogOwner;
    private readonly CheckBox _includeChords = new()
    {
        IsChecked = true,
        WidthRequest = 36,
        MinimumWidthRequest = 0, // the WinUI box carries an implicit min width — hold the cell at 36
        HorizontalOptions = LayoutOptions.Start,
        VerticalOptions = LayoutOptions.Center,
    };
    private readonly Grid _body = new();
    private readonly VerticalStackLayout _fields = new();
    private Border? _options;
    private bool _optionsStacked;
    private readonly Entry _url = new() { Placeholder = "https://…" };
    private readonly Editor _pasted = new()
    {
        Placeholder = "[Am]Amazing [G]grace…",
        MinimumHeightRequest = 120,
        FontFamily = "monospace",
    };
    private readonly Label _message = new() { IsVisible = false };
    private readonly Button _import = new() { Text = "Import" };
    private readonly Button _cancel = new() { Text = "Cancel", IsVisible = false };
    private readonly Button _paste = new() { Text = "Import pasted text" };
    private readonly Button _file = new() { Text = "Choose files or ZIPs…" };
    private readonly Button _scoreFile = new() { Text = "Import Guitar Pro / MusicXML…" };
    private readonly Button _songsterr = new() { Text = "songsterr.com" };
    private readonly VerticalStackLayout _scoreRows = new() { Spacing = 4 };
    private readonly List<ScoreDraft> _scoreDrafts = new();
    private readonly List<Button> _scoreButtons = new();
    private string? _scoreRoot;
    private readonly Button _saveReady = new() { Text = "Save ready charts", IsVisible = false };
    private readonly VerticalStackLayout _batchRows = new() { Spacing = 4 };
    private readonly Label _fileMessage = new() { IsVisible = false, FontSize = 12, LineBreakMode = LineBreakMode.WordWrap };
    private readonly Entry _searchQuery = new() { Placeholder = "Song or artist…" };
    private readonly Button _search = new() { Text = "Search" };
    private readonly Button _searchCancel = new() { Text = "Cancel", IsVisible = false };
    private readonly VerticalStackLayout _searchResults = new() { Spacing = 0 };
    private readonly Label _searchStatus = new() { IsVisible = false, FontSize = 11, Opacity = 0.65 };
    private readonly List<ChordProFileDraft> _batch = new();
    private readonly List<Button> _draftButtons = new();
    private string? _batchRoot;
    private CancellationTokenSource? _fetchCts;
    private CancellationTokenSource? _fileCts;
    private CancellationTokenSource? _searchCts;
    private readonly ColumnDefinition _optionsColumn = new(new GridLength(200));
    private int _searchSerial;
    private bool _fileBusy;
    private bool _detached;

    /// <param name="openScore">delivers a validated score file (Guitar Pro /
    /// MusicXML) to the score editor task; when null the section hides.</param>
    public NativeImportView(NativeWorkspaceFeatures features, Action<ImportDraft, Action> openDraft,
        Page dialogOwner, Action<ScoreDraft>? openScore = null)
    {
        _f = features;
        _openDraft = openDraft;
        _openScore = openScore;
        _dialogOwner = dialogOwner;
        SemanticProperties.SetDescription(_includeChords, "Include chords in imported charts");

        _import.Clicked += async (_, _) => await ImportUrlAsync();
        _cancel.Clicked += (_, _) => _fetchCts?.Cancel();
        _paste.Clicked += (_, _) => ImportPaste();
        _file.Clicked += async (_, _) => await ImportFilesAsync();
        _scoreFile.Clicked += async (_, _) => await ImportScoresAsync();
        _songsterr.Clicked += async (_, _) =>
            await Browser.OpenAsync("https://www.songsterr.com", BrowserLaunchMode.External);
        _saveReady.Clicked += async (_, _) => await SaveReadyAsync();
        _search.Clicked += async (_, _) => await SearchAsync();
        _searchCancel.Clicked += (_, _) => _searchCts?.Cancel();
        _searchQuery.Completed += async (_, _) => await SearchAsync();
        Loaded += (_, _) =>
        {
            _detached = false;
            UpdateFileButtons(); // root-scoped availability refreshes on return
        };
        Unloaded += (_, _) =>
        {
            _detached = true;
            CancelPending(); // in-flight pick/read must not deliver after navigation
        };

        // options rail — a themed card right of the fields; on thin screens
        // it narrows beside them rather than sinking under the keyboard
        // the checkbox keeps a fixed 36 dp cell — a HorizontalStackLayout
        // lets the WinUI box's implicit minimum stretch the row; a Grid
        // pins it and lets the label wrap beside it
        var includeRow = new Grid
        {
            ColumnSpacing = 6,
            ColumnDefinitions =
            {
                new ColumnDefinition(new GridLength(36)),
                new ColumnDefinition(GridLength.Star),
            },
        };
        includeRow.Add(_includeChords, 0, 0);
        includeRow.Add(new Label
        {
            Text = "Include chords",
            VerticalTextAlignment = TextAlignment.Center,
            LineBreakMode = LineBreakMode.WordWrap,
        }, 1, 0);

        var options = new Border
        {
            StrokeShape = new RoundRectangle { CornerRadius = 8 },
            StrokeThickness = 1,
            Padding = new Thickness(12, 10),
            Margin = new Thickness(0, 0, 0, 8),
            VerticalOptions = LayoutOptions.Start,
            Content = new VerticalStackLayout
            {
                Spacing = 6,
                Children =
                {
                    new Label { Text = "Options", FontAttributes = FontAttributes.Bold },
                    includeRow,
                    new Label { Text = "Uncheck to import lyrics without chords — applies to every import path; source files stay untouched.", FontSize = 12, Opacity = 0.6 },
                },
            },
        };
        _options = options;
        options.SetAppThemeColor(VisualElement.BackgroundColorProperty,
            Color.FromArgb(AppPalette.ListRestLight), Color.FromArgb(AppPalette.ListRestDark));
        options.SetAppTheme<Brush>(Border.StrokeProperty,
            new SolidColorBrush(Color.FromArgb(AppPalette.BorderLight)),
            new SolidColorBrush(Color.FromArgb(AppPalette.ListBorderDark)));

        var fields = _fields;
        fields.Spacing = 8;
        fields.Children.Clear();
        foreach (var child in new View[]
        {
            new Label { Text = "Search accordiespartiti.it", FontAttributes = FontAttributes.Bold },
            new Label { Text = "Finds song pages on accordiespartiti.it only — picking a result imports it straight away.", FontSize = 12, Opacity = 0.6 },
            _searchQuery,
            new HorizontalStackLayout { Spacing = 6, Children = { _search, _searchCancel } },
            _searchStatus,
            _searchResults,
            new Label { Text = "From a URL", FontAttributes = FontAttributes.Bold },
            new Label { Text = "Public HTTPS pages only — no credentials, assets or scripts are fetched. ultimate-guitar.com requires pasting instead.", FontSize = 12, Opacity = 0.6 },
            _url,
            new HorizontalStackLayout { Spacing = 6, Children = { _import, _cancel } },
            new Label { Text = "Paste text", FontAttributes = FontAttributes.Bold },
            new Label { Text = "ChordPro, aligned chord-over-lyrics, or plain lyrics. Add the source URL above to keep provenance.", FontSize = 12, Opacity = 0.6 },
            _pasted,
            _paste,
            new Label { Text = "From files", FontAttributes = FontAttributes.Bold },
            new Label { Text = ".cho / .chopro / .pro / .crd charts or a .zip of charts, up to 100 files at 2 MiB each — text only; archive images and setlists are not imported. Pick a companion *.metadata.json beside a chart to carry its saved properties. One chart opens in the editor; several stage below for review and an explicit save.", FontSize = 12, Opacity = 0.6 },
            new HorizontalStackLayout { Spacing = 6, Children = { _file, _saveReady } },
            new Label { Text = "Guitar Pro / MusicXML", FontAttributes = FontAttributes.Bold },
            new Label { Text = ".gp / .gpx / .gp3–.gp5 / .musicxml / .xml / .mxl files, up to 16 MiB each — one opens straight in the score editor; several stage below for review. Nothing is saved until you save in the editor. songsterr.com hosts official Guitar Pro downloads; the page link fits the score's Source URL.", FontSize = 12, Opacity = 0.6 },
#if WINDOWS
            new HorizontalStackLayout { Spacing = 6, Children = { _scoreFile, _songsterr } },
#else
            new VerticalStackLayout { Spacing = 6, Children = { _scoreFile, _songsterr } },
#endif
            _scoreRows,
            _batchRows,
            _fileMessage,
            _message,
        })
            fields.Children.Add(child);

        var body = _body;
        body.Padding = 12;
        body.ColumnSpacing = 12;
        body.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        body.ColumnDefinitions.Add(_optionsColumn);
        body.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        body.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        body.Add(fields, 0, 0);
        body.Add(options, 1, 0);
        Content = new ScrollView { Content = body };

        // rail beside the fields when width allows — under 400 dp the card
        // stacks full-width on top instead of shrinking past usefulness;
        // only a real threshold crossing mutates the layout
        SizeChanged += (_, _) => ApplyImportLayout(Width);
    }

    private void ApplyImportLayout(double width)
    {
        if (width <= 0 || _options is null)
            return;
        var stacked = width < 400;
        if (stacked != _optionsStacked)
        {
            _optionsStacked = stacked;
            if (stacked)
            {
                Grid.SetRow(_options, 0);
                Grid.SetColumn(_options, 0);
                Grid.SetColumnSpan(_options, 2);
                Grid.SetRow(_fields, 1);
                Grid.SetColumn(_fields, 0);
                Grid.SetColumnSpan(_fields, 2);
            }
            else
            {
                Grid.SetRow(_fields, 0);
                Grid.SetColumn(_fields, 0);
                Grid.SetColumnSpan(_fields, 1);
                Grid.SetRow(_options, 0);
                Grid.SetColumn(_options, 1);
                Grid.SetColumnSpan(_options, 1);
            }
        }
        if (!stacked)
        {
            var rail = width < 560 ? 136 : 200;
            if (_optionsColumn.Width.Value != rail)
                _optionsColumn.Width = new GridLength(rail);
        }
    }

    private Uri? TrySourceUrl() =>
        Uri.TryCreate(_url.Text?.Trim(), UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps ? u : null;

    private void SetMessage(string? text)
    {
        _message.Text = text;
        _message.IsVisible = text is not null;
    }

    private void SetFileMessage(string? text)
    {
        _fileMessage.Text = text;
        _fileMessage.IsVisible = text is not null;
    }

    private async Task ImportUrlAsync()
    {
        if (_fetchCts is not null)
            return; // one fetch in flight — re-entry is a no-op
        SetMessage(null);
        if (TrySourceUrl() is not { } uri)
        {
            SetMessage("Enter a full https:// URL first.");
            return;
        }
        var includeChords = _includeChords.IsChecked; // snapshot before awaits
        _fetchCts = new CancellationTokenSource();
        _import.IsEnabled = false;
        _import.Text = "Fetching…";
        _cancel.IsVisible = true;
        try
        {
            var outcome = await _f.Web.ImportAsync(uri, _fetchCts.Token);
            if (outcome.Draft is not null)
            {
                Deliver(ImportChordFilter.Apply(outcome.Draft, includeChords));
                return;
            }
            SetMessage(outcome.Reason ?? "Nothing to import."
                + (outcome.PasteRequired ? " Paste the chart text below instead." : string.Empty));
        }
        catch (OperationCanceledException)
        {
            SetMessage("Fetch cancelled.");
        }
        catch (Exception ex)
        {
            SetMessage($"Import failed: {ex.Message}");
        }
        finally
        {
            _import.Text = "Import";
            _import.IsEnabled = true;
            _cancel.IsVisible = false;
            var cts = _fetchCts;
            _fetchCts = null;
            cts?.Dispose();
        }
    }

    private void ImportPaste()
    {
        SetMessage(null);
        var outcome = PasteSheetImporter.Parse(_pasted.Text ?? string.Empty, TrySourceUrl());
        if (outcome.Draft is not null)
        {
            Deliver(ImportChordFilter.Apply(outcome.Draft, _includeChords.IsChecked));
            return;
        }
        SetMessage(outcome.Reason ?? "Nothing to import.");
    }

    // ---- local files (multi-pick charts + ZIPs) ---------------------------

    /// <summary>The picker runs on the UI thread; conversion runs on a
    /// worker. Busy + the captured root are set BEFORE the native picker so
    /// nothing else can interleave, and a cancelled pick keeps the staged
    /// list — a successful one replaces it, bound to the root that was open
    /// when picking started. One ordinary chart keeps the old
    /// straight-to-editor behavior; anything else stages a reviewable batch.</summary>
    private async Task ImportFilesAsync()
    {
        if (_fileBusy)
            return;
        SetFileMessage(null);
        _fileBusy = true;
        using var cts = new CancellationTokenSource();
        _fileCts = cts;
        var root = _f.Session.IsReady ? _f.Session.RootPath : null;
        var includeChords = _includeChords.IsChecked; // snapshot before awaits
        UpdateFileButtons();
        try
        {
            var picked = await FilePicker.Default.PickMultipleAsync(
                new PickOptions { PickerTitle = "Choose ChordPro files or ZIPs" });
            if (_detached || cts.IsCancellationRequested)
                return;
            var files = picked?.Take(101).ToList();
            if (files is null || files.Count == 0)
                return; // cancelled — a staged list stays as it is

            var inputs = files.Select(f => new ChordProFileInput(f.FileName, f.OpenReadAsync));
            var result = await Task.Run(async () =>
            {
                var read = await ChordProFileImporter.ReadAsync(inputs, cts.Token);
                // strip once, on the captured flag — a later toggle must not
                // reach back into drafts already staged or delivered
                return includeChords ? read : read with
                {
                    Drafts = read.Drafts.Select(item => item with
                    {
                        Draft = ImportChordFilter.Apply(item.Draft, includeChords),
                    }).ToArray(),
                };
            }, cts.Token);
            if (_detached || cts.IsCancellationRequested)
                return;

            // the library must not have moved while the picker/read ran
            var currentRoot = _f.Session.IsReady ? _f.Session.RootPath : null;
            if (!string.Equals(currentRoot, root, RootComparison))
            {
                SetFileMessage("The library changed while reading — pick the files again.");
                return;
            }

            var single = files.Count == 1
                && !files[0].FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                && result.Drafts.Count == 1;
            if (single)
            {
                ClearBatch();
                Deliver(result.Drafts[0].Draft);
                return;
            }
            StageBatch(result, root);
        }
        catch (OperationCanceledException)
        {
            if (!_detached)
                SetFileMessage("File import cancelled.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException
            or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            if (!_detached)
                SetFileMessage($"File import failed: {ex.Message}");
        }
        finally
        {
            _fileBusy = false;
            _fileCts = null;
            UpdateFileButtons();
        }
    }

    // ---- score files (Guitar Pro / MusicXML) ------------------------------

    /// <summary>Pick cap and total staged-bytes cap for the score review
    /// queue — a runaway selection can never pin unbounded memory.</summary>
    private const int MaxScorePicks = 20;
    private const long MaxScoreStagedBytes = 64L * 1024 * 1024;

    /// <summary>
    /// Multi-pick of loose score files: extension + bounded read +
    /// structure preflight happen here; the real decode gate is the
    /// editor's preview — nothing is saved there until the user saves. One
    /// eligible file keeps the straight-to-editor flow; several stage a
    /// reviewable queue whose Open buttons deliver one draft each —
    /// rejected files and queue-overflow drops are named in the status.
    /// The queue is bound to the root captured before the picker ran.
    /// </summary>
    private async Task ImportScoresAsync()
    {
        if (_openScore is null || _fileBusy)
            return;
        SetFileMessage(null);
        _fileBusy = true;
        using var cts = new CancellationTokenSource();
        _fileCts = cts;
        var root = _f.Session.IsReady ? _f.Session.RootPath : null;
        UpdateFileButtons();
        try
        {
            var picked = await FilePicker.Default.PickMultipleAsync(
                new PickOptions { PickerTitle = "Choose Guitar Pro or MusicXML files" });
            if (_detached || cts.IsCancellationRequested)
                return;
            var files = picked?.Take(MaxScorePicks + 1).ToList();
            if (files is null || files.Count == 0)
                return;
            var overPick = files.Count > MaxScorePicks;

            // the library must not have moved while the picker ran
            var currentRoot = _f.Session.IsReady ? _f.Session.RootPath : null;
            if (!string.Equals(currentRoot, root, RootComparison))
            {
                SetFileMessage("The library changed while picking — pick the files again.");
                return;
            }

            var staged = new List<ScoreDraft>();
            var rejected = new List<string>();
            foreach (var file in files.Take(MaxScorePicks))
            {
                var extension = System.IO.Path.GetExtension(file.FileName)?.ToLowerInvariant() ?? string.Empty;
                if (!ScoreFileReference.IsSupportedExtension(extension))
                {
                    rejected.Add($"{file.FileName} — not a supported score type");
                    continue;
                }
                byte[] bytes;
                try
                {
                    await using var source = await file.OpenReadAsync();
                    using var memory = new MemoryStream();
                    var buffer = new byte[81920];
                    long total = 0;
                    int read;
                    while ((read = await source.ReadAsync(buffer, 0, buffer.Length, cts.Token)) > 0)
                    {
                        total += read;
                        if (total > ScoreFileReference.MaxBytes)
                            throw new InvalidDataException("exceeds the 16 MiB score limit");
                        memory.Write(buffer, 0, read);
                    }
                    bytes = memory.ToArray();
                    // a probe leaf — Stage regenerates the real owner-bound
                    // name inside the editor
                    ScoreFileReference.Validate(ScoreFileReference.Create(Guid.NewGuid(), extension), bytes);
                }
                catch (InvalidDataException ex)
                {
                    rejected.Add($"{file.FileName} — {ex.Message}");
                    continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                    or NotSupportedException or ArgumentException)
                {
                    rejected.Add($"{file.FileName} — {ex.Message}");
                    continue;
                }
                staged.Add(new ScoreDraft(bytes, file.FileName));
            }
            if (_detached || cts.IsCancellationRequested)
                return;

            // one clean file keeps the straight-to-editor flow — anything
            // else stages a review queue so drafts never stack as modals
            if (staged.Count == 1 && rejected.Count == 0 && !overPick)
            {
                SetFileMessage(null);
                _openScore(staged[0]);
                return;
            }

            var notices = rejected.ToList();
            if (overPick)
                notices.Add($"only the first {MaxScorePicks} files were considered");
            long queuedBytes = _scoreDrafts.Sum(d => (long)d.Bytes.Length);
            var dropped = new List<string>();
            foreach (var draft in staged)
            {
                if (_scoreDrafts.Count >= MaxScorePicks
                    || queuedBytes + draft.Bytes.Length > MaxScoreStagedBytes)
                {
                    dropped.Add(draft.FileName);
                    continue;
                }
                _scoreDrafts.Add(draft);
                queuedBytes += draft.Bytes.Length;
            }
            if (dropped.Count > 0)
                notices.Add("the queue is full — skipped " + string.Join("; ", dropped));
            _scoreRoot = root;
            RenderScoreQueue();
            SetFileMessage(notices.Count == 0
                ? (staged.Count == 0 ? null : $"{staged.Count} file(s) staged — open each below.")
                : string.Join('\n', notices));
        }
        catch (OperationCanceledException)
        {
            if (!_detached)
                SetFileMessage("Score import cancelled.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException
            or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            if (!_detached)
                SetFileMessage($"Score import failed: {ex.Message}");
        }
        finally
        {
            _fileBusy = false;
            _fileCts = null;
            UpdateFileButtons();
        }
    }

    /// <summary>The review queue: one Open button per staged draft —
    /// clicking removes only that draft and hands it to the score editor.
    /// </summary>
    private void RenderScoreQueue()
    {
        _scoreRows.Children.Clear();
        _scoreButtons.Clear();
        foreach (var draft in _scoreDrafts)
        {
            var open = new Button { Text = "Open", IsEnabled = !_fileBusy };
            var captured = draft;
            open.Clicked += (_, _) => OpenScoreDraft(captured);
            _scoreButtons.Add(open);
            _scoreRows.Children.Add(new Native.Library.NativeListRow(open)
            {
                Title = draft.FileName,
                Subtitle = $"{draft.Bytes.Length / 1024} KiB — opens in the score editor",
            });
        }
    }

    /// <summary>Delivers one staged draft to the host's score editor — the
    /// queue entry is retired first so a second click can't re-deliver;
    /// the root is re-verified at click time, not just at pick time.</summary>
    private void OpenScoreDraft(ScoreDraft draft)
    {
        if (_fileBusy || _detached || _openScore is null)
            return;
        var root = _f.Session.IsReady ? _f.Session.RootPath : null;
        if (!string.Equals(root, _scoreRoot, RootComparison))
        {
            ClearScoreQueue();
            SetFileMessage("The library changed — pick the files again.");
            return;
        }
        _scoreDrafts.Remove(draft);
        RenderScoreQueue();
        _openScore(draft); // last — opening the editor may navigate away
    }

    /// <summary>Drops the staged score queue — root changes retire it;
    /// merely hiding Import (the view stays alive) never does.</summary>
    private void ClearScoreQueue()
    {
        _scoreDrafts.Clear();
        _scoreRoot = null;
        _scoreRows.Children.Clear();
        _scoreButtons.Clear();
    }

    /// <summary>A staged batch is bound to the root captured before the
    /// picker ran — a later root change retires it at save time.</summary>
    private void StageBatch(ChordProFileImportResult result, string? root)
    {
        _batch.Clear();
        _batch.AddRange(result.Drafts);
        _batchRoot = root;
        RenderBatch();
        SetFileMessage(result.Notices.Count == 0 ? null : string.Join('\n', result.Notices));
        UpdateFileButtons();
    }

    private void ClearBatch()
    {
        _batch.Clear();
        _batchRoot = null;
        _batchRows.Children.Clear();
        _draftButtons.Clear();
        _saveReady.IsVisible = false;
        UpdateFileButtons();
    }

    private void RenderBatch()
    {
        _batchRows.Children.Clear();
        _draftButtons.Clear();
        foreach (var item in _batch)
        {
            var open = new Button { Text = "Open draft", IsEnabled = !_fileBusy };
            var captured = item;
            open.Clicked += (_, _) =>
            {
                if (_fileBusy)
                    return;
                _batch.Remove(captured);
                RenderBatch();
                UpdateFileButtons();
                Deliver(captured.Draft); // last — opening the editor may navigate away
            };
            _draftButtons.Add(open);
            var title = item.Draft.Document.Metadata.Title;
            var warnings = item.Draft.Warnings.Count == 0
                ? ""
                : " — " + string.Join("; ", item.Draft.Warnings);
            _batchRows.Children.Add(new Native.Library.NativeListRow(open)
            {
                Title = string.IsNullOrWhiteSpace(title) ? "(No title)" : title,
                Subtitle = item.Source + warnings,
            });
        }
        _saveReady.IsVisible = _batch.Count > 0;
    }

    private void UpdateFileButtons()
    {
        _file.IsEnabled = !_fileBusy;
        _scoreFile.IsEnabled = !_fileBusy;
        var stagedHere = _batchRoot is not null && _f.Session.IsReady
            && string.Equals(_batchRoot, _f.Session.RootPath, RootComparison);
        _saveReady.IsEnabled = !_fileBusy && stagedHere
            && _batch.Any(d => !string.IsNullOrWhiteSpace(d.Draft.Document.Metadata.Title));
        foreach (var button in _draftButtons)
            button.IsEnabled = !_fileBusy;
        // the score queue is bound to the root it was staged under — a
        // later root change retires it, hiding the pane alone never does
        if (_scoreDrafts.Count > 0
            && !string.Equals(_scoreRoot,
                _f.Session.IsReady ? _f.Session.RootPath : null, RootComparison))
            ClearScoreQueue();
        foreach (var button in _scoreButtons)
            button.IsEnabled = !_fileBusy;
    }

    /// <summary>Create-only save of the titled drafts — confirmed first,
    /// verified against the same root at click time AND inside the session.
    /// Only IDs the repository reports saved leave the batch; failures keep
    /// their rows.</summary>
    private async Task SaveReadyAsync()
    {
        if (_fileBusy || _batch.Count == 0)
            return;
        if (_batchRoot is null || !_f.Session.IsReady
            || !string.Equals(_batchRoot, _f.Session.RootPath, RootComparison))
        {
            ClearBatch();
            SetFileMessage("The library changed since these charts were staged — pick the files again.");
            return;
        }
        var ready = _batch
            .Where(d => !string.IsNullOrWhiteSpace(d.Draft.Document.Metadata.Title))
            .ToList();
        if (ready.Count == 0)
        {
            SetFileMessage("No titled charts to save — open a draft and set a title first.");
            return;
        }
        var root = _batchRoot;
        var drafts = ready.Select(d => d.Draft).ToList();

        _fileBusy = true; // busy BEFORE the modal — nothing else interleaves
        using var cts = new CancellationTokenSource();
        _fileCts = cts;
        UpdateFileButtons();
        try
        {
            var confirmed = await _dialogOwner.DisplayAlertAsync(
                "Save ready charts?",
                $"Save {ready.Count} chart(s) as new songs in {root}? Each is added as a new file — existing charts are never replaced.",
                "Save", "Cancel");
            if (!confirmed || _detached || cts.IsCancellationRequested)
                return;
            if (!_f.Session.IsReady || !string.Equals(root, _f.Session.RootPath, RootComparison))
            {
                ClearBatch();
                SetFileMessage("The library changed — pick the files again.");
                return;
            }

            var result = await _f.Session.SaveImportedSongsAsync(root, drafts, cts.Token);
            // reported IDs leave the batch — including partial saves before
            // a failure or a late cancel
            var saved = new HashSet<Guid>(result.SavedIds);
            _batch.RemoveAll(d => saved.Contains(d.Draft.Document.Id));
            if (!_f.Session.IsReady || !string.Equals(root, _f.Session.RootPath, RootComparison))
            {
                ClearBatch();
                SetFileMessage(result.Failure ?? "The library changed — pick the files again.");
                return;
            }
            RenderBatch();
            UpdateFileButtons();
            SetFileMessage(result.Failure is null
                ? $"Saved {saved.Count} chart(s) to the library."
                : $"Saved {saved.Count} chart(s). {result.Failure}");
        }
        catch (OperationCanceledException)
        {
            SetFileMessage("Save cancelled — some charts may already be in the library; check before saving again.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException
            or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            SetFileMessage($"Save failed: {ex.Message}");
        }
        finally
        {
            _fileBusy = false;
            _fileCts = null;
            UpdateFileButtons();
        }
    }

    /// <summary>Cancel any in-flight fetch, search or file read — called
    /// when the workspace swaps this destination out or the view unloads,
    /// so a late result can't steal the pane.</summary>
    public void CancelPending()
    {
        var fetch = _fetchCts;
        _fetchCts = null; // frees the one-in-flight guard; the fetch still unwinds on the token
        fetch?.Cancel();
        fetch?.Dispose();
        _fileCts?.Cancel();
        _searchCts?.Cancel();
        _searchCts = null;
        _searchSerial++; // any late completion is stale
    }

    /// <summary>Hands the draft to the host. The on-saved callback retires
    /// only what still holds the draft's captured text — anything typed
    /// while the editor was open is the user's, not the draft's.</summary>
    private void Deliver(ImportDraft draft)
    {
        var url = _url.Text;
        var paste = _pasted.Text;
        var query = _searchQuery.Text;
        _openDraft(draft, () =>
        {
            if (string.Equals(_url.Text, url, StringComparison.Ordinal))
                _url.Text = string.Empty;
            if (string.Equals(_pasted.Text, paste, StringComparison.Ordinal))
                _pasted.Text = string.Empty;
            if (string.Equals(_searchQuery.Text, query, StringComparison.Ordinal))
                _searchQuery.Text = string.Empty;
            _searchResults.Children.Clear();
            SetSearchStatus(null);
            SetMessage(null);
            SetFileMessage(null);
        });
    }

    // ---- source search (accordiespartiti.it — labeled, link-fill only) ----

    private async Task SearchAsync()
    {
        var query = _searchQuery.Text?.Trim();
        if (string.IsNullOrEmpty(query))
        {
            _searchResults.Children.Clear();
            SetSearchStatus("Type a song or artist to search accordiespartiti.it.");
            return;
        }

        _searchCts?.Cancel();
        _searchCts = new CancellationTokenSource();
        var serial = ++_searchSerial;
        var token = _searchCts.Token;
        _search.Text = "Searching…";
        _search.IsEnabled = false;
        _searchCancel.IsVisible = true;
        SetSearchStatus(null);
        _searchResults.Children.Clear();
        try
        {
            var results = await _f.Search.SearchAsync(query, token);
            if (serial != _searchSerial)
                return; // a newer search or CancelPending superseded this one
            if (results.Count == 0)
            {
                SetSearchStatus($"No accordiespartiti.it results for “{query}”.");
                return;
            }
            foreach (var result in results)
            {
                var row = new Native.Library.NativeListRow
                {
                    Title = result.Title,
                    Subtitle = result.Url.AbsoluteUri,
                };
                // a transparent button over the whole card keeps real
                // activation semantics (keyboard + screen reader) without a
                // nested "Use link" action
                var pick = new Button { Opacity = 0, BackgroundColor = Colors.Transparent };
                SemanticProperties.SetDescription(pick, $"Use link {result.Url}");
                var captured = result;
                pick.Clicked += async (_, _) => await PickResultAsync(captured);
                var cell = new Grid();
                cell.Children.Add(row);
                cell.Children.Add(pick);
                _searchResults.Children.Add(cell);
            }
            SetSearchStatus($"{results.Count} result(s) — picking one imports it.");
        }
        catch (OperationCanceledException)
        {
            if (serial == _searchSerial)
                SetSearchStatus("Search cancelled.");
        }
        catch (Exception ex)
        {
            if (serial == _searchSerial)
                SetSearchStatus($"Search failed: {ex.Message}");
        }
        finally
        {
            if (serial == _searchSerial)
            {
                _search.Text = "Search";
                _search.IsEnabled = true;
                _searchCancel.IsVisible = false;
            }
        }
    }

    /// <summary>A picked result fills the URL and goes straight through the
    /// normal fetch path — the results fold away first.</summary>
    private async Task PickResultAsync(SheetSearchResult result)
    {
        if (_fetchCts is not null)
            return; // a fetch is already in flight
        _searchResults.Children.Clear();
        SetSearchStatus(null);
        _url.Text = result.Url.ToString();
        await ImportUrlAsync();
    }

    private void SetSearchStatus(string? text)
    {
        _searchStatus.Text = text;
        _searchStatus.IsVisible = text is not null;
    }
}
