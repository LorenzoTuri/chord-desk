using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChordDesk.Sync.GoogleDrive;
using ChordDesk.Sync.GoogleDrive.Authentication;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Requests;
using Google.Apis.Util;

namespace ChordDesk.App.Platforms.Windows;

/// <summary>
/// Windows token source for the read-only Drive check: the browser consent
/// round-trips through the project's public OAuth broker (a fixed Cloudflare
/// Worker), which performs the confidential token exchange; the signed ticket
/// it hands back over the loopback redirect is redeemed for a short-lived
/// access token here. No client secret or config file lives in the build and
/// nothing is persisted — the token exists only for this diagnostic call.
/// </summary>
public sealed class WindowsGoogleDriveAccessTokenSource : IGoogleDriveAccessTokenSource
{
    private static readonly Uri BrokerOrigin = new("https://chorddesk.lorenzoturi1994.workers.dev/");
    private static readonly HttpClient ExchangeClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(20),
    };
    private const int MaxTicketLength = 8192;
    private const int MaxTokenResponseBytes = 16 * 1024;

    public async Task<GoogleDriveAccessToken> GetAccessTokenAsync(CancellationToken cancellationToken = default)
        => (await GetGrantAsync(false, cancellationToken)).Token;

    /// <summary>Interactive OnePicker folder selection: the same broker
    /// round-trip with <c>picker=folder</c>, after which the signed ticket
    /// carries the provider-verified folder id. Anything missing or
    /// malformed means the user never confirmed a folder.</summary>
    public async Task<GoogleDriveFolderGrant> PickFolderAsync(CancellationToken cancellationToken = default)
    {
        var grant = await GetGrantAsync(true, cancellationToken);
        if (grant.FolderId is null || grant.FolderId.Length > 256
            || grant.FolderId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            throw new DriveConnectionSetupException(
                "Google did not return a folder. Select one in Google Picker. If no picker opened, check that the latest Cloudflare Worker is deployed.");
        return new GoogleDriveFolderGrant(grant.Token, grant.FolderId);
    }

    private async Task<(GoogleDriveAccessToken Token, string? FolderId)> GetGrantAsync(
        bool pickFolder, CancellationToken cancellationToken)
    {
        var receiver = new LocalServerCodeReceiver(
            "<html><body>Return to ChordDesk to check the connection result.</body></html>",
            LocalServerCodeReceiver.CallbackUriChooserStrategy.ForceLoopbackIp);
        var port = new Uri(receiver.RedirectUri).Port;
        var state = Base64Url(RandomNumberGenerator.GetBytes(32));
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

        // The broker authorizes its own Web application client; the desktop
        // sends only the loopback port, CSRF state, and PKCE challenge.
        var request = new BrokerAuthorizationRequest(new Uri(BrokerOrigin, "oauth/start"))
        {
            Port = port.ToString(CultureInfo.InvariantCulture),
            State = state,
            Challenge = challenge,
            Picker = pickFolder ? "folder" : null,
        };
        var result = await receiver.ReceiveCodeAsync(request, cancellationToken);

        if (!string.Equals(result.State, state, StringComparison.Ordinal))
            throw new DriveConnectionSetupException("The Google sign-in response could not be verified.");
        if (result.Error == "access_denied")
            throw new DriveConnectionSetupException("Google Drive access was not granted.");
        if (!string.IsNullOrEmpty(result.Error))
            throw new DriveConnectionSetupException("The Google sign-in did not complete. Try again; if it persists, review the Google Cloud project setup.");
        var ticket = result.Code;
        if (string.IsNullOrWhiteSpace(ticket) || ticket.Length > MaxTicketLength)
            throw new DriveConnectionSetupException("The Google sign-in did not return a usable response. Try again.");

        BrokerToken? token;
        using (var exchangeRequest = new HttpRequestMessage(HttpMethod.Post, new Uri(BrokerOrigin, "oauth/exchange"))
        {
            Content = JsonContent.Create(new { ticket, verifier }),
        })
        using (var response = await ExchangeClient.SendAsync(exchangeRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
        {
            if (!response.IsSuccessStatusCode)
                throw await ExchangeFailureAsync(response, cancellationToken);
            await response.Content.LoadIntoBufferAsync(MaxTokenResponseBytes, cancellationToken);
            try
            {
                token = await response.Content.ReadFromJsonAsync<BrokerToken>(cancellationToken);
            }
            catch (JsonException)
            {
                token = null;
            }
        }

        if (token is null
            || !string.Equals(token.TokenType, "Bearer", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(token.AccessToken)
            || token.AccessToken.Length > 4096
            || token.ExpiresIn <= 0)
        {
            throw new DriveConnectionSetupException(
                "ChordDesk's sign-in service returned an unusable token response. Try again; if it persists, report the error to the maintainer.");
        }
        return (new GoogleDriveAccessToken(token.AccessToken, TimeSpan.FromSeconds(token.ExpiresIn)),
            token.FolderId);
    }

    /// <summary>
    /// Maps the broker's symbolic error marker to authored guidance. Only
    /// allowlisted codes are echoed — including <c>exchange_failed</c> from an
    /// older Worker, which gets its own deploy-latest hint — while unknown or
    /// unreadable markers fall back to generic advice. Provider text never
    /// reaches the status line.
    /// </summary>
    private static async Task<DriveConnectionSetupException> ExchangeFailureAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var marker = await ReadBrokerErrorAsync(response, cancellationToken);
        var (code, guidance) = marker switch
        {
            "google_invalid_client" => (marker,
                "Check that the Worker's client ID and secret are from the same Google Web application OAuth client."),
            "google_unauthorized_client" or "google_redirect_uri_mismatch" => (marker,
                "Verify the Worker's callback URI matches the exact address registered on the Google Web application OAuth client."),
            "google_invalid_grant" or "ticket_invalid" => (marker,
                "Select Connect and check access again for a fresh consent — do not reuse the previous browser address."),
            "verifier_mismatch" => (marker,
                "Start a fresh check from the same ChordDesk window."),
            "google_scope_missing" => (marker,
                "Consent to Google Drive access and retry."),
            "origin_mismatch" => (marker,
                "Check that the Worker's public origin setting matches its deployed address exactly."),
            "unavailable" => (marker,
                "Check that the Worker's OAuth settings are configured, then retry."),
            "google_unreachable" => (marker,
                "The Worker could not reach Google's token service. Try again shortly."),
            "google_invalid_request" or "google_rejected" => (marker,
                "Google rejected the token exchange. Check the Worker's Google OAuth settings."),
            "google_token_invalid" => (marker,
                "Google returned an incomplete token response. Try again; report this code if it persists."),
            "bad_request" => (marker,
                "The Worker could not read the exchange request. Use the latest Windows build and Worker."),
            "exchange_failed" => (marker,
                "The Worker returned the older generic exchange error. Deploy the latest Worker to get a more specific code."),
            _ => ("unknown_error",
                "Check that the latest Worker has been deployed, then retry."),
        };
        return new DriveConnectionSetupException(
            $"Google Drive sign-in failed (HTTP {(int)response.StatusCode}, {code}). {guidance}");
    }

    /// <summary>Bounded, typed read of the broker's sanitized marker; anything
    /// unexpected yields null and the generic guidance — never raw text.</summary>
    private static async Task<string?> ReadBrokerErrorAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!string.Equals(response.Content.Headers.ContentType?.MediaType,
                "application/json", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            await response.Content.LoadIntoBufferAsync(MaxTokenResponseBytes, cancellationToken);
            var error = await response.Content.ReadFromJsonAsync<BrokerError>(cancellationToken);
            return error?.Error;
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    private static string Base64Url(byte[] value)
        => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>The broker's projected token payload — the only fields it returns.</summary>
    private sealed record BrokerToken(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("token_type")] string TokenType,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("folder_id")] string? FolderId);

    /// <summary>The broker's sanitized error body: a single symbolic marker.</summary>
    private sealed record BrokerError([property: JsonPropertyName("error")] string? Error);

    /// <summary>
    /// /oauth/start takes port/state/challenge as query parameters; the SDK's
    /// parameter serialization emits any [RequestParameter] properties alongside
    /// the inherited <see cref="AuthorizationCodeRequestUrl.State"/>. ClientId and
    /// RedirectUri are deliberately left unset — the broker owns both.
    /// </summary>
    private sealed class BrokerAuthorizationRequest(Uri uri) : AuthorizationCodeRequestUrl(uri)
    {
        [RequestParameter("port", RequestParameterType.Query)]
        public required string Port { get; init; }

        [RequestParameter("challenge", RequestParameterType.Query)]
        public required string Challenge { get; init; }

        /// <summary><c>picker=folder</c> switches the broker into OnePicker
        /// folder selection; null leaves the property out of the query.</summary>
        [RequestParameter("picker", RequestParameterType.Query)]
        public string? Picker { get; init; }
    }
}
