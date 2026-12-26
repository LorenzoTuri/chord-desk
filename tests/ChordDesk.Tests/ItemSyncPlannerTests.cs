using ChordDesk.Core.Sync;

namespace ChordDesk.Tests;

/// <summary>
/// The pure per-item planner: every scenario feeds a complete local state,
/// baseline and remote-head inventory plus a fixed trusted-time cutoff — no
/// IO, no real clock.
/// </summary>
public class ItemSyncPlannerTests
{
    private static readonly DateTimeOffset Cutoff = At(60);
    private static readonly LocalItem Missing = new(LocalItemState.Missing);

    private static DateTimeOffset At(int minutes) =>
        new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(minutes);

    private static ItemVersion V(string? value, int minutes) => new(value, At(minutes));

    private static ItemBaseline Baseline(string? localFingerprint, string remoteFingerprint, int remoteMinutes) =>
        new(localFingerprint, V(remoteFingerprint, remoteMinutes));

    private static LocalItem Present(ItemVersion version) => new(LocalItemState.Present, version);
    private static LocalItem Deleted(ItemVersion tombstone) => new(LocalItemState.ExplicitlyDeleted, tombstone);

    // (1) both sides moved past the baseline: the newer instant wins, with
    // the exact winner reported for the caller's conflict summary
    [Fact]
    public void Two_sided_conflict_resolves_to_the_newer_side()
    {
        var baseline = Baseline("base", "base", 1);

        var upload = ItemSyncPlanner.Plan(
            Present(V("local", 20)), baseline, new[] { V("drive", 10) }, Cutoff);
        Assert.Equal(SyncAction.Upload, upload.Action);
        Assert.Equal(SyncIssue.ConflictResolved, upload.Issue);
        Assert.Equal(SyncSide.Local, upload.WinnerSide);
        Assert.Equal("local", upload.Winner!.Fingerprint);
        Assert.Equal(At(20), upload.Winner.ChangedAtUtc);

        var download = ItemSyncPlanner.Plan(
            Present(V("local", 10)), baseline, new[] { V("drive", 20) }, Cutoff);
        Assert.Equal(SyncAction.Download, download.Action);
        Assert.Equal(SyncIssue.ConflictResolved, download.Issue);
        Assert.Equal(SyncSide.Remote, download.WinnerSide);
        Assert.Equal("drive", download.Winner!.Fingerprint);
        Assert.Equal(At(20), download.Winner.ChangedAtUtc);
    }

    // (2) different offsets can name the same UTC instant — distinct
    // contents tied on the clock cannot be ordered honestly
    [Fact]
    public void Same_instant_in_different_offsets_cannot_pick_a_winner()
    {
        var local = new ItemVersion("local", new DateTimeOffset(2026, 1, 1, 2, 20, 0, TimeSpan.FromHours(2)));
        var remote = new ItemVersion("drive", new DateTimeOffset(2026, 1, 1, 0, 20, 0, TimeSpan.Zero));
        Assert.Equal(local.ChangedAtUtc, remote.ChangedAtUtc); // same instant

        var decision = ItemSyncPlanner.Plan(
            Present(local), Baseline("base", "base", 1), new[] { remote }, Cutoff);

        Assert.Equal(SyncAction.Skip, decision.Action);
        Assert.Equal(SyncIssue.EqualTimestamps, decision.Issue);
    }

    // (3) any competing version without a trusted instant blocks resolution
    [Theory]
    [InlineData(0)] // no timestamp at all
    [InlineData(1)] // sentinel minimum instant
    [InlineData(2)] // later than the caller's cutoff
    public void Conflict_with_an_untrusted_timestamp_skips(int variant)
    {
        var drive = variant switch
        {
            0 => new ItemVersion("drive", null),
            1 => new ItemVersion("drive", DateTimeOffset.MinValue),
            _ => V("drive", 120),
        };
        var decision = ItemSyncPlanner.Plan(
            Present(V("local", 20)), Baseline("base", "base", 1), new[] { drive }, Cutoff);

        Assert.Equal(SyncAction.Skip, decision.Action);
        Assert.Equal(SyncIssue.UnreliableTimestamp, decision.Issue);
    }

