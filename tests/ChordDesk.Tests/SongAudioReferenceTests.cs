using ChordDesk.Core.Songs;

namespace ChordDesk.Tests;

/// <summary>
/// Audio attachment naming and the bounded MP3 plausibility check — pure
/// bytes, plus the ChordPro metadata binding and round-trip.
/// </summary>
public class SongAudioReferenceTests
{
    /// <summary>A plausible MPEG-1 Layer III frame header + padding —
    /// synthetic bytes, no real audio anywhere in the tests.</summary>
    internal static byte[] Mp3(int length = 64, byte fill = 0x11)
    {
        var bytes = new byte[Math.Max(4, length)];
        bytes[0] = 0xFF; bytes[1] = 0xFB; bytes[2] = 0x90; bytes[3] = 0x00;
        for (var i = 4; i < bytes.Length; i++)
            bytes[i] = fill;
        return bytes;
    }

    /// <summary>An ID3v2 tag (zero-length payload) followed by an MPEG frame.</summary>
    internal static byte[] Mp3WithId3()
    {
        var frame = Mp3(64);
        var bytes = new byte[10 + frame.Length];
        bytes[0] = (byte)'I'; bytes[1] = (byte)'D'; bytes[2] = (byte)'3';
        bytes[3] = 4; bytes[4] = 0; bytes[5] = 0;      // version + flags
        // bytes[6..9] stay zero — a synchsafe size of 0
        frame.CopyTo(bytes, 10);
        return bytes;
    }

    internal static string Name(int seed = 1) =>
        $"audio-{new Guid(seed, 0, 0, new byte[8]):N}.mp3";

    [Fact]
    public void NewFileName_produces_a_safe_leaf_name()
    {
        var name = SongAudioReference.NewFileName();
        Assert.True(SongAudioReference.IsSafeFileName(name));
        Assert.Equal(name, Path.GetFileName(name));
    }

    [Theory]
    [InlineData("audio-0123456789abcdef0123456789abcdef.mp3", true)]
    [InlineData("audio-0123456789ABCDEF0123456789ABCDEF.MP3", true)]
    [InlineData("audio-01234567-89ab-cdef-0123-456789abcdef.mp3", false)] // D format, not N
    [InlineData("AUDIO-0123456789abcdef0123456789abcdef.mp3", false)]     // prefix is case-sensitive
    [InlineData("audio-00000000000000000000000000000000.mp3", false)]    // empty GUID
    [InlineData("audio-0123456789abcdef0123456789abcde.mp3", false)]     // 31 hex digits
    [InlineData("audio-0123456789abcdef0123456789abcdefg.mp3", false)]   // 33 hex digits
    [InlineData("audio-0123456789abcdef0123456789abcdeg.mp3", false)]    // non-hex
    [InlineData("audio-0123456789abcdef0123456789abcdef.mp4", false)]
    [InlineData("audio-0123456789abcdef0123456789abcdef.mp3.bak", false)]
    [InlineData("../audio-0123456789abcdef0123456789abcdef.mp3", false)]
    [InlineData("Songs/audio-0123456789abcdef0123456789abcdef.mp3", false)]
    [InlineData("audio_0123456789abcdef0123456789abcdef.mp3", false)]
    [InlineData("riff.mp3", false)]
    [InlineData(".mp3", false)]
    [InlineData("audio-.mp3", false)]
    [InlineData("", false)]
    public void IsSafeFileName_accepts_only_the_generated_shape(string leaf, bool expected) =>
        Assert.Equal(expected, SongAudioReference.IsSafeFileName(leaf));

    [Fact]
    public void IsUsable_accepts_mpeg_and_id3_framed_payloads()
    {
        Assert.True(SongAudioReference.IsUsable(Mp3()));
        Assert.True(SongAudioReference.IsUsable(Mp3WithId3()));
    }

    [Fact]
    public void IsUsable_rejects_short_junk_and_bad_frame_indexes()
    {
        Assert.False(SongAudioReference.IsUsable(ReadOnlySpan<byte>.Empty));
        Assert.False(SongAudioReference.IsUsable(new byte[] { 0xFF, 0xFB, 0x90 }));
        Assert.False(SongAudioReference.IsUsable("definitely not an mp3"u8));
        Assert.False(SongAudioReference.IsUsable(new byte[] { 0xFF, 0xEA, 0x90, 0x00 })); // reserved version
        Assert.False(SongAudioReference.IsUsable(new byte[] { 0xFF, 0xFD, 0x90, 0x00 })); // Layer II
        Assert.False(SongAudioReference.IsUsable(new byte[] { 0xFF, 0xFB, 0x00, 0x00 })); // free bitrate index
        Assert.False(SongAudioReference.IsUsable(new byte[] { 0xFF, 0xFB, 0xF0, 0x00 })); // bad bitrate index
        Assert.False(SongAudioReference.IsUsable(new byte[] { 0xFF, 0xFB, 0x9C, 0x00 })); // reserved sample-rate index
        Assert.False(SongAudioReference.IsUsable(new byte[] { 0xFE, 0xFB, 0x90, 0x00 })); // no sync
    }

