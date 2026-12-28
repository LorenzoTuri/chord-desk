using ChordDesk.Core.Chords;

namespace ChordDesk.App.Native.Tools;

/// <summary>
/// Native tools: a segmented picker switches between **Chord diagrams**
/// (name + tuning → <see cref="GuitarDiagramLookup.FindVariations"/>),
/// **Scales** (<see cref="NativeScaleView"/> fretboard) and **Exercises**
/// (<see cref="NativeExerciseView"/> cards). Each section keeps its own
/// ScrollView and is built once — selections persist while the page lives.
/// </summary>
internal sealed class NativeToolsView : ContentView
{
    private readonly Entry _chord = new() { Placeholder = "Chord name (e.g. Am, D7, G/B)" };
    private readonly Picker _tuning = new();
    private readonly Button _find = new() { Text = "Find voicings" };
    private readonly Label _status = new() { IsVisible = false };
    private readonly VerticalStackLayout _voicings = new() { Spacing = 10 };

    private readonly Picker _section = new()
    {
        ItemsSource = new List<string> { "Chord diagrams", "Scales", "Exercises" },
        SelectedIndex = 0,
    };
    private readonly ContentView _chordSection;
    private readonly ContentView _scaleSection;
    private readonly ContentView _exerciseSection;

    public NativeToolsView(NativeWorkspaceFeatures features)
    {
        _tuning.ItemsSource = GuitarTuning.Catalog.Select(t => t.Name).ToList();
        _tuning.SelectedIndex = 0;
        _find.Clicked += (_, _) => Lookup();
        _chord.Completed += (_, _) => Lookup();

        _chordSection = new ContentView
        {
            Content = new ScrollView
            {
                Content = new VerticalStackLayout
                {
                    Spacing = 8,
                    Padding = 12,
                    Children =
                    {
                        new Label { Text = "Chord diagrams", FontAttributes = FontAttributes.Bold },
                        _chord,
                        _tuning,
                        _find,
                        _status,
                        _voicings,
                    },
                },
            },
        };
        _scaleSection = new NativeScaleView { IsVisible = false };
        _exerciseSection = new NativeExerciseView { IsVisible = false };

        SemanticProperties.SetDescription(_section, "Tools section");
        _section.SelectedIndexChanged += (_, _) =>
        {
            _chordSection.IsVisible = _section.SelectedIndex == 0;
            _scaleSection.IsVisible = _section.SelectedIndex == 1;
            _exerciseSection.IsVisible = _section.SelectedIndex == 2;
        };

        // the three section views overlap in one cell — only the picked
        // one is visible, so every selection survives a switch
        var host = new Grid();
        host.Children.Add(_chordSection);
        host.Children.Add(_scaleSection);
        host.Children.Add(_exerciseSection);

        var grid = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Star),
            },
        };
        _section.Margin = new Thickness(12, 8, 12, 0);
        grid.Add(_section, 0, 0);
        grid.Add(host, 0, 1);
        Content = grid;
    }

    private void Lookup()
    {
        _voicings.Children.Clear();
        _status.IsVisible = false;
        var tuning = GuitarTuning.Catalog[Math.Max(0, _tuning.SelectedIndex)];
        var results = GuitarDiagramLookup.FindVariations(_chord.Text ?? string.Empty, tuning);
        if (results.Count == 0)
        {
            _status.Text = string.IsNullOrWhiteSpace(_chord.Text)
                ? "Type a chord name first."
                : $"No voicings found for “{_chord.Text.Trim()}” in {tuning.Name}.";
            _status.IsVisible = true;
            return;
        }

        for (var i = 0; i < results.Count; i++)
        {
            _voicings.Children.Add(new Label
            {
                Text = $"Voicing {i + 1} — frets {results[i].MinFret}–{results[i].MaxFret}",
                FontSize = 12, Opacity = 0.7,
            });
            _voicings.Children.Add(NativeVoicingGrid.Create(results[i]));
        }
    }

}
