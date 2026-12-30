using ChordDesk.App.Native.Scores;
using ChordDesk.Core.Library;
using ChordDesk.Core.Songs;

namespace ChordDesk.App.Native.Songs;

/// <summary>An imported/picked score file staged for editing — raw bytes
/// plus the source name for title seeding; it is validated again before
/// staging and the real leaf name is generated against the song id.</summary>
internal sealed record ScoreDraft(byte[] Bytes, string FileName)
{
    public string Extension => Path.GetExtension(FileName)?.ToLowerInvariant() ?? string.Empty;
}

/// <summary>
/// Score-song editor (a workspace task): metadata entries (title, artist,
/// tags, notes, source URL) plus the score file itself — stage a file for a
/// new score song or replace the existing one. A staged payload must pass
/// the bounded <see cref="ScoreFileReference"/> preflight AND decode in the
/// alphaTab preview before Save enables, so an unreadable file can never be
/// committed. Replacement keeps metadata, id and setlists: the same
/// document id with a fresh owner-bound leaf — the repository retires the
/// old file to Trash. Cancel or a failed stage never touches the original.
/// </summary>
internal sealed class ScoreEditorView : WorkspaceTaskView
{
#if WINDOWS
    private const StringComparison RootComparison = StringComparison.OrdinalIgnoreCase;
#else
    private const StringComparison RootComparison = StringComparison.Ordinal;
#endif

    private readonly NativeWorkspaceFeatures _f;
    private readonly Action? _onSaved;
    private readonly string? _root;

    private SongDocument _document;
    private SongSnapshot? _expected;
    private string? _stagedLeaf;
    private byte[]? _stagedBytes;
    private bool _stagedDecoded;
    private bool _dirty;
    private bool _saving;
    private bool _pickOnOpen;
    private bool _previewArmed;

    private readonly Entry _title = new() { Placeholder = "Title" };
    private readonly Entry _artist = new() { Placeholder = "Artist" };
    private readonly Entry _tags = new() { Placeholder = "Tags (comma-separated)" };
    private readonly Entry _notes = new() { Placeholder = "Notes (one line)" };
    private readonly Entry _sourceUrl = new() { Placeholder = "https://…" };
    private readonly Label _fileLabel = new() { FontSize = 12, Opacity = 0.75, LineBreakMode = LineBreakMode.CharacterWrap };
    private readonly Label _fileStatus = new() { FontSize = 12, Opacity = 0.7, IsVisible = false, LineBreakMode = LineBreakMode.WordWrap };
    private readonly Button _pick = new() { Text = "Choose score file…" };
    private readonly NativeScoreView _preview = new() { IsVisible = false, HeightRequest = 380 };
    private readonly Button _save = NativeActionButtons.Save();
    private readonly Label _status = new() { IsVisible = false, FontSize = 12, Padding = new Thickness(10, 2) };

    /// <summary>The song id this editor owns — the workspace dedups by it.</summary>
    public Guid SongId => _document.Id;

