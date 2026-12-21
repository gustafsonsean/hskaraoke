namespace HSKaraoke.Core.Domain;

/// <summary>Entities that get CreatedAt/UpdatedAt maintained automatically on save.</summary>
public interface ITimestamped
{
    DateTime CreatedAt { get; set; }
    DateTime UpdatedAt { get; set; }
}

/// <summary>A karaoke content source such as a YouTube channel (Sing King, KY Karaoke, TJ…).</summary>
public class Provider
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public string? YoutubeChannelId { get; set; }

    /// <summary>Regex with named groups (artist, title) for this provider's video titles.</summary>
    public string? TitlePattern { get; set; }

    /// <summary>Pipe-separated tokens that introduce featured artists, e.g. "feat.|ft.|featuring|with|x|&amp;".</summary>
    public string? FeaturedSeparators { get; set; }

    /// <summary>BCP-47 tag used when detection is inconclusive.</summary>
    public string? DefaultLanguage { get; set; }

    public List<Song> Songs { get; } = [];
}

public class Artist
{
    public int Id { get; set; }

    /// <summary>Name in its own script, e.g. 아이유. Unique.</summary>
    public required string NameNative { get; set; }

    /// <summary>Romanized / Latin-script name, e.g. IU.</summary>
    public string? NameLatin { get; set; }

    public string? SortName { get; set; }

    public List<SongArtist> Songs { get; } = [];
}

public class Song : ITimestamped
{
    public int Id { get; set; }

    public required string TitleNative { get; set; }
    public string? TitleLatin { get; set; }
    public string? TitleEnglish { get; set; }

    /// <summary>BCP-47 language tag: en, ko, ja, zh-Hans, es, tl…</summary>
    public string? Language { get; set; }

    public int? ProviderId { get; set; }
    public Provider? Provider { get; set; }

    /// <summary>11-character YouTube video id. Unique when present.</summary>
    public string? YoutubeVideoId { get; set; }

    /// <summary>Original YouTube title, kept so metadata can be re-parsed later.</summary>
    public string? YoutubeTitleRaw { get; set; }

    public int? DurationSeconds { get; set; }
    public string? ThumbnailUrl { get; set; }
    public string? Genre { get; set; }
    public int? ReleaseYear { get; set; }

    /// <summary>Path relative to the media root.</summary>
    public string? MediaPath { get; set; }
    public MediaStatus MediaStatus { get; set; } = MediaStatus.Pending;

    /// <summary>Why the last download/processing attempt failed (shown in the admin library).</summary>
    public string? MediaError { get; set; }

    /// <summary>Path (relative to the spectra root) of the precomputed song spectrum.</summary>
    public string? SpectrumPath { get; set; }

    /// <summary>Integrated loudness measured at import, used for playback normalization.</summary>
    public double? LoudnessLufs { get; set; }

    public MetadataStatus MetadataStatus { get; set; } = MetadataStatus.Auto;
    public bool IsEnabled { get; set; } = true;

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public List<SongArtist> Artists { get; } = [];
    public SongStats? Stats { get; set; }
}

/// <summary>Links a song to an artist as primary or featured, in display order.</summary>
public class SongArtist
{
    public int SongId { get; set; }
    public Song Song { get; set; } = null!;

    public int ArtistId { get; set; }
    public Artist Artist { get; set; } = null!;

    public ArtistRole Role { get; set; }

    /// <summary>0-based display order within the role.</summary>
    public int Position { get; set; }
}
