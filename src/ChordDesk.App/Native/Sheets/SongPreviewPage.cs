using ChordDesk.App.Native.Android;
using ChordDesk.App.Native.Printing;
using ChordDesk.App.Native.Songs;
using ChordDesk.App.Features.Printing;
using ChordDesk.App.Features.Settings;
using ChordDesk.Core.Setlists;
using ChordDesk.Core.Songs;

namespace ChordDesk.App.Native.Sheets;

/// <summary>
/// Android reader page: hosts a NativeReaderView (production reader.js
/// engine in a WebView) plus page-level error/status above the chart.
/// Optional setlist context keeps stored order including repeats — Prev/Next
/// push a new page for the neighbouring entry. OnAppearing re-checks the
/// file revision (e.g. after a modal edit saved); OnDisappearing pauses
/// auto-scroll and releases keep-awake.
/// </summary>
internal sealed class SongPreviewPage : ContentPage
{
    private readonly NativeWorkspaceFeatures _f;
    private readonly Guid _songId;
    private readonly IReadOnlyList<SetlistEntry>? _entries;
    private readonly Grid _root = new();
    private readonly ActivityIndicator _spinner = new() { IsRunning = true };
    private readonly Label _error = new()
    {
        IsVisible = false,
        TextColor = Color.FromArgb(AppPalette.DangerInk),
        Padding = new Thickness(10, 4),
    };
    private readonly Label _status = new()
    {
        IsVisible = false,
        HorizontalTextAlignment = TextAlignment.Center,
        Margin = new Thickness(24),
    };
    private readonly NativeReaderView _reader;
    private SongSnapshot? _snapshot;
    private int _openSerial;
    private bool _appeared;

    public SongPreviewPage(
        NativeWorkspaceFeatures features,
        Guid songId,
        string title,
        IReadOnlyList<SetlistEntry>? setlistEntries = null,
        int setlistIndex = 0)
    {
        _f = features;
        _songId = songId;
        _entries = setlistEntries;
        Title = title;
        SafeAreaEdges = SafeAreaEdges.Container;

        _reader = new NativeReaderView(features);
        _reader.SetSetlist(_entries, setlistIndex);
        _reader.BackRequested += async () => await Navigation.PopAsync();
        _reader.EditRequested += async () =>
        {
            if (_snapshot is not null)
                await Navigation.PushModalAsync(_snapshot.Document.ScoreFile is not null
                    ? new ScoreEditorView(_f, null, _snapshot).CreatePage()
                    : new SongEditorView(_f, _snapshot.Document, _snapshot).CreatePage());
        };
        _reader.ScoreOptionsRequested += async () =>
        {
            if (_snapshot is null)
                return;
            await ScoreActions.ShowAsync(this, _f, _reader, _snapshot,
                (snapshot, pick) => _ = Navigation.PushModalAsync(
                    new ScoreEditorView(_f, null, snapshot, pickOnOpen: pick).CreatePage()),
                DeleteAsync);
        };
        _reader.PrintRequested += () =>
        {
            if (_snapshot is null)
                return;
            var request = new PrintRequest(_snapshot, _reader.Transpose, _reader.CapoOverride, _reader.PreferFlats, null);
            _ = Navigation.PushModalAsync(new PrintTaskView(_f, request).CreatePage());
        };
        _reader.DeleteRequested += async () => await DeleteAsync();
        _reader.SongStepRequested += delta => _ = StepSongAsync(delta);
        _reader.IsVisible = false;

        _root.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        _root.RowDefinitions.Add(new RowDefinition(GridLength.Star));
        _root.Add(_error, 0, 0);
        _root.Add(_spinner, 0, 1);
        _root.Add(_status, 0, 1);
        _root.Add(_reader, 0, 1);
        Content = _root;
        _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        var serial = ++_openSerial;
        try
        {
            var song = await _f.Session.OpenSongAsync(_songId);
            if (serial != _openSerial)
                return; // superseded

            _spinner.IsRunning = false;
            _spinner.IsVisible = false;

            if (song is null)
            {
                ShowStatus("That song is no longer in the library.");
                return;
            }
            _snapshot = song;
            _reader.SetSong(song);
            _reader.IsVisible = true;
            // a load that finishes while the page is covered must not
            // re-activate (keep-awake) the hidden reader
            if (_appeared)
                await _reader.SetActive(true);
        }
        catch (Exception ex)
        {
            if (serial != _openSerial)
                return;
            _spinner.IsRunning = false;
            _spinner.IsVisible = false;
            ShowStatus($"Could not open the song: {ex.Message}");
        }
    }

    /// <summary>
    /// Revision check on every appearance: a modal edit that saved while this
    /// page was covered reloads the chart; an unchanged revision is a no-op.
    /// The reader is (re)activated here so keep-awake tracks visibility —
    /// a same-ID reload preserves it.
    /// </summary>
    protected override void OnAppearing()
    {
        base.OnAppearing();
        _appeared = true;
        if (_snapshot is not null)
        {
            _ = _reader.SetActive(true);
            _ = _reader.ReloadIfChangedAsync();
        }
    }

    /// <summary>
    /// Keep-awake releases synchronously (the JS round-trip continues
    /// detached); a late LoadAsync sees <see cref="_appeared"/> false and
    /// never re-activates the covered reader.
    /// </summary>
    protected override void OnDisappearing()
    {
        _appeared = false;
        _ = _reader.SetActive(false);
        base.OnDisappearing();
    }

    private async Task StepSongAsync(int delta)
    {
        if (_entries is null)
            return;
        var index = _reader.EntryIndex;
        var entry = _entries[index];
        var title = _f.Session.Snapshot.Songs
            .FirstOrDefault(s => s.Id == entry.SongId)?.Title ?? "Song";
        _error.IsVisible = false;
        await NativeNavigation.PushAsync(this, new SongPreviewPage(_f, entry.SongId, title, _entries, index));
    }

    private async Task DeleteAsync()
    {
        if (_snapshot is null)
            return;
        if (!await DisplayAlertAsync("Delete song?",
            $"Delete “{Title}”? The file moves to Trash.", "Delete", "Cancel"))
            return;
        try
        {
            await _f.Session.DeleteSongAsync(_snapshot);
            await Navigation.PopAsync();
        }
        catch (Exception ex)
        {
            // above the chart, never hidden behind the reader surface
            _error.Text = $"Delete failed: {ex.Message}";
            _error.IsVisible = true;
        }
    }

    private void ShowStatus(string message)
    {
        _status.Text = message;
        _status.IsVisible = true;
    }
}
