using System.Net;
using System.Text;
using System.Text.Json;
using HSKaraoke.Player.Playback;
using HSKaraoke.Player.Server;
using HSKaraoke.Player.UI;

namespace HSKaraoke.Player.Tests;

public sealed class ClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Home_assistant_gets_each_state_once_and_failures_are_retried_after_5_seconds()
    {
        var clock = new ManualClock();
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        var ha = new HomeAssistantNotifier(http, clock) { WebhookUrl = new Uri("http://ha.local:8123/api/webhook/test") };

        Assert.Null(ha.Update(null));
        await ha.Update(LightsState.Playing)!;
        Assert.Equal(LightsState.Playing, ha.LastSent);
        Assert.Equal("""{"state":"playing","source":"hs-karaoke"}""", handler.Bodies.Single());

        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Null(ha.Update(LightsState.Playing));   // already sent

        handler.Fail = true;
        await ha.Update(LightsState.Idle)!;
        Assert.Equal(LightsState.Playing, ha.LastSent);
        Assert.Null(ha.Update(LightsState.Idle));   // within 5 s of the failed attempt
        clock.Advance(TimeSpan.FromSeconds(5));
        handler.Fail = false;
        await ha.Update(LightsState.Idle)!;
        Assert.Equal(LightsState.Idle, ha.LastSent);

        ha.WebhookUrl = new Uri("http://ha.local:8123/api/webhook/other");
        Assert.Null(ha.LastSent);   // new target: resend
    }

    [Fact]
    public async Task Event_stream_delivers_typed_events_and_reports_the_connection()
    {
        const string sse = "event: hello\ndata: {\"type\":\"hello\",\"revision\":3,\"data\":null}\n\n"
            + "event: queue-added\ndata: {\"type\":\"queue-added\",\"revision\":4,\"data\":{\"title\":\"밤편지\",\"nickname\":\"Alice\"}}\n\n";
        using var http = new HttpClient(new RecordingHandler { Response = sse }) { BaseAddress = new Uri("http://localhost:8080/") };
        var client = new KaraokeServerClient(http);
        var events = new List<(string Type, JsonElement? Data)>();
        var connection = new List<bool>();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        await client.RunEventsAsync((type, data) =>
        {
            events.Add((type, data));
            if (events.Count == 2) cts.Cancel();
            return Task.CompletedTask;
        }, connection.Add, cts.Token);

        Assert.Equal(["hello", "queue-added"], events.Select(e => e.Type));
        Assert.Null(events[0].Data);
        Assert.Equal("밤편지", events[1].Data!.Value.GetProperty("title").GetString());
        Assert.Equal([true], connection);
    }

    [Fact]
    public async Task Next_returns_null_for_an_empty_queue_and_parses_items()
    {
        var handler = new RecordingHandler { Status = HttpStatusCode.NoContent };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:8080/") };
        var client = new KaraokeServerClient(http);
        Assert.Null(await client.NextAsync(Ct));

        handler.Status = HttpStatusCode.OK;
        handler.Response = """
            {"item":{"id":7,"position":0,"status":"playing","nickname":"Bob","isMine":false,
             "song":{"id":3,"titleNative":"달리기","titleLatin":"Dalligi","language":"ko","provider":"TJ Karaoke","durationSeconds":216,
                     "playable":true,"artists":[{"id":1,"nameNative":"고윤정","nameLatin":"Goyunjeong","role":"primary"}],"plays":0,"reserves":1}},
             "mediaPath":"C:\\data\\media\\youtube\\NHaJI5LwACA.mp4"}
            """;
        var item = await client.NextAsync(Ct);
        Assert.Equal(7, item!.Item.Id);
        Assert.Equal("고윤정 (Goyunjeong)", PlayerWindow.Artists(item.Item.Song));
        Assert.EndsWith("NHaJI5LwACA.mp4", item.MediaPath, StringComparison.Ordinal);
    }

    [Fact]
    public void Qr_codes_have_a_quiet_zone_and_finder_patterns()
    {
        var m = QrCodeView.Encode("http://192.168.1.20:8080/")!;
        var n = m.GetLength(0);
        Assert.True(n >= 21 + 8);
        Assert.False(m[0, 0]);   // quiet zone
        Assert.True(m[4, 4]);    // top-left finder pattern corner
        Assert.Null(QrCodeView.Encode(" "));
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        public bool Fail { get; set; }
        public string Response { get; set; } = "";
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is not null) Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            if (Fail) throw new HttpRequestException("unreachable");
            return new HttpResponseMessage(Status)
            {
                Content = Status == HttpStatusCode.NoContent ? null : new StringContent(Response, Encoding.UTF8,
                    Response.StartsWith("event:", StringComparison.Ordinal) ? "text/event-stream" : "application/json"),
            };
        }
    }
}
