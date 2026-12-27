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
    public static WebView Create(Func<SongSnapshot> snapshot, out Action refresh) =>
        Create(snapshot, out refresh, viewSettings: null);

    /// <summary>
    /// Same as <see cref="Create(Func{SongSnapshot}, out Action)"/>, but
    /// <paramref name="viewSettings"/> is consulted on every render so the
    /// preview mirrors the reader's transpose/capo/naming/simplify state
    /// instead of raw print output. The snapshot must embed reader settings
    /// (useReaderSettings) for transpose/capo to take effect — simplify is
    /// applied directly here.
    /// </summary>
    public static WebView Create(Func<SongSnapshot> snapshot, out Action refresh,
        Func<(int Transpose, int? Capo, bool PreferFlats, bool Simplify)>? viewSettings)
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

        HtmlWebViewSource PreviewSource(bool dark)
        {
            var (transpose, capo, preferFlats, simplify) =
                viewSettings?.Invoke() ?? (0, null, false, false);
            return new HtmlWebViewSource
            {
                Html = PrintHtmlBuilder.Build(
                    new PrintRequest(snapshot(), transpose, capo, preferFlats, null),
                    useReaderSettings: viewSettings is not null, darkPreview: dark, simplify: simplify),
            };
        }
    }
}