    // (4) one-sided edits never conflict — clock age is irrelevant when the
    // remote side still matches its baseline
    [Fact]
    public void One_sided_local_edit_uploads_regardless_of_older_clock()
    {
        var decision = ItemSyncPlanner.Plan(
            Present(V("local", 10)), Baseline("base", "base", 20), new[] { V("base", 20) }, Cutoff);

        Assert.Equal(SyncAction.Upload, decision.Action);
        Assert.Equal(SyncIssue.None, decision.Issue);
        Assert.Equal(SyncSide.Local, decision.WinnerSide);
    }

    // (5) an explicit tombstone propagates quietly against an unchanged
    // remote, and wins/loses a real conflict by its deletion instant
    [Fact]
    public void Deletion_against_unchanged_remote_uploads_without_conflict()
    {
        var decision = ItemSyncPlanner.Plan(
            Deleted(V(null, 30)), Baseline("base", "base", 20), new[] { V("base", 20) }, Cutoff);

        Assert.Equal(SyncAction.Upload, decision.Action);
        Assert.Equal(SyncIssue.None, decision.Issue);
        Assert.Equal(SyncSide.Local, decision.WinnerSide);
        Assert.True(decision.Winner!.IsDeletion);
    }

    [Theory]
    [InlineData(25, true)]  // remote amended before the deletion — tombstone wins
    [InlineData(40, false)] // remote amended after it — live version wins
    public void Deletion_conflicting_with_a_remote_edit_picks_the_newest(int driveMinutes, bool deletionWins)
    {
        var decision = ItemSyncPlanner.Plan(
            Deleted(V(null, 30)), Baseline("base", "base", 20), new[] { V("drive", driveMinutes) }, Cutoff);

        Assert.Equal(deletionWins ? SyncAction.Upload : SyncAction.Download, decision.Action);
        Assert.Equal(SyncIssue.ConflictResolved, decision.Issue);
        Assert.Equal(deletionWins ? SyncSide.Local : SyncSide.Remote, decision.WinnerSide);
        Assert.Equal(deletionWins, decision.Winner!.IsDeletion);
    }

    // (6) guard rails and brand-new items
    [Fact]
    public void Locally_missing_item_with_a_live_baseline_waits_for_confirmation()
    {
        var decision = ItemSyncPlanner.Plan(
            Missing, Baseline("base", "base", 20), new[] { V("base", 20) }, Cutoff);

        Assert.Equal(SyncAction.Skip, decision.Action);
        Assert.Equal(SyncIssue.UnconfirmedLocalAbsence, decision.Issue);
    }

    [Fact]
    public void Unavailable_item_is_skipped()
    {
        var decision = ItemSyncPlanner.Plan(
            new LocalItem(LocalItemState.Unavailable), Baseline("base", "base", 20), new[] { V("base", 20) }, Cutoff);

        Assert.Equal(SyncAction.Skip, decision.Action);
        Assert.Equal(SyncIssue.UnavailableItem, decision.Issue);
    }

    [Fact]
    public void Vanished_remote_history_is_skipped()
    {
        var decision = ItemSyncPlanner.Plan(
            Present(V("local", 10)), Baseline("base", "base", 20), Array.Empty<ItemVersion>(), Cutoff);

        Assert.Equal(SyncAction.Skip, decision.Action);
        Assert.Equal(SyncIssue.HistoryMissing, decision.Issue);
    }

    [Fact]
    public void Local_only_item_uploads_and_remote_only_item_downloads()
    {
        var upload = ItemSyncPlanner.Plan(Present(V("new", 5)), null, Array.Empty<ItemVersion>(), Cutoff);
        Assert.Equal(SyncAction.Upload, upload.Action);
        Assert.Equal(SyncIssue.None, upload.Issue);
        Assert.Equal(SyncSide.Local, upload.WinnerSide);

        var download = ItemSyncPlanner.Plan(Missing, null, new[] { V("drive", 5) }, Cutoff);
        Assert.Equal(SyncAction.Download, download.Action);
        Assert.Equal(SyncIssue.None, download.Issue);
        Assert.Equal(SyncSide.Remote, download.WinnerSide);
    }

    [Fact]
    public void Remote_tombstone_and_double_absence_are_no_ops()
    {
        var tombstone = ItemSyncPlanner.Plan(Missing, null, new[] { V(null, 10) }, Cutoff);
        Assert.Equal(SyncAction.None, tombstone.Action);
        Assert.Equal(SyncIssue.None, tombstone.Issue);

        var absent = ItemSyncPlanner.Plan(Missing, null, Array.Empty<ItemVersion>(), Cutoff);
        Assert.Equal(SyncAction.None, absent.Action);
        Assert.Equal(SyncIssue.None, absent.Issue);
    }