    /// <param name="draft">Staged bytes for a brand-new score song (import),
    /// or null to edit/replace an existing song's score.</param>
    /// <param name="expected">The loaded snapshot for an existing song —
    /// its revision is the save's concurrency token.</param>
    /// <param name="pickOnOpen">Open the file picker as soon as the view
    /// loads — the "Replace score…" menu path.</param>
    public ScoreEditorView(NativeWorkspaceFeatures features, ScoreDraft? draft,
        SongSnapshot? expected = null, WorkspaceTaskHost? host = null,
        Action? onSaved = null, bool pickOnOpen = false)
        : base(host)
    {
        _f = features;
        _onSaved = onSaved;
        _expected = expected;
        _pickOnOpen = pickOnOpen;
        _root = _f.Session.IsReady ? _f.Session.RootPath : null;
        _document = expected?.Document
            ?? new SongDocument(Guid.NewGuid(), new SongMetadata(), string.Empty, Array.Empty<string>());
        Title = expected is null ? "New score" : "Score details";

        var meta = _document.Metadata;
        _title.Text = meta.Title ?? TitleFromFileName(draft?.FileName);
        _artist.Text = meta.Artist ?? string.Empty;
        _tags.Text = string.Join(", ", meta.Tags);
        _notes.Text = meta.Notes ?? string.Empty;
        _sourceUrl.Text = meta.SourceUrl ?? string.Empty;
        foreach (var entry in new[] { _title, _artist, _tags, _notes, _sourceUrl })
            entry.TextChanged += (_, _) => MarkDirty();

        _pick.Clicked += async (_, _) => await PickFileAsync();
        _save.Clicked += async (_, _) => await SaveAsync();
        SemanticProperties.SetDescription(_pick, "Choose a Guitar Pro or MusicXML file");
        SemanticProperties.SetDescription(_preview, "Score preview");

        var fileRow = new VerticalStackLayout
        {
            Spacing = 6,
            Children =
            {
                new Label { Text = "Score file", FontAttributes = FontAttributes.Bold },
                _fileLabel,
                new HorizontalStackLayout { Spacing = 8, Children = { _pick } },
                _fileStatus,
                _preview,
            },
        };

        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = new Thickness(12), Spacing = 8,
                Children =
                {
                    fileRow,
                    Labeled("Title", _title),
                    Labeled("Artist", _artist),
                    Labeled("Tags", _tags),
                    Labeled("Notes", _notes),
                    Labeled("Source URL (Songsterr or other page link)", _sourceUrl),
                    _save,
                    _status,
                },
            },
        };

        if (draft is not null)
        {
            // the picked bytes are staged now; the preview decodes them once
            // the view's handler exists (Loaded)
            try
            {
                Stage(draft.FileName, draft.Bytes);
                _previewArmed = true;
            }
            catch (InvalidDataException ex)
            {
                SetFileStatus(ex.Message);
            }
        }
        RefreshFileLabel();
        UpdateSave();

        Loaded += (_, _) =>
        {
            if (_previewArmed)
            {
                _previewArmed = false;
                _ = LoadPreviewAsync();
            }
            if (_pickOnOpen)
            {
                _pickOnOpen = false;
                _ = PickFileAsync();
            }
        };
        Unloaded += (_, _) => _ = _preview.PauseAsync();
    }

    /// <summary>Pause the preview's audio when the task goes away.</summary>
    public override void OnClosed() => _ = _preview.PauseAsync();

    /// <summary>Close guard — staged bytes or edited fields need a confirm.</summary>
    public override async Task<bool> CanCloseAsync()
    {
        if (_saving)
            return false;
        if (_dirty && !await DialogOwner.DisplayAlertAsync(
                "Discard changes?", "The staged score and edited fields will be lost.", "Discard", "Keep editing"))
            return false;
        return true;
    }

    private static View Labeled(string caption, Entry entry) => new VerticalStackLayout
    {
        Spacing = 2,
        Children = { new Label { Text = caption, FontSize = 12, Opacity = 0.7 }, entry },
    };

    private static string TitleFromFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return string.Empty;
        var stem = (Path.GetFileNameWithoutExtension(fileName) ?? string.Empty).Trim();
        return stem.Replace('_', ' ').Replace('-', ' ').Trim();
    }

    private void MarkDirty()
    {
        _dirty = true;
        UpdateSave();
    }

    private void SetStatus(string? text)
    {
        _status.Text = text;
        _status.IsVisible = text is not null;
    }

    private void SetFileStatus(string? text)
    {
        _fileStatus.Text = text;
        _fileStatus.IsVisible = text is not null;
    }

    private void RefreshFileLabel()
    {
        if (_stagedBytes is not null && _stagedLeaf is not null)
        {
            _fileLabel.Text = _stagedDecoded
                ? $"Staged: {_stagedLeaf}"
                : $"Staged: {_stagedLeaf} — decoding preview…";
        }
        else if (_expected?.Document.ScoreFile is { } current)
        {
            _fileLabel.Text = $"Current file: {current}";
        }
        else
        {
            _fileLabel.Text = "No file chosen yet.";
        }
        _pick.Text = _expected?.Document.ScoreFile is not null || _stagedBytes is not null
            ? "Replace score file…"
            : "Choose score file…";
    }

    /// <summary>Save is armed only by a provable state: a title plus either
    /// the already-stored score (metadata edit) or decoded staged bytes.</summary>
    private void UpdateSave()
    {
        var titled = !string.IsNullOrWhiteSpace(_title.Text);
        var hasFile = _stagedBytes is null
            ? _document.ScoreFile is not null
            : _stagedDecoded;
        _save.IsEnabled = !_saving && titled && hasFile;
    }

    /// <summary>Stage validated bytes under a fresh owner-bound leaf — the
    /// preview decode is what arms Save for a new or replaced file.</summary>
    private void Stage(string fileName, byte[] bytes)
    {
        var leaf = ScoreFileReference.Create(_document.Id, Path.GetExtension(fileName) ?? string.Empty);
        ScoreFileReference.Validate(leaf, bytes); // throws on bad containers
        _stagedLeaf = leaf;
        _stagedBytes = bytes;
        _stagedDecoded = false;
        _dirty = true;
        RefreshFileLabel();
        UpdateSave();
    }

    /// <summary>Bounded pick + stage: supported extension, 16 MiB cap,
    /// structure preflight, then the preview proves it decodes.</summary>
    private async Task PickFileAsync()
    {
        FileResult? picked;
        try
        {
            picked = await FilePicker.Default.PickAsync(new PickOptions
            {
                PickerTitle = "Choose a Guitar Pro or MusicXML file",
            });
        }
        catch (Exception ex)
        {
            SetFileStatus($"The file picker failed: {ex.Message}");
            return;
        }
        if (picked is null)
            return;

        var extension = Path.GetExtension(picked.FileName)?.ToLowerInvariant() ?? string.Empty;
        if (!ScoreFileReference.IsSupportedExtension(extension))
        {
            SetFileStatus($"'{picked.FileName}' is not a supported score file (.gp3–.gp, .gpx, .musicxml, .xml, .mxl).");
            return;
        }

        byte[] bytes;
        try
        {
            await using var source = await picked.OpenReadAsync();
            using var memory = new MemoryStream();
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > ScoreFileReference.MaxBytes)
                {
                    SetFileStatus("The file exceeds the 16 MiB score limit.");
                    return;
                }
                memory.Write(buffer, 0, read);
            }
            bytes = memory.ToArray();
        }
        catch (Exception ex)
        {
            SetFileStatus($"Could not read the file: {ex.Message}");
            return;
        }

        try
        {
            Stage(picked.FileName, bytes);
        }
        catch (InvalidDataException ex)
        {
            SetFileStatus(ex.Message);
            return;
        }
        SetFileStatus(null);
        _preview.IsVisible = true;
        await LoadPreviewAsync();
    }

    /// <summary>Decode the staged bytes in the preview — the only real
    /// parser. Success marks the stage provable and offers the score's own
    /// title/artist into fields the user has not typed into.</summary>
    private async Task LoadPreviewAsync()
    {
        if (_stagedBytes is null)
            return;
        var bytes = _stagedBytes;
        _preview.IsVisible = true;
        SetFileStatus("Decoding preview…");
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await _preview.LoadAsync(bytes, practiceId: null, cts.Token);
            if (!ReferenceEquals(_stagedBytes, bytes))
                return; // superseded by a newer stage
            _stagedDecoded = true;
            SetFileStatus(null);
            if (string.IsNullOrWhiteSpace(_title.Text) && !string.IsNullOrWhiteSpace(_preview.LoadedTitle))
                _title.Text = _preview.LoadedTitle;
            if (string.IsNullOrWhiteSpace(_artist.Text) && !string.IsNullOrWhiteSpace(_preview.LoadedArtist))
                _artist.Text = _preview.LoadedArtist;
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_stagedBytes, bytes))
                SetFileStatus("The preview took too long — the file may still be usable, but Save requires a decoded preview.");
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_stagedBytes, bytes))
                SetFileStatus($"The file could not be decoded: {ex.Message}");
        }
        RefreshFileLabel();
        UpdateSave();
    }

    private static string? TrimOrNull(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private string? ValidationError()
    {
        if (string.IsNullOrWhiteSpace(_title.Text))
            return "Title is required.";
        if (_stagedBytes is not null && !_stagedDecoded)
            return "The staged file has not decoded yet — wait for the preview or pick another file.";
        if (_stagedBytes is null && _document.ScoreFile is null)
            return "Choose a score file first.";
        var url = _sourceUrl.Text?.Trim();
        if (!string.IsNullOrEmpty(url)
            && !(Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps))
            return "Source URL must be a full https:// link (or empty).";
        return null;
    }

    private async Task SaveAsync()
    {
        if (_saving)
            return;
        SetStatus(null);
        if (ValidationError() is { } invalid)
        {
            SetStatus(invalid);
            return;
        }
        // the staged bytes must still belong to the leaf they were
        // validated under — Stage kept them paired
        var rootNow = _f.Session.IsReady ? _f.Session.RootPath : null;
        if (!string.Equals(_root, rootNow, RootComparison))
        {
            SetStatus("The library changed while editing — reopen this editor before saving.");
            return;
        }

        _saving = true;
        UpdateSave();
        try
        {
            var document = _document with
            {
                Metadata = _document.Metadata with
                {
                    Title = _title.Text!.Trim(),
                    Artist = TrimOrNull(_artist.Text),
                    Tags = (_tags.Text ?? string.Empty)
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                    Notes = TrimOrNull(_notes.Text),
                    SourceUrl = TrimOrNull(_sourceUrl.Text),
                },
                ScoreFile = _stagedLeaf ?? _document.ScoreFile,
            };
            var attachments = _stagedBytes is null
                ? null
                : new Dictionary<string, byte[]> { [_stagedLeaf!] = _stagedBytes };
            var wasNew = _expected is null;
            var saved = await _f.Session.SaveSongAsync(document, _expected, attachments);
            _expected = saved;
            _document = saved.Document;
            _stagedBytes = null; // persisted — no longer pending
            _dirty = false;
            _stagedDecoded = _document.ScoreFile is not null;
            Title = "Score details";
            RefreshFileLabel();
            SetStatus($"Saved to {saved.RelativePath}");
            if (wasNew)
                _onSaved?.Invoke();
        }
        catch (LibraryConflictException)
        {
            SetStatus("The file changed outside the app — reopen the song before editing again.");
        }
        catch (Exception ex)
        {
            SetStatus($"Save failed: {ex.Message}");
        }
        finally
        {
            _saving = false;
            UpdateSave();
        }
    }
}
