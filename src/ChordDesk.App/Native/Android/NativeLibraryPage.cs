using ChordDesk.App.Features.Library;
using ChordDesk.App.Native.Library;
using ChordDesk.App.Native.Sheets;
using ChordDesk.App.Native.Songs;
using ChordDesk.Core.Songs;

namespace ChordDesk.App.Native.Android;

/// <summary>
/// Shell "Library" flyout page: the shared searchable song list plus a
/// "New chart" action; tapping a row pushes a <see cref="SongPreviewPage"/>
/// on the Shell navigation stack. Subscribes to the session while attached
/// and re-reads the snapshot on activation.
/// </summary>
internal sealed class NativeLibraryPage : ContentPage
{
    private readonly NativeWorkspaceFeatures _f;
    private readonly LibraryBrowserView _browser = new();
    private readonly Label _status = new() { FontSize = 12, Opacity = 0.6, Margin = new Thickness(12, 4) };
    private bool _isVisible;

    public NativeLibraryPage(NativeWorkspaceFeatures features)
    {
        _f = features;
        Title = "Library";
        SafeAreaEdges = SafeAreaEdges.Container;
        _browser.SongOpened += OpenSong;
        _browser.SongEditRequested += id => _ = EditSongAsync(id);
        _browser.SongDeleteRequested += id => _ = DeleteSongAsync(id);

        var newChart = new Button { Text = "New chart", MinimumHeightRequest = 48, Margin = new Thickness(12, 2) };
        newChart.Clicked += async (_, _) => await Navigation.PushModalAsync(new SongEditorView(_f,
            new SongDocument(Guid.NewGuid(), new SongMetadata(), string.Empty, Array.Empty<string>()), null).CreatePage());

        var grid = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Star),
            },
        };
        grid.Add(_status, 0, 0);
        grid.Add(newChart, 0, 1);
        grid.Add(_browser, 0, 2);
        Content = grid;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _isVisible = true;
        _f.Session.Changed += OnSessionChanged;
        RefreshSnapshot(); // re-read the snapshot on activation — paints immediately
    }

    protected override void OnDisappearing()
    {
        _f.Session.Changed -= OnSessionChanged;
        _isVisible = false;
        base.OnDisappearing();
    }

    // Session.Changed fires from watcher workers — marshal to the UI thread
    // and drop callbacks that arrive after the page detached.
    private void OnSessionChanged() =>
        Dispatcher.Dispatch(() => { if (_isVisible) RefreshSnapshot(); });

    private void RefreshSnapshot()
    {
        _browser.SetSongs(_f.Session.Snapshot.Songs);
        _status.Text = _f.Session.InitError ?? _f.Session.Status;
    }

    private void OpenSong(Guid songId)
    {
        var title = _f.Session.Snapshot.Songs.FirstOrDefault(s => s.Id == songId)?.Title ?? "Song";
        _ = NativeNavigation.PushAsync(this, new SongPreviewPage(_f, songId, title));
    }

    /// <summary>Row icon — load the live document before editing so the
    /// editor's concurrency token is the on-disk state, not the snapshot.</summary>
    private async Task EditSongAsync(Guid songId)
    {
        try
        {
            var snapshot = await _f.Session.OpenSongAsync(songId);
            if (snapshot is null)
            {
                _status.Text = "That song is no longer in the library.";
                return;
            }
            await Navigation.PushModalAsync(snapshot.Document.ScoreFile is not null
                ? new ScoreEditorView(_f, null, snapshot).CreatePage()
                : new SongEditorView(_f, snapshot.Document, snapshot).CreatePage());
        }
        catch (Exception ex)
        {
            _status.Text = $"Open failed: {ex.Message}";
        }
    }

    private async Task DeleteSongAsync(Guid songId)
    {
        try
        {
            var snapshot = await _f.Session.OpenSongAsync(songId);
            if (snapshot is null)
            {
                _status.Text = "That song is no longer in the library.";
                return;
            }
            var title = snapshot.Document.Metadata.Title;
            if (!await DisplayAlertAsync("Delete song?",
                $"Delete “{title}”? The file moves to Trash.", "Delete", "Cancel"))
                return;
            await _f.Session.DeleteSongAsync(snapshot);
        }
        catch (Exception ex)
        {
            _status.Text = $"Delete failed: {ex.Message}";
        }
    }
}
