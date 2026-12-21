using System.Text.Json;
using System.Text.Json.Serialization;
using HSKaraoke.Core.Domain;

namespace HSKaraoke.Core.Import;

/// <summary>An artist credit in an import draft.</summary>
public sealed record DraftArtist(string NameNative, string? NameLatin, ArtistRole Role = ArtistRole.Primary);

/// <summary>
/// The proposed song for one import item, stored as JSON in <see cref="ImportItem.ParsedJson"/>.
/// The parser fills it in; the admin may edit the song fields in the review grid before committing.
/// </summary>
public sealed record ImportDraft
{
    // ---- Editable song fields ----
    public required string TitleNative { get; init; }
    public string? TitleLatin { get; init; }
    public string? TitleEnglish { get; init; }
    public string? Language { get; init; }
    public string? Genre { get; init; }
    public IReadOnlyList<DraftArtist> Artists { get; init; } = [];

    // ---- From the parser / listing (read-only in the UI) ----
    public IReadOnlyList<string> ReviewReasons { get; init; } = [];
    public string? Alias { get; init; }
    public string? Source { get; init; }
    public int? DurationSeconds { get; init; }
    public long? ViewCount { get; init; }
    public string? ChannelName { get; init; }
    public string? ChannelId { get; init; }

    /// <summary>Existing provider id, or null when a new provider <see cref="ProviderName"/> will be created.</summary>
    public int? ProviderId { get; init; }
    public string? ProviderName { get; init; }
    public string? ProviderPattern { get; init; }

    /// <summary>True once an admin has changed anything: the song is then saved as Verified.</summary>
    public bool Edited { get; init; }

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static ImportDraft? FromJson(string? json) =>
        string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<ImportDraft>(json, Json);
}

/// <summary>An admin's edit to one review-grid row. Null fields are left unchanged.</summary>
public sealed record ImportItemEdit(
    ImportItemAction? Action = null,
    string? TitleNative = null,
    string? TitleLatin = null,
    string? TitleEnglish = null,
    string? Language = null,
    string? Genre = null,
    IReadOnlyList<DraftArtist>? Artists = null);
