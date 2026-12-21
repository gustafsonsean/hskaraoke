using System.Net;
using System.Net.Http.Json;
using System.Text;

namespace HSKaraoke.Player.Playback;

internal enum ExitCheck
{
    /// <summary>The admin password was right.</summary>
    Allowed,
    /// <summary>No admin password has been set up yet, so there is nothing to protect.</summary>
    NotConfigured,
    WrongPassword,
    TooManyTries,
    /// <summary>The server could not be asked.</summary>
    Unavailable,
}

/// <summary>
/// Checks the admin password before the kiosk player quits, using the server's login endpoint.
/// The HttpClient must not keep cookies: the check must not leave an admin session behind.
/// </summary>
internal sealed class ExitGuard(HttpClient http)
{
    public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(10);

    public async Task<ExitCheck> CheckAsync(string password, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallTimeout);
        try
        {
            using var r = await http.PostAsJsonAsync(new Uri("api/admin/login", UriKind.Relative), new { password }, cts.Token);
            return r.StatusCode switch
            {
                _ when r.IsSuccessStatusCode => ExitCheck.Allowed,
                HttpStatusCode.Conflict => ExitCheck.NotConfigured,
                HttpStatusCode.Unauthorized => ExitCheck.WrongPassword,
                HttpStatusCode.TooManyRequests => ExitCheck.TooManyTries,
                _ => ExitCheck.Unavailable,
            };
        }
        catch (HttpRequestException) { return ExitCheck.Unavailable; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return ExitCheck.Unavailable; }
    }

    public static string Describe(ExitCheck result) => result switch
    {
        ExitCheck.WrongPassword => "Wrong password. Try again · Esc cancels",
        ExitCheck.TooManyTries => "Too many tries. Wait a minute · Esc cancels",
        ExitCheck.Unavailable => "Can't reach the server to check the password · Esc cancels",
        _ => "",
    };
}

/// <summary>
/// The on-screen "quit player" password prompt (Ctrl+Shift+Q in kiosk mode). Holds the typed characters
/// and closes itself after <see cref="IdleTimeout"/> without a key press.
/// </summary>
internal sealed class ExitPrompt(TimeProvider clock)
{
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);
    public const int MaxLength = 128;
    public const string Hint = "Type the admin password, then Enter · Esc cancels";

    private readonly StringBuilder _typed = new();
    private DateTimeOffset _deadline;

    public bool Active { get; private set; }

    /// <summary>A check is running; typing is ignored until it finishes.</summary>
    public bool Busy { get; private set; }

    public string Message { get; private set; } = Hint;

    public int Length => _typed.Length;

    /// <summary>One dot per character (capped so a long password doesn't overflow the box).</summary>
    public string Mask => new('•', Math.Min(_typed.Length, 24));

    public bool Expired => Active && !Busy && clock.GetUtcNow() >= _deadline;

    public void Open()
    {
        _typed.Clear();
        Active = true;
        Busy = false;
        Message = Hint;
        Touch();
    }

    public void Type(string? text)
    {
        if (!Active || Busy || text is null) return;
        foreach (var c in text)
            if (!char.IsControl(c) && _typed.Length < MaxLength) _typed.Append(c);
        Touch();
    }

    public void Backspace()
    {
        if (!Active || Busy) return;
        if (_typed.Length > 0) _typed.Length--;
        Touch();
    }

    /// <summary>Hands over the typed password for checking and clears it; null when nothing was typed.</summary>
    public string? Submit()
    {
        if (!Active || Busy || _typed.Length == 0) return null;
        var password = _typed.ToString();
        _typed.Clear();
        Busy = true;
        Message = "Checking…";
        return password;
    }

    public void Fail(string message)
    {
        Busy = false;
        Message = message;
        Touch();
    }

    public void Close()
    {
        _typed.Clear();
        Active = false;
        Busy = false;
        Message = Hint;
    }

    private void Touch() => _deadline = clock.GetUtcNow() + IdleTimeout;
}
