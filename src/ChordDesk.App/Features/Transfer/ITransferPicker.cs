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
}
