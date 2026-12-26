using System.Globalization;

namespace ChordDesk.App.Features.Settings;

/// <summary>
/// The app's whole custom color vocabulary in one place — named hex
/// constants consumed by MAUI (<c>Color.FromArgb(AppPalette.X)</c>), WinUI
/// (<see cref="ToRgb"/> into <c>Windows.UI.Color.FromArgb</c>), and the
/// reader/print stylesheets (interpolated raw strings). Hex strings only —
/// no MAUI types so the browser test assembly can link this file alongside
/// the other pure-source sheets. Transparent/control defaults and brand
/// assets (icons, logos, splash) intentionally keep their own literals.
/// </summary>
public static class AppPalette
{
    // ---- workspace chrome ----
    public const string WindowChromeLight = "#DCEAF8";
    public const string WindowChromeDark = "#202C3A";
    public const string NavigationLight = "#EAF3FC";
    public const string NavigationDark = "#182330";
    public const string WorkspaceLight = "#F7FBFF";
    public const string WorkspaceDark = "#131A23";
    public const string BorderLight = "#BFD3E8";
    public const string BorderDark = "#38495D";
    public const string DividerLight = "#D7E0E9";
    public const string DividerDark = "#38495D";

    // ---- ink ----
    public const string InkLight = "#1A1A1A";
    public const string InkDark = "#F0F4F8";
    public const string MutedLight = "#5A5F66";
    public const string MutedDark = "#B6C4D4";

    // ---- reader surface ----
    public const string PaperLight = "#FFFFFF";
    public const string PaperDark = "#202A36";
    public const string ReaderBackdropLight = "#1C2128";
    public const string ReaderBackdropDark = "#10151D";
    public const string ReaderBorderLight = "#D8DCE0";
    public const string ReaderBorderDark = "#40526A";
    public const string ReaderFocusLight = "#2F6FD0";
    public const string ReaderFocusDark = "#9BCAFF";
    public const string AccentLight = "#1B4F8A";
    public const string AccentDark = "#9BCAFF";
    /// <summary>Dim backdrop behind the reader's chord popup.</summary>
    public const string ReaderOverlay = "#8C000000";
    /// <summary>Page drop shadow — CSS rgba value, not hex.</summary>
    public const string ReaderShadow = "rgba(10, 20, 35, 0.25)";

    // ---- Android navigation gradient + labels ----
    public const string NavGradientTop = "#0E1626";
    public const string NavGradientMid = "#1C3A66";
    public const string NavGradientBottom = "#2C5285";
    public const string NavLabel = "#9DB2D0";
    public const string NavTitle = "#E8EFFB";

    // ---- library list rows (light stroke shares BorderLight) ----
    public const string ListRestLight = "#FFFFFF";
    public const string ListRestDark = "#26292F";
    public const string ListHoverLight = "#EDF3F9";
    public const string ListHoverDark = "#2E333B";
    public const string ListBorderDark = "#3A4048";

    // ---- action buttons (background + text per theme) ----
    public const string ActionBackgroundLight = "#E0EDF8";
    public const string ActionBackgroundDark = "#273C51";
    public const string ActionTextLight = "#224A6C";
    public const string ActionTextDark = "#D5E8F7";
    public const string WarnBackgroundLight = "#F9EDDA";
    public const string WarnBackgroundDark = "#4D3A26";
    public const string WarnTextLight = "#7A5A26";
    public const string WarnTextDark = "#F5DFA9";
    public const string DangerBackgroundLight = "#F7E8E8";
    public const string DangerBackgroundDark = "#4D3034";
    public const string DangerTextLight = "#7C353C";
    public const string DangerTextDark = "#F8D5D7";

    // ---- fretboard diagram ----
    public const string DiagramInkLight = "#24364A";
    public const string DiagramInkDark = "#E7EFF9";
    public const string DiagramFaintLight = "#9DB2C8";
    public const string DiagramFaintDark = "#91A6BE";

    // ---- error text (was Colors.IndianRed) ----
    public const string DangerInk = "#CD5C5C";

    /// <summary>Highlight-comment wash — CSS rgba value, not hex.</summary>
    public const string CommentHighlight = "rgba(255, 213, 79, 0.45)";

    // ---- print: always light, never themed ----
    public const string PrintPaper = "#FFFFFF";
    public const string PrintInk = "#000000";
    public const string PrintMuted = "#333333";
    public const string PrintFaint = "#555555";

    /// <summary>Parses a <c>#RRGGBB</c> or <c>#AARRGGBB</c> palette constant
    /// into RGB bytes so WinUI brushes can consume the same constants —
    /// no second copy of the hex values.</summary>
    public static (byte R, byte G, byte B) ToRgb(string hex)
    {
        var value = int.Parse(
            hex.StartsWith('#') ? hex[1..] : hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        if (value > 0xFFFFFF) // #AARRGGBB — alpha sits in the top byte
            value &= 0xFFFFFF;
        return ((byte)(value >> 16), (byte)(value >> 8), (byte)value);
    }
}
