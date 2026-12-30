using ChordDesk.Core.Songs;

namespace ChordDesk.App.Native.Library;

/// <summary>
/// Shared native song list: a <see cref="CollectionView"/> over
/// <see cref="SongSummary"/> cards (title + artist via safe Bindings).
/// Normal mode keeps single selection — tapping a row raises
/// <see cref="SongOpened"/> with the song id and selection resets so the same
/// row can be tapped again. In action mode (a row-action label, e.g. "Add")
/// each row carries an explicit button bound to its song and selection is
/// disabled, so the event fires exactly once per click.
/// </summary>
public sealed class NativeSongList : ContentView
{
    private readonly CollectionView _view;

    /// <summary>Raised with the tapped/added song's id.</summary>
    public event Action<Guid>? SongOpened;

    /// <summary>Normal mode only — the row's icon buttons, with the row's
    /// <see cref="SongSummary"/> as the button BindingContext.</summary>
    public event Action<Guid>? SongEditRequested;
    public event Action<Guid>? SongDeleteRequested;

    public NativeSongList(string? rowAction = null)
    {
        _view = new CollectionView
        {
            SelectionMode = rowAction is null ? SelectionMode.Single : SelectionMode.None,
            ItemTemplate = new DataTemplate(() => CreateRow(rowAction)),
            EmptyView = new Label
            {
                Text = "The library is empty.",
                HorizontalTextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 24),
            },
        };
        _view.SelectionChanged += OnSelectionChanged;
        Content = _view;
    }

    /// <summary>Replaces the displayed songs.</summary>
    public void SetSongs(IReadOnlyList<SongSummary> songs) => _view.ItemsSource = songs;

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (e.CurrentSelection.FirstOrDefault() is not SongSummary song)
            return;

        _view.SelectedItem = null; // reset before invoking so a re-tap still fires
        SongOpened?.Invoke(song.Id);
    }

    private View CreateRow(string? action)
    {
        // the margin lives on the cell, not the card, so the whole item —
        // padding included — belongs to the CollectionView selection target
        var row = new NativeListRow(action is null ? RowActions() : ActionButton(action))
        {
            Margin = new Thickness(0),
        };
        row.SetBinding(NativeListRow.TitleProperty, nameof(SongSummary.Title));
        row.SetBinding(NativeListRow.SubtitleProperty, nameof(SongSummary.Artist));
        // written capo/tone from the chart's own metadata — never the
        // reader's transposed display
        // score songs lead with the container type so they're
        // distinguishable in the list
        row.BindingContextChanged += (_, _) => row.Details = row.BindingContext is SongSummary song
            ? (song.ScoreFile is { } leaf
                ? $"{Sheets.ScoreActions.KindLabel(leaf)}  \u00b7  "
                : string.Empty)
              + $"Capo {song.Capo ?? 0}  \u00b7  Tone {(string.IsNullOrWhiteSpace(song.Key) ? "\u2014" : song.Key.Trim())}"
            : string.Empty;
        var cell = new Grid { Padding = new Thickness(10, 4) };
        cell.SetBinding(SemanticProperties.DescriptionProperty, new Binding(nameof(SongSummary.Title),
            stringFormat: action is null ? "Open {0}" : $"{{0}} — {action}"));
        cell.Children.Add(row);
        return cell;

        IView RowActions()
        {
            // icon buttons handle their own tap — they never reach the
            // CollectionView selection, so edit/delete can't open the song
            var edit = NativeActionButtons.IconOnly(NativeActionButtons.Edit(), "Edit");
            var delete = NativeActionButtons.IconOnly(NativeActionButtons.Delete(), "Delete");
            edit.Clicked += (s, _) =>
            {
                if (((Button)s!).BindingContext is SongSummary song)
                    SongEditRequested?.Invoke(song.Id);
            };
            delete.Clicked += (s, _) =>
            {
                if (((Button)s!).BindingContext is SongSummary song)
                    SongDeleteRequested?.Invoke(song.Id);
            };
            return new HorizontalStackLayout
            {
                Spacing = 2,
                VerticalOptions = LayoutOptions.Center,
                Children = { edit, delete },
            };
        }

        Button ActionButton(string text)
        {
            var button = new Button
            {
                Text = text,
                FontSize = 13,
                HeightRequest = 32,
                Padding = new Thickness(12, 0),
                VerticalOptions = LayoutOptions.Center,
            };
            button.Clicked += (s, _) =>
            {
                if (((Button)s!).BindingContext is SongSummary song)
                    SongOpened?.Invoke(song.Id);
            };
            return button;
        }
    }
}
