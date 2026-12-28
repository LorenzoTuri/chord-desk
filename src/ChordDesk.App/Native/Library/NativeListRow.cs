using ChordDesk.App.Features.Settings;
using Microsoft.Maui.Controls.Shapes;

namespace ChordDesk.App.Native.Library;

/// <summary>
/// Shared "Explorer" list row: a pale bordered surface with a title/subtitle
/// text hierarchy and an optional trailing element (a chevron by default, or
/// an action button supplied by the caller). Pointer gestures give Windows/
/// MacCatalyst hover feedback (inert on Android). Title/Subtitle are bindable
/// so the row works inside DataTemplates.
/// </summary>
internal sealed class NativeListRow : Border
{
    private static readonly Color RestBackgroundLight = Color.FromArgb(AppPalette.ListRestLight);
    private static readonly Color RestBackgroundDark = Color.FromArgb(AppPalette.ListRestDark);
    private static readonly Color HoverBackgroundLight = Color.FromArgb(AppPalette.ListHoverLight);
    private static readonly Color HoverBackgroundDark = Color.FromArgb(AppPalette.ListHoverDark);
    private static readonly Brush StrokeLight = new SolidColorBrush(Color.FromArgb(AppPalette.BorderLight));
    private static readonly Brush StrokeDark = new SolidColorBrush(Color.FromArgb(AppPalette.ListBorderDark));

    public static readonly BindableProperty TitleProperty =
        BindableProperty.Create(nameof(Title), typeof(string), typeof(NativeListRow), string.Empty);
    public static readonly BindableProperty SubtitleProperty =
        BindableProperty.Create(nameof(Subtitle), typeof(string), typeof(NativeListRow), string.Empty);
    /// <summary>Optional one-line metadata under the subtitle — collapsed
    /// until supplied, so callers that never set it are unaffected.</summary>
    public static readonly BindableProperty DetailsProperty =
        BindableProperty.Create(nameof(Details), typeof(string), typeof(NativeListRow), string.Empty,
            propertyChanged: (bindable, _, value) =>
                ((NativeListRow)bindable)._details.IsVisible = !string.IsNullOrEmpty((string?)value));

    private readonly Label _details = new()
    {
        FontSize = 11,
        Opacity = 0.65,
        IsVisible = false,
        LineBreakMode = LineBreakMode.TailTruncation,
        MaxLines = 1,
    };

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string Subtitle
    {
        get => (string)GetValue(SubtitleProperty);
        set => SetValue(SubtitleProperty, value);
    }

    public string Details
    {
        get => (string)GetValue(DetailsProperty);
        set => SetValue(DetailsProperty, value);
    }

    public NativeListRow(IView? trailing = null)
    {
        StrokeShape = new RoundRectangle { CornerRadius = 8 };
        StrokeThickness = 1;
        Padding = new Thickness(14, 10);
        Margin = new Thickness(10, 4);
        MinimumHeightRequest = 48;
        this.SetAppThemeColor(BackgroundColorProperty, RestBackgroundLight, RestBackgroundDark);
        this.SetAppTheme<Brush>(StrokeProperty, StrokeLight, StrokeDark);

        var title = new Label { FontSize = 15 };
        title.SetBinding(Label.TextProperty, new Binding(nameof(Title), source: this));
        var subtitle = new Label { FontSize = 12, Opacity = 0.65 };
        subtitle.SetBinding(Label.TextProperty, new Binding(nameof(Subtitle), source: this));
        _details.SetBinding(Label.TextProperty, new Binding(nameof(Details), source: this));

        var texts = new VerticalStackLayout { Spacing = 2, Children = { title, subtitle, _details } };
        var grid = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto),
            },
            ColumnSpacing = 8,
        };
        grid.Add(texts, 0, 0);
        grid.Add((View?)trailing ?? new Label
        {
            Text = "›",
            FontSize = 18,
            Opacity = 0.45,
            VerticalTextAlignment = TextAlignment.Center,
        }, 1, 0);
        Content = grid;

        var hover = new PointerGestureRecognizer();
        hover.PointerEntered += (_, _) =>
            this.SetAppThemeColor(BackgroundColorProperty, HoverBackgroundLight, HoverBackgroundDark);
        hover.PointerExited += (_, _) =>
            this.SetAppThemeColor(BackgroundColorProperty, RestBackgroundLight, RestBackgroundDark);
        GestureRecognizers.Add(hover);
    }
}
