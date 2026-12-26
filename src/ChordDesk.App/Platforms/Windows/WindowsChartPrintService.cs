using ChordDesk.App.Features.Printing;
using Microsoft.UI.Xaml.Controls;

namespace ChordDesk.App.Platforms.Windows;

/// <summary>
/// Windows print path for the print task: the browser print UI for paper
/// output, and WebView2 PDF generation followed by the system save picker.
/// The PDF is written to a temp file in the chosen directory and renamed into
/// place, so a failure or cancel never leaves a partial or overwritten file.
/// The WebView2 is read off the caller's preview WebView on demand — no
/// shared accessor or page-handler timing.
/// </summary>
public sealed class WindowsChartPrintService : IChartPrintService
{
    public bool CanSavePdf => true;
    public bool CanPrint => true;

    public async Task PrintAsync(string title, WebView preview, PrintRequest request, bool useReaderSettings)
    {
        var webView = await ReadyWebViewAsync(preview);
        webView.CoreWebView2.ShowPrintUI(Microsoft.Web.WebView2.Core.CoreWebView2PrintDialogKind.Browser);
    }

    public async Task<bool> SavePdfAsync(string suggestedName, WebView preview, PrintRequest request, bool useReaderSettings)
    {
        var webView = await ReadyWebViewAsync(preview);

        var window = Application.Current?.Windows.FirstOrDefault()
            ?? throw new InvalidOperationException("No application window.");
        if (window.Handler?.PlatformView is not Microsoft.UI.Xaml.Window platformWindow)
            throw new InvalidOperationException("No native window handle yet.");
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(platformWindow);

        var picker = new global::Windows.Storage.Pickers.FileSavePicker
        {
            SuggestedStartLocation = global::Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary,
            SuggestedFileName = suggestedName,
        };
        picker.FileTypeChoices.Add("PDF document", new List<string> { ".pdf" });
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

        var file = await picker.PickSaveFileAsync();
        if (file is null)
            return false; // cancelled — nothing written

        // Same-directory temp + rename: an atomic replace on the same volume,
        // and only ever over the file the picker returned.
        var tempPath = file.Path + $".chorddesk-{Guid.NewGuid():N}.tmp";
        try
        {
            var settings = webView.CoreWebView2.Environment.CreatePrintSettings();
            settings.ShouldPrintHeaderAndFooter = false; // no URL/date chrome in the PDF
            var ok = await webView.CoreWebView2.PrintToPdfAsync(tempPath, settings);
            if (!ok)
                return false;
            File.Move(tempPath, file.Path, overwrite: true);
            return true;
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    private static async Task<WebView2> ReadyWebViewAsync(WebView preview)
    {
        if (preview.Handler?.PlatformView is not WebView2 webView)
            throw new InvalidOperationException("The print preview is not ready yet.");
        await webView.EnsureCoreWebView2Async();
        return webView;
    }
}
