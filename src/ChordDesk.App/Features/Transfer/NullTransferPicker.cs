namespace ChordDesk.App.Features.Transfer;

public sealed class NullTransferPicker : ITransferPicker
{
    public bool IsSupported => false;

    public Task<Stream?> OpenArchiveAsync() => Task.FromResult<Stream?>(null);

    public Task<bool> SaveArchiveAsync(string suggestedName, Stream content) => Task.FromResult(false);
}
