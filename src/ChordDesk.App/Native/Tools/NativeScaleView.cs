using ChordDesk.App.Features.Settings;
using ChordDesk.Core.Chords;
using Microsoft.Maui.Controls.Shapes;

namespace ChordDesk.App.Native.Tools;

/// <summary>
/// Native scale fretboard: root + scale kind + 5-fret window (+ tuning)
/// drive a six-string Grid — the root cell is accented <c>R</c>, scale
/// members are <c>●</c>, anything else stays empty. All picks persist
/// while the view lives; nothing is saved.
/// </summary>
internal sealed class NativeScaleView : ContentView
{
    private static readonly string[] RootNames =
        { "C", "C#/Db", "D", "D#/Eb", "E", "F", "F#/Gb", "G", "G#/Ab", "A", "A#/Bb", "B" };
    private static readonly string[] KindNames =
        { "Major", "Natural minor", "Major pentatonic", "Minor pentatonic", "Blues" };
    // flat-side roots spell with flats; everything else sharps
    private static readonly HashSet<int> FlatRoots = new() { 1, 3, 5, 6, 8, 10 };
    private static readonly string[] Sharps =
        { "C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B" };
    private static readonly string[] Flats =
        { "C", "Db", "D", "Eb", "E", "F", "Gb", "G", "Ab", "A", "Bb", "B" };

    private static readonly Brush StrokeLight = new SolidColorBrush(Color.FromArgb(AppPalette.BorderLight));
    private static readonly Brush StrokeDark = new SolidColorBrush(Color.FromArgb(AppPalette.ListBorderDark));
    private static readonly Color AccentLight = Color.FromArgb(AppPalette.AccentLight);
    private static readonly Color AccentDark = Color.FromArgb(AppPalette.AccentDark);

    private readonly Picker _root = new() { ItemsSource = RootNames.ToList(), SelectedIndex = 9 }; // A
    private readonly Picker _kind = new() { ItemsSource = KindNames.ToList(), SelectedIndex = 3 };  // minor pentatonic
    private readonly Picker _position = new();
    private readonly Picker _tuning = new();
    private readonly Label _notes = new() { FontSize = 12, Opacity = 0.75 };
    private readonly Grid _board = new() { ColumnSpacing = 4, RowSpacing = 3 };

    public NativeScaleView()
    {
        _position.ItemsSource = Enumerable.Range(0, 13).Select(f => $"Frets {f}–{f + 4}").ToList();
        _position.SelectedIndex = 5;
        _tuning.ItemsSource = GuitarTuning.Catalog.Select(t => t.Name).ToList();
        _tuning.SelectedIndex = 0; // Standard
        SemanticProperties.SetDescription(_root, "Scale root");
        SemanticProperties.SetDescription(_kind, "Scale kind");
        SemanticProperties.SetDescription(_position, "Fret position");
        SemanticProperties.SetDescription(_tuning, "Tuning");

        _root.SelectedIndexChanged += (_, _) => Rebuild();
        _kind.SelectedIndexChanged += (_, _) => Rebuild();
        _position.SelectedIndexChanged += (_, _) => Rebuild();
        _tuning.SelectedIndexChanged += (_, _) => Rebuild();

        // string-name column + five equal fret columns; a fret-number row
        // above the six string rows (highest string first)
        _board.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        for (var c = 0; c < 5; c++)
            _board.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        _board.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        for (var r = 0; r < 6; r++)
            _board.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        var controls = new Grid { ColumnSpacing = 8, RowSpacing = 4 };
        controls.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        controls.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        controls.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        controls.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        controls.Add(_root, 0, 0);
        controls.Add(_kind, 1, 0);
        controls.Add(_position, 0, 1);
        controls.Add(_tuning, 1, 1);

        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Spacing = 8,
                Padding = 12,
                Children =
                {
                    new Label { Text = "Scale fretboard", FontAttributes = FontAttributes.Bold },
                    controls,
                    _notes,
                    _board,
                },
            },
        };
        Rebuild();
    }

    private void Rebuild()
    {
        var kind = (GuitarScaleKind)Math.Max(0, _kind.SelectedIndex);
        var root = Math.Clamp(_root.SelectedIndex, 0, 11);
        var start = Math.Clamp(_position.SelectedIndex, 0, 12);
        var tuning = GuitarTuning.Catalog[Math.Max(0, _tuning.SelectedIndex)];
        var names = FlatRoots.Contains(root) ? Flats : Sharps;

        _notes.Text = "Notes: " + string.Join("  ",
            GuitarScale.Intervals(kind).Select(i => names[(root + i) % 12]));

        _board.Children.Clear();
        for (var c = 0; c < 5; c++)
            _board.Add(new Label
            {
                Text = (start + c).ToString(),
                FontSize = 10, Opacity = 0.55,
                HorizontalTextAlignment = TextAlignment.Center,
            }, c + 1, 0);

        for (var row = 0; row < 6; row++)
        {
            var open = tuning.OpenMidi[5 - row]; // high string first
            var name = names[open % 12];
            var stringName = row == 0 ? name.ToLowerInvariant() : name; // only the top e string
            _board.Add(new Label
            {
                Text = stringName,
                FontSize = 11, Opacity = 0.6, WidthRequest = 16,
                HorizontalTextAlignment = TextAlignment.Center,
                VerticalTextAlignment = TextAlignment.Center,
            }, 0, row + 1);

            for (var f = 0; f < 5; f++)
            {
                var fret = start + f;
                var degree = GuitarScale.DegreeAt(kind, root, open, fret);
                var isRoot = degree == 1;
                var label = new Label
                {
                    Text = isRoot ? "R" : degree is not null ? "●" : "",
                    FontSize = isRoot ? 13 : 11,
                    FontAttributes = isRoot ? FontAttributes.Bold : FontAttributes.None,
                    HorizontalTextAlignment = TextAlignment.Center,
                    VerticalTextAlignment = TextAlignment.Center,
                };
                var cell = new Border
                {
                    StrokeShape = new RoundRectangle { CornerRadius = 4 },
                    StrokeThickness = 1,
                    Padding = 0,
                    HeightRequest = 30,
                    Content = label,
                };
                cell.SetAppTheme<Brush>(Border.StrokeProperty, StrokeLight, StrokeDark);
                var note = names[(open + fret) % 12];
                SemanticProperties.SetDescription(cell,
                    $"{stringName} string fret {fret}, {note}"
                    + (isRoot ? ", root" : degree is { } d ? $", scale degree {d}" : ""));
                if (isRoot)
                {
                    cell.SetAppThemeColor(VisualElement.BackgroundColorProperty, AccentLight, AccentDark);
                    label.SetAppThemeColor(Label.TextColorProperty,
                        Color.FromArgb(AppPalette.PaperLight), Color.FromArgb(AppPalette.PaperDark));
                }
                else if (degree is not null)
                {
                    label.SetAppThemeColor(Label.TextColorProperty,
                        Color.FromArgb(AppPalette.InkLight), Color.FromArgb(AppPalette.InkDark));
                }
                _board.Add(cell, f + 1, row + 1);
            }
        }
    }
}
