using ChordDesk.App.Features.Transfer;

namespace ChordDesk.App.Platforms.Windows;

/// <summary>Windows archive transfer via the system StorageFile pickers.</summary>
public sealed class WindowsTransferPicker : ITransferPicker
{
    public bool IsSupported => true;

    public async Task<Stream?> OpenArchiveAsync()
    {
        var picker = new global::Windows.Storage.Pickers.FileOpenPicker
        {
            SuggestedStartLocation = global::Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary,
        };
        picker.FileTypeFilter.Add(".zip");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd());

        var file = await picker.PickSingleFileAsync();
        return file is null ? null : await file.OpenStreamForReadAsync();
    }

    public Task<bool> SaveArchiveAsync(string suggestedName, Stream content) =>
        SaveFileAsync(suggestedName, "Zip archive", ".zip", "application/zip", content);

    public async Task<bool> SaveFileAsync(string suggestedName, string fileTypeLabel,
        string extension, string mimeType, Stream content)
    {
        var picker = new global::Windows.Storage.Pickers.FileSavePicker
        {
            SuggestedStartLocation = global::Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary,
            SuggestedFileName = suggestedName,
        };
        picker.FileTypeChoices.Add(fileTypeLabel, new List<string> { extension });
        WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd());

        var file = await picker.PickSaveFileAsync();
        if (file is null)
            return false;

        await using (var destination = await file.OpenStreamForWriteAsync())
            await content.CopyToAsync(destination);

        var status = await global::Windows.Storage.CachedFileManager.CompleteUpdatesAsync(file);
        return status == global::Windows.Storage.Provider.FileUpdateStatus.Complete;
    }

    private static IntPtr Hwnd()
    {
        var window = Application.Current?.Windows.FirstOrDefault()
            ?? throw new InvalidOperationException("No application window.");
        if (window.Handler?.PlatformView is not Microsoft.UI.Xaml.Window platformWindow)
            throw new InvalidOperationException("No native window handle yet.");
        return WinRT.Interop.WindowNative.GetWindowHandle(platformWindow);
    }
}
