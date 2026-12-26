using ChordDesk.Core.Library;
using ChordDesk.Storage.FileSystem.Repositories;

namespace ChordDesk.Storage.FileSystem;

/// <summary>Creates <see cref="FileLibraryRepository"/>-backed storage per root.
/// The optional boundaries are OS-provided directories (Android app-private and
/// shared external-storage roots), never user input — the root must sit inside
/// one and reparse checks stop there instead of walking to fs root.</summary>
internal sealed class FileLibraryStorageFactory(IReadOnlyList<string>? boundaries) : ILibraryStorageFactory
{
    public ILibraryStorage Create(string root) => new FileLibraryRepository(root, boundaries);
}
