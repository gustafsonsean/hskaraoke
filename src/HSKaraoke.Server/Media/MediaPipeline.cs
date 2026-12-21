using System.Collections.Concurrent;
using System.Threading.Channels;
using HSKaraoke.Core.Domain;
using HSKaraoke.Core.Import;
using HSKaraoke.Core.Media;
using HSKaraoke.Core.Queue;

namespace HSKaraoke.Server.Media;

/// <summary>
/// Downloads and processes Pending songs in the background, two at a time. Woken by imports and
/// re-download requests, and polls every minute as a safety net. Songs cut off by a shutdown go
/// back to Pending and are resumed on the next start.
/// </summary>
internal sealed partial class MediaPipeline(IServiceScopeFactory scopes, IKaraokeEvents events, ILogger<MediaPipeline> log)
    : BackgroundService, IMediaQueueSignal
{
    public const int Concurrency = 2;
    private static readonly TimeSpan Poll = TimeSpan.FromMinutes(1);

    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly ConcurrentDictionary<int, MediaProgress> _active = new();

    public void Wake() => _wake.Writer.TryWrite(true);

    /// <summary>Songs being worked on right now, for the dashboard.</summary>
    public IReadOnlyList<MediaProgress> Active => [.. _active.Values.OrderBy(p => p.SongId)];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield(); // let the host finish starting
        using (var scope = scopes.CreateScope())
        {
            var reset = await scope.ServiceProvider.GetRequiredService<MediaProcessor>().ResetInterruptedAsync(stoppingToken);
            if (reset > 0) Log.Resumed(log, reset);
        }

        var running = new List<Task>();
        while (!stoppingToken.IsCancellationRequested)
        {
            running.RemoveAll(t => t.IsCompleted);
            var free = Concurrency - running.Count;
            if (free > 0)
            {
                IReadOnlyList<int> next;
                using (var scope = scopes.CreateScope())
                    next = await scope.ServiceProvider.GetRequiredService<MediaProcessor>().NextPendingAsync([.. _active.Keys], free, stoppingToken);
                foreach (var id in next) running.Add(RunOneAsync(id, stoppingToken));
            }

            // Wait for a wake-up, a finished worker, or the poll interval.
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var waits = new List<Task>(running) { _wake.Reader.WaitToReadAsync(waitCts.Token).AsTask(), Task.Delay(Poll, waitCts.Token) };
            try
            {
                await Task.WhenAny(waits);
            }
            finally
            {
                await waitCts.CancelAsync();
            }
            _wake.Reader.TryRead(out _);
        }

        try { await Task.WhenAll(running); }
        catch (OperationCanceledException) { /* shutting down */ }
    }

    private async Task RunOneAsync(int songId, CancellationToken ct)
    {
        _active[songId] = new MediaProgress(songId, "", MediaStatus.Pending, null);
        try
        {
            using var scope = scopes.CreateScope();
            await scope.ServiceProvider.GetRequiredService<MediaProcessor>().ProcessAsync(songId, p =>
            {
                if (p.Stage is MediaStatus.Ready or MediaStatus.Failed) _active.TryRemove(songId, out _);
                else _active[songId] = p;
                events.Publish(AdminEvents.PipelineProgress, p);
            }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // song was put back to Pending by the processor
        }
#pragma warning disable CA1031 // a crash in one song must not stop the pipeline
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Log.Crashed(log, ex, songId);
        }
        finally
        {
            _active.TryRemove(songId, out _);
            Wake(); // look for the next song
        }
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "Resuming {Count} interrupted download(s)")]
        public static partial void Resumed(ILogger logger, int count);

        [LoggerMessage(Level = LogLevel.Error, Message = "Media pipeline crashed on song {SongId}")]
        public static partial void Crashed(ILogger logger, Exception ex, int songId);
    }
}

/// <summary>Runs import listings (and interrupted commits) in the background, one at a time.</summary>
internal sealed partial class ImportWorker(IServiceScopeFactory scopes, IYoutubeLister lister, ILogger<ImportWorker> log) : BackgroundService
{
    private readonly Channel<(Guid Id, bool Commit)> _jobs = Channel.CreateUnbounded<(Guid, bool)>();

    public void EnqueueListing(Guid jobId) => _jobs.Writer.TryWrite((jobId, false));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        using (var scope = scopes.CreateScope())
        {
            var (listing, importing) = await scope.ServiceProvider.GetRequiredService<ImportService>().UnfinishedJobsAsync(stoppingToken);
            foreach (var id in listing) _jobs.Writer.TryWrite((id, false));
            foreach (var id in importing) _jobs.Writer.TryWrite((id, true));
        }

        await foreach (var (id, commit) in _jobs.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                using var scope = scopes.CreateScope();
                var imports = scope.ServiceProvider.GetRequiredService<ImportService>();
                if (commit) await imports.CommitAsync(id, stoppingToken);
                else await imports.RunListingAsync(id, lister, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // keep the worker alive for the next job
            catch (Exception ex)
#pragma warning restore CA1031
            {
                Log.Failed(log, ex, id);
            }
        }
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Error, Message = "Import job {JobId} crashed")]
        public static partial void Failed(ILogger logger, Exception ex, Guid jobId);
    }
}
