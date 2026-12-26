namespace ChordDesk.Core.Library;

/// <summary>
/// Creates independent <see cref="ILibraryStorage"/> instances for a chosen
/// root — the runtime root switches, so storage is never a DI singleton.
/// </summary>
public interface ILibraryStorageFactory
{
    ILibraryStorage Create(string root);
}
