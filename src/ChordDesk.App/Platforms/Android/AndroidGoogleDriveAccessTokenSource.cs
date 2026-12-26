using Android.App;
using Android.Content;
using Android.Gms.Auth.Api.Identity;
using Android.Gms.Common.Apis;
using Android.Gms.Extensions;
using ChordDesk.Sync.GoogleDrive;
using ChordDesk.Sync.GoogleDrive.Authentication;

namespace ChordDesk.App.Platforms.Android;

/// <summary>
/// Android token source for the read-only Drive check: Google Play services'
/// <c>AuthorizationClient</c> (the Credential-Manager-era API — no WebView,
/// no client secret in the app) grants one access token for the
/// <c>drive.file</c> scope only. Identity comes from the package name +
/// signing SHA-1 registered in the Google Cloud project.
/// MainActivity forwards OnActivityResult into <see cref="Complete"/>.
/// </summary>
public sealed class AndroidGoogleDriveAccessTokenSource : IGoogleDriveAccessTokenSource
{
    // Each attempt takes the next code in the reserved rolling range — a
    // delayed result only ever matches a newer attempt if the range wraps a
    // full cycle, which the pending-slot guard and finally-clear prevent.
    private const int FirstRequestCode = 7400;
    private const int LastRequestCode = 7499;

    private static int _nextRequestCode = FirstRequestCode;
    private static (int Code, TaskCompletionSource<(Result ResultCode, Intent? Data)> Result)? Pending;

    public async Task<GoogleDriveAccessToken> GetAccessTokenAsync(CancellationToken cancellationToken = default) =>
        (await MainThread.InvokeOnMainThreadAsync(
            () => GetGrantOnMainThreadAsync(false, cancellationToken))).Token;

    /// <summary>Interactive OnePicker folder selection: the same Play
    /// services authorization with the picker resource parameters — a
    /// folder grant and an access token arrive together.</summary>
    public async Task<GoogleDriveFolderGrant> PickFolderAsync(CancellationToken cancellationToken = default)
    {
        var grant = await MainThread.InvokeOnMainThreadAsync(
            () => GetGrantOnMainThreadAsync(true, cancellationToken));
        if (grant.FolderId is null || grant.FolderId.Length > 256
            || grant.FolderId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            throw new DriveConnectionSetupException(
                "Google did not return a folder. Select one in Google Picker.");
        return new GoogleDriveFolderGrant(grant.Token, grant.FolderId);
    }

    private static async Task<(GoogleDriveAccessToken Token, string? FolderId)> GetGrantOnMainThreadAsync(
        bool pickFolder, CancellationToken cancellationToken)
    {
        var activity = Platform.CurrentActivity
            ?? throw new DriveConnectionSetupException("No foreground activity is available for Google sign-in.");

        AuthorizationResult? result;
        var client = Identity.GetAuthorizationClient(activity);
        try
        {
            using var scope = new Scope(DriveDefaults.FileScope);
            using var builder = AuthorizationRequest.InvokeBuilder()
                .SetRequestedScopes(new List<Scope> { scope });
            if (pickFolder)
            {
                builder
                    .SetOptOutIncludingGrantedScopes(true)
                    .SetPrompt(AuthorizationRequest.Prompt.Consent)
                    .AddResourceParameter(AuthorizationRequest.ResourceParameter.PickerOauthTrigger, "true")
                    .AddResourceParameter(AuthorizationRequest.ResourceParameter.PickerAllowFolderSelection, "true")
                    .AddResourceParameter(AuthorizationRequest.ResourceParameter.PickerMimetypes, "application/vnd.google-apps.folder");
            }
            using var request = builder.Build();
            result = await client.Authorize(request)
                .AsAsync<AuthorizationResult>()
                .WaitAsync(cancellationToken);
        }
        catch (ApiException ex)
        {
            throw PlayServicesFailure("during the authorization request", ex.StatusCode);
        }
        catch (Java.Lang.Exception)
        {
            throw PlayServicesFailure("during the authorization request");
        }

        if (result?.HasResolution == true)
        {
            var resolution = result.PendingIntent
                ?? throw PlayServicesFailure("while resolving the sign-in prompt");
            if (Pending is not null)
                throw new DriveConnectionSetupException("A Google sign-in prompt is already open.");
            var code = NextRequestCode();
            var pending = new TaskCompletionSource<(Result ResultCode, Intent? Data)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            Pending = (code, pending);
            try
            {
                activity.StartIntentSenderForResult(resolution.IntentSender, code, null, 0, 0, 0);
                var (resultCode, data) = await pending.Task.WaitAsync(cancellationToken);
                if (data is null)
                    throw new DriveConnectionSetupException(
                        $"Google returned no consent details after account selection (Android result: {(int)resultCode}). If you did not cancel, check Google Play services and the OAuth test-user setup.");
                // Parse first so an error Intent still surfaces its status —
                // a token is only ever used from a completed (OK) result.
                result = client.GetAuthorizationResultFromIntent(data);
                if (resultCode != Result.Ok)
                    throw new DriveConnectionSetupException(
                        $"Google did not complete consent (Android result: {(int)resultCode}). Nothing was authorized.");
            }
            catch (ApiException ex)
            {
                throw PlayServicesFailure("while reading the consent result", ex.StatusCode);
            }
            catch (Java.Lang.Exception)
            {
                throw PlayServicesFailure("while reading the consent result");
            }
            finally
            {
                // Late results land on the rolling code and complete nothing —
                // clear only if this attempt still owns the pending slot.
                if (Pending is { } current && ReferenceEquals(current.Result, pending))
                    Pending = null;
            }
        }

        var token = result?.AccessToken;
        if (string.IsNullOrWhiteSpace(token))
            throw new DriveConnectionSetupException("Google returned no Drive access token after the consent step.");
        // The picked id travels in the token response params — the MIME
        // filter is a hint (Recent can surface non-folders), so the folder
        // is only trusted after the provider confirms the type.
        var folderId = result?.TokenResponseParams?.GetString("picked_file_ids");
        return (new GoogleDriveAccessToken(token, null), folderId);
    }

    private static int NextRequestCode()
    {
        var code = _nextRequestCode;
        _nextRequestCode = code == LastRequestCode ? FirstRequestCode : code + 1;
        return code;
    }

    private static DriveConnectionSetupException PlayServicesFailure(string stage, int? statusCode = null) =>
        new($"Google Play services failed {stage}"
            + (statusCode is { } code ? $" (status {code})" : string.Empty)
            + ". Update Google Play services on the device and confirm this APK's package name and signing SHA-1 fingerprint are registered in the Google Cloud project's Android OAuth client.");

    /// <summary>Called by MainActivity.OnActivityResult.</summary>
    public static void Complete(int requestCode, Result resultCode, Intent? data)
    {
        if (requestCode < FirstRequestCode || requestCode > LastRequestCode)
            return;
        if (Pending is not { } pending || pending.Code != requestCode)
            return;
        Pending = null;
        pending.Result.TrySetResult((resultCode, data));
    }
}
