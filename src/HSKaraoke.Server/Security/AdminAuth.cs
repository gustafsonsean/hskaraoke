using System.Net;
using System.Security.Claims;
using System.Threading.RateLimiting;
using HSKaraoke.Core.Queue;
using HSKaraoke.Core.Settings;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;

namespace HSKaraoke.Server.Security;

/// <summary>
/// One admin password (hashed with ASP.NET Core Identity's PBKDF2 hasher, stored in settings) and a
/// session cookie. Guests need no account: a random per-browser token in <see cref="GuestTokenHeader"/>
/// lets them manage their own queue entries.
/// </summary>
internal static class AdminAuth
{
    public const string AdminPolicy = "admin";
    public const string PlayerPolicy = "player";
    public const string LoginRateLimit = "login";
    public const string GuestTokenHeader = "X-Guest-Token";
    public const int MinPasswordLength = 8;

    private static readonly PasswordHasher<string> Hasher = new();
    private const string HasherUser = "admin";

    public static IServiceCollection AddKaraokeAuth(this IServiceCollection services)
    {
        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(o =>
            {
                o.Cookie.Name = "hsk_admin";
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Strict;
                o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest; // LAN appliance, plain HTTP
                o.ExpireTimeSpan = TimeSpan.FromDays(30);
                o.SlidingExpiration = true;
                // API only: answer with status codes instead of redirecting to a login page.
                o.Events.OnRedirectToLogin = c => { c.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
                o.Events.OnRedirectToAccessDenied = c => { c.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };
            });

        services.AddAuthorizationBuilder()
            .AddPolicy(AdminPolicy, p => p.RequireAuthenticatedUser())
            // The player runs on the same PC, so loopback requests are trusted; an admin may also drive it.
            .AddPolicy(PlayerPolicy, p => p.RequireAssertion(c =>
                c.User.Identity?.IsAuthenticated == true || (c.Resource is HttpContext h && IsLocal(h))));

        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddPolicy(LoginRateLimit, http => RateLimitPartition.GetFixedWindowLimiter(
                http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromMinutes(1) }));
        });
        return services;
    }

    public static bool IsLocal(HttpContext http) =>
        http.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip);

    public static bool IsAdmin(HttpContext http) => http.User.Identity?.IsAuthenticated == true;

    /// <summary>The caller for queue changes, with the host's "guests manage the queue" setting applied.</summary>
    public static async Task<QueueCaller> QueueCallerAsync(HttpContext http, SettingsStore settings, CancellationToken ct) =>
        Caller(http) with { ManagesQueue = !IsAdmin(http) && await settings.GetAsync(SettingKeys.GuestsCanManageQueue, false, ct) };

    public static QueueCaller Caller(HttpContext http, bool asPlayer = false) => new(
        http.Request.Headers[GuestTokenHeader].FirstOrDefault(),
        IsAdmin: IsAdmin(http),
        IsPlayer: asPlayer);

    public static RouteGroupBuilder MapAdminAuth(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/admin");

        // First-run: the password can only be set from the karaoke PC itself, and only once.
        group.MapPost("/setup", async (PasswordRequest req, HttpContext http, SettingsStore settings, CancellationToken ct) =>
        {
            if (!IsLocal(http)) return Results.Problem("The admin password can only be set up from the karaoke PC.", statusCode: 403);
            if (await IsConfiguredAsync(settings, ct)) return Results.Problem("An admin password is already set.", statusCode: 409);
            if (!IsStrongEnough(req.Password)) return TooShort();
            await settings.SetAsync(SettingKeys.AdminPasswordHash, Hasher.HashPassword(HasherUser, req.Password), ct);
            await SignInAsync(http);
            return Results.NoContent();
        });

        group.MapPost("/login", async (PasswordRequest req, HttpContext http, SettingsStore settings, CancellationToken ct) =>
        {
            var hash = await settings.GetAsync<string?>(SettingKeys.AdminPasswordHash, null, ct);
            if (hash is null) return Results.Problem("No admin password has been set up yet.", statusCode: 409);
            var result = Hasher.VerifyHashedPassword(HasherUser, hash, req.Password ?? "");
            if (result == PasswordVerificationResult.Failed) return Results.Problem("Wrong password.", statusCode: 401);
            if (result == PasswordVerificationResult.SuccessRehashNeeded)
                await settings.SetAsync(SettingKeys.AdminPasswordHash, Hasher.HashPassword(HasherUser, req.Password!), ct);
            await SignInAsync(http);
            return Results.NoContent();
        }).RequireRateLimiting(LoginRateLimit);

        group.MapPost("/logout", async (HttpContext http) =>
        {
            await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.NoContent();
        });

        group.MapPost("/password", async (ChangePasswordRequest req, SettingsStore settings, CancellationToken ct) =>
        {
            var hash = await settings.GetAsync<string?>(SettingKeys.AdminPasswordHash, null, ct);
            if (hash is null || Hasher.VerifyHashedPassword(HasherUser, hash, req.Current ?? "") == PasswordVerificationResult.Failed)
                return Results.Problem("Current password is wrong.", statusCode: 400);
            if (!IsStrongEnough(req.Password)) return TooShort();
            await settings.SetAsync(SettingKeys.AdminPasswordHash, Hasher.HashPassword(HasherUser, req.Password), ct);
            return Results.NoContent();
        }).RequireAuthorization(AdminPolicy).RequireRateLimiting(LoginRateLimit);

        return group;
    }

    public static async Task<bool> IsConfiguredAsync(SettingsStore settings, CancellationToken ct) =>
        await settings.GetAsync<string?>(SettingKeys.AdminPasswordHash, null, ct) is not null;

    private static bool IsStrongEnough(string? password) => password is { Length: >= MinPasswordLength };

    private static IResult TooShort() =>
        Results.Problem($"Use at least {MinPasswordLength} characters.", statusCode: 400);

    private static Task SignInAsync(HttpContext http) =>
        http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, HasherUser)], CookieAuthenticationDefaults.AuthenticationScheme)),
            new AuthenticationProperties { IsPersistent = true });
}

internal sealed record PasswordRequest(string Password);

internal sealed record ChangePasswordRequest(string Current, string Password);
