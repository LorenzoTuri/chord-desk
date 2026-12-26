using ChordDesk.App.Features.Library;
using ChordDesk.App.Features.Settings;
using ChordDesk.App.Features.Sync;
using ChordDesk.App.Native;

namespace ChordDesk.App;

public partial class App : Application
{
    private readonly LibrarySession _session;
    private readonly INativeWorkspace _workspace;
    private readonly FolderExchangeMonitor _folderMonitor;

    public App(LibrarySession session, INativeWorkspace workspace, FolderExchangeMonitor folderMonitor,
        AppearancePreferences appearance)
    {
        _session = session;
        _workspace = workspace;
        _folderMonitor = folderMonitor;
        InitializeComponent();
        // the remembered appearance drives every surface — system default
        // on Android, the historical light default on Windows
        UserAppTheme = appearance.Theme;
    }

    protected override Window CreateWindow(IActivationState? activationState)
    {
        var page = _workspace.CreateRootPage();
        var window = new Window(page) { Title = "ChordDesk" };
        // NOTE: window.TitleBar (MAUI TitleBar view) crashes this unpackaged
        // app with WinRT 0x80070057 — the sidebar toggle lives in the WinUI
        // top bar instead.
        // Foreground/resume is a reconcile point for external file changes.
        window.Activated += (_, _) =>
        {
            _session.NotifyPossiblyChanged();
            _folderMonitor.SetForeground(window.Dispatcher, true);
        };
        window.Deactivated += (_, _) => _folderMonitor.SetForeground(window.Dispatcher, false);
        window.Stopped += (_, _) => _folderMonitor.SetForeground(window.Dispatcher, false);
        window.Destroying += (_, _) => _folderMonitor.SetForeground(window.Dispatcher, false);
        _ = InitializeLibraryAsync();
        return window;
    }

    private async Task InitializeLibraryAsync()
    {
        await _session.InitializeAsync();
        // Activation can race startup — the first RequestCheck may have run
        // before the library was ready, so ask again once it is.
        _folderMonitor.RequestCheck();
    }
}
