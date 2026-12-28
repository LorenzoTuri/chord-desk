using ChordDesk.App.Features.Settings;
using ChordDesk.Core.Library;
using Microsoft.Maui.Controls.Shapes;

namespace ChordDesk.App.Native.Library;

/// <summary>
/// Song list + "Filters" sidebar card: free-text search plus artist, tag and
/// sort pickers, fed through <see cref="LibrarySearch.Find"/>. At 640dp the
/// card docks right of the list (~232dp); below that it stacks above it as
/// a two-column strip — a pure layout transition, the same controls keep
/// their values either way. Pickers carry explicit "All artists"/"All
/// tags" sentinel entries at index 0 — a real artist or tag with that name
/// is still selectable by value. Re-populated from the session snapshot;
/// filters persist across refreshes.
/// </summary>
internal sealed class LibraryBrowserView : ContentView
{
    private const string AllArtists = "All artists";
    private const string AllTags = "All tags";
    private const double WideLayout = 640;
    private const double CardWidth = 232;

    private static readonly GridLength CardColumnWide = new(CardWidth);

    private readonly NativeSongList _list;
    private readonly string? _rowAction;
    private readonly SearchBar _search = new() { Placeholder = "Search songs" };
    private readonly Picker _artist = new() { Title = "Artist" };
    private readonly Picker _tag = new() { Title = "Tag" };
    private readonly Picker _sort = new() { Title = "Sort songs" };
    private readonly Label _count = new() { FontSize = 11, Opacity = 0.6, Margin = new Thickness(16, 4, 16, 6), VerticalOptions = LayoutOptions.Center };
    private readonly Grid _filters;
    private readonly ColumnDefinition _cardColumn = new(new GridLength(0));
    private readonly Border _card;
    private readonly Grid _main;
    private bool _wide;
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
#endif
        SemanticProperties.SetDescription(_artist, "Artist filter");
        SemanticProperties.SetDescription(_tag, "Tag filter");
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

        // the five filter controls never move — only their grid slots do,
        // so typed search text and picker selections survive resizes
        _filters = new Grid
        {
            RowSpacing = 8,
            ColumnSpacing = 8,
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Star),
            },
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto), // title
                new RowDefinition(GridLength.Auto), // search
                new RowDefinition(GridLength.Auto), // artist + tag
                new RowDefinition(GridLength.Auto), // sort (narrow)
                new RowDefinition(GridLength.Auto), // sort (wide)
            },
        };
        var title = new Label { Text = "Filters", FontSize = 13, FontAttributes = FontAttributes.Bold, Opacity = 0.75 };
        _filters.Add(title, 0, 0);
        Grid.SetColumnSpan(title, 2);
        _filters.Add(_search, 0, 1);
        Grid.SetColumnSpan(_search, 2);
        _filters.Add(_artist);
        _filters.Add(_tag);
        _filters.Add(_sort);

        // Options-style card — same rest/border palette as the import page
        _card = new Border
        {
            StrokeShape = new RoundRectangle { CornerRadius = 8 },
            StrokeThickness = 1,
            Padding = new Thickness(10),
            Margin = new Thickness(10, 6, 10, 4),
            VerticalOptions = LayoutOptions.Start,
            Content = _filters,
        };
        _card.SetAppThemeColor(VisualElement.BackgroundColorProperty,
            Color.FromArgb(AppPalette.ListRestLight), Color.FromArgb(AppPalette.ListRestDark));
        _card.SetAppTheme<Brush>(Border.StrokeProperty,
            new SolidColorBrush(Color.FromArgb(AppPalette.BorderLight)),
            new SolidColorBrush(Color.FromArgb(AppPalette.ListBorderDark)));

        // count above the list, list filling what remains
        _main = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Star),
            },
        };
        _main.Add(_count, 0, 0);
        _main.Add(_list, 0, 1);

        var grid = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Star),
                _cardColumn,
            },
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Star),
            },
        };
        grid.Add(_card);
        grid.Add(_main);
        ApplyFiltersLayout(wide: false); // compact defaults until measured
        Content = grid;
    }

    /// <summary>Threshold transition only: moves the card between the fixed
    /// right column (wide) and a full-width row above the list (narrow), and
    /// re-slots the five controls between a single stack and the two-column
    /// strip. No controls are reparented or recreated.</summary>
    private void ApplyFiltersLayout(bool wide)
    {
        _wide = wide;
        _cardColumn.Width = wide ? CardColumnWide : new GridLength(0);

        Grid.SetRow(_card, 0);
        Grid.SetColumn(_card, wide ? 1 : 0);
        Grid.SetColumnSpan(_card, wide ? 1 : 2);
        Grid.SetRow(_main, wide ? 0 : 1);
        Grid.SetRowSpan(_main, wide ? 2 : 1);
        Grid.SetColumnSpan(_main, wide ? 1 : 2);

        Grid.SetRow(_artist, 2);
        Grid.SetColumn(_artist, 0);
        Grid.SetColumnSpan(_artist, wide ? 2 : 1);
        Grid.SetRow(_tag, wide ? 3 : 2);
        Grid.SetColumn(_tag, wide ? 0 : 1);
        Grid.SetColumnSpan(_tag, wide ? 2 : 1);
        Grid.SetRow(_sort, wide ? 4 : 3);
        Grid.SetColumn(_sort, 0);
        Grid.SetColumnSpan(_sort, 2);
    }

    protected override void OnSizeAllocated(double width, double height)
    {
        base.OnSizeAllocated(width, height);
        var wide = width >= WideLayout;
        if (width >= 0 && wide != _wide)
            ApplyFiltersLayout(wide);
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
