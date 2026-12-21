namespace HSKaraoke.Core.Domain;

/// <summary>One YouTube statistics reading for a song. Append-only time series.</summary>
public class ViewSnapshot
{
    public int SongId { get; set; }
    public Song Song { get; set; } = null!;
    public DateTime CapturedAt { get; set; }
    public long ViewCount { get; set; }
    public long? LikeCount { get; set; }
}

/// <summary>Derived popularity figures, recomputed after each snapshot run.</summary>
public class SongStats
{
    public int SongId { get; set; }
    public Song Song { get; set; } = null!;

    public long ViewsLatest { get; set; }
    public long? ViewsDelta1d { get; set; }
    public long? ViewsDelta7d { get; set; }
    public long? ViewsDelta30d { get; set; }

    public int LocalPlays30d { get; set; }
    public int LocalReserves30d { get; set; }

    public double HotnessScore { get; set; }
    public int? HotRank { get; set; }
    public int? HotRankPrev { get; set; }

    public DateTime ComputedAt { get; set; }
}

public class QueueEntry
{
    public int Id { get; set; }
    public int SongId { get; set; }
    public Song Song { get; set; } = null!;

    public required string Nickname { get; set; }

    /// <summary>Random per-browser token so guests can manage only their own entries.</summary>
    public string? GuestToken { get; set; }

    public int Position { get; set; }
    public QueueStatus Status { get; set; } = QueueStatus.Queued;

    public DateTime CreatedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
}

/// <summary>Every play attempt; the source for local popularity.</summary>
public class PlayHistory
{
    public int Id { get; set; }
    public int SongId { get; set; }
    public Song Song { get; set; } = null!;
    public string? Nickname { get; set; }
    public DateTime PlayedAt { get; set; }

    /// <summary>True only when the song reached its natural end.</summary>
    public bool Completed { get; set; }
}

public class ImportJob
{
    public Guid Id { get; set; }
    public ImportKind Kind { get; set; }
    public required string SourceUrl { get; set; }

    /// <summary>Playlist/channel/video title from the listing.</summary>
    public string? Title { get; set; }
    public int? ProviderId { get; set; }
    public Provider? Provider { get; set; }
    public ImportJobStatus Status { get; set; } = ImportJobStatus.Pending;
    public int Total { get; set; }
    public int Done { get; set; }
    public int Failed { get; set; }
    public string? Message { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? FinishedAt { get; set; }

    public List<ImportItem> Items { get; } = [];
}

public class ImportItem
{
    public int Id { get; set; }
    public Guid JobId { get; set; }
    public ImportJob Job { get; set; } = null!;

    public required string YoutubeVideoId { get; set; }
    public string? RawTitle { get; set; }

    /// <summary>Parser output (titles, artists, language) as JSON, edited in the review grid.</summary>
    public string? ParsedJson { get; set; }

    public ImportItemAction Action { get; set; } = ImportItemAction.Import;
    public ImportItemStatus Status { get; set; } = ImportItemStatus.Pending;
    public string? Error { get; set; }
    public int? SongId { get; set; }
}

/// <summary>Admin-editable runtime setting. Values are JSON.</summary>
public class Setting
{
    public required string Key { get; set; }
    public required string Value { get; set; }
    public DateTime UpdatedAt { get; set; }
}