    [Fact]
    public void IsUsable_rejects_broken_or_audioless_id3_tags()
    {
        // ID3 header claiming a tag that consumes the whole file — no audio behind it
        var noAudio = new byte[14];
        "ID3"u8.ToArray().CopyTo(noAudio, 0);
        noAudio[9] = 4; // synchsafe size 4 → offset 14 == file end
        Assert.False(SongAudioReference.IsUsable(noAudio));

        // a tag size beyond the file
        var truncated = new byte[20];
        "ID3"u8.ToArray().CopyTo(truncated, 0);
        truncated[8] = 1; // synchsafe size 128 → offset 138 > length
        Assert.False(SongAudioReference.IsUsable(truncated));

        // a non-synchsafe size byte (top bit set)
        var badSize = Mp3WithId3();
        badSize[6] = 0x80;
        Assert.False(SongAudioReference.IsUsable(badSize));

        // undefined version bytes
        var badVersion = Mp3WithId3();
        badVersion[3] = 0xFF;
        Assert.False(SongAudioReference.IsUsable(badVersion));

        // an ID3 tag followed by non-audio bytes
        var tagThenJunk = new byte[14];
        "ID3"u8.ToArray().CopyTo(tagThenJunk, 0);
        tagThenJunk[10] = 0x12; tagThenJunk[11] = 0x34; tagThenJunk[12] = 0x56; tagThenJunk[13] = 0x78;
        Assert.False(SongAudioReference.IsUsable(tagThenJunk));
    }

    [Fact]
    public void IsUsable_enforces_the_25_mib_cap()
    {
        Assert.False(SongAudioReference.IsUsable(new byte[SongAudioReference.MaxBytes + 1]));
    }

    [Fact]
    public void ReferencedFiles_returns_the_two_safe_names_in_slot_order()
    {
        var original = Name(1);
        var recorded = Name(2);
        var m = new SongMetadata { OriginalAudio = original, RecordedAudio = recorded };

        Assert.Equal(new[] { original, recorded }, SongAudioReference.ReferencedFiles(m));

        var duplicate = new SongMetadata { OriginalAudio = original, RecordedAudio = original };
        Assert.Equal(new[] { original }, SongAudioReference.ReferencedFiles(duplicate));

        var unsafeRef = new SongMetadata { OriginalAudio = "../evil.mp3", RecordedAudio = recorded };
        Assert.Equal(new[] { recorded }, SongAudioReference.ReferencedFiles(unsafeRef));

        Assert.Empty(SongAudioReference.ReferencedFiles(new SongMetadata()));
        Assert.Empty(SongAudioReference.ReferencedFiles(null!));
    }

    [Fact]
    public void Codec_roundtrips_audio_metadata_through_meta_keys()
    {
        var original = Name(1);
        var recorded = Name(2);
        var source = $"{{title: With Audio}}\n"
            + $"{{meta: chorddesk_audio_original {original}}}\n"
            + $"{{meta: chorddesk_audio_recorded {recorded}}}\n"
            + "\nbody\n";
        var doc = ChordProCodec.Parse(source, "with-audio.cho");

        Assert.Equal(original, doc.Metadata.OriginalAudio);
        Assert.Equal(recorded, doc.Metadata.RecordedAudio);

        var serialized = ChordProCodec.Serialize(doc);
        Assert.Contains($"{{meta: chorddesk_audio_original {original}}}", serialized);
        Assert.Contains($"{{meta: chorddesk_audio_recorded {recorded}}}", serialized);
        Assert.Equal(doc.Metadata.OriginalAudio,
            ChordProCodec.Parse(serialized, "roundtrip.cho").Metadata.OriginalAudio);
    }

    [Theory]
    [InlineData("chorddesk_audio_original", "../evil.mp3")]
    [InlineData("chorddesk_audio_recorded", "https://x.example/a.mp3")]
    [InlineData("chorddesk_audio_original", "not-a-name.mp3")]
    [InlineData("chorddesk_audio_original", "audio-01234567-89ab-cdef-0123-456789abcdef.mp3")] // D format
    public void Codec_preserves_unsafe_audio_refs_as_unknown_headers(string key, string value)
    {
        var line = $"{{meta: {key} {value}}}";
        var doc = ChordProCodec.Parse($"{{title: T}}\n{line}\n\nbody\n", "unsafe.cho");

        Assert.Null(doc.Metadata.OriginalAudio);
        Assert.Null(doc.Metadata.RecordedAudio);
        Assert.Contains(line, doc.UnknownHeader);

        // and the preserved line round-trips verbatim — never silently dropped
        Assert.Contains(line, ChordProCodec.Serialize(doc));
    }

    [Fact]
    public void Codec_never_serializes_a_programmatically_unsafe_ref()
    {
        var doc = ChordProCodec.Parse("{title: T}\n\nbody\n", "x.cho")
            with { Metadata = ChordProCodec.Parse("{title: T}\n\nbody\n", "x.cho").Metadata
                with { OriginalAudio = "../evil.mp3" } };
        Assert.DoesNotContain("chorddesk_audio", ChordProCodec.Serialize(doc));
    }
}
