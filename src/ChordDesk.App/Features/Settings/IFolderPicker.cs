namespace ChordDesk.App.Features.Settings;

/// <summary>Native folder selection for the library root.</summary>
public interface IFolderPicker
{
    bool IsSupported { get; }

    Task<string?> PickFolderAsync();
}

public sealed class NullFolderPicker : IFolderPicker
{
    public bool IsSupported => false;

    public Task<string?> PickFolderAsync() => Task.FromResult<string?>(null);
}
