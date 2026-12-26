#if WINDOWS
using Microsoft.Maui.Handlers;
using Microsoft.UI.Xaml;

namespace ChordDesk.App.Native.Windows;

/// <summary>
/// Hosts a real WinUI element inside the MAUI visual tree — the Explorer
/// chrome (TabView, CommandBar, NavigationView) is built as FrameworkElements
/// and laid out by the workspace's MAUI grid. Windows-only type.
/// </summary>
internal sealed class WindowsChromeHost : View
{
    internal WindowsChromeHost(FrameworkElement element) => Element = element;

    internal FrameworkElement Element { get; }
}

internal sealed class WindowsChromeHandler : ViewHandler<WindowsChromeHost, FrameworkElement>
{
    private static readonly IPropertyMapper<WindowsChromeHost, WindowsChromeHandler> Mapper =
        new PropertyMapper<WindowsChromeHost, WindowsChromeHandler>(ViewMapper);

    public WindowsChromeHandler() : base(Mapper) { }

    protected override FrameworkElement CreatePlatformView() => VirtualView.Element;
}
#endif
