using ChordDesk.App.Features.Settings;
using ChordDesk.Core.Songs;

namespace ChordDesk.App.Native.Songs;

/// <summary>
/// In-place strum-pattern builder: one numbered row per beat with a tappable
/// on-beat and off-beat cell cycling Rest → Down → Up → Mute, a 2–8 beat
/// picker (prefix cells are preserved when the bar is resized) and pinned
/// actions. The panel only decides the stroke list — the parent owns the
/// ChordPro source edit via <see cref="ChordProStrumPattern"/>.
/// </summary>
internal sealed class StrumPatternEditor : ContentView
{
    private StrumStroke[] _strokes; // flat on/off pairs, 2×beats
    private readonly Grid _cells = new() { ColumnSpacing = 6, RowSpacing = 6 };
    private readonly Picker _beats = new();
    private readonly Button _apply = NativeActionButtons.Save();
    private readonly Button _remove = NativeActionButtons.Delete();

    /// <summary>The seeded common-time preset: down, down-up, -up, down-up.</summary>
    private static readonly StrumStroke[] DefaultPattern =
    {
        StrumStroke.Down, StrumStroke.Rest,
        StrumStroke.Down, StrumStroke.Up,
        StrumStroke.Rest, StrumStroke.Up,
        StrumStroke.Down, StrumStroke.Up,
    };

