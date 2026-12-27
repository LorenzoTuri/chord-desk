using ChordDesk.App.Features.Settings;

namespace ChordDesk.App.Native;

/// <summary>
/// Styled action buttons for native chrome — a compact line-icon left of
/// the label on a theme-aware tinted background, so Save reads as the
/// primary action and Delete as the destructive one instead of unstyled
/// grey buttons. Icon strokes use a mid tone legible on both theme tints;
/// the text carries the meaning regardless.
/// </summary>
internal static class NativeActionButtons
{
    public static Button Save() => Create(
        "Save", "action_save.png",
        Color.FromArgb(AppPalette.ActionBackgroundLight), Color.FromArgb(AppPalette.ActionBackgroundDark),
        Color.FromArgb(AppPalette.ActionTextLight), Color.FromArgb(AppPalette.ActionTextDark));

    /// <summary>Conflict recovery — an attention tint distinct from plain Save.</summary>
    public static Button SaveCopy() => Create(
        "Save as copy", "action_save.png",
        Color.FromArgb(AppPalette.WarnBackgroundLight), Color.FromArgb(AppPalette.WarnBackgroundDark),
        Color.FromArgb(AppPalette.WarnTextLight), Color.FromArgb(AppPalette.WarnTextDark));

    public static Button Delete() => Create(
        "Delete", "action_delete.png",
        Color.FromArgb(AppPalette.DangerBackgroundLight), Color.FromArgb(AppPalette.DangerBackgroundDark),
        Color.FromArgb(AppPalette.DangerTextLight), Color.FromArgb(AppPalette.DangerTextDark));

    public static Button Edit() => Create(
        "Edit", "action_edit.png",
        Color.FromArgb(AppPalette.ActionBackgroundLight), Color.FromArgb(AppPalette.ActionBackgroundDark),
        Color.FromArgb(AppPalette.ActionTextLight), Color.FromArgb(AppPalette.ActionTextDark));

    /// <summary>Neutral surface — Print is a routine action, not an accent.</summary>
    public static Button Print() => Create(
        "Print", "action_print.png",
        Color.FromArgb(AppPalette.ListRestLight), Color.FromArgb(AppPalette.ListRestDark),
        Color.FromArgb(AppPalette.InkLight), Color.FromArgb(AppPalette.InkDark));

    /// <summary>44×44 icon-only row action — the semantics description and
    /// tooltip carry the name the hidden label would have.</summary>
    public static Button IconOnly(Button button, string name)
    {
        button.Text = null;
        button.Padding = new Thickness(6, 0);
        button.WidthRequest = 44;
        button.MinimumHeightRequest = 44;
        SemanticProperties.SetDescription(button, name);
        ToolTipProperties.SetText(button, name);
        return button;
    }

    /// <summary>
    /// Icon + label button with per-theme background/text pairs.
    /// <paramref name="icon"/> is a generated MauiImage name (the
    /// <c>Resources/Images/*.svg</c> source ships as <c>.png</c>).
    /// </summary>
    public static Button Create(
        string label,
        string icon,
        Color lightBackground,
        Color darkBackground,
        Color lightText,
        Color darkText)
    {
        var button = new Button
        {
            Text = label,
            ImageSource = ImageSource.FromFile(icon),
            ContentLayout = new Button.ButtonContentLayout(
                Button.ButtonContentLayout.ImagePosition.Left, 6),
            CornerRadius = 7,
        };
        button.SetAppThemeColor(VisualElement.BackgroundColorProperty, lightBackground, darkBackground);
        button.SetAppThemeColor(Button.TextColorProperty, lightText, darkText);
        return button;
    }
}
