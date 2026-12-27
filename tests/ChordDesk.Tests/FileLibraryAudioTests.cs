using System.Text;
using ChordDesk.Core.Songs;

namespace ChordDesk.Tests;

/// <summary>
/// Repository-side MP3 attachments: create-only writes bound to the chart's
/// metadata references, the occupied-path refusal, and the bounded playback
/// stream — all on temp libraries.
/// </summary>
public class FileLibraryAudioTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private static SongDocument DocWithAudio(string title, string? original, string? recorded)
    {
        var doc = ChordProCodec.Parse($"{{title: {title}}}\n\nBody\n", $"{title}-{Guid.NewGuid():N}.cho");
        return doc with
        {
            Metadata = doc.Metadata with { OriginalAudio = original, RecordedAudio = recorded },
        };
    }

    [Fact]
    public async Task Save_writes_both_referenced_mp3s_and_open_streams_the_bytes()
    {
        using var lib = new TempLibrary();
        var original = SongAudioReferenceTests.Name(1);
        var recorded = SongAudioReferenceTests.Name(2);
        var mp3A = SongAudioReferenceTests.Mp3(fill: 0x21);
        var mp3B = SongAudioReferenceTests.Mp3WithId3();

        var doc = DocWithAudio("Both Slots", original, recorded);
        var saved = await lib.Repo.SaveSongAsync(doc, null,
            attachments: new Dictionary<string, byte[]> { [original] = mp3A, [recorded] = mp3B });

        Assert.Equal(mp3A, File.ReadAllBytes(Path.Combine(lib.Repo.SongsPath, original)));
        Assert.Equal(mp3B, File.ReadAllBytes(Path.Combine(lib.Repo.SongsPath, recorded)));

        await using var stream = await lib.Repo.OpenSongAudioAsync(saved.Document.Id, original);
        Assert.NotNull(stream);
        using var copy = new MemoryStream();
        await stream!.CopyToAsync(copy);
        Assert.Equal(mp3A, copy.ToArray());
    }

    [Fact]
    public async Task Save_ignores_audio_payloads_the_document_does_not_reference()
    {
        using var lib = new TempLibrary();
        var referenced = SongAudioReferenceTests.Name(3);
        var orphan = SongAudioReferenceTests.Name(4);

        await lib.Repo.SaveSongAsync(DocWithAudio("One Slot", referenced, null), null,
            attachments: new Dictionary<string, byte[]>
            {
                [referenced] = SongAudioReferenceTests.Mp3(),
                [orphan] = SongAudioReferenceTests.Mp3(),
                ["notes.txt"] = SongAudioReferenceTests.Mp3(),
            });

        Assert.True(File.Exists(Path.Combine(lib.Repo.SongsPath, referenced)));
        Assert.False(File.Exists(Path.Combine(lib.Repo.SongsPath, orphan)));
        Assert.False(File.Exists(Path.Combine(lib.Repo.SongsPath, "notes.txt")));
    }

    [Fact]
    public async Task Save_skips_a_malformed_or_oversized_audio_payload()
    {
        using var lib = new TempLibrary();
        var junk = SongAudioReferenceTests.Name(5);
        var huge = SongAudioReferenceTests.Name(6);

        await lib.Repo.SaveSongAsync(DocWithAudio("Bad Payloads", junk, huge), null,
            attachments: new Dictionary<string, byte[]>
            {
                [junk] = "not an mp3 at all"u8.ToArray(),
                [huge] = new byte[SongAudioReference.MaxBytes + 1],
            });

        Assert.False(File.Exists(Path.Combine(lib.Repo.SongsPath, junk)));
        Assert.False(File.Exists(Path.Combine(lib.Repo.SongsPath, huge)));
    }

    [Fact]
    public async Task Save_refuses_an_occupied_audio_path_with_different_content()
    {
        using var lib = new TempLibrary();
        var name = SongAudioReferenceTests.Name(7);
        File.WriteAllBytes(Path.Combine(lib.Repo.SongsPath, name), SongAudioReferenceTests.Mp3(fill: 0x77));

        await Assert.ThrowsAsync<IOException>(() => lib.Repo.SaveSongAsync(
            DocWithAudio("Occupied", name, null), null,
            attachments: new Dictionary<string, byte[]> { [name] = SongAudioReferenceTests.Mp3(fill: 0x99) }));

        // identical content is an idempotent re-save, not a refusal
        var same = SongAudioReferenceTests.Mp3(fill: 0x42);
        File.WriteAllBytes(Path.Combine(lib.Repo.SongsPath, name), same);
        await lib.Repo.SaveSongAsync(DocWithAudio("Idempotent", name, null), null,
            attachments: new Dictionary<string, byte[]> { [name] = same });
    }

    [Fact]
    public async Task Removing_a_slot_reference_keeps_the_file_on_disk()
    {
        using var lib = new TempLibrary();
        var name = SongAudioReferenceTests.Name(8);
        var saved = await lib.Repo.SaveSongAsync(DocWithAudio("Detach", name, null), null,
            attachments: new Dictionary<string, byte[]> { [name] = SongAudioReferenceTests.Mp3() });

        var cleared = saved.Document with
        {
            Metadata = saved.Document.Metadata with { OriginalAudio = null },
        };
        await lib.Repo.SaveSongAsync(cleared, saved);

        // the file stays — local recovery is a design promise
        Assert.True(File.Exists(Path.Combine(lib.Repo.SongsPath, name)));
        // but the chart no longer references it, so it can no longer be opened
        Assert.Null(await lib.Repo.OpenSongAudioAsync(saved.Document.Id, name));
    }

    [Fact]
    public async Task OpenSongAudio_never_opens_an_unreferenced_or_unsafe_name()
    {
        using var lib = new TempLibrary();
        var name = SongAudioReferenceTests.Name(9);
        var saved = await lib.Repo.SaveSongAsync(DocWithAudio("Guarded", name, null), null,
            attachments: new Dictionary<string, byte[]> { [name] = SongAudioReferenceTests.Mp3() });

        // a sibling MP3 that no chart references
        var stray = SongAudioReferenceTests.Name(10);
        File.WriteAllBytes(Path.Combine(lib.Repo.SongsPath, stray), SongAudioReferenceTests.Mp3());

        Assert.Null(await lib.Repo.OpenSongAudioAsync(saved.Document.Id, stray));
        Assert.Null(await lib.Repo.OpenSongAudioAsync(saved.Document.Id, "../" + name));
        Assert.Null(await lib.Repo.OpenSongAudioAsync(saved.Document.Id, "not-a-name.mp3"));
        Assert.Null(await lib.Repo.OpenSongAudioAsync(Guid.NewGuid(), name)); // wrong song
        Assert.Null(await lib.Repo.OpenSongAudioAsync(saved.Document.Id, SongAudioReferenceTests.Name(11))); // absent file
    }

    [Fact]
    public async Task Audio_references_survive_a_chart_round_trip_on_disk()
    {
        using var lib = new TempLibrary();
        var original = SongAudioReferenceTests.Name(12);
        var recorded = SongAudioReferenceTests.Name(13);
        var saved = await lib.Repo.SaveSongAsync(DocWithAudio("Persisted", original, recorded), null,
            attachments: new Dictionary<string, byte[]>
            {
                [original] = SongAudioReferenceTests.Mp3(fill: 0x31),
                [recorded] = SongAudioReferenceTests.Mp3(fill: 0x32),
            });

        var chart = File.ReadAllText(Path.Combine(lib.Repo.SongsPath, Path.GetFileName(saved.RelativePath)), Utf8NoBom);
        Assert.Contains($"{{meta: chorddesk_audio_original {original}}}", chart);
        Assert.Contains($"{{meta: chorddesk_audio_recorded {recorded}}}", chart);

        var reopened = await lib.Repo.OpenSongAsync(saved.Document.Id);
        Assert.Equal(original, reopened!.Document.Metadata.OriginalAudio);
        Assert.Equal(recorded, reopened.Document.Metadata.RecordedAudio);
    }
}
