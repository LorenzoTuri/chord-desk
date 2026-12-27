using ChordDesk.Core.Library;
using ChordDesk.Core.Songs;
using ChordDesk.Storage.FileSystem.Archive;

namespace ChordDesk.Tests;

/// <summary>
/// Relative image files beside the chart: referenced pending PNGs are
/// written create-only before the chart, loaded back through the snapshot,
/// skipped quietly when missing/malformed, and travel inside archives.
/// </summary>
public class LibraryImageTests
{
    /// <summary>Minimal structurally-valid PNG (signature + IHDR, w×h).</summary>
    private static byte[] TinyPng(int width, int height)
    {
        var png = new byte[33];
        byte[] signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        signature.CopyTo(png, 0);
        png[11] = 13;
        png[12] = (byte)'I'; png[13] = (byte)'H'; png[14] = (byte)'D'; png[15] = (byte)'R';
        WriteUInt32(png, 16, (uint)width);
        WriteUInt32(png, 20, (uint)height);
        return png;
    }

    private static void WriteUInt32(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static SongDocument NewDoc(string title, string body) =>
        ChordProCodec.Parse($"{{title: {title}}}\n\n{body}", $"{title}-{Guid.NewGuid():N}.cho");

    private static string SongPath(TempLibrary lib, SongSnapshot snapshot) =>
        Path.Combine(lib.Root, snapshot.RelativePath.Replace('/', Path.DirectorySeparatorChar));

    [Fact]
    public async Task Save_writes_referenced_png_beside_chart_and_reopen_loads_bytes()
    {
        using var lib = new TempLibrary();
        var png = TinyPng(4, 6);
        var doc = NewDoc("Riff", "{image: src=\"riff.png\"}\n[C]lyric\n");

        var saved = await lib.Repo.SaveSongAsync(doc, null,
            attachments: new Dictionary<string, byte[]> { ["riff.png"] = png });

        // the PNG landed as a sibling file and the snapshot carries its bytes
        var pngPath = Path.Combine(lib.Repo.SongsPath, "riff.png");
        Assert.True(File.Exists(pngPath));
        Assert.Equal(png, File.ReadAllBytes(pngPath));
        Assert.NotNull(saved.Images);
        Assert.Equal(png, saved.Images!["riff.png"]);

        var reopened = await lib.Repo.OpenSongAsync(doc.Id);
        Assert.NotNull(reopened?.Images);
        Assert.Equal(png, reopened!.Images!["riff.png"]);
    }

    [Fact]
    public async Task Save_ignores_attachments_the_body_does_not_reference()
    {
        using var lib = new TempLibrary();
        var doc = NewDoc("Plain", "[C]lyric\n");

        var saved = await lib.Repo.SaveSongAsync(doc, null,
            attachments: new Dictionary<string, byte[]> { ["orphan.png"] = TinyPng(2, 2) });

        Assert.False(File.Exists(Path.Combine(lib.Repo.SongsPath, "orphan.png")));
        Assert.Null(saved.Images);
    }

    [Fact]
    public async Task Save_never_overwrites_an_existing_png()
    {
        using var lib = new TempLibrary();
        var existing = TinyPng(9, 9);
        File.WriteAllBytes(Path.Combine(lib.Repo.SongsPath, "shared.png"), existing);

        var doc = NewDoc("Shared", "{image: src=\"shared.png\"}\n[C]x\n");
        await lib.Repo.SaveSongAsync(doc, null,
            attachments: new Dictionary<string, byte[]> { ["shared.png"] = TinyPng(1, 1) });

        Assert.Equal(existing, File.ReadAllBytes(Path.Combine(lib.Repo.SongsPath, "shared.png")));
    }

    [Fact]
    public async Task Stale_conflict_writes_no_pending_png()
    {
        using var lib = new TempLibrary();
        var saved = await lib.Repo.SaveSongAsync(NewDoc("Song", "[C]v1\n"), null);

        // a second writer changes the file behind the snapshot's back
        File.WriteAllText(SongPath(lib, saved), "{title: Song}\n\n[C]v2\n");

        var edited = saved.Document with { Body = "{image: src=\"new.png\"}\n[C]v3\n" };
        await Assert.ThrowsAsync<LibraryConflictException>(() => lib.Repo.SaveSongAsync(
            edited, saved, attachments: new Dictionary<string, byte[]> { ["new.png"] = TinyPng(1, 1) }));

        Assert.False(File.Exists(Path.Combine(lib.Repo.SongsPath, "new.png")));
    }

    [Fact]
    public async Task Open_skips_missing_malformed_and_oversized_images()
    {
        using var lib = new TempLibrary();
        var good = TinyPng(3, 3);
        File.WriteAllBytes(Path.Combine(lib.Repo.SongsPath, "ok.png"), good);
        File.WriteAllBytes(Path.Combine(lib.Repo.SongsPath, "fake.png"), "not a png"u8.ToArray());
        File.WriteAllBytes(Path.Combine(lib.Repo.SongsPath, "big.png"),
            new byte[ChordProInlineImage.MaxImageBytes + 8]);

        lib.WriteSong("img.cho",
            "{title: Imgs}\n\n{image: src=\"ok.png\"}\n{image: src=\"missing.png\"}\n"
            + "{image: src=\"fake.png\"}\n{image: src=\"big.png\"}\n[C]x\n");
        var snapshot0 = await lib.Repo.ScanAsync();
        var docId = Assert.Single(snapshot0.Songs).Id;

        var snapshot = await lib.Repo.OpenSongAsync(docId);

        Assert.NotNull(snapshot?.Images);
        Assert.Single(snapshot!.Images!);
        Assert.Equal(good, snapshot.Images!["ok.png"]);
    }

    [Fact]
    public async Task Manually_copied_safe_png_loads_through_the_snapshot()
    {
        using var lib = new TempLibrary();
        var png = TinyPng(2, 5);
        File.WriteAllBytes(Path.Combine(lib.Repo.SongsPath, "my_riff.png"), png);
        lib.WriteSong("manual.cho", "{title: M}\n\n{image: src=\"my_riff.png\"}\n[C]x\n");
        var snapshot0 = await lib.Repo.ScanAsync();
        var docId = Assert.Single(snapshot0.Songs).Id;

        var snapshot = await lib.Repo.OpenSongAsync(docId);

        Assert.NotNull(snapshot?.Images);
        Assert.Equal(png, snapshot!.Images!["my_riff.png"]);
    }

    [Fact]
    public async Task Invalid_png_payload_is_never_written()
    {
        using var lib = new TempLibrary();
        var doc = NewDoc("Bad", "{image: src=\"bad.png\"}\n[C]x\n");

        await lib.Repo.SaveSongAsync(doc, null,
            attachments: new Dictionary<string, byte[]> { ["bad.png"] = "not a png"u8.ToArray() });

        Assert.False(File.Exists(Path.Combine(lib.Repo.SongsPath, "bad.png")));
    }

    [Fact]
    public async Task Deleting_a_chart_takes_its_exclusive_png_along()
    {
        using var lib = new TempLibrary();
        var png = TinyPng(2, 2);
        var doc = NewDoc("Doomed", "{image: src=\"kept.png\"}\n[C]x\n");
        var saved = await lib.Repo.SaveSongAsync(doc, null,
            attachments: new Dictionary<string, byte[]> { ["kept.png"] = png });

        await lib.Repo.DeleteSongAsync(saved);

        // an exclusive image is a companion of the deleted chart — it moves
        // into the same Trash group for recovery, never deleted outright
        Assert.False(File.Exists(Path.Combine(lib.Repo.SongsPath, "kept.png")));
        var group = Assert.Single(Directory.GetDirectories(lib.Repo.TrashPath));
        Assert.Equal(png, File.ReadAllBytes(Path.Combine(group, "kept.png")));
    }
}
