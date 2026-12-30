using System.Text;
using ChordDesk.Core.Library;
using ChordDesk.Core.Songs;
using ChordDesk.Core.Sync;

namespace ChordDesk.Tests;

/// <summary>
/// Score companions end to end: the <c>{chorddesk_score_v1}</c> envelope,
/// save/replace rules with rollback into Trash, the bounded open API, scan
/// flags for missing/invalid payloads and exclusive cleanup on delete —
/// all on temp libraries with synthetic score payloads.
/// </summary>
public class FileLibraryScoreTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private static SongDocument DocWithScore(string title, string? leaf = null)
    {
        var doc = ChordProCodec.Parse($"{{title: {title}}}\n\nBody\n", $"s-{Guid.NewGuid():N}.cho");
        return doc with { ScoreFile = leaf ?? ScoreFileReference.Create(doc.Id, ".gp5") };
    }

    private static string ScoreChart(Guid id, string title, string leaf, string body = "Body\n") =>
        $"{{chorddesk_score_v1 {leaf}\n{{title: {title}}}\n{{meta: chorddesk_id {id:D}}}\n\n{body}";

    // ---- envelope ------------------------------------------------------

    [Fact]
    public void Envelope_round_trips_through_serialize_and_parse()
    {
        var doc = DocWithScore("Scored");
        var text = ChordProCodec.Serialize(doc);

        Assert.StartsWith($"{{chorddesk_score_v1 {doc.ScoreFile}\n", text);
        Assert.Contains($"{{meta: chorddesk_id {doc.Id:D}}}", text);

        var parsed = ChordProCodec.Parse(text, "anything.cho");
        Assert.Equal(doc.ScoreFile, parsed.ScoreFile);
        Assert.Equal(doc.Id, parsed.Id);
        Assert.Equal("Scored", parsed.Metadata.Title);
        Assert.Equal(ChordProCodec.Serialize(parsed), text); // stable re-write
    }

    [Fact]
    public void Ordinary_charts_parse_with_no_score_reference()
    {
        var parsed = ChordProCodec.Parse("{title: Plain}\n\nx\n", "plain.cho");
        Assert.Null(parsed.ScoreFile);
        Assert.DoesNotContain("chorddesk_score_", ChordProCodec.Serialize(parsed));
    }

    [Fact]
    public void Envelope_rejects_unknown_versions_and_malformed_leaves()
    {
        var doc = DocWithScore("T");
        var good = ScoreFileReference.Create(doc.Id, ".gp5");
        var other = ScoreFileReference.Create(Guid.NewGuid(), ".gp5"); // owned elsewhere

        Assert.Throws<InvalidDataException>(() => ChordProCodec.Parse(
            "{chorddesk_score_v2 " + good + "\n{title: T}\n\nx\n", "x.cho"));
        Assert.Throws<InvalidDataException>(() => ChordProCodec.Parse(
            "{chorddesk_score_v1 not-a-score-name\n{title: T}\n\nx\n", "x.cho"));
        Assert.Throws<InvalidDataException>(() => ChordProCodec.Parse(
            "{chorddesk_score_v1 " + good + "}\n{title: T}\n\nx\n", "x.cho")); // closed = malformed
        Assert.Throws<InvalidDataException>(() => ChordProCodec.Parse(
            "{chorddesk_score_v1 " + other + "\n{title: T}\n{meta: chorddesk_id " + doc.Id.ToString("D") + "}\n\nx\n",
            "x.cho")); // wrong owner
        // an envelope NOT on the first line is an unterminated directive —
        // the same rejection pre-envelope clients produce on the first line.
        Assert.Throws<InvalidDataException>(() => ChordProCodec.Parse(
            "{title: T}\n{chorddesk_score_v1 " + good + "\n\nx\n", "x.cho"));
    }

    [Fact]
    public void Serialize_rejects_a_leaf_not_owned_by_the_document()
    {
        var doc = DocWithScore("T") with
        {
            ScoreFile = ScoreFileReference.Create(Guid.NewGuid(), ".gp5"),
        };
        Assert.Throws<ArgumentException>(() => ChordProCodec.Serialize(doc));
    }

    // ---- save rules ----------------------------------------------------

    [Fact]
    public async Task Save_writes_score_file_and_sidecar_lists_it()
    {
        using var lib = new TempLibrary();
        var doc = DocWithScore("Scored");
        var payload = ScoreFileReferenceTests.Gp();

        var saved = await lib.Repo.SaveSongAsync(doc, null,
            attachments: new Dictionary<string, byte[]> { [doc.ScoreFile!] = payload });

        Assert.Equal(payload, File.ReadAllBytes(Path.Combine(lib.Repo.SongsPath, doc.ScoreFile!)));
        var chart = File.ReadAllText(
            Path.Combine(lib.Root, saved.RelativePath), Utf8NoBom);
        Assert.StartsWith($"{{chorddesk_score_v1 {doc.ScoreFile}\n", chart);

        var reopened = await lib.Repo.OpenSongAsync(doc.Id);
        Assert.Equal(doc.ScoreFile, reopened!.Document.ScoreFile);

        var sidecar = SyncItemMetadataCodec.Read(
            File.ReadAllBytes(Path.Combine(lib.Repo.SongsPath, SyncItemMetadataCodec.FileName(doc.Id))),
            SyncItemKind.Song, doc.Id);
        Assert.Contains(doc.ScoreFile, sidecar.Resources ?? Array.Empty<string>());

        Assert.Equal(payload, await lib.Repo.OpenSongScoreAsync(doc.Id));
        Assert.Null(await lib.Repo.OpenSongScoreAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task Scan_projects_the_score_leaf_onto_the_summary()
    {
        using var lib = new TempLibrary();
        var doc = DocWithScore("Summarized");
        await lib.Repo.SaveSongAsync(doc, null,
            attachments: new Dictionary<string, byte[]> { [doc.ScoreFile!] = ScoreFileReferenceTests.Gp() });

        var snapshot = await lib.Repo.ScanAsync();
        var summary = Assert.Single(snapshot.Songs);
        Assert.Equal(doc.ScoreFile, summary.ScoreFile);
        Assert.Empty(snapshot.Issues);
    }

    [Fact]
    public async Task Save_refuses_missing_or_invalid_score_payloads()
    {
        using var lib = new TempLibrary();
        var missing = DocWithScore("No Bytes");
        var bad = DocWithScore("Bad Bytes");

        await Assert.ThrowsAsync<IOException>(() => lib.Repo.SaveSongAsync(missing, null)); // no payload at all
        await Assert.ThrowsAsync<InvalidDataException>(() => lib.Repo.SaveSongAsync(bad, null,
            attachments: new Dictionary<string, byte[]> { [bad.ScoreFile!] = "junk"u8.ToArray() }));

        Assert.False(File.Exists(Path.Combine(lib.Repo.SongsPath, missing.ScoreFile!)));
        Assert.False(File.Exists(Path.Combine(lib.Repo.SongsPath, bad.ScoreFile!)));
    }

    [Fact]
    public async Task Save_refuses_an_occupied_score_name_with_different_bytes()
    {
        using var lib = new TempLibrary();
        var doc = DocWithScore("Occupied");
        File.WriteAllBytes(Path.Combine(lib.Repo.SongsPath, doc.ScoreFile!), ScoreFileReferenceTests.Gp(3));

        await Assert.ThrowsAsync<IOException>(() => lib.Repo.SaveSongAsync(doc, null,
            attachments: new Dictionary<string, byte[]> { [doc.ScoreFile!] = ScoreFileReferenceTests.Gp(5) }));

        // identical bytes are an idempotent re-save, not a refusal
        var same = ScoreFileReferenceTests.Gp(5);
        File.WriteAllBytes(Path.Combine(lib.Repo.SongsPath, doc.ScoreFile!), same);
        await lib.Repo.SaveSongAsync(doc, null,
            attachments: new Dictionary<string, byte[]> { [doc.ScoreFile!] = same });
    }

    [Fact]
    public async Task Metadata_edit_keeps_the_existing_score_without_new_bytes()
    {
        using var lib = new TempLibrary();
        var doc = DocWithScore("Editable");
        var payload = ScoreFileReferenceTests.Gp();
        var saved = await lib.Repo.SaveSongAsync(doc, null,
            attachments: new Dictionary<string, byte[]> { [doc.ScoreFile!] = payload });

        var edited = saved.Document with
        {
            Metadata = saved.Document.Metadata with { Artist = "New Artist" },
        };
        var resaved = await lib.Repo.SaveSongAsync(edited, saved); // no attachments

        Assert.Equal(payload, File.ReadAllBytes(Path.Combine(lib.Repo.SongsPath, doc.ScoreFile!)));
        Assert.Equal(payload, await lib.Repo.OpenSongScoreAsync(doc.Id));
        Assert.Equal("New Artist", resaved.Document.Metadata.Artist);
    }

    [Fact]
    public async Task Save_refuses_to_detach_a_score_silently()
    {
        using var lib = new TempLibrary();
        var doc = DocWithScore("Attached");
        var payload = ScoreFileReferenceTests.Gp();
        var saved = await lib.Repo.SaveSongAsync(doc, null,
            attachments: new Dictionary<string, byte[]> { [doc.ScoreFile!] = payload });
        var chartBefore = File.ReadAllBytes(Path.Combine(lib.Root, saved.RelativePath));

        await Assert.ThrowsAsync<InvalidOperationException>(() => lib.Repo.SaveSongAsync(
            saved.Document with { ScoreFile = null }, saved));

        // chart + payload byte-identical — the refusal touched nothing
        Assert.Equal(chartBefore, File.ReadAllBytes(Path.Combine(lib.Root, saved.RelativePath)));
        Assert.Equal(payload, File.ReadAllBytes(Path.Combine(lib.Repo.SongsPath, doc.ScoreFile!)));
    }

    [Fact]
    public async Task Replace_swaps_the_leaf_and_retires_the_old_payload_to_trash()
    {
        using var lib = new TempLibrary();
        var doc = DocWithScore("Versioned");
        var oldLeaf = doc.ScoreFile!;
        var oldBytes = ScoreFileReferenceTests.Gp(3);
        var saved = await lib.Repo.SaveSongAsync(doc, null,
            attachments: new Dictionary<string, byte[]> { [oldLeaf] = oldBytes });

        var newLeaf = ScoreFileReference.Create(doc.Id, ".musicxml");
        var newBytes = ScoreFileReferenceTests.MusicXml();
        var replaced = await lib.Repo.SaveSongAsync(
            saved.Document with { ScoreFile = newLeaf }, saved,
            attachments: new Dictionary<string, byte[]> { [newLeaf] = newBytes });

        // new payload live + chart re-pointed
        Assert.Equal(newBytes, File.ReadAllBytes(Path.Combine(lib.Repo.SongsPath, newLeaf)));
        Assert.Equal(newBytes, await lib.Repo.OpenSongScoreAsync(doc.Id));
        Assert.Equal(newLeaf, replaced.Document.ScoreFile);

        // old payload recovered in a grouped Trash folder — never deleted,
        // and NO deletion tombstone: a replacement is not a delete.
        Assert.False(File.Exists(Path.Combine(lib.Repo.SongsPath, oldLeaf)));
        var retired = Directory.EnumerateFiles(lib.Repo.TrashPath, oldLeaf, SearchOption.AllDirectories).ToList();
        Assert.Single(retired);
        Assert.Equal(oldBytes, File.ReadAllBytes(retired[0]));
        Assert.False(File.Exists(
            Path.Combine(lib.Repo.SongsPath, SongDeletionCodec.FileName(doc.Id))));
    }

    [Fact]
    public async Task Replace_keeps_the_stale_snapshot_contract()
    {
        using var lib = new TempLibrary();
        var doc = DocWithScore("Revisioned");
        var saved = await lib.Repo.SaveSongAsync(doc, null,
            attachments: new Dictionary<string, byte[]> { [doc.ScoreFile!] = ScoreFileReferenceTests.Gp() });

        var leafB = ScoreFileReference.Create(doc.Id, ".gp5");
        await lib.Repo.SaveSongAsync(saved.Document with { ScoreFile = leafB }, saved,
            attachments: new Dictionary<string, byte[]> { [leafB] = ScoreFileReferenceTests.Gp() });

        // the stale expected snapshot still conflicts — revision checking
        // is unchanged by the replacement rule
        await Assert.ThrowsAsync<LibraryConflictException>(() =>
            lib.Repo.SaveSongAsync(saved.Document with { Metadata = saved.Document.Metadata with { Artist = "x" } },
                saved));
    }

    // ---- scan + open guards ---------------------------------------------

    [Fact]
    public async Task Scan_flags_a_missing_score_without_dropping_the_song()
    {
        using var lib = new TempLibrary();
        var id = Guid.NewGuid();
        var leaf = ScoreFileReferenceTests.Name(id);
        lib.WriteSong($"{id:D}.cho", ScoreChart(id, "Missing Score", leaf));
        lib.WriteSong("ok.cho", "{title: Fine}\n\nx\n");

        var snapshot = await lib.Repo.ScanAsync();

        Assert.Equal(2, snapshot.Songs.Count);
        Assert.Contains(snapshot.Issues, i =>
            i.Kind == LibraryIssueKind.Invalid && i.Message.Contains(leaf));
        Assert.Null(await lib.Repo.OpenSongScoreAsync(id));
    }

    [Fact]
    public async Task Scan_flags_an_invalid_score_payload()
    {
        using var lib = new TempLibrary();
        var id = Guid.NewGuid();
        var leaf = ScoreFileReferenceTests.Name(id);
        lib.WriteSong($"{id:D}.cho", ScoreChart(id, "Broken Score", leaf));
        File.WriteAllBytes(Path.Combine(lib.Repo.SongsPath, leaf), "definitely not a score"u8.ToArray());

        var snapshot = await lib.Repo.ScanAsync();

        Assert.Single(snapshot.Songs);
        Assert.Contains(snapshot.Issues, i => i.Kind == LibraryIssueKind.Invalid);
        Assert.Null(await lib.Repo.OpenSongScoreAsync(id));
    }

    [Fact]
    public async Task Scan_flags_a_chart_whose_envelope_points_at_another_id()
    {
        using var lib = new TempLibrary();
        var id = Guid.NewGuid();
        var leaf = ScoreFileReferenceTests.Name(Guid.NewGuid()); // different owner
        lib.WriteSong($"{id:D}.cho",
            $"{{chorddesk_score_v1 {leaf}\n{{title: Foreign}}\n{{meta: chorddesk_id {id:D}}}\n\nx\n");

        var snapshot = await lib.Repo.ScanAsync();

        Assert.Empty(snapshot.Songs); // the chart itself fails to parse
        Assert.Contains(snapshot.Issues, i => i.Kind == LibraryIssueKind.Invalid);
    }

    // ---- delete ----------------------------------------------------------

    [Fact]
    public async Task Delete_moves_the_exclusive_score_to_trash_with_the_chart()
    {
        using var lib = new TempLibrary();
        var doc = DocWithScore("Disposable");
        var payload = ScoreFileReferenceTests.Gp();
        var saved = await lib.Repo.SaveSongAsync(doc, null,
            attachments: new Dictionary<string, byte[]> { [doc.ScoreFile!] = payload });

        await lib.Repo.DeleteSongAsync(saved);

        Assert.False(File.Exists(Path.Combine(lib.Repo.SongsPath, doc.ScoreFile!)));
        var retired = Directory.EnumerateFiles(lib.Repo.TrashPath, doc.ScoreFile!, SearchOption.AllDirectories).ToList();
        Assert.Single(retired);
        Assert.Equal(payload, File.ReadAllBytes(retired[0]));
        Assert.True(File.Exists(
            Path.Combine(lib.Repo.SongsPath, SongDeletionCodec.FileName(doc.Id))));
    }

    [Fact]
    public async Task Other_id_payloads_can_never_serve_another_chart()
    {
        using var lib = new TempLibrary();
        var ownerId = Guid.NewGuid();
        var leaf = ScoreFileReferenceTests.Name(ownerId);
        File.WriteAllBytes(Path.Combine(lib.Repo.SongsPath, leaf), ScoreFileReferenceTests.Gp());
        var doc = ChordProCodec.Parse("{title: Squatter}\n\nx\n", $"{Guid.NewGuid():D}.cho");

        // a different song id can never reference the occupied leaf — the
        // codec/serialize ownership rule refuses before any write
        Assert.Throws<ArgumentException>(() => ChordProCodec.Serialize(
            doc with { ScoreFile = leaf }));
    }
}
