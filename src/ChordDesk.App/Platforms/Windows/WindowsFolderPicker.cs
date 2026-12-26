using ChordDesk.App.Features.Settings;

namespace ChordDesk.App.Platforms.Windows;

/// <summary>Windows native FolderPicker anchored to the MAUI window.</summary>
public sealed class WindowsFolderPicker : IFolderPicker
{
    public bool IsSupported => true;

    public async Task<string?> PickFolderAsync()
    {
        var window = Application.Current?.Windows.FirstOrDefault()
            ?? throw new InvalidOperationException("No application window.");
        if (window.Handler?.PlatformView is not Microsoft.UI.Xaml.Window platformWindow)
            throw new InvalidOperationException("No native window handle yet.");
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(platformWindow);

        var picker = new global::Windows.Storage.Pickers.FolderPicker
        {
            SuggestedStartLocation = global::Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary,
        };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }
}
