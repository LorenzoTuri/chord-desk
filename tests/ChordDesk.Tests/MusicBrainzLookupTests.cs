using System.Net;
using System.Text;
using ChordDesk.Core.Songs;
using ChordDesk.Metadata.MusicBrainz;

namespace ChordDesk.Tests;

/// <summary>MusicBrainz lookup verified against a stub transport — no live network.</summary>
public class MusicBrainzLookupTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest;
        public Func<HttpRequestMessage, HttpResponseMessage> Responder = _ =>
            new(HttpStatusCode.OK) { Content = new StringContent("{\"recordings\":[]}", Encoding.UTF8, "application/json") };
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            LastRequest = request;
            return Task.FromResult(Responder(request));
        }
    }

    private const string FixtureJson = """
        {"recordings":[
          {"id":"rec-1","title":"Blue in Green","length":327000,
           "artist-credit":[{"name":"Miles Davis","joinphrase":""}],
           "releases":[{"title":"Kind of Blue","date":"1959-08-17"}]},
          {"id":"rec-2","title":"Blue in Green (live)","length":512340,
           "artist-credit":[{"name":"Miles Davis","joinphrase":" feat. "},{"name":"John Coltrane"}],
           "releases":[{"title":"Live","date":"bad-date"}]}
        ]}
        """;

    [Fact]
    public async Task Sends_well_formed_lucene_query_with_ua()
    {
        var stub = new StubHandler
        {
            Responder = _ => new(HttpStatusCode.OK)
            { Content = new StringContent(FixtureJson, Encoding.UTF8, "application/json") }
        };
        var lookup = new MusicBrainzSongMetadataLookup(new HttpClient(stub));
        await lookup.FindAsync("Blue in Green", "Miles \"Davis\"");

        var req = stub.LastRequest!;
        Assert.Equal("https", req.RequestUri!.Scheme);
        Assert.Equal("musicbrainz.org", req.RequestUri.Host);
        Assert.Equal("/ws/2/recording", req.RequestUri.AbsolutePath);
        var q = Uri.UnescapeDataString(req.RequestUri.Query);
        Assert.Contains("recording:\"Blue in Green\"", q);
        Assert.Contains("artist:\"Miles \\\"Davis\\\"\"", q); // embedded quote escaped
        Assert.Contains("limit=8", q);
        Assert.Contains("fmt=json", q);
        Assert.Equal(MusicBrainzSongMetadataLookup.UserAgent, req.Headers.UserAgent.ToString());
    }

    [Fact]
    public async Task Parses_suggestions_with_joinphrases_length_and_release()
    {
        var stub = new StubHandler
        {
            Responder = _ => new(HttpStatusCode.OK)
            { Content = new StringContent(FixtureJson, Encoding.UTF8, "application/json") }
        };
        var lookup = new MusicBrainzSongMetadataLookup(new HttpClient(stub));
        var r = await lookup.FindAsync("Blue in Green", "Miles Davis");

        Assert.Equal(2, r.Count);
        Assert.Equal("rec-1", r[0].RecordingId);
        Assert.Equal("Blue in Green", r[0].Title);
        Assert.Equal("Miles Davis", r[0].Artist);
        Assert.Equal("Kind of Blue", r[0].Album);
        Assert.Equal("1959", r[0].Year);
        Assert.Equal(327, r[0].DurationSeconds);
        Assert.Equal("Miles Davis feat. John Coltrane", r[1].Artist);
        Assert.Equal(512, r[1].DurationSeconds);
        Assert.Equal("Live", r[1].Album);
        Assert.Null(r[1].Year); // invalid date skipped
    }

    [Fact]
    public async Task Http_error_raises_lookup_exception_with_reason()
    {
        var stub = new StubHandler
        {
            Responder = _ => new(HttpStatusCode.BadRequest)
            { Content = new StringContent("bad query") }
        };
        var lookup = new MusicBrainzSongMetadataLookup(new HttpClient(stub));
        var ex = await Assert.ThrowsAsync<MetadataLookupException>(() => lookup.FindAsync("x", null));
        Assert.Contains("400", ex.Message);
        Assert.Equal(1, stub.Calls); // permanent status — never retried
    }

    [Fact]
    public async Task Oversized_response_is_rejected()
    {
        var stub = new StubHandler
        {
            Responder = _ => new(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[MusicBrainzSongMetadataLookup.MaxResponseBytes + 10])
            }
        };
        var lookup = new MusicBrainzSongMetadataLookup(new HttpClient(stub));
        await Assert.ThrowsAsync<MetadataLookupException>(() => lookup.FindAsync("x", null));
    }

    [Fact]
    public async Task Requests_are_serialized_at_one_per_second()
    {
        var stub = new StubHandler();
        var lookup = new MusicBrainzSongMetadataLookup(new HttpClient(stub));
        var t0 = Environment.TickCount64;
        await Task.WhenAll(lookup.FindAsync("a", null), lookup.FindAsync("b", null));
        var elapsed = Environment.TickCount64 - t0;
        Assert.Equal(2, stub.Calls);
        Assert.True(elapsed >= 900, $"second request not rate-limited ({elapsed}ms)");
    }

    [Fact]
    public async Task Service_unavailable_retries_once_then_succeeds()
    {
        var stub = new StubHandler();
        stub.Responder = _ => stub.Calls == 1
            ? new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("busy") }
            : new(HttpStatusCode.OK) { Content = new StringContent(FixtureJson, Encoding.UTF8, "application/json") };
        var lookup = new MusicBrainzSongMetadataLookup(new HttpClient(stub));

        var r = await lookup.FindAsync("Blue in Green", "Miles Davis");
        Assert.Equal(2, stub.Calls);
        Assert.Equal(2, r.Count);
    }

    [Fact]
    public async Task Persistent_busy_surfaces_a_busy_message()
    {
        var stub = new StubHandler
        {
            Responder = _ => new(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("rate limited"),
                Headers = { RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMilliseconds(10)) },
            }
        };
        var lookup = new MusicBrainzSongMetadataLookup(new HttpClient(stub));

        var ex = await Assert.ThrowsAsync<MetadataLookupException>(() => lookup.FindAsync("x", null));
        Assert.Equal(3, stub.Calls); // two retries, then give up
        Assert.Contains("busy", ex.Message);
        Assert.Contains("429", ex.Message);
    }

    [Fact]
    public async Task Transient_transient_then_success()
    {
        var stub = new StubHandler();
        stub.Responder = _ => stub.Calls <= 2
            ? new(HttpStatusCode.BadGateway) { Content = new StringContent("bad gateway") }
            : new(HttpStatusCode.OK) { Content = new StringContent(FixtureJson, Encoding.UTF8, "application/json") };
        var lookup = new MusicBrainzSongMetadataLookup(new HttpClient(stub));

        var r = await lookup.FindAsync("Blue in Green", null);
        Assert.Equal(3, stub.Calls);
        Assert.Equal(2, r.Count);
    }

    [Fact]
    public async Task Network_errors_retry_then_give_up()
    {
        var stub = new StubHandler
        {
            Responder = _ => throw new HttpRequestException("connection reset")
        };
        var lookup = new MusicBrainzSongMetadataLookup(new HttpClient(stub));

        var ex = await Assert.ThrowsAsync<MetadataLookupException>(() => lookup.FindAsync("x", null));
        Assert.Equal(3, stub.Calls); // transport error — two retries, then give up
        Assert.Contains("could not be reached", ex.Message);
    }

    [Fact]
    public async Task Retry_after_beyond_cap_is_not_retried_early()
    {
        var stub = new StubHandler
        {
            Responder = _ => new(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("down"),
                Headers = { RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30)) },
            }
        };
        var lookup = new MusicBrainzSongMetadataLookup(new HttpClient(stub));

        var ex = await Assert.ThrowsAsync<MetadataLookupException>(() => lookup.FindAsync("x", null));
        Assert.Equal(1, stub.Calls); // honor the server's 30 s — surface busy now
        Assert.Contains("busy", ex.Message);
        Assert.Contains("503", ex.Message);
    }

    [Fact]
    public async Task Empty_artist_match_falls_back_to_title_only()
    {
        var stub = new StubHandler();
        var requests = new List<string>();
        stub.Responder = req =>
        {
            requests.Add(Uri.UnescapeDataString(req.RequestUri!.Query));
            var empty = requests.Count == 1;
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    empty ? "{\"recordings\":[]}" : FixtureJson, Encoding.UTF8, "application/json")
            };
        };
        var lookup = new MusicBrainzSongMetadataLookup(new HttpClient(stub));

        var r = await lookup.FindAsync("Blue in Green", "Definitely Wrong Artist");
        Assert.Equal(2, stub.Calls);
        Assert.Contains("artist:", requests[0]);
        Assert.DoesNotContain("artist:", requests[1]);
        Assert.Contains("recording:\"Blue in Green\"", requests[1]);
        Assert.Equal(2, r.Count);
    }

    [Fact]
    public async Task Malformed_json_is_a_polite_failure()
    {
        var stub = new StubHandler
        {
            Responder = _ => new(HttpStatusCode.OK)
            { Content = new StringContent("{not json", Encoding.UTF8, "application/json") }
        };
        var lookup = new MusicBrainzSongMetadataLookup(new HttpClient(stub));
        var ex = await Assert.ThrowsAsync<MetadataLookupException>(() => lookup.FindAsync("x", null));
        Assert.Contains("understood", ex.Message);
    }
}
