namespace ChordDesk.App.Native;

/// <summary>
/// Root of the native workspace — platform-native MAUI pages are the app's
/// only UI (the chart surface is the one WebView).
/// </summary>
public interface INativeWorkspace
{
    /// <summary>The root page the app window is created from.</summary>
    Page CreateRootPage();
}
