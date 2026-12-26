using ChordDesk.App.Features.Printing;
using ChordDesk.Core.Songs;

namespace ChordDesk.App.Native.Sheets;

/// <summary>
/// Chart preview for the native workspace: the app's existing encoded print
/// HTML rendered in a bare <see cref="WebView"/>. No parser, no JS, no HTML
/// chrome — the WebView is the only non-native piece, deliberately. Follows
/// the app theme on screen; the document itself stays print-light.
/// </summary>
public static class NativeSheetPreview
{
    /// <summary>A frozen-snapshot preview — the content never changes.</summary>
    public static WebView Create(SongSnapshot song) => Create(() => song, out _);

    /// <summary>
    /// A snapshot-delegating preview: <paramref name="refresh"/> re-renders
    /// from the CURRENT snapshot in the current theme — the theme path and
    /// callers that own a live document share it.
    /// </summary>
    public static WebView Create(Func<SongSnapshot> snapshot, out Action refresh)
    {
        var web = new WebView();
        bool? lastDark = null;
        Application? app = null;

        refresh = () => ApplyTheme(force: true);
        ApplyTheme(); // Html immediately, from the theme in effect now
        web.Loaded += (_, _) =>
        {
            if (app is not null)
                return;
            app = Application.Current;
            if (app is not null)
                app.RequestedThemeChanged += OnThemeChanged;
            ApplyTheme(); // a cached preview may have missed a change offscreen
        };
        web.Unloaded += (_, _) =>
        {
            if (app is null)
                return;
            app.RequestedThemeChanged -= OnThemeChanged;
            app = null;
        };
        return web;

        void OnThemeChanged(object? sender, AppThemeChangedEventArgs e) => ApplyTheme();

        void ApplyTheme(bool force = false)
        {
            var dark = IsDark();
            if (!force && lastDark == dark)
                return;
            lastDark = dark;
            web.Source = PreviewSource(dark);
        }

        static bool IsDark() => Application.Current?.RequestedTheme == AppTheme.Dark;

        HtmlWebViewSource PreviewSource(bool dark) => new()
        {
            Html = PrintHtmlBuilder.Build(
                new PrintRequest(snapshot(), 0, null, false, null), false, darkPreview: dark),
        };
    }
}
