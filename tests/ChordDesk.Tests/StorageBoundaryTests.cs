using ChordDesk.Core.Library;
using ChordDesk.Core.Songs;
using ChordDesk.Storage.FileSystem;
using Microsoft.Extensions.DependencyInjection;

namespace ChordDesk.Tests;

/// <summary>
/// The Android app-private boundary: the bootstrap passes
/// <c>FileSystem.AppDataDirectory</c> so reparse checks stop at that dir
/// instead of walking ancestors to the filesystem root — Android's path to
/// it can legitimately cross a system-managed symlink (/data/user/0).
/// </summary>
public class StorageBoundaryTests : IDisposable
{
    private readonly string _base;
    private readonly string _boundary;
    private readonly ServiceProvider _provider;

    public StorageBoundaryTests()
    {
        _base = Path.Combine(Path.GetTempPath(), "cd-boundary-" + Guid.NewGuid().ToString("N"));
        _boundary = Path.Combine(_base, "appdata");
        Directory.CreateDirectory(_boundary);
        _provider = new ServiceCollection().AddFileLibraryStorage(_boundary).BuildServiceProvider();
    }

    public void Dispose()
    {
        _provider.Dispose();
        try
        {
            if (Directory.Exists(_base))
                Directory.Delete(_base, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private ILibraryStorageFactory Factory() => _provider.GetRequiredService<ILibraryStorageFactory>();

    private static SongDocument NewDoc(string title) =>
        ChordProCodec.Parse($"{{title: {title}}}\n\nBody\n", "generated.cho");

    [Fact]
    public void Root_outside_the_boundary_fails_before_any_io()
    {
        var outside = Path.Combine(_base, "elsewhere", "Data");

        Assert.Throws<InvalidOperationException>(() => Factory().Create(outside));

        Assert.False(Directory.Exists(outside));
    }

    [Fact]
    public void The_boundary_itself_is_rejected_as_root()
    {
        // root == boundary would put its lock/staging siblings ABOVE the line
        Assert.Throws<InvalidOperationException>(() => Factory().Create(_boundary));
    }

    [Fact]
    public async Task Library_inside_the_boundary_opens_and_round_trips_through_staging()
    {
        var root = Path.Combine(_boundary, "Data");
        using var repo = Factory().Create(root);
        repo.Initialize();

        Assert.True(Directory.Exists(Path.Combine(root, "Songs")));
        Assert.True(File.Exists(root + ".lock")); // lock sibling lives inside the boundary
        var saved = await repo.SaveSongAsync(NewDoc("Bounded"), null);

        using var archive = new MemoryStream();
        await repo.ExportArchiveAsync(archive);
        archive.Position = 0;

        // staging is a nested sibling inside the boundary and inherits it
        using IPreparedLibraryRestore prepared = await repo.PrepareRestoreAsync(archive);
        Assert.Equal(1, prepared.SongCount);
        await repo.ApplyRestoreAsync(prepared);

        var snapshot = await repo.ScanAsync();
        var song = Assert.Single(snapshot.Songs);
        Assert.Equal(saved.Document.Id, song.Id);
    }

    [Fact]
    public void Symlinked_ancestor_above_the_boundary_is_accepted()
    {
        // e.g. Android's /data/user/0: a system symlink ABOVE the app-private
        // dir must not fail the library — the walk stops at the boundary.
        // Boundary here is a REAL subdir reached through the symlinked parent.
        var real = Path.Combine(_base, "real-appdata");
        var link = Path.Combine(_base, "link-appdata");
        Directory.CreateDirectory(real);
        try
        {
            Directory.CreateSymbolicLink(link, real);
        }
        catch (Exception)
        {
            return; // cannot create links without privilege on this machine
        }

        var boundary = Path.Combine(link, "appdata");
        Directory.CreateDirectory(boundary);
        using var provider = new ServiceCollection().AddFileLibraryStorage(boundary).BuildServiceProvider();
        var root = Path.Combine(boundary, "Data");
        using var repo = provider.GetRequiredService<ILibraryStorageFactory>().Create(root);
        repo.Initialize(); // the symlink sits above the boundary — never checked

        Assert.True(Directory.Exists(Path.Combine(real, "appdata", "Data", "Songs")));
    }

    [Fact]
    public void Symlink_at_the_boundary_is_rejected()
    {
        var real = Path.Combine(_base, "real-appdata2");
        var link = Path.Combine(_base, "link-appdata2");
        Directory.CreateDirectory(real);
        try
        {
            Directory.CreateSymbolicLink(link, real);
        }
        catch (Exception)
        {
            return; // cannot create links without privilege on this machine
        }

        using var provider = new ServiceCollection().AddFileLibraryStorage(link).BuildServiceProvider();
        var repo = provider.GetRequiredService<ILibraryStorageFactory>().Create(Path.Combine(link, "Data"));

        // the boundary itself is a symlink — the inclusive check must catch it
        Assert.Throws<InvalidOperationException>(repo.Initialize);
        repo.Dispose();
    }

    [Fact]
    public void Multiple_boundaries_accept_descendants_of_either_and_reject_the_rest()
    {
        var shared = Path.Combine(_base, "shared");
        Directory.CreateDirectory(shared);
        using var provider = new ServiceCollection()
            .AddFileLibraryStorageForBoundaries(new[] { _boundary, shared })
            .BuildServiceProvider();
        var factory = provider.GetRequiredService<ILibraryStorageFactory>();

        using var appPrivate = factory.Create(Path.Combine(_boundary, "Data"));
        appPrivate.Initialize();
        using var sharedRoot = factory.Create(Path.Combine(shared, "ChordDesk"));
        sharedRoot.Initialize();

        Assert.True(Directory.Exists(Path.Combine(_boundary, "Data", "Songs")));
        Assert.True(Directory.Exists(Path.Combine(shared, "ChordDesk", "Songs")));

        // escaping every boundary still fails before any IO
        Assert.Throws<InvalidOperationException>(
            () => factory.Create(Path.Combine(_base, "outside", "Data")));
        // a boundary itself is still not a legal root
        Assert.Throws<InvalidOperationException>(() => factory.Create(shared));
    }

    [Fact]
    public void Symlink_inside_the_boundary_is_rejected()
    {
        var real = Path.Combine(_base, "elsewhere-target");
        Directory.CreateDirectory(real);
        var link = Path.Combine(_boundary, "linked-data");
        try
        {
            Directory.CreateSymbolicLink(link, real);
        }
        catch (Exception)
        {
            return; // cannot create links without privilege on this machine
        }

        using var repo = Factory().Create(link);
        Assert.Throws<InvalidOperationException>(repo.Initialize);
    }
}
