namespace ChordDesk.Sync.GoogleDrive;

/// <summary>Approved Drive sync constants — shared by the auth and sync code.</summary>
public static class DriveDefaults
{
    /// <summary>Per-file access rather than access to the entire Drive.</summary>
    public const string FileScope = "https://www.googleapis.com/auth/drive.file";

    /// <summary>Display name of the app-created root folder; binding is by folder ID, never by name.</summary>
    internal const string FolderName = "ChordDesk";

    /// <summary>Largest archive the provider client will ever send — a
    /// vendor-side cap, checked before any byte is read for upload.</summary>
    public const int MaxArchiveBytes = 5_000_000;
}
