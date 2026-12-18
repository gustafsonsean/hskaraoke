namespace HSKaraoke.Core.Domain;

/// <summary>Lifecycle of a song's local media file. Stored as text.</summary>
public enum MediaStatus
{
    Pending,
    Downloading,
    Normalizing,
    Ready,
    Failed,
    Missing,
}

/// <summary>How much a human has checked the song's metadata. Stored as text.</summary>
public enum MetadataStatus
{
    Auto,
    NeedsReview,
    Verified,
}

public enum ArtistRole
{
    Primary,
    Featured,
}

public enum QueueStatus
{
    Queued,
    Playing,
    Played,
    Skipped,
    Removed,
}

public enum ImportKind
{
    SingleVideo,
    Playlist,
    Channel,
    LegacyV3,
}

public enum ImportJobStatus
{
    Pending,
    Listing,
    AwaitingReview,
    Importing,
    Done,
    Failed,
    Cancelled,
}

/// <summary>What the admin decided to do with one item in an import review grid.</summary>
public enum ImportItemAction
{
    Import,
    Skip,
    Duplicate,
}

public enum ImportItemStatus
{
    Pending,
    Imported,
    Skipped,
    Failed,
}
