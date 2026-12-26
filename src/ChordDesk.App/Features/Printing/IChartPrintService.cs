namespace ChordDesk.App.Features.Printing;

/// <summary>
/// Print/PDF seam for the print task's preview WebView. Windows prints the
/// preview's WebView2 (PDF stream → system save picker, browser print UI);
/// Android renders a dedicated off-screen WebView from the request through
/// PrintManager, whose own UI offers Save as PDF — so CanSavePdf is false
/// there. Every call carries its own <see cref="PrintRequest"/> and flag —
/// there is no shared print session.
/// </summary>
public interface IChartPrintService
{
    /// <summary>Whether a separate "Save PDF…" button is offered (Android hides it).</summary>
    bool CanSavePdf { get; }

    bool CanPrint { get; }

    /// <summary>
    /// Save the print output to a PDF chosen via the system picker.
    /// Returns false on cancel or failure; an existing file is only ever
    /// replaced when the system picker returned it.
    /// </summary>
    Task<bool> SavePdfAsync(string suggestedName, WebView preview, PrintRequest request, bool useReaderSettings);

    /// <summary>Open the platform print UI for the preview's current output.</summary>
    Task PrintAsync(string title, WebView preview, PrintRequest request, bool useReaderSettings);
}
