namespace ChordDesk.App.Features.Printing;

public sealed class NullChartPrintService : IChartPrintService
{
    public bool CanSavePdf => false;

    public bool CanPrint => false;

    public Task<bool> SavePdfAsync(string suggestedName, WebView preview, PrintRequest request, bool useReaderSettings) =>
        Task.FromResult(false);

    public Task PrintAsync(string title, WebView preview, PrintRequest request, bool useReaderSettings) =>
        Task.CompletedTask;
}
