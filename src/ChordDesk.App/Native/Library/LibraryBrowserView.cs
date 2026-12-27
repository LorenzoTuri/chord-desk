using Microsoft.Maui.Layouts;
using ChordDesk.Core.Library;

namespace ChordDesk.App.Native.Library;

/// <summary>
/// Song list + filter bar: free-text search plus artist and tag pickers, fed
/// through <see cref="LibrarySearch.Find"/>. The filter row wraps onto a
/// second line when narrow (Android); on a wide desktop search stretches and
/// the pickers sit beside it. Pickers carry explicit "All artists"/"All
/// tags" sentinel entries at index 0 — a real artist or tag with that name
/// is still selectable by value. Re-populated from the session snapshot;
/// filters persist across refreshes.
/// </summary>
internal sealed class LibraryBrowserView : ContentView
{
    private const string AllArtists = "All artists";
    private const string AllTags = "All tags";

    private readonly NativeSongList _list;
    private readonly string? _rowAction;
    private readonly SearchBar _search = new() { Placeholder = "Search title, artist, tag…" };
    private readonly Picker _artist = new() { Title = "Artist", MinimumWidthRequest = 138 };
    private readonly Picker _tag = new() { Title = "Tag", MinimumWidthRequest = 138 };
    private readonly Picker _sort = new() { Title = "Sort songs", MinimumWidthRequest = 110 };
    private readonly Label _count = new() { FontSize = 11, Opacity = 0.6, Margin = new Thickness(16, 4, 16, 6), VerticalOptions = LayoutOptions.Center };
    private IReadOnlyList<ChordDesk.Core.Songs.SongSummary> _songs = Array.Empty<ChordDesk.Core.Songs.SongSummary>();

    /// <summary>Raised with the tapped song's id (forwarded from the list).</summary>
    public event Action<Guid>? SongOpened;

    /// <summary>Forwarded from the list's row icon buttons.</summary>
    public event Action<Guid>? SongEditRequested;
    public event Action<Guid>? SongDeleteRequested;

    public LibraryBrowserView(string? rowAction = null)
    {
        _rowAction = rowAction;
        _list = new NativeSongList(rowAction);
#if WINDOWS
        // WinUI renders Picker.Title as a header above the selector, pushing
        // the box out of line with the search field — the "All …" sentinels
        // already label them
        _artist.Title = null;
        _tag.Title = null;
        _sort.Title = null;
        SemanticProperties.SetDescription(_artist, "Artist filter");
        SemanticProperties.SetDescription(_tag, "Tag filter");
#endif
        SemanticProperties.SetDescription(_sort, "Sort songs");
        _sort.ItemsSource = new[] { "Title", "Artist" };
        _sort.SelectedIndex = 0;
        _search.TextChanged += (_, _) => Apply();
        _artist.SelectedIndexChanged += (_, _) => Apply();
        _tag.SelectedIndexChanged += (_, _) => Apply();
        _sort.SelectedIndexChanged += (_, _) => Apply();
        _list.SongEditRequested += id => SongEditRequested?.Invoke(id);
        _list.SongDeleteRequested += id => SongDeleteRequested?.Invoke(id);
        _list.SongOpened += id =>
        {
            // library mode only: opening a song leaves the filtered list —
            // clear the text and drop the keyboard first; artist/tag stay.
            // In picker ("Add") mode every filter must survive repeat picks.
            if (_rowAction is null)
            {
                _search.Text = string.Empty;
                _search.Unfocus();
            }
            SongOpened?.Invoke(id);
        };

#if ANDROID
        // two fixed rows on the phone: full-width search above two
        // equal pickers — nothing wraps or clips at any width
        var bar = new Grid
        {
            Padding = new Thickness(12, 8),
            RowSpacing = 8,
            ColumnSpacing = 8,
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Star),
            },
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
            },
        };
        bar.Add(_search, 0, 0);
        Grid.SetColumnSpan(_search, 2);
        bar.Add(_artist, 0, 1);
        bar.Add(_tag, 1, 1);
