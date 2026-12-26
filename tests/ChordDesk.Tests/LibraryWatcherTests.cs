using ChordDesk.Core.Library;
using ChordDesk.Storage.FileSystem.Monitoring;

namespace ChordDesk.Tests;

public class LibraryWatcherTests
{
    [Fact]
    public async Task RequestRefresh_publishes_a_fresh_snapshot()
    {
        using var lib = new TempLibrary();
        lib.WriteSong("a.cho", "{title: Alpha}\n\nx\n");
        using var watcher = new LibraryWatcher(lib.Repo, TimeSpan.FromMilliseconds(30));
        var published = new TaskCompletionSource<LibrarySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.SnapshotPublished += s => published.TrySetResult(s);

        watcher.Start();
        watcher.RequestRefresh();

        var snapshot = await published.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains(snapshot.Songs, s => s.Title == "Alpha");
    }

    [Fact]
    public async Task File_events_and_manual_refresh_coalesce_into_snapshots()
    {
        using var lib = new TempLibrary();
        using var watcher = new LibraryWatcher(lib.Repo, TimeSpan.FromMilliseconds(50));
        var gate = new object();
        var seen = new List<LibrarySnapshot>();
        var allArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.SnapshotPublished += s =>
        {
            lock (gate)
            {
                seen.Add(s);
                if (s.Songs.Count >= 3)
                    allArrived.TrySetResult();
            }
        };

        watcher.Start();
        for (var i = 0; i < 3; i++)
            lib.WriteSong($"s{i}.cho", $"{{title: S{i}}}\n\nx\n");
        watcher.RequestRefresh(); // exercises the same seam events/overflow use

        await allArrived.Task.WaitAsync(TimeSpan.FromSeconds(10));

        lock (gate)
        {
            // rapid writes inside the debounce window collapse to a handful of scans
            Assert.InRange(seen.Count, 1, 4);
            var last = seen[^1];
            Assert.Equal(3, last.Songs.Count);
            Assert.Equal(new[] { "S0", "S1", "S2" }, last.Songs.Select(s => s.Title));
        }
    }

    [Fact]
    public async Task Rebind_keeps_refreshing_after_watcher_rebuild()
    {
        using var lib = new TempLibrary();
        using var watcher = new LibraryWatcher(lib.Repo, TimeSpan.FromMilliseconds(30));
        watcher.Start();
        watcher.Rebind(); // simulates the post-archive-swap rebuild

        var published = new TaskCompletionSource<LibrarySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.SnapshotPublished += s => published.TrySetResult(s);
        watcher.RequestRefresh();

        var snapshot = await published.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(snapshot);
    }
}
