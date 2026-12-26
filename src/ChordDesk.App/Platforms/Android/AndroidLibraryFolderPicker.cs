using Android.App;
using Android.Content;
using Android.Provider;
using ChordDesk.App.Features.Settings;

namespace ChordDesk.App.Platforms.Android;

/// <summary>
/// Android opt-in shared-folder picker (Android 11+). Flow: if the per-app
/// "All files access" grant is missing, send the user to this package's
/// system toggle and bail (they tap Choose folder again to continue); once
/// granted, ACTION_OPEN_DOCUMENT_TREE returns a tree URI that is mapped —
/// strictly — onto a real path under the OS-reported shared-storage root.
/// Only the ExternalStorage provider's <c>primary:</c> volume is accepted:
/// SD cards, cloud providers, storage roots, and paths escaping the shared
/// root are all rejected.
/// MainActivity forwards OnActivityResult into <see cref="Complete"/>.
/// </summary>
public sealed class AndroidLibraryFolderPicker : IFolderPicker
{
    private const int TreeRequestCode = 7303;
    private const string PrimaryPrefix = "primary:";
    private const string ExternalStorageAuthority = "com.android.externalstorage.documents";

    private static TaskCompletionSource<global::Android.Net.Uri?>? _pending;

    /// <summary>All-files access only exists on Android 11 (API 30) and later.</summary>
    public bool IsSupported => OperatingSystem.IsAndroidVersionAtLeast(30);

    public async Task<string?> PickFolderAsync()
    {
        if (!IsSupported)
            return null;

        var activity = Platform.CurrentActivity
            ?? throw new InvalidOperationException("No foreground activity.");

        if (OperatingSystem.IsAndroidVersionAtLeast(30)
            && !global::Android.OS.Environment.IsExternalStorageManager)
        {
            try
            {
                activity.StartActivity(new Intent(Settings.ActionManageAppAllFilesAccessPermission)
                    .SetData(global::Android.Net.Uri.Parse("package:" + activity.PackageName)));
            }
            catch (ActivityNotFoundException)
            {
                activity.StartActivity(new Intent(Settings.ActionManageAllFilesAccessPermission));
            }
            return null;
        }

        var tcs = Begin();
        try
        {
            activity.StartActivityForResult(new Intent(Intent.ActionOpenDocumentTree), TreeRequestCode);
        }
        catch
        {
            _pending = null;
            throw;
        }

        var uri = await tcs.Task;
        return uri is null ? null : ResolveSharedPath(uri);
    }

    private static TaskCompletionSource<global::Android.Net.Uri?> Begin()
    {
        if (_pending is not null)
            throw new InvalidOperationException("A folder pick is already in progress.");
        return _pending = new TaskCompletionSource<global::Android.Net.Uri?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Called by MainActivity.OnActivityResult.</summary>
    public static void Complete(int requestCode, Result resultCode, Intent? data)
    {
        if (requestCode != TreeRequestCode)
            return;
        var pending = _pending;
        _pending = null;
        pending?.TrySetResult(resultCode == Result.Ok ? data?.Data : null);
    }

    /// <summary>
    /// Maps a document-tree URI to a canonical filesystem path, or null when
    /// the selection is not a folder inside the primary shared volume.
    /// </summary>
    private static string? ResolveSharedPath(global::Android.Net.Uri uri)
    {
        if (!string.Equals(uri.Authority, ExternalStorageAuthority, StringComparison.Ordinal))
            return null; // cloud / removable / app providers — never a filesystem path

        var docId = DocumentsContract.GetTreeDocumentId(uri); // e.g. "primary:Music/ChordDesk"
        if (docId is null || !docId.StartsWith(PrimaryPrefix, StringComparison.Ordinal))
            return null; // only the primary shared volume — SD cards use a volume UUID

        var relative = docId[PrimaryPrefix.Length..].Trim('/');
        if (relative.Length == 0)
            return null; // the whole shared root stays off-limits

        var first = relative.Split('/')[0];
        if (string.Equals(first, "Android", StringComparison.OrdinalIgnoreCase))
            return null; // other apps' protected dirs

        var shared = SharedStorageRoot();
        if (shared is null)
            return null;

        var full = Path.GetFullPath(
            Path.Combine(shared, relative.Replace('/', Path.DirectorySeparatorChar)));

        // Canonical containment: the resolved path must be a strict
        // descendant of the OS-reported shared root — no traversal escapes.
        var check = Path.GetRelativePath(shared, full);
        if (check == "."
            || Path.IsPathRooted(check)
            || check.Equals("..", StringComparison.Ordinal)
            || check.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || check.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
            return null;

        return full;
    }

    private static string? SharedStorageRoot()
    {
#pragma warning disable CA1422 // ExternalStorageDirectory — deprecated, but it is
        // the canonical shared-storage root this feature deliberately targets.
        var root = global::Android.OS.Environment.ExternalStorageDirectory?.AbsolutePath;
#pragma warning restore CA1422
        return string.IsNullOrEmpty(root) ? null : Path.GetFullPath(root);
    }
}
