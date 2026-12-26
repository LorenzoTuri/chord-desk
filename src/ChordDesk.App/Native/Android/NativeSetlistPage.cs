using ChordDesk.App.Native.Library;
using ChordDesk.App.Native.Setlists;
using ChordDesk.App.Native.Sheets;

namespace ChordDesk.App.Native.Android;

/// <summary>
/// Pushed page listing one setlist's entries in stored order (repeats kept);
/// entries whose song left the library show a non-tappable "missing" row.
/// "Edit setlist" opens the modal editor; songs push
/// <see cref="SongPreviewPage"/>. Re-resolves the setlist from the session
/// snapshot on every activation.
/// </summary>
internal sealed class NativeSetlistPage : ContentPage
{
    private readonly NativeWorkspaceFeatures _f;
    private readonly Guid _setlistId;
    private readonly VerticalStackLayout _entries = new() { Spacing = 0, Padding = new Thickness(8, 4) };
    private readonly Button _edit = new()
    {
        Text = "Edit setlist",
        IsVisible = false,
        MinimumHeightRequest = 48, // comfortable touch target
        Margin = new Thickness(12, 10, 12, 4),
    };
    private bool _isVisible;

    public NativeSetlistPage(NativeWorkspaceFeatures features, Guid setlistId, string name)
    {
        _f = features;
        _setlistId = setlistId;
        Title = name;
        SafeAreaEdges = SafeAreaEdges.Container;
        _edit.Clicked += async (_, _) =>
        {
            var setlist = _f.Session.Snapshot.Setlists.FirstOrDefault(s => s.Id == _setlistId);
            if (setlist is not null)
                await Navigation.PushModalAsync(new SetlistEditorView(_f, setlist).CreatePage());
        };

        var grid = new Grid
        {
            RowDefinitions = { new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Star) },
        };
        grid.Add(_edit, 0, 0);
        grid.Add(new ScrollView { Content = _entries }, 0, 1);
        Content = grid;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _isVisible = true;
        _f.Session.Changed += OnSessionChanged;
        RefreshSnapshot();
    }

    protected override void OnDisappearing()
    {
        _f.Session.Changed -= OnSessionChanged;
        _isVisible = false;
        base.OnDisappearing();
    }

    private void OnSessionChanged() =>
        Dispatcher.Dispatch(() => { if (_isVisible) RefreshSnapshot(); });

    private void RefreshSnapshot()
    {
        _entries.Children.Clear();
        var setlist = _f.Session.Snapshot.Setlists.FirstOrDefault(s => s.Id == _setlistId);
        _edit.IsVisible = setlist is not null;
        if (setlist is null)
        {
            _entries.Children.Add(Note("That setlist is no longer in the library."));
            return;
        }

        var byId = _f.Session.Snapshot.Songs.ToDictionary(s => s.Id);
        if (setlist.Entries.Count == 0)
            _entries.Children.Add(Note("This setlist is empty."));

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
                var title = song.Title;
                tap.Tapped += (_, _) => _ = NativeNavigation.PushAsync(this, new SongPreviewPage(_f, songId, title, entries, index));
                row.GestureRecognizers.Add(tap);
                _entries.Children.Add(row);
            }
            else
            {
                _entries.Children.Add(new NativeListRow
                {
                    Title = "Missing song",
                    Subtitle = "It is no longer in the library.",
                    Opacity = 0.55,
                });
            }
        }
    }

    private static Label Note(string text) =>
        new() { Text = text, Opacity = 0.6, Margin = new Thickness(14, 8) };
}
