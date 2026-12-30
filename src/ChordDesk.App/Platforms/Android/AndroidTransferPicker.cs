using Android.App;
using Android.Content;
using ChordDesk.App.Features.Transfer;

namespace ChordDesk.App.Platforms.Android;

/// <summary>
/// Android archive transfer via the system document picker
/// (ACTION_OPEN_DOCUMENT / ACTION_CREATE_DOCUMENT) — stream based, needs no
/// storage permission and works with the local Documents provider offline.
/// MainActivity forwards OnActivityResult into <see cref="Complete"/>.
/// </summary>
public sealed class AndroidTransferPicker : ITransferPicker
{
    private const int OpenRequestCode = 7301;
    private const int CreateRequestCode = 7302;

    private static TaskCompletionSource<global::Android.Net.Uri?>? _pending;

    public bool IsSupported => true;

    public Task<Stream?> OpenArchiveAsync()
    {
        var activity = Platform.CurrentActivity
            ?? throw new InvalidOperationException("No foreground activity.");
        var intent = new Intent(Intent.ActionOpenDocument)
            .AddCategory(Intent.CategoryOpenable)
            .SetType("*/*");
        intent.PutExtra(Intent.ExtraMimeTypes, new[] { "application/zip", "application/octet-stream" });

        var tcs = Begin();
        activity.StartActivityForResult(intent, OpenRequestCode);
        return tcs.Task.ContinueWith(
            t => t.Result is null ? null : activity.ContentResolver?.OpenInputStream(t.Result),
            TaskScheduler.Default);
    }

    public Task<bool> SaveArchiveAsync(string suggestedName, Stream content) =>
        SaveFileAsync(suggestedName, "Zip archive", ".zip", "application/zip", content);

    public Task<bool> SaveFileAsync(string suggestedName, string fileTypeLabel,
        string extension, string mimeType, Stream content)
    {
        var activity = Platform.CurrentActivity
            ?? throw new InvalidOperationException("No foreground activity.");
        var intent = new Intent(Intent.ActionCreateDocument)
            .AddCategory(Intent.CategoryOpenable)
            .SetType(mimeType)
            .PutExtra(Intent.ExtraTitle, suggestedName);

        var tcs = Begin();
        activity.StartActivityForResult(intent, CreateRequestCode);
        return tcs.Task.ContinueWith(t =>
        {
            var uri = t.Result;
            if (uri is null)
                return false;
            try
            {
                using var destination = activity.ContentResolver?.OpenOutputStream(uri);
                if (destination is null)
                    return false;
                content.CopyTo(destination);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }, TaskScheduler.Default);
    }

    private static TaskCompletionSource<global::Android.Net.Uri?> Begin() =>
        _pending = new TaskCompletionSource<global::Android.Net.Uri?>(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Called by MainActivity.OnActivityResult.</summary>
    public static void Complete(int requestCode, Result resultCode, Intent? data)
    {
        if (requestCode is not (OpenRequestCode or CreateRequestCode))
            return;
        var pending = _pending;
        _pending = null;
        pending?.TrySetResult(resultCode == Result.Ok ? data?.Data : null);
    }
}
