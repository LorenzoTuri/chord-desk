namespace ChordDesk.Core.Sync;

/// <summary>What the local scan observed for one syncable item.</summary>
internal enum LocalItemState
{
    /// <summary>No local file and no explicit tombstone — absence may still
    /// need confirmation against the baseline.</summary>
    Missing,
    /// <summary>A live local version is available.</summary>
    Present,
    /// <summary>The user deleted the item locally; the tombstone is the
    /// local version.</summary>
    ExplicitlyDeleted,
    /// <summary>The local store could not answer — never treated as absent.</summary>
    Unavailable,
}

/// <summary>What the planner decided for one item.</summary>
internal enum SyncAction
{
    /// <summary>Nothing to do — versions already agree.</summary>
    None,
    /// <summary>Publish the local version over the reviewed remote heads —
    /// never rewrites the local original.</summary>
    Upload,
    /// <summary>Adopt the winning remote version locally.</summary>
    Download,
    /// <summary>Publish a merge revision over the reviewed remote heads and
    /// adopt its winner locally when needed.</summary>
    Consolidate,
    /// <summary>No safe automatic decision — surfaced to the user.</summary>
    Skip,
}

/// <summary>Which side produced a decision's winning version.</summary>
internal enum SyncSide
{
    Local,
    Remote,
}

/// <summary>Why a plan resolved or bailed out.</summary>
internal enum SyncIssue
{
    None,
    /// <summary>Local state could not be read — touching it is unsafe.</summary>
    UnavailableItem,
    /// <summary>A baseline exists but no remote heads do — history cannot
    /// vanish, so this is an inventory defect.</summary>
    HistoryMissing,
    /// <summary>The item was seen before but the scan reports it gone without
    /// an explicit deletion — absence is not yet trustworthy.</summary>
    UnconfirmedLocalAbsence,
    /// <summary>A real conflict resolved deterministically.</summary>
    ConflictResolved,
    /// <summary>A competing version lacks a trustworthy change time — no
    /// honest newest exists.</summary>
    UnreliableTimestamp,
    /// <summary>Competing versions share the newest instant but differ in
    /// content — clocks cannot separate them.</summary>
    EqualTimestamps,
}

/// <summary>
/// One observed revision: a content fingerprint plus the instant the change
/// was recorded. A null fingerprint is an explicit tombstone; a null
/// <see cref="ItemVersion"/> reference means "not available", never a
/// deletion.
/// </summary>
internal sealed record ItemVersion(string? Fingerprint, DateTimeOffset? ChangedAtUtc)
{
    /// <summary>True for an explicit deletion tombstone.</summary>
    public bool IsDeletion => Fingerprint is null;
}

/// <summary>The local observation for one item — state plus the version the
/// state carries (a tombstone for explicit deletions).</summary>
internal sealed record LocalItem(LocalItemState State, ItemVersion? Version = null);

/// <summary>What this device last agreed on: the local fingerprint it last
/// wrote (possibly rewritten locally under a new name) and the remote
/// version it last synced.</summary>
internal sealed record ItemBaseline(string? LocalFingerprint, ItemVersion RemoteVersion);

/// <summary>The plan for one item: the action, why, and — when a winning
/// version exists — which side won and the exact version to apply.</summary>
internal sealed record ItemDecision(
    SyncAction Action,
    SyncIssue Issue = SyncIssue.None,
    SyncSide? WinnerSide = null,
    ItemVersion? Winner = null);

/// <summary>
/// Pure per-item sync planner. Inputs arrive prevalidated and complete —
/// one local observation, the device's baseline for the item, and every
/// current remote head — and no input carries a clock of its own: the only
/// trusted-time comparison is against the caller-supplied cutoff, and the
/// planner never fabricates a timestamp. There is no library-global "now"
/// here either.
/// </summary>
internal static class ItemSyncPlanner
{
    /// <summary>
    /// Decide one item. Returns a deterministic <see cref="ItemDecision"/>:
    /// skips keep their reason in <see cref="SyncIssue"/>; conflicts resolved
    /// by clock carry the exact winning side and version so batch
    /// orchestration can build the user-facing conflict warning from the
    /// same local/remote inputs (that construction is intentionally not the
    /// planner's job, and nothing here persists anything or collects times).
    /// </summary>
    public static ItemDecision Plan(
        LocalItem local,
        ItemBaseline? baseline,
        IReadOnlyList<ItemVersion> remoteHeads,
        DateTimeOffset latestTrustedChangeUtc)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(remoteHeads);
        if (baseline is not null)
            ArgumentNullException.ThrowIfNull(baseline.RemoteVersion);

        // contradictory local states fail loudly — planning over them would
        // silently corrupt both sides
        switch (local.State)
        {
            case LocalItemState.Present when local.Version?.Fingerprint is null:
                throw new ArgumentException("A present item requires a version with a fingerprint.", nameof(local));
            case LocalItemState.ExplicitlyDeleted when local.Version is not { Fingerprint: null }:
                throw new ArgumentException("An explicit deletion requires a tombstone version.", nameof(local));
            case LocalItemState.Missing when local.Version is not null:
                throw new ArgumentException("A missing item cannot carry a version.", nameof(local));
        }

