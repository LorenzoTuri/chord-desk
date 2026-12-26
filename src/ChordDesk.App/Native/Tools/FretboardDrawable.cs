using ChordDesk.App.Features.Settings;
using ChordDesk.Core.Chords;

namespace ChordDesk.App.Native.Tools;

/// <summary>
/// Six-string chord diagram drawn on a <see cref="GraphicsView"/>: vertical
/// strings (low E on the left), horizontal frets, a thick nut or a "nfr"
/// position label, × for muted and ○ for open strings, and filled dots for
/// fretted notes. Drives the reader's chord popup — one voicing per draw.
/// </summary>
internal sealed class FretboardDrawable : IDrawable
{
    private static readonly Color Ink = Color.FromArgb(AppPalette.DiagramInkLight);
    private static readonly Color Faint = Color.FromArgb(AppPalette.DiagramFaintLight);
    private static readonly Color InkDark = Color.FromArgb(AppPalette.DiagramInkDark);
    private static readonly Color FaintDark = Color.FromArgb(AppPalette.DiagramFaintDark);

    private readonly GuitarVoicing _voicing;
    private readonly Color _ink;
    private readonly Color _faint;

    public FretboardDrawable(GuitarVoicing voicing, bool dark = false)
    {
        _voicing = voicing;
        _ink = dark ? InkDark : Ink;
        _faint = dark ? FaintDark : Faint;
    }

    public void Draw(ICanvas canvas, RectF dirtyRect)
    {
        var frets = _voicing.Frets;
        var startFret = Math.Max(1, _voicing.MinFret);
        var span = Math.Max(4, _voicing.MaxFret - startFret + 1);

        var top = dirtyRect.Y + 22f;               // room for the ×/○ marks
        var bottom = dirtyRect.Bottom - 10f;
        var left = dirtyRect.X + 18f;
        var right = dirtyRect.Right - 30f;         // room for the fr label
        var cellW = (right - left) / 5f;
        var cellH = (bottom - top) / span;

        canvas.StrokeColor = _faint;
        canvas.StrokeSize = 1;
        for (var s = 0; s < 6; s++)
        {
            var x = left + s * cellW;
            canvas.DrawLine(x, top, x, bottom);
        }
        for (var f = 0; f <= span; f++)
            canvas.DrawLine(left, top + f * cellH, right, top + f * cellH);

        if (startFret == 1)
        {
            canvas.StrokeColor = _ink;
            canvas.StrokeSize = 3;
            canvas.DrawLine(left, top, right, top); // the nut
        }
        else
        {
            canvas.FontColor = _ink;
            canvas.FontSize = 10;
            canvas.DrawString($"{startFret}fr", right + 5, top + cellH * 0.5f - 6, 26, 14,
                HorizontalAlignment.Left, VerticalAlignment.Top);
        }

        canvas.FontSize = 13;
        for (var s = 0; s < 6 && s < frets.Count; s++)
        {
            var x = left + s * cellW;
            var f = frets[s];
            if (f <= 0)
            {
                canvas.FontColor = f < 0 ? _ink : _faint;
                canvas.DrawString(f < 0 ? "×" : "○", x, top - 19, 14, 16,
                    HorizontalAlignment.Left, VerticalAlignment.Top);
                continue;
            }
            var row = f - startFret;
            if (row < 0 || row >= span)
                continue;
            canvas.FillColor = _ink;
            canvas.FillCircle(x, top + (row + 0.5f) * cellH, Math.Min(7f, cellH * 0.3f));
        }
    }
}
