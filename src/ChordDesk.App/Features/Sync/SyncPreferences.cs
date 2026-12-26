using System.Security.Cryptography;
using System.Text;
using Microsoft.Maui.Storage;

namespace ChordDesk.App.Features.Sync;

/// <summary>The sync provider the user picked — nothing runs until one is
/// chosen explicitly.</summary>
public enum SyncProvider
{
    Off,
    SharedFolder,
    GoogleDrive,
}

/// <summary>
/// Persisted sync choices: the active provider (Off until the user picks
/// one) and, for the shared-folder provider, the chosen location — stored
/// per library root so each library keeps its own exchange folder. The
/// Google account/folder binding preferences live in the Drive view and
/// are not touched here.
/// </summary>
public sealed class SyncPreferences(IPreferences preferences)
{
    public const string ProviderPreferenceKey = "ChordDesk.Sync.Provider";

    private const string FolderPrefix = "ChordDesk.Sync.SharedFolder.";
    private const string ProviderOff = "off";
    private const string ProviderFile = "file";
    private const string ProviderDrive = "google-drive";

    private readonly IPreferences _preferences = preferences;

    public SyncProvider Provider
    {
        get => _preferences.Get(ProviderPreferenceKey, ProviderOff) switch
        {
            ProviderFile => SyncProvider.SharedFolder,
            ProviderDrive => SyncProvider.GoogleDrive,
            _ => SyncProvider.Off, // anything unknown reads as Off
        };
        set => _preferences.Set(ProviderPreferenceKey, value switch
        {
            SyncProvider.SharedFolder => ProviderFile,
            SyncProvider.GoogleDrive => ProviderDrive,
            _ => ProviderOff,
        });
    }

    /// <summary>The stored shared-folder parent for one library root.</summary>
    public string? GetFolder(string root)
    {
        if (string.IsNullOrWhiteSpace(root))
            return null;
        var parent = _preferences.Get(FolderKey(root), string.Empty);
        return string.IsNullOrWhiteSpace(parent) ? null : parent;
    }

    /// <summary>Stores the shared-folder parent for one library root —
    /// callers pass a picker-normalized path; the key carries the canonical
    /// root.</summary>
    public void SetFolder(string root, string parent)
    {
        if (string.IsNullOrWhiteSpace(root))
            return;
        _preferences.Set(FolderKey(root), parent);
    }

    /// <summary>One preference key per canonical root — the same scoping
    /// the Drive folder binding uses: Windows paths are case-insensitive,
    /// elsewhere they compare exactly.</summary>
    private static string FolderKey(string root)
    {
        var canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (OperatingSystem.IsWindows())
            canonical = canonical.ToUpperInvariant();
        return FolderPrefix + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }
}
