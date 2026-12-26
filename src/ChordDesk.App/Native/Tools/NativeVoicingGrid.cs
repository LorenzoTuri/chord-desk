using ChordDesk.Core.Chords;

namespace ChordDesk.App.Native.Tools;

/// <summary>Native label-grid rendering of one guitar voicing — shared by the
/// Tools lookup and the reader's chord popup (no WebView for diagrams).</summary>
internal static class NativeVoicingGrid
{
    private static readonly string[] StringNames = { "E", "A", "D", "G", "B", "e" };

    public static View Create(GuitarVoicing voicing)
    {
        var grid = new Grid { ColumnSpacing = 4 };
        for (var c = 0; c < 6; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(36)));
        for (var c = 0; c < 6; c++)
            grid.Add(new Label
            {
                Text = StringNames[c],
                FontSize = 11, Opacity = 0.6,
                HorizontalTextAlignment = TextAlignment.Center,
            }, c, 0);
        for (var c = 0; c < 6; c++)
        {
            var fret = c < voicing.Frets.Count ? voicing.Frets[c] : -1;
            grid.Add(new Label
            {
                Text = fret < 0 ? "x" : fret.ToString(),
                FontSize = 16, FontAttributes = FontAttributes.Bold,
                HorizontalTextAlignment = TextAlignment.Center,
            }, c, 1);
        }
        return grid;
    }
}
