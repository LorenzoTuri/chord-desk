#if WINDOWS
namespace ChordDesk.App.Native.Windows;

/// <summary>Windows native workspace entry point (native preview slice).</summary>
internal sealed class WindowsWorkspace : INativeWorkspace
{
    private readonly NativeWorkspaceFeatures _features;

    public WindowsWorkspace(NativeWorkspaceFeatures features) => _features = features;

    public Page CreateRootPage() => new WorkspacePage(_features);
}
#endif
