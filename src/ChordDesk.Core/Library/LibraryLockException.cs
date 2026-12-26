namespace ChordDesk.Core.Library;

/// <summary>
/// Another app instance already holds the library lock, or the lock file
/// could not be acquired.
/// </summary>
public sealed class LibraryLockException : IOException
{
    public LibraryLockException(string message) : base(message)
    {
    }

    public LibraryLockException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
