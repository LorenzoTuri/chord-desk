namespace ChordDesk.Sync.GoogleDrive.Authentication;

/// <summary>
/// The platform Drive sign-in is not configured — the exception message is
/// authored guidance safe to show verbatim (paths and prerequisites only,
/// never credential values).
/// </summary>
public sealed class DriveConnectionSetupException : Exception
{
    public DriveConnectionSetupException(string message) : base(message) { }

    public DriveConnectionSetupException(string message, Exception innerException) : base(message, innerException) { }
}
