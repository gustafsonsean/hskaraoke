using System.Net;
using HSKaraoke.Player.Playback;

namespace HSKaraoke.Player.Tests;

public sealed class KioskTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Exit_prompt_collects_typed_text_ignores_control_chars_and_clears_on_submit()
    {
        var prompt = new ExitPrompt(new ManualClock());
        prompt.Type("x");
        Assert.Equal(0, prompt.Length);   // not open yet

        prompt.Open();
        prompt.Type("ab\u0011c");
        prompt.Backspace();
        prompt.Type("d");
        Assert.Equal(3, prompt.Length);
        Assert.Equal("•••", prompt.Mask);

        Assert.Equal("abd", prompt.Submit());
        Assert.True(prompt.Busy);
        Assert.Equal(0, prompt.Length);
        prompt.Type("ignored while checking");
        Assert.Equal(0, prompt.Length);
        Assert.Null(prompt.Submit());

        prompt.Fail("Wrong password");
        Assert.False(prompt.Busy);
        Assert.Equal("Wrong password", prompt.Message);
        Assert.Null(prompt.Submit());   // nothing typed
    }

    [Fact]
    public void Exit_prompt_expires_after_30_seconds_without_a_key_but_not_while_checking()
    {
        var clock = new ManualClock();
        var prompt = new ExitPrompt(clock);
        prompt.Open();
        clock.Advance(TimeSpan.FromSeconds(20));
        prompt.Type("a");
        clock.Advance(TimeSpan.FromSeconds(20));
        Assert.False(prompt.Expired);

        prompt.Submit();
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.False(prompt.Expired);   // busy

        prompt.Fail("x");
        clock.Advance(ExitPrompt.IdleTimeout);
        Assert.True(prompt.Expired);
        prompt.Close();
        Assert.False(prompt.Active);
        Assert.False(prompt.Expired);
    }

    [Fact]
    public void Exit_prompt_caps_length()
    {
        var prompt = new ExitPrompt(new ManualClock());
        prompt.Open();
        prompt.Type(new string('a', 500));
        Assert.Equal(ExitPrompt.MaxLength, prompt.Length);
        Assert.Equal(24, prompt.Mask.Length);
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent, (int)ExitCheck.Allowed)]
    [InlineData(HttpStatusCode.Conflict, (int)ExitCheck.NotConfigured)]
    [InlineData(HttpStatusCode.Unauthorized, (int)ExitCheck.WrongPassword)]
    [InlineData(HttpStatusCode.TooManyRequests, (int)ExitCheck.TooManyTries)]
    [InlineData(HttpStatusCode.InternalServerError, (int)ExitCheck.Unavailable)]
    public async Task Exit_guard_maps_login_responses(HttpStatusCode status, int expected)
    {
        var handler = new StatusHandler(status);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://karaoke.test:8080/") };
        Assert.Equal((ExitCheck)expected, await new ExitGuard(http).CheckAsync("secret-from-test", Ct));
        Assert.Equal("http://karaoke.test:8080/api/admin/login", handler.LastUri?.ToString());
        Assert.Equal("""{"password":"secret-from-test"}""", handler.LastBody);
    }

    [Fact]
    public async Task Exit_guard_reports_an_unreachable_server()
    {
        using var http = new HttpClient(new StatusHandler(HttpStatusCode.OK) { Throw = true }) { BaseAddress = new Uri("http://karaoke.test/") };
        Assert.Equal(ExitCheck.Unavailable, await new ExitGuard(http).CheckAsync("x", Ct));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(-1, false)]
    [InlineData(-532462766, false)]   // unhandled .NET exception
    public void Watchdog_restarts_only_after_a_crash(int code, bool final) => Assert.Equal(final, Watchdog.IsFinal(code));

    [Fact]
    public void Watchdog_backs_off_while_the_player_keeps_crashing()
    {
        var quick = TimeSpan.FromSeconds(3);
        var d = Watchdog.NextDelay(TimeSpan.Zero, quick);
        Assert.Equal(Watchdog.MinDelay, d);
        d = Watchdog.NextDelay(d, quick);
        Assert.Equal(TimeSpan.FromSeconds(4), d);
        for (var i = 0; i < 10; i++) d = Watchdog.NextDelay(d, quick);
        Assert.Equal(Watchdog.MaxDelay, d);
        Assert.Equal(Watchdog.MinDelay, Watchdog.NextDelay(d, TimeSpan.FromHours(2)));   // healthy run resets
    }

    private sealed class StatusHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public bool Throw { get; init; }
        public Uri? LastUri { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Throw) throw new HttpRequestException("connection refused");
            LastUri = request.RequestUri;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status);
        }
    }
}
