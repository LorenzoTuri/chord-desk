using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ChordDesk.Core.Import;
using ChordDesk.Core.Sync;

namespace ChordDesk.Tests;

/// <summary>ChordProFileImporter — synthetic in-memory files and ZIPs only;
/// no real folders, no library.</summary>
public class ChordProFileImporterTests
{
    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static ChordProFileInput Chart(string name, string text) =>
        File(name, Utf8(text));

    private static ChordProFileInput File(string name, byte[] bytes, Func<Stream, Stream>? wrap = null) =>
        new(name, () => Task.FromResult(
            wrap?.Invoke(new MemoryStream(bytes)) ?? (Stream)new MemoryStream(bytes)));

    private static byte[] ZipBytes(params (string Name, byte[]? Content)[] entries)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = zip.CreateEntry(name);
                if (content is not null)
                {
                    using var stream = entry.Open();
                    stream.Write(content, 0, content.Length);
                }
            }
        }
        return ms.ToArray();
    }

    private static byte[] ZipText(params (string Name, string Content)[] entries) =>
        ZipBytes(entries.Select(e => (e.Name, (byte[]?)Utf8(e.Content))).ToArray());

    /// <summary>MAUI picker streams are allowed to be non-seekable.</summary>
    private sealed class NonSeekableStream(Stream inner) : Stream
    {
        private readonly Stream _inner = inner;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Mixed_selection_reads_charts_and_nested_archive_paths()
    {
        var zip = ZipText(
            ("set/sub/alpha.cho", "{title: Alpha}\n\n[G]One\n"),
            ("deeper/nested/beta.pro", "{title: Beta}\n\n[C]Two\n"),
            ("set/skip.txt", "not a chart"),
            ("set/", ""));

        var result = await ChordProFileImporter.ReadAsync(new[]
        {
            Chart("gamma.crd", "{title: Gamma}\n\n[D]Three\n"),
            File("pack.zip", zip),
        });

        Assert.Equal(3, result.Drafts.Count);
        Assert.Equal(
            new[] { "Alpha", "Beta", "Gamma" },
            result.Drafts.Select(d => d.Draft.Document.Metadata.Title).OrderBy(t => t).ToArray());
        Assert.Equal(3, result.Drafts.Select(d => d.Draft.Document.Id).Distinct().Count());
        Assert.Contains(result.Drafts, d => d.Source == "pack.zip:set/sub/alpha.cho");
        Assert.Contains(result.Drafts, d => d.Source == "gamma.crd");
        Assert.Empty(result.Notices);
    }

    [Fact]
    public async Task Title_less_file_stays_a_reviewable_draft()
    {
        var result = await ChordProFileImporter.ReadAsync(new[] { Chart("bare.cho", "[Am]Words\n") });

        var draft = Assert.Single(result.Drafts);
        Assert.Null(draft.Draft.Document.Metadata.Title);
        Assert.Equal(ImportConfidence.Review, draft.Draft.Confidence);
        Assert.NotEmpty(draft.Draft.Warnings);
    }

    [Fact]
    public async Task Invalid_and_oversized_siblings_do_not_block_a_good_file()
    {
        var result = await ChordProFileImporter.ReadAsync(new[]
        {
            File("huge.cho", new byte[2 * 1024 * 1024 + 1]),
            File("mojibake.cho", new byte[] { 0xFF, 0xFE, 0x41 }),
            Chart("good.cho", "{title: Good}\n\n[G]Hi\n"),
        });

        var draft = Assert.Single(result.Drafts);
        Assert.Equal("Good", draft.Draft.Document.Metadata.Title);
        Assert.Equal(2, result.Notices.Count);
    }

    [Fact]
    public async Task Corrupt_archive_does_not_block_an_ordinary_chart()
    {
        var result = await ChordProFileImporter.ReadAsync(new[]
        {
            File("broken.zip", new byte[] { 1, 2, 3, 4, 5 }),
            Chart("still-good.cho", "{title: Good}\n\n[G]Hi\n"),
        });

        var draft = Assert.Single(result.Drafts);
        Assert.Equal("still-good.cho", draft.Source);
        Assert.Single(result.Notices);
        Assert.Contains("not a readable ZIP", result.Notices[0]);
    }

    [Fact]
    public async Task Escaping_link_and_nested_entries_are_ignored()
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var name in new[]
            {
                "../escape.cho", "/abs.cho", "a//b.cho", "C:\\drive.cho",
                "a/../b.cho", "ctrl\tx.cho", "nested.zip", "img.png", "setlist.json",
            })
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write("{title: ShouldNeverLand}\n");
            }
            var link = zip.CreateEntry("linked.cho");
            link.ExternalAttributes = (0xA000 << 16) | 0x1FF;
            var reparse = zip.CreateEntry("reparse.cho");
            reparse.ExternalAttributes = (int)FileAttributes.ReparsePoint;
        }

        var result = await ChordProFileImporter.ReadAsync(new[] { File("pack.zip", ms.ToArray()) });

        Assert.Empty(result.Drafts);
        Assert.Single(result.Notices);
        Assert.Contains("no readable charts", result.Notices[0]);
    }

    [Fact]
    public async Task Non_seekable_streams_read_fine()
    {
        var result = await ChordProFileImporter.ReadAsync(new[]
        {
            File("pack.zip", ZipText(("a.cho", "{title: ZipSong}\n\n[G]Hi\n")), s => new NonSeekableStream(s)),
            File("plain.cho", Utf8("{title: Plain}\n\n[C]Yo\n"), s => new NonSeekableStream(s)),
        });

        Assert.Equal(2, result.Drafts.Count);
        Assert.Empty(result.Notices);
    }

    [Fact]
    public async Task Utf8_bom_is_stripped_and_the_title_parses()
    {
        var bytes = Encoding.UTF8.GetPreamble().Concat(Utf8("{title: Bom}\n\n[G]x\n")).ToArray();
        var result = await ChordProFileImporter.ReadAsync(new[] { File("bom.cho", bytes) });

        var draft = Assert.Single(result.Drafts);
        Assert.Equal("Bom", draft.Draft.Document.Metadata.Title);
    }

    [Fact]
    public async Task Cancellation_propagates()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ChordProFileImporter.ReadAsync(new[] { Chart("a.cho", "{title: A}\n") }, cts.Token));
    }

    [Fact]
    public async Task More_than_a_hundred_inputs_reads_only_the_first_hundred()
    {
        var inputs = Enumerable.Range(0, 101)
            .Select(i => Chart($"song{i}.cho", $"{{title: S{i}}}\n\n[G]x\n"));
        var result = await ChordProFileImporter.ReadAsync(inputs);

        Assert.Equal(100, result.Drafts.Count);
        Assert.Contains(result.Notices, n => n.Contains("100"));
    }

    [Fact]
    public async Task An_archive_can_fill_the_draft_cap_and_stop()
    {
        var zip = ZipText(Enumerable.Range(0, 105)
            .Select(i => ($"s{i}.cho", $"{{title: Z{i}}}\n\nx")).ToArray());
        var result = await ChordProFileImporter.ReadAsync(new[] { File("many.zip", zip) });

        Assert.Equal(100, result.Drafts.Count);
        Assert.Contains(result.Notices, n => n.Contains("100"));
    }

    [Fact]
    public async Task Selection_chart_budget_stops_the_read()
    {
        // each file just under the 2 MiB cap — the 13th pushes past 24 MiB total
        var body = new string('x', 2 * 1024 * 1024 - 64);
        var inputs = Enumerable.Range(0, 13)
            .Select(i => Chart($"big{i}.cho", $"{{title: B{i}}}\n\n{body}"));
        var result = await ChordProFileImporter.ReadAsync(inputs);

        Assert.Equal(12, result.Drafts.Count);
        Assert.Contains(result.Notices, n => n.Contains("byte limit"));
    }

    [Fact]
    public async Task Notices_collapse_past_the_detail_cap()
    {
        var inputs = Enumerable.Range(0, 15).Select(i => File($"bad{i}.xyz", Utf8("x")));
        var result = await ChordProFileImporter.ReadAsync(inputs);

        Assert.Empty(result.Drafts);
        Assert.Equal(13, result.Notices.Count);
        Assert.Contains("more notice", result.Notices[^1]);
    }

    // ---- companion *.metadata.json sidecars ------------------------------

    private static readonly Guid OriginalId =
        Guid.Parse("11111111-2222-3333-4444-555555555555");

    /// <summary>A chart whose embedded id is a known constant — the sidecar
    /// match keys off this ORIGINAL id, never the fresh draft id.</summary>
    private static string TaggedChart(string title, Guid? id = null) =>
        $"{{title: {title}}}\n{{meta: chorddesk_id {(id ?? OriginalId):D}}}\n\n[G]x\n";

    private static byte[] Sidecar(Guid? itemId = null, SyncItemKind kind = SyncItemKind.Song,
        IReadOnlyDictionary<string, JsonElement>? properties = null) =>
        SyncItemMetadataCodec.Write(new SyncItemMetadata(
            kind, itemId ?? OriginalId,
            new DateTimeOffset(2024, 3, 4, 5, 6, 7, TimeSpan.Zero), "stamp-9",
            properties));

    private static IReadOnlyDictionary<string, JsonElement> Props() =>
        new Dictionary<string, JsonElement>
        {
            ["rating"] = JsonDocument.Parse("5").RootElement.Clone(),
            ["mood"] = JsonDocument.Parse("\"mellow\"").RootElement.Clone(),
        };

    [Fact]
    public async Task Loose_sidecar_pairs_regardless_of_pick_order()
    {
        var result = await ChordProFileImporter.ReadAsync(new[]
        {
            File($"{OriginalId:D}.metadata.json", Sidecar(properties: Props())), // picked FIRST
            Chart("mysong.cho", TaggedChart("Carried")),
        });

        var draft = Assert.Single(result.Drafts);
        Assert.NotNull(draft.Draft.SongMetadataSidecar);
        var sidecar = draft.Draft.SongMetadataSidecar!;
        Assert.Equal(draft.Draft.Document.Id, sidecar.ItemId); // rebound to the fresh id
        Assert.NotEqual(OriginalId, sidecar.ItemId);
        Assert.Null(sidecar.ChangedAtUtc);                     // stamp pair cleared —
        Assert.Null(sidecar.ContentFingerprint);               // new content, new identity
        Assert.Equal(5, sidecar.Properties!["rating"].GetInt32());
        Assert.Equal("mellow", sidecar.Properties["mood"].GetString());
        Assert.Empty(result.Notices);
    }

    [Fact]
    public async Task Stem_and_plain_json_aliases_pair_too()
    {
        var byStem = await ChordProFileImporter.ReadAsync(new[]
        {
            Chart("ballad.cho", TaggedChart("Ballad")),
            File("ballad.metadata.json", Sidecar()),
        });
        Assert.NotNull(Assert.Single(byStem.Drafts).Draft.SongMetadataSidecar);

        var byPlain = await ChordProFileImporter.ReadAsync(new[]
        {
            Chart("plain.cho", TaggedChart("Plain")),
            File("plain.json", Sidecar()),
        });
        Assert.NotNull(Assert.Single(byPlain.Drafts).Draft.SongMetadataSidecar);
    }

    [Fact]
    public async Task Ambiguous_or_duplicate_sidecars_skip_with_notice()
    {
        var twoAliases = await ChordProFileImporter.ReadAsync(new[]
        {
            Chart("twice.cho", TaggedChart("Twice")),
            File("twice.metadata.json", Sidecar()),
            File("twice.json", Sidecar()),
        });
        Assert.Null(Assert.Single(twoAliases.Drafts).Draft.SongMetadataSidecar);
        Assert.Contains(twoAliases.Notices, n => n.Contains("more than one matching metadata"));

        var sameName = await ChordProFileImporter.ReadAsync(new[]
        {
            Chart("dup.cho", TaggedChart("Dup")),
            File("dup.json", Sidecar()),
            File("dup.json", Sidecar()),
        });
        Assert.Null(Assert.Single(sameName.Drafts).Draft.SongMetadataSidecar);
        Assert.Contains(sameName.Notices, n => n.Contains("more than one matching metadata"));
    }

    [Fact]
    public async Task Wrong_id_or_kind_sidecar_is_skipped_chart_kept()
    {
        var foreignId = await ChordProFileImporter.ReadAsync(new[]
        {
            Chart("kept.cho", TaggedChart("Kept")),
            File($"{OriginalId:D}.metadata.json", Sidecar(itemId: Guid.NewGuid())),
        });
        var kept = Assert.Single(foreignId.Drafts);
        Assert.Null(kept.Draft.SongMetadataSidecar);
        Assert.Contains(foreignId.Notices, n => n.Contains("not valid song metadata"));

        var setlistId = Guid.NewGuid();
        var wrongKind = await ChordProFileImporter.ReadAsync(new[]
        {
            Chart("solo.cho", TaggedChart("Solo", setlistId)),
            File($"{setlistId:D}.metadata.json", Sidecar(kind: SyncItemKind.Setlist, itemId: setlistId)),
        });
        var solo = Assert.Single(wrongKind.Drafts);
        Assert.Null(solo.Draft.SongMetadataSidecar);
        Assert.Contains(wrongKind.Notices, n => n.Contains("not valid song metadata"));
    }

    [Fact]
    public async Task Zip_sidecars_pair_only_within_the_same_folder()
    {
        var zip = ZipBytes(
            ("sub/a.cho", Utf8(TaggedChart("Alpha"))),
            ("sub/a.metadata.json", Sidecar()),
            ("other/a.metadata.json", Sidecar()),       // right name, wrong folder — no pairing
            ("sub/unrelated.json", Utf8("{\"junk\":1}")), // never opened
            ("b.cho", Utf8(TaggedChart("Root"))));

        var result = await ChordProFileImporter.ReadAsync(new[] { File("pack.zip", zip) });

        Assert.Equal(2, result.Drafts.Count);
        var alpha = Assert.Single(result.Drafts, d => d.Source.EndsWith("sub/a.cho"));
        Assert.NotNull(alpha.Draft.SongMetadataSidecar);
        var root = Assert.Single(result.Drafts, d => d.Source.EndsWith(":b.cho"));
        Assert.Null(root.Draft.SongMetadataSidecar);
        Assert.Empty(result.Notices);
    }

    [Fact]
    public async Task Oversize_sidecar_is_skipped_chart_kept()
    {
        var result = await ChordProFileImporter.ReadAsync(new[]
        {
            Chart("fat.cho", TaggedChart("Fat")),
            File("fat.json", new byte[SyncItemMetadataCodec.MaxBytes + 1]),
        });

        var draft = Assert.Single(result.Drafts);
        Assert.Null(draft.Draft.SongMetadataSidecar);
        Assert.Contains(result.Notices, n => n.Contains("64 KiB"));
    }

    [Fact]
    public async Task Unmatched_json_is_never_opened()
    {
        var opened = 0;
        var result = await ChordProFileImporter.ReadAsync(new ChordProFileInput[]
        {
            Chart("solo.cho", TaggedChart("Solo")),
            new("settings.json", () =>
            {
                opened++;
                return Task.FromResult<Stream>(new MemoryStream(Utf8("{\"app\":\"cfg\"}")));
            }),
        });

        Assert.Single(result.Drafts);
        Assert.Equal(0, opened);
        Assert.Empty(result.Notices);
    }

    [Fact]
    public async Task Sidecar_that_expands_past_the_encoded_limit_is_skipped()
    {
        // 12,000 literal é chars: ~24 KB of UTF-8 in (under the 64 KiB read
        // cap), but the canonical encoder escapes each to 6 ASCII chars —
        // ~72 KB out. The chart must not fail save over it: drop, warn.
        var value = new string('é', 12_000);
        var bytes = Utf8($$$"""{"schemaVersion":1,"kind":"song","itemId":"{{{OriginalId:D}}}","properties":{"p":"{{{value}}}"}}""");
        Assert.True(bytes.Length <= SyncItemMetadataCodec.MaxBytes);

        var result = await ChordProFileImporter.ReadAsync(new[]
        {
            Chart("wide.cho", TaggedChart("Wide")),
            File("wide.json", bytes),
        });

        var draft = Assert.Single(result.Drafts);
        Assert.Null(draft.Draft.SongMetadataSidecar);
        Assert.Contains(result.Notices, n => n.Contains("storage limit after normalization"));
    }

    [Fact]
    public async Task Legacy_numeric_only_sidecar_still_pairs_and_keeps_properties()
    {
        // schema 1 without formatVersion — what every 1.0-era device wrote
        var legacy = Utf8($$$"""{"schemaVersion":1,"kind":"song","itemId":"{{{OriginalId:D}}}","properties":{"era":"old"}}""");
        var result = await ChordProFileImporter.ReadAsync(new[]
        {
            Chart("old.cho", TaggedChart("Old")),
            File("old.json", legacy),
        });

        var draft = Assert.Single(result.Drafts);
        Assert.Equal("old", draft.Draft.SongMetadataSidecar!.Properties!["era"].GetString());
        Assert.Empty(result.Notices);
    }

    [Fact]
    public async Task Future_format_version_sidecar_is_skipped_chart_kept()
    {
        var future = Utf8($$$"""{"schemaVersion":1,"formatVersion":"9.9","kind":"song","itemId":"{{{OriginalId:D}}}"}""");
        var result = await ChordProFileImporter.ReadAsync(new[]
        {
            Chart("new.cho", TaggedChart("New")),
            File("new.json", future),
        });

        var draft = Assert.Single(result.Drafts);
        Assert.Null(draft.Draft.SongMetadataSidecar);
        Assert.Contains(result.Notices, n => n.Contains("not valid song metadata"));
    }
}
