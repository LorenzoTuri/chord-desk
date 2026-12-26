namespace ChordDesk.Sync.GoogleDrive.Authentication;

/// <summary>
/// A granted access token plus its provider-reported lifetime when known.
/// A plain class rather than a record so the token value can never appear in
/// a generated <see cref="object.ToString"/>.
/// </summary>
public sealed class GoogleDriveAccessToken(string value, TimeSpan? lifetime)
{
    public string Value { get; } = value;
    public TimeSpan? Lifetime { get; } = lifetime;
}

/// <summary>
/// A granted access token paired with a provider-verified folder selection —
/// produced only by an interactive picker flow, never by silent auth.
/// </summary>
public sealed record GoogleDriveFolderGrant(GoogleDriveAccessToken Token, string FolderId);

/// <summary>
/// Supplies Google OAuth access tokens on demand. Implementations own sign-in
/// state and secure storage entirely — tokens exist only for the lifetime of
/// one provider call and never cross into Core.
/// </summary>
public interface IGoogleDriveAccessTokenSource
{
    /// <summary>A usable access token — refreshed or re-prompted as the
    /// platform implementation requires.</summary>
    Task<GoogleDriveAccessToken> GetAccessTokenAsync(CancellationToken cancellationToken = default);

    /// <summary>An interactive folder pick: the user selects a Drive folder
    /// and grants access to it in one flow. Platforms without a picker flow
    /// report it unsupported rather than faking a choice.</summary>
    Task<GoogleDriveFolderGrant> PickFolderAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Google Picker is not available on this platform.");
}