    // (7) multi-head races
    [Fact]
    public void Divergent_heads_resolve_to_the_newest_version()
    {
        var decision = ItemSyncPlanner.Plan(
            Present(V("local", 5)), null,
            new[] { V("a", 10), V("b", 30), V("c", 20) }, Cutoff);

        Assert.Equal(SyncAction.Consolidate, decision.Action);
        Assert.Equal(SyncIssue.ConflictResolved, decision.Issue);
        Assert.Equal(SyncSide.Remote, decision.WinnerSide);
        Assert.Equal("b", decision.Winner!.Fingerprint);
    }

    [Fact]
    public void Divergent_heads_tied_newest_but_different_skip()
    {
        var decision = ItemSyncPlanner.Plan(
            Missing, null, new[] { V("a", 30), V("b", 30) }, Cutoff);

        Assert.Equal(SyncAction.Skip, decision.Action);
        Assert.Equal(SyncIssue.EqualTimestamps, decision.Issue);
    }

    [Fact]
    public void Equivalent_heads_matching_local_consolidate()
    {
        var decision = ItemSyncPlanner.Plan(
            Present(V("same", 30)), null, new[] { V("same", 30), V("same", 10) }, Cutoff);

        Assert.Equal(SyncAction.Consolidate, decision.Action);
        Assert.Equal(SyncIssue.None, decision.Issue);
        Assert.Equal(SyncSide.Remote, decision.WinnerSide);
    }

    [Fact]
    public void Unchanged_local_does_not_compete_against_divergent_remote_heads()
    {
        // local still carries the accepted baseline fingerprint — a fresher
        // clock cannot promote it into the winner race
        var decision = ItemSyncPlanner.Plan(
            Present(V("base", 50)), Baseline("base", "base", 20),
            new[] { V("a", 30), V("b", 40) }, Cutoff);

        Assert.Equal(SyncAction.Consolidate, decision.Action);
        Assert.Equal(SyncIssue.ConflictResolved, decision.Issue);
        Assert.Equal(SyncSide.Remote, decision.WinnerSide);
        Assert.Equal("b", decision.Winner!.Fingerprint);
    }

    // (8) content agreement is a no-op however the clocks read
    [Fact]
    public void Equivalent_local_and_remote_are_a_no_op_regardless_of_timestamps()
    {
        var decision = ItemSyncPlanner.Plan(
            Present(V("same", 10)), null, new[] { V("same", 50) }, Cutoff);

        Assert.Equal(SyncAction.None, decision.Action);
        Assert.Equal(SyncIssue.None, decision.Issue);
        Assert.Equal(SyncSide.Remote, decision.WinnerSide);
        Assert.Equal("same", decision.Winner!.Fingerprint);
    }

    [Fact]
    public void Unchanged_sides_against_the_baseline_are_a_no_op()
    {
        // locally rewritten fingerprint vs remote fingerprint — both sides
        // still match what the baseline recorded, timestamps notwithstanding
        var decision = ItemSyncPlanner.Plan(
            Present(V("a", 30)), new ItemBaseline("a", V("b", 5)), new[] { V("b", 40) }, Cutoff);

        Assert.Equal(SyncAction.None, decision.Action);
        Assert.Equal(SyncIssue.None, decision.Issue);
        Assert.Equal(SyncSide.Remote, decision.WinnerSide);
    }

    [Fact]
    public void Contradictory_local_state_is_rejected()
    {
        Assert.Throws<ArgumentException>(() =>
            ItemSyncPlanner.Plan(new LocalItem(LocalItemState.Present), null, Array.Empty<ItemVersion>(), Cutoff));
        Assert.Throws<ArgumentException>(() =>
            ItemSyncPlanner.Plan(new LocalItem(LocalItemState.Present, V(null, 5)), null, Array.Empty<ItemVersion>(), Cutoff));
        Assert.Throws<ArgumentException>(() =>
            ItemSyncPlanner.Plan(new LocalItem(LocalItemState.Missing, V("x", 5)), null, Array.Empty<ItemVersion>(), Cutoff));
        Assert.Throws<ArgumentException>(() =>
            ItemSyncPlanner.Plan(new LocalItem(LocalItemState.ExplicitlyDeleted, V("x", 5)), null, Array.Empty<ItemVersion>(), Cutoff));
    }
}