#else
        // wraps to extra rows on narrow widths — nothing clips
        var bar = new FlexLayout
        {
            Direction = FlexDirection.Row,
            Wrap = FlexWrap.Wrap,
            Padding = new Thickness(14, 12),
            AlignItems = FlexAlignItems.Center,
        };
        _search.Margin = new Thickness(0, 0, 8, 6);
        _artist.Margin = new Thickness(0, 0, 8, 6);
        _tag.Margin = new Thickness(0, 0, 0, 6);
        FlexLayout.SetGrow(_search, 1f);
        FlexLayout.SetBasis(_search, new FlexBasis(240, isRelative: false));
        bar.Children.Add(_search);
        bar.Children.Add(_artist);
        bar.Children.Add(_tag);
#endif

        var grid = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Star),
            },
        };
        // sort order sits beside the count — a quiet secondary control,
        // not a fourth filter competing with artist/tag
        var countRow = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto),
            },
        };
        countRow.Add(_count, 0, 0);
        _sort.Margin = new Thickness(0, 0, 8, 0);
        countRow.Add(_sort, 1, 0);

        grid.Add(bar, 0, 0);
        grid.Add(countRow, 0, 1);
        grid.Add(_list, 0, 2);
        Content = grid;
    }

    /// <summary>New snapshot — re-applies the current filters.</summary>
    public void SetSongs(IReadOnlyList<ChordDesk.Core.Songs.SongSummary> songs)
    {
        _songs = songs;

        var artists = songs.Select(s => s.Artist).Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a!).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(a => a).ToList();
        var tags = songs.SelectMany(s => s.Tags).Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t!).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(t => t).ToList();
        RebuildPicker(_artist, AllArtists, artists);
        RebuildPicker(_tag, AllTags, tags);
        Apply();
    }

    private static void RebuildPicker(Picker picker, string sentinel, IReadOnlyList<string> values)
    {
        // keep the current selection by value — the sentinel is always index 0
        var previous = picker.SelectedIndex > 0
            ? picker.ItemsSource?.Cast<string>().ElementAtOrDefault(picker.SelectedIndex)
            : null;
        var items = new List<string> { sentinel };
        items.AddRange(values);
        picker.ItemsSource = items;
        var selected = 0;
        for (var i = 1; previous is not null && i < items.Count; i++)
            if (string.Equals(items[i], previous, StringComparison.OrdinalIgnoreCase)) { selected = i; break; }
        picker.SelectedIndex = selected;
    }

    private void Apply()
    {
        var artist = _artist.SelectedIndex > 0
            ? _artist.ItemsSource?.Cast<string>().ElementAtOrDefault(_artist.SelectedIndex)
            : null;
        var tagSet = _tag.SelectedIndex > 0
                && _tag.ItemsSource?.Cast<string>().ElementAtOrDefault(_tag.SelectedIndex) is { } tag
            ? new HashSet<string> { tag }
            : null;
        var results = LibrarySearch.Find(_songs, _search.Text, artist, tagSet);
        _list.SetSongs(Sorted(results));
        _count.Text = _songs.Count == 0
            ? "No songs yet"
            : results.Count == _songs.Count
                ? $"{_songs.Count:N0} songs"
                : $"{results.Count:N0} of {_songs.Count:N0} songs match";
    }

    /// <summary>Display order — culture-aware, always ends on the song id so
    /// equal keys stay stable across refreshes. Artist order puts untitled
    /// artists last, then artist/title; Title order is title then artist.</summary>
    private IReadOnlyList<ChordDesk.Core.Songs.SongSummary> Sorted(
        IReadOnlyList<ChordDesk.Core.Songs.SongSummary> songs)
    {
        var culture = StringComparer.CurrentCultureIgnoreCase;
        return _sort.SelectedIndex == 1 // "Artist"
            ? songs.OrderBy(s => string.IsNullOrWhiteSpace(s.Artist))
                .ThenBy(s => s.Artist ?? string.Empty, culture)
                .ThenBy(s => s.Title, culture)
                .ThenBy(s => s.Id)
                .ToArray()
            : songs.OrderBy(s => s.Title, culture)
                .ThenBy(s => s.Artist ?? string.Empty, culture)
                .ThenBy(s => s.Id)
                .ToArray();
    }
}