    public StrumPatternEditor(
        StrumStroke[]? existing,
        Action<IReadOnlyList<StrumStroke>> apply,
        Action? remove,
        Action cancel)
    {
        var source = existing ?? DefaultPattern;
        _strokes = (StrumStroke[])source.Clone();

        for (var beats = ChordProStrumPattern.MinBeats; beats <= ChordProStrumPattern.MaxBeats; beats++)
            _beats.Items.Add($"{beats} beats");
        _beats.SelectedIndex = _strokes.Length / 2 - ChordProStrumPattern.MinBeats;
        _beats.SelectedIndexChanged += (_, _) => ResizeBeats();

        _apply.Text = existing is null ? "Add pattern" : "Update pattern";
        _apply.Clicked += (_, _) => apply(_strokes);
        _remove.Text = "Remove pattern";
        _remove.IsVisible = remove is not null && existing is not null;
        _remove.Clicked += (_, _) => remove?.Invoke();
        var cancelButton = new Button { Text = "Cancel", FontSize = 13, Padding = new Thickness(12, 6) };
        cancelButton.Clicked += (_, _) => cancel();

        var legend = new Label
        {
            Text = "Tap a cell to cycle: \u00b7 rest  \u2192  \u2193 down  \u2192  \u2191 up  \u2192  \u00d7 mute. " +
                   "The left column is the beat, the right column the & between beats.",
            FontSize = 11, Opacity = 0.65, LineBreakMode = LineBreakMode.WordWrap,
        };

        var card = new Border
        {
            StrokeThickness = 1,
            Padding = 14,
            Content = new VerticalStackLayout
            {
                Spacing = 10,
                Children =
                {
                    new Label { Text = "Strumming pattern", FontSize = 16, FontAttributes = FontAttributes.Bold },
                    new Label
                    {
                        Text = "One bar shown before the song \u2014 a playing reference, not chords.",
                        FontSize = 12, Opacity = 0.7, LineBreakMode = LineBreakMode.WordWrap,
                    },
                    new Grid
                    {
                        ColumnDefinitions =
                        {
                            new ColumnDefinition(GridLength.Auto),
                            new ColumnDefinition(GridLength.Star),
                        },
                        Children =
                        {
                            new Label { Text = "Beats per bar", VerticalTextAlignment = TextAlignment.Center },
                            _beats,
                        },
                    },
                    _cells,
                    legend,
                },
            },
        };
        card.SetAppTheme<Brush>(Border.StrokeProperty,
            new SolidColorBrush(Color.FromArgb(AppPalette.DividerLight)),
            new SolidColorBrush(Color.FromArgb(AppPalette.DividerDark)));
        card.MaximumWidthRequest = 520;
        card.HorizontalOptions = LayoutOptions.Center;
        Grid.SetColumn(_beats, 1);

        // pinned actions — two columns so a narrow phone keeps every
        // button; Remove gets its own full-width row in update mode. The
        // row sits beneath the scroll so it can never scroll out of reach.
        var actions = new Grid
        {
            ColumnSpacing = 8,
            RowSpacing = 6,
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Star),
            },
            RowDefinitions = { new RowDefinition(GridLength.Auto) },
        };
        actions.Add(_apply, 0, 0);
        actions.Add(cancelButton, 1, 0);
        if (_remove.IsVisible)
        {
            actions.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            actions.Add(_remove, 0, 1);
            Grid.SetColumnSpan(_remove, 2);
        }

        HorizontalOptions = LayoutOptions.Fill;
        Padding = new Thickness(12);
        var layout = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition(GridLength.Star),
                new RowDefinition(GridLength.Auto),
            },
        };
        layout.Add(new ScrollView { Content = card }, 0, 0);
        layout.Add(actions, 0, 1);
        Content = layout;

        RebuildCells();
    }

    /// <summary>The beats picker resized the bar: keep every cell still in
    /// range, pad new ones with rests.</summary>
    private void ResizeBeats()
    {
        if (_beats.SelectedIndex < 0)
            return;
        var beats = _beats.SelectedIndex + ChordProStrumPattern.MinBeats;
        if (beats * 2 == _strokes.Length)
            return;
        Array.Resize(ref _strokes, beats * 2);
        RebuildCells();
    }

    /// <summary>Header row (Beat / On beat / Offbeat) plus one numbered row
    /// per beat — three compact columns: number, on-beat, off-beat.</summary>
    private void RebuildCells()
    {
        _cells.RowDefinitions.Clear();
        _cells.Children.Clear();
        _cells.ColumnDefinitions.Clear();
        _cells.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(42)));
        _cells.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        _cells.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        _cells.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        _cells.Add(new Label { Text = "Beat", FontSize = 11, Opacity = 0.65, VerticalTextAlignment = TextAlignment.Center }, 0, 0);
        _cells.Add(new Label { Text = "On beat", FontSize = 11, Opacity = 0.65, HorizontalTextAlignment = TextAlignment.Center }, 1, 0);
        _cells.Add(new Label { Text = "Offbeat (&)", FontSize = 11, Opacity = 0.65, HorizontalTextAlignment = TextAlignment.Center }, 2, 0);

        var beats = _strokes.Length / 2;
        for (var beat = 0; beat < beats; beat++)
        {
            var row = beat + 1;
            _cells.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            _cells.Add(new Label
            {
                Text = $"{beat + 1}",
                FontAttributes = FontAttributes.Bold,
                VerticalTextAlignment = TextAlignment.Center,
            }, 0, row);
            _cells.Add(CellButton(beat, off: false), 1, row);
            _cells.Add(CellButton(beat, off: true), 2, row);
        }
    }

    private Button CellButton(int beat, bool off)
    {
        var index = beat * 2 + (off ? 1 : 0);
        var button = new Button { FontSize = 18, Padding = new Thickness(4, 4), MinimumHeightRequest = 44 };
        void Refresh()
        {
            button.Text = Glyph(_strokes[index]);
            var name = $"Beat {beat + 1} {(off ? "offbeat" : "on beat")}: {Name(_strokes[index])} \u2014 tap to change";
            SemanticProperties.SetDescription(button, name);
            ToolTipProperties.SetText(button, name);
        }
        button.Clicked += (_, _) =>
        {
            _strokes[index] = _strokes[index] switch
            {
                StrumStroke.Rest => StrumStroke.Down,
                StrumStroke.Down => StrumStroke.Up,
                StrumStroke.Up => StrumStroke.Mute,
                _ => StrumStroke.Rest,
            };
            Refresh();
        };
        Refresh();
        return button;
    }

    private static string Glyph(StrumStroke stroke) => stroke switch
    {
        StrumStroke.Down => "\u2193",
        StrumStroke.Up => "\u2191",
        StrumStroke.Mute => "\u00d7",
        _ => "\u00b7",
    };

    private static string Name(StrumStroke stroke) => stroke switch
    {
        StrumStroke.Down => "downstroke",
        StrumStroke.Up => "upstroke",
        StrumStroke.Mute => "muted",
        _ => "rest",
    };
}
