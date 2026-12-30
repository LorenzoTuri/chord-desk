namespace ChordDesk.App.Features.Transfer;

/// <summary>
/// Native file-transfer picker: opens a library archive for reading and
/// saves one to a user-chosen location. Windows uses StorageFile pickers;
/// Android uses ACTION_OPEN_DOCUMENT / ACTION_CREATE_DOCUMENT streams — no
/// broad storage permission either way.
/// </summary>
public interface ITransferPicker
{
    bool IsSupported { get; }

    /// <summary>Pick an archive to restore from; null when cancelled.</summary>
    Task<Stream?> OpenArchiveAsync();

    /// <summary>Pick a destination and write the archive; false on cancel or failure.</summary>
    Task<bool> SaveArchiveAsync(string suggestedName, Stream content);

    /// <summary>Pick a destination for any single file — a score source
    /// export, not just archives. Default: unsupported.</summary>
    Task<bool> SaveFileAsync(string suggestedName, string fileTypeLabel,
        string extension, string mimeType, Stream content) =>
        Task.FromResult(false);
}