        if (local.State == LocalItemState.Unavailable)
            return new ItemDecision(SyncAction.Skip, SyncIssue.UnavailableItem);
        if (remoteHeads.Count == 0 && baseline is not null)
            return new ItemDecision(SyncAction.Skip, SyncIssue.HistoryMissing);
        if (local.State == LocalItemState.Missing && baseline?.LocalFingerprint is not null)
            return new ItemDecision(SyncAction.Skip, SyncIssue.UnconfirmedLocalAbsence);
        if (remoteHeads.Count == 0)
        {
            // no remote history: a live local item uploads; an item already
            // gone locally has nothing to push
            return local.State == LocalItemState.Present
                ? new ItemDecision(SyncAction.Upload, WinnerSide: SyncSide.Local, Winner: local.Version)
                : new ItemDecision(SyncAction.None);
        }

        // equal fingerprints are the same version (paired tombstones
        // included); any head differing from the first makes the set divergent
        var first = remoteHeads[0];
        var divergent = remoteHeads.Any(h => !Equivalent(h, first));

        // within an equivalent set the representative is the trusted newest
        // head — for everything else it is NOT an input: divergence is
        // resolved candidate-by-candidate below
        var representative = remoteHeads
            .OrderByDescending(h => Trusted(h, latestTrustedChangeUtc))
            .ThenByDescending(h => h.ChangedAtUtc)
            .First();

        if (!divergent)
        {
            if (local.State == LocalItemState.Missing)
            {
                // nothing local: a live remote pulls down; a remote
                // tombstone leaves nothing to pull
                return representative.IsDeletion
                    ? new ItemDecision(SyncAction.None, WinnerSide: SyncSide.Remote, Winner: representative)
                    : new ItemDecision(SyncAction.Download, WinnerSide: SyncSide.Remote, Winner: representative);
            }

            if (Equivalent(local.Version!, representative))
            {
                // already in sync — the remote winner is reported for the
                // caller's checkpoint either way
                return remoteHeads.Count > 1
                    ? new ItemDecision(SyncAction.Consolidate, WinnerSide: SyncSide.Remote, Winner: representative)
                    : new ItemDecision(SyncAction.None, WinnerSide: SyncSide.Remote, Winner: representative);
            }

            if (baseline is not null)
            {
                // common-state shortcut: one side still matching its baseline
                // fingerprint means the other side moved — no conflict
                var localUnchanged = string.Equals(local.Version!.Fingerprint, baseline.LocalFingerprint, StringComparison.Ordinal);
                var remoteUnchanged = Equivalent(representative, baseline.RemoteVersion);
                if (localUnchanged && remoteUnchanged)
                    return new ItemDecision(SyncAction.None, WinnerSide: SyncSide.Remote, Winner: representative);
                if (!localUnchanged && remoteUnchanged)
                    return new ItemDecision(SyncAction.Upload, WinnerSide: SyncSide.Local, Winner: local.Version);
                if (localUnchanged && !remoteUnchanged)
                    return new ItemDecision(SyncAction.Download, WinnerSide: SyncSide.Remote, Winner: representative);
            }
        }

        // True conflict — divergent heads, or both sides moved past the
        // baseline. A local version that still matches the accepted baseline
        // fingerprint is not a competing edit and never joins the race.
        var candidates = remoteHeads
            .Select(h => (Side: SyncSide.Remote, Version: h))
            .ToList();
        if (local.Version is { } localVersion &&
            (baseline is null || !string.Equals(localVersion.Fingerprint, baseline.LocalFingerprint, StringComparison.Ordinal)))
        {
            candidates.Add((SyncSide.Local, localVersion));
        }

        // with competing versions there is no safe winner unless every
        // candidate carries a trustworthy instant
        if (candidates.Any(c => !Trusted(c.Version, latestTrustedChangeUtc)))
            return new ItemDecision(SyncAction.Skip, SyncIssue.UnreliableTimestamp);

        // instant equality is offset-independent; distinct contents sharing
        // the newest instant cannot be ordered honestly
        var latest = candidates.Max(c => c.Version.ChangedAtUtc!.Value);
        var newest = candidates.Where(c => c.Version.ChangedAtUtc == latest).ToArray();
        if (newest.Any(c => !Equivalent(c.Version, newest[0].Version)))
            return new ItemDecision(SyncAction.Skip, SyncIssue.EqualTimestamps);

        // Remote candidates precede the local one, so identical winners tie
        // deterministically — every choice at the top is equivalent anyway
        var winner = newest[0];
        var action = winner.Side == SyncSide.Local
            ? SyncAction.Upload
            : remoteHeads.Count > 1 ? SyncAction.Consolidate : SyncAction.Download;
        return new ItemDecision(action, SyncIssue.ConflictResolved, winner.Side, winner.Version);
    }

    /// <summary>Same content = same version, tombstones included.</summary>
    private static bool Equivalent(ItemVersion a, ItemVersion b) =>
        string.Equals(a.Fingerprint, b.Fingerprint, StringComparison.Ordinal);

    /// <summary>An instant is trusted only when it exists, isn't the
    /// sentinel minimum, and doesn't postdate the caller's cutoff.</summary>
    private static bool Trusted(ItemVersion version, DateTimeOffset latestTrustedChangeUtc) =>
        version.ChangedAtUtc is { } t && t != DateTimeOffset.MinValue && t <= latestTrustedChangeUtc;
}
