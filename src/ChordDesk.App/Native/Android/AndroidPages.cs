using ChordDesk.App.Native.Import;
using ChordDesk.App.Native.Settings;
using ChordDesk.App.Native.Sync;
using ChordDesk.App.Native.Tools;

namespace ChordDesk.App.Native.Android;

/// <summary>Thin Shell pages wrapping the shared routine views — Android
/// keeps real pages in the flyout; Windows hosts the same views in its
/// persistent right pane without navigation.</summary>
internal sealed class NativeImportPage : ContentPage
{
    public NativeImportPage(NativeWorkspaceFeatures features, Action<Core.Import.ImportDraft, Action> openDraft,
        Action<Songs.ScoreDraft>? openScore = null)
    {
        Title = "Import";
        SafeAreaEdges = SafeAreaEdges.Container;
        Content = new NativeImportView(features, openDraft, this, openScore);
    }
}

internal sealed class NativeToolsPage : ContentPage
{
    public NativeToolsPage(NativeWorkspaceFeatures features)
    {
        Title = "Tools";
        SafeAreaEdges = SafeAreaEdges.Container;
        Content = new NativeToolsView(features);
    }
}

internal sealed class NativeSyncPage : ContentPage
{
    public NativeSyncPage(NativeWorkspaceFeatures features)
    {
        Title = "Sync";
        SafeAreaEdges = SafeAreaEdges.Container;
        Content = new NativeSyncView(features, this);
    }
}

internal sealed class NativeSettingsPage : ContentPage
{
    public NativeSettingsPage(NativeWorkspaceFeatures features)
    {
        Title = "Settings";
        SafeAreaEdges = SafeAreaEdges.Container;
        Content = new NativeSettingsView(features, this); // dialogs anchor to this page
    }
}
