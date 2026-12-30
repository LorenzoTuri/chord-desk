using ChordDesk.App.Features.Library;
using ChordDesk.App.Features.Settings;
using ChordDesk.App.Native.Import;
using ChordDesk.App.Native.Setlists;
using ChordDesk.App.Native.Settings;
using ChordDesk.App.Native.Tools;

namespace ChordDesk.App.Native.Android;

/// <summary>
/// Android native workspace entry point: the standard MAUI Shell with a
/// Library / Setlists / Import / Tools / Sync / Settings flyout — no hand-built
/// tabs, no fake chrome.
/// </summary>
internal sealed class AndroidWorkspace : INativeWorkspace
{
    private readonly NativeWorkspaceFeatures _features;

    public AndroidWorkspace(NativeWorkspaceFeatures features) => _features = features;

    public Page CreateRootPage() => new NativeShell(_features);
}

internal sealed class NativeShell : Shell
{
    public NativeShell(NativeWorkspaceFeatures features)
    {
        // the flyout below is brand-constant; the Shell's own page chrome
        // follows the selected theme
        this.SetAppThemeColor(Shell.BackgroundColorProperty,
            Color.FromArgb(AppPalette.WorkspaceLight), Color.FromArgb(AppPalette.WorkspaceDark));
        this.SetAppThemeColor(Shell.ForegroundColorProperty,
            Color.FromArgb(AppPalette.InkLight), Color.FromArgb(AppPalette.InkDark));
        this.SetAppThemeColor(Shell.TitleColorProperty,
            Color.FromArgb(AppPalette.InkLight), Color.FromArgb(AppPalette.InkDark));

        // branded flyout — a midnight gradient with a text header (no icon
        // asset ships as a MauiImage; the appicon svg is build-time only)
        FlyoutBackground = new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(Color.FromArgb(AppPalette.NavGradientTop), 0f),
                new GradientStop(Color.FromArgb(AppPalette.NavGradientMid), 0.62f),
                new GradientStop(Color.FromArgb(AppPalette.NavGradientBottom), 1f),
            },
            new Point(0, 0), new Point(0, 1));
        FlyoutHeader = new VerticalStackLayout
        {
            Padding = new Thickness(20, 24, 20, 18),
            Spacing = 2,
            Children =
            {
                new Label
                {
                    Text = "ChordDesk",
                    FontSize = 22,
                    FontAttributes = FontAttributes.Bold,
                    TextColor = Colors.White,
                },
                new Label
                {
                    Text = "chords · charts · setlists",
                    FontSize = 12,
                    TextColor = Color.FromArgb(AppPalette.NavLabel),
                },
            },
        };

        // roomy light-on-midnight rows — the default template is sized for
        // a light flyout and cramped for thumbs
        MenuItemTemplate = new DataTemplate(() =>
        {
            var label = new Label
            {
                FontSize = 15,
                TextColor = Color.FromArgb(AppPalette.NavTitle),
                Padding = new Thickness(20, 14),
                VerticalTextAlignment = TextAlignment.Center,
            };
            label.SetBinding(Label.TextProperty, nameof(ShellItem.Title));
            label.SetBinding(SemanticProperties.DescriptionProperty, nameof(ShellItem.Title));
            return label;
        });

        FlyoutItem Flyout(string title, Func<Page> content) => new()
        {
            Title = title,
            Items = { new ShellContent { Title = title, ContentTemplate = new DataTemplate(content) } },
        };

        Items.Add(Flyout("Library", () => new NativeLibraryPage(features)));
        Items.Add(Flyout("Setlists", () => new NativeSetlistsPage(features)));
        Items.Add(Flyout("Import", () => new NativeImportPage(features,
            (draft, saved) =>
            {
                var editor = new Songs.SongEditorView(features, draft.Document, null, draft.Warnings,
                    initialMetadata: draft.SongMetadataSidecar);
                editor.FirstSaved += saved; // retires the import's inputs only after the first commit
                OpenModal(editor.CreatePage());
            },
            scoreDraft => OpenModal(new Songs.ScoreEditorView(features, scoreDraft).CreatePage()))));
        Items.Add(Flyout("Tools", () => new NativeToolsPage(features)));
        Items.Add(Flyout("Sync", () => new NativeSyncPage(features)));
        Items.Add(Flyout("Settings", () => new NativeSettingsPage(features)));
    }

    private static void OpenModal(Page page) =>
        _ = Shell.Current?.Navigation.PushModalAsync(page);
}
