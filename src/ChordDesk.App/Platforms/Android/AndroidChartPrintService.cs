using System.Collections.Concurrent;
using Android.Print;
using WebView = Android.Webkit.WebView;
using WebViewClient = Android.Webkit.WebViewClient;

using ChordDesk.App.Features.Printing;

namespace ChordDesk.App.Platforms.Android;

/// <summary>
/// Android print path: renders the chart into a dedicated off-screen WebView
/// built from app-generated local HTML (no remote content, no scripts), then
/// hands it to PrintManager — Android's own print UI offers Save as PDF, so
/// no separate PDF writer is exposed. Each job retains its own view + adapter
/// pair until that job reaches a finished state, so concurrent jobs never
/// release each other's natives.
/// </summary>
public sealed class AndroidChartPrintService : IChartPrintService
{
    private static readonly ConcurrentDictionary<PrintJob, (WebView View, PrintDocumentAdapter Adapter)> InFlight = new();

    public bool CanSavePdf => false; // Android's print UI provides "Save as PDF"
    public bool CanPrint => true;

    public Task<bool> SavePdfAsync(string suggestedName, Microsoft.Maui.Controls.WebView preview,
        PrintRequest request, bool useReaderSettings) => Task.FromResult(false);

    public Task PrintAsync(string title, Microsoft.Maui.Controls.WebView preview,
        PrintRequest request, bool useReaderSettings)
    {
        var activity = Platform.CurrentActivity
            ?? throw new InvalidOperationException("No foreground activity.");

        var html = PrintHtmlBuilder.Build(request, useReaderSettings);
        var jobName = string.IsNullOrWhiteSpace(title) ? "ChordDesk chart" : title;

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // WebView construction and printing must run on the native UI thread.
        activity.RunOnUiThread(() =>
        {
            WebView? webView = null;
            try
            {
                webView = new WebView(activity);
                webView.Settings.JavaScriptEnabled = false;
                var finished = 0;
                webView.SetWebViewClient(new PrintWebViewClient(() =>
                {
                    // Exactly one finish callback per render — OnPageFinished
                    // can fire again (e.g. anchors); only the first prints.
                    if (Interlocked.Exchange(ref finished, 1) != 0)
                        return;
                    try
                    {
                        var manager = (PrintManager?)activity.GetSystemService(global::Android.Content.Context.PrintService);
                        if (manager is null)
                        {
                            tcs.TrySetException(new InvalidOperationException("The Android print service is unavailable."));
                            DestroyView(activity, webView);
                            return;
                        }

                        var adapter = webView.CreatePrintDocumentAdapter(jobName);
                        var job = manager.Print(jobName, adapter, new PrintAttributes.Builder().Build());
                        InFlight[job] = (webView, adapter); // retain per job until finished
                        _ = ReleaseWhenFinishedAsync(activity, job);
                        tcs.TrySetResult();
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetException(ex);
                        DestroyView(activity, webView);
                    }
                }));
                webView.LoadDataWithBaseURL(null, html, "text/html", "UTF-8", null);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
                DestroyView(activity, webView); // a failed setup destroys only its own view
            }
        });
        return tcs.Task;
    }

    private static async Task ReleaseWhenFinishedAsync(global::Android.App.Activity activity, PrintJob job)
    {
        while (!job.IsCompleted && !job.IsCancelled && !job.IsFailed)
            await Task.Delay(1000);
        if (InFlight.TryRemove(job, out var held))
            activity.RunOnUiThread(() => held.View.Destroy());
    }

    private static void DestroyView(global::Android.App.Activity activity, WebView? view)
    {
        if (view is null)
            return;
        try
        {
            view.StopLoading();
            view.Destroy();
        }
        catch (Exception) { }
    }

    private sealed class PrintWebViewClient : WebViewClient
    {
        private readonly Action _loaded;
        public PrintWebViewClient(Action loaded) => _loaded = loaded;
        public override void OnPageFinished(WebView? view, string? url) => _loaded();
    }
}
