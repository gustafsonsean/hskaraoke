using System.Threading.Channels;
using HSKaraoke.Core.Popularity;
using HSKaraoke.Core.Settings;

namespace HSKaraoke.Server.Media;

/// <summary>
/// Takes a YouTube view-count snapshot every <c>popularity.snapshot_interval_hours</c> (default 6),
/// counted from the last run so restarts don't cause extra fetches, and re-ranks the HOT chart
/// hourly in between so local plays and reserves show up. "Snapshot now" from the admin page
/// skips the wait. A failed run is retried after 30 minutes.
/// </summary>
internal sealed partial class PopularityWorker(IServiceScopeFactory scopes, TimeProvider clock, ILogger<PopularityWorker> log) : BackgroundService
{
    private static readonly TimeSpan Recheck = TimeSpan.FromHours(1);
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(30);

    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(4) { FullMode = BoundedChannelFullMode.DropWrite });
    private DateTime? _retryAt;

    public bool Running { get; private set; }
    public DateTime? NextRunAt { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>Take a snapshot as soon as possible.</summary>
    public void RunNow() => _wake.Writer.TryWrite(true);

    /// <summary>Re-read the schedule and re-rank (e.g. after settings changed).</summary>
    public void Wake() => _wake.Writer.TryWrite(false);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        var force = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var popularity = scope.ServiceProvider.GetRequiredService<PopularityService>();
                var settings = scope.ServiceProvider.GetRequiredService<SettingsStore>();
                var interval = TimeSpan.FromHours(Math.Clamp(await settings.GetAsync(SettingKeys.SnapshotIntervalHours, PopularityService.DefaultIntervalHours, stoppingToken), 1, 168));
                var last = await popularity.LastRunAsync(stoppingToken);
                var due = _retryAt ?? (last is null ? DateTime.MinValue : last.At + interval);
                var now = clock.GetUtcNow().UtcDateTime;

                if (force || now >= due)
                {
                    Running = true;
                    var report = await popularity.SnapshotAsync(stoppingToken);
                    Log.Snapshot(log, report.Source, report.Updated, report.Songs);
                    foreach (var e in report.Errors) Log.SourceError(log, e);
                    _retryAt = null;
                    LastError = null;
                    due = report.At + interval;
                }
                else
                {
                    await popularity.RecomputeAsync(stoppingToken);
                }
                NextRunAt = due;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // keep the schedule alive; the admin page shows the error
            catch (Exception ex)
#pragma warning restore CA1031
            {
                Log.Failed(log, ex);
                LastError = ex.Message;
                _retryAt = clock.GetUtcNow().UtcDateTime + RetryAfterFailure;
                NextRunAt = _retryAt;
            }
            finally
            {
                Running = false;
            }

            // Sleep until the next run, an hourly re-rank, or a wake-up.
            var wait = NextRunAt is { } next ? next - clock.GetUtcNow().UtcDateTime : Recheck;
            if (wait > Recheck) wait = Recheck;
            if (wait < TimeSpan.FromSeconds(1)) wait = TimeSpan.FromSeconds(1);
            force = false;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            cts.CancelAfter(wait);
            try
            {
                force = await _wake.Reader.ReadAsync(cts.Token);
                while (_wake.Reader.TryRead(out var more)) force |= more;
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { /* timer */ }
            catch (OperationCanceledException) { return; }
        }
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "View snapshot via {Source}: {Updated}/{Songs} songs updated")]
        public static partial void Snapshot(ILogger logger, string source, int updated, int songs);

        [LoggerMessage(Level = LogLevel.Warning, Message = "View snapshot: {Error}")]
        public static partial void SourceError(ILogger logger, string error);

        [LoggerMessage(Level = LogLevel.Error, Message = "View snapshot failed; retrying in 30 minutes")]
        public static partial void Failed(ILogger logger, Exception ex);
    }
}
