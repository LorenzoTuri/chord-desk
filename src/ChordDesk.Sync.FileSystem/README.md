# ChordDesk.Sync.FileSystem

Offline, add-only exchange with a managed `ChordDesk Sync` folder.
Register `AddFileSystemSync()` and pass the active `ILibraryStorage` to preview
and apply. The provider supports `FileLibraryRepository` and shares its
locking, path checks, and portable file rules without using ZIP archives.
