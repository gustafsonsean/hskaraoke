using System.Globalization;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using HSKaraoke.Core.Import;
using HSKaraoke.Core.Queue;

namespace HSKaraoke.Server.Live;

internal sealed record KaraokeEvent(string Type, long Revision, object? Data);

/// <summary>
/// Fans queue events out to every connected phone and the player over Server-Sent Events.
/// Each subscriber has its own small buffer (oldest dropped when full), so a slow or sleeping
/// phone never holds up anyone else. Clients re-read state on any event, so a dropped event only
/// delays a refresh.
/// </summary>
internal sealed class EventBroadcaster : IKaraokeEvents
{
    public static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(20);
    private const int BufferPerClient = 64;

    /// <summary>Import/library/pipeline chatter only goes to the admin stream.</summary>
    private static readonly HashSet<string> AdminOnly = [AdminEvents.ImportChanged, AdminEvents.LibraryChanged, AdminEvents.PipelineProgress];

    private readonly Lock _lock = new();
    private readonly Dictionary<Channel<KaraokeEvent>, bool> _subscribers = [];
    private long _revision;

    public int SubscriberCount
    {
        get { lock (_lock) return _subscribers.Count; }
    }

    public void Publish(string type, object? data = null)
    {
        KaraokeEvent e;
        KeyValuePair<Channel<KaraokeEvent>, bool>[] subscribers;
        lock (_lock)
        {
            e = new KaraokeEvent(type, ++_revision, data);
            subscribers = [.. _subscribers];
        }
        var adminOnly = AdminOnly.Contains(type);
        foreach (var (s, admin) in subscribers)
            if (admin || !adminOnly) s.Writer.TryWrite(e);
    }

    /// <summary>"hello" first (clients load full state on it), then events, with a "ping" when idle.</summary>
    /// <param name="admin">Also receive admin-only events (imports, library, pipeline).</param>
    /// <param name="ct">Ends the stream.</param>
    public async IAsyncEnumerable<SseItem<KaraokeEvent>> StreamAsync(bool admin, [EnumeratorCancellation] CancellationToken ct)
    {
        var channel = Channel.CreateBounded<KaraokeEvent>(new BoundedChannelOptions(BufferPerClient)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });
        long revision;
        lock (_lock)
        {
            _subscribers.Add(channel, admin);
            revision = _revision;
        }
        try
        {
            yield return Item(new KaraokeEvent("hello", revision, null));
            while (!ct.IsCancellationRequested)
            {
                var next = await ReadOrTimeoutAsync(channel.Reader, ct);
                yield return Item(next ?? new KaraokeEvent("ping", Interlocked.Read(ref _revision), null));
            }
        }
        finally
        {
            lock (_lock) _subscribers.Remove(channel);
        }
    }

    private static async Task<KaraokeEvent?> ReadOrTimeoutAsync(ChannelReader<KaraokeEvent> reader, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(KeepAlive);
        try
        {
            return await reader.ReadAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private static SseItem<KaraokeEvent> Item(KaraokeEvent e) =>
        new(e, e.Type) { EventId = e.Revision.ToString(CultureInfo.InvariantCulture) };
}
