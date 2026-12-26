using ChordDesk.Core.Chords;

namespace ChordDesk.App.Native.Tools;

/// <summary>
/// Native chord-diagram lookup: name + tuning →
/// <see cref="GuitarDiagramLookup.FindVariations"/> rendered as plain MAUI
/// label grids (fret per string, low to high; x = muted, 0 = open). No
/// WebView, no images.
/// </summary>
internal sealed class NativeToolsView : ContentView
{
    private readonly Entry _chord = new() { Placeholder = "Chord name (e.g. Am, D7, G/B)" };
    private readonly Picker _tuning = new();
    private readonly Button _find = new() { Text = "Find voicings" };
    private readonly Label _status = new() { IsVisible = false };
    private readonly VerticalStackLayout _voicings = new() { Spacing = 10 };

    public NativeToolsView(NativeWorkspaceFeatures features)
    {

        _tuning.ItemsSource = GuitarTuning.Catalog.Select(t => t.Name).ToList();
        _tuning.SelectedIndex = 0;
        _find.Clicked += (_, _) => Lookup();
        _chord.Completed += (_, _) => Lookup();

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
        };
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
