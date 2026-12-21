using System.Globalization;
using HSKaraoke.Core.Domain;
using HSKaraoke.Core.Import;
using Microsoft.EntityFrameworkCore;

namespace HSKaraoke.Core.Library;

public sealed record SheetFieldChange(string Field, string From, string To);

public sealed record SheetRowChange(int Row, int Id, string Title, IReadOnlyList<SheetFieldChange> Fields);

public sealed record SheetRowError(int Row, int? Id, string Message);

/// <summary>Outcome of checking (and maybe applying) an uploaded library sheet.</summary>
public sealed record SheetImportResult(
    int Rows,
    int Unchanged,
    IReadOnlyList<SheetRowChange> Changes,
    IReadOnlyList<SheetRowError> Errors,
    IReadOnlyList<string> IgnoredColumns,
    bool Applied,
    int Updated);

/// <summary>
/// The library as a spreadsheet: export every song, let a person (or an LLM) fill in titles, artists,
/// language and so on, then upload it again. Rows are matched by <c>id</c>; only cells that differ change.
/// </summary>
public sealed partial class LibraryEditor
{
    public const string SongsSheet = "Songs";
    private static readonly char[] ArtistSeparators = [';', '\n', '\r'];
    private static readonly string[] FeaturedPrefixes = ["ft.", "feat.", "featuring ", "ft ", "feat "];

    /// <summary>Spreadsheet columns, in export order. Editable ones are applied on import.</summary>
    public static readonly IReadOnlyList<(string Name, bool Editable, double Width, string Help)> SheetColumns =
    [
        ("id", false, 7, "Song number. Do not change: it is how rows are matched on upload."),
        ("youtube_title", false, 60, "The video's title on YouTube, as downloaded. Read-only: use it to work out the fields below."),
        ("provider", false, 18, "Karaoke channel the video came from. Read-only."),
        ("youtube_video_id", false, 14, "Read-only."),
        ("duration", false, 9, "Length (m:ss). Read-only."),
        ("media_status", false, 12, "Download state. Read-only."),
        ("metadata_status", false, 13, "auto = guessed from the title, needsReview = the guess was unsure, verified = checked by a person (or set by an upload). Read-only."),
        ("title_native", true, 34, "REQUIRED. The song title in its original script, e.g. 사랑했나봐, 千本桜, Bohemian Rhapsody."),
        ("title_latin", true, 30, "Romanized title, only when title_native is not in Latin letters (e.g. Saranghaenabwa, Senbonzakura). Leave empty otherwise."),
        ("title_english", true, 30, "English translation of the title, only when it is not already English. Leave empty otherwise."),
        ("artists", true, 36, "Performing artists separated by ';'. Write each as  Native / Latin  (the Latin part only when the native name is not in Latin letters). Prefix featured artists with 'ft. '. Example: 아이유 / IU; ft. 수지 / Suzy"),
        ("language", true, 10, "Language of the lyrics as a short tag: en, ko, ja, zh, zh-Hans, zh-Hant, es, tl, vi, …"),
        ("genre", true, 14, "Optional, e.g. K-pop, J-pop, Rock, Ballad, Musical, Disney, OPM."),
        ("release_year", true, 12, "Year the original song came out (not the karaoke video), 1900–2100. Leave empty if unsure."),
        ("visible", true, 9, "yes = guests can find and queue it, no = hidden."),
    ];

    /// <summary>Every song plus an instructions sheet, as an .xlsx workbook.</summary>
    public async Task WriteSheetAsync(Stream output, CancellationToken ct = default)
    {
        var songs = await Rows().OrderBy(s => s.Id).ToListAsync(ct);
        var rows = songs.Select(ToRow).Select(s => (IReadOnlyList<object?>)
        [
            s.Id, s.YoutubeTitleRaw, s.Provider, s.YoutubeVideoId,
            s.DurationSeconds is { } d ? $"{d / 60}:{d % 60:00}" : null,
            Camel(s.MediaStatus.ToString()), Camel(s.MetadataStatus.ToString()),
            s.TitleNative, s.TitleLatin, s.TitleEnglish, FormatArtists(s.Artists), s.Language, s.Genre, s.ReleaseYear,
            s.IsEnabled ? "yes" : "no",
        ]).ToList();

        var songsSheet = new SheetData(SongsSheet, [.. SheetColumns.Select(c => c.Name)], rows)
        {
            ReadOnlyColumns = SheetColumns.Select((c, i) => (c, i)).Where(x => !x.c.Editable).Select(x => x.i).ToHashSet(),
            Widths = [.. SheetColumns.Select(c => c.Width)],
        };
        List<IReadOnlyList<object?>> help =
        [
            ["How to use this file"],
            ["1. Edit the white columns on the Songs sheet. Grey columns are for reference and are ignored on upload."],
            ["2. Keep the id column and the header row as they are. You may delete rows you don't want to change, or whole columns you don't want to touch."],
            ["3. An empty cell clears that field (except title_native, which is required)."],
            ["4. Save as .xlsx (or .csv) and upload it on the admin page: Library → IMPORT SHEET. You get a preview before anything changes."],
            ["5. Updated songs are marked verified."],
            [""],
            ["Prompt idea for an AI assistant: \"For each row of the Songs sheet, read youtube_title and fill in title_native, title_latin, title_english, artists, language, genre and release_year following the column notes on the Instructions sheet. Do not change id. Return the sheet in the same format.\""],
            [""],
            ["Column", "Editable", "What goes in it"],
            .. SheetColumns.Select(c => (IReadOnlyList<object?>)[c.Name, c.Editable ? "yes" : "no", c.Help]),
        ];
        var helpSheet = new SheetData("Instructions", ["HS Karaoke library sheet", "", ""], help) { Widths = [20, 10, 110] };
        Spreadsheet.WriteXlsx(output, [songsSheet, helpSheet]);
    }

    /// <summary>
    /// Compares an uploaded sheet with the library. With <paramref name="apply"/> the valid changed rows are
    /// saved (rows with errors are skipped); without it nothing is written.
    /// </summary>
    /// <exception cref="SpreadsheetException">The file can't be read or has no id column.</exception>
    public async Task<SheetImportResult> ImportSheetAsync(Stream input, bool apply, CancellationToken ct = default)
    {
        var table = Spreadsheet.Read(input, SongsSheet);
        if (table.Count == 0) throw new SpreadsheetException("The sheet is empty.");
        var header = table[0].Select(h => h.Trim().ToLowerInvariant().Replace(' ', '_')).ToArray();
        var col = new Dictionary<string, int>();
        for (var i = 0; i < header.Length; i++)
            if (header[i].Length > 0) col.TryAdd(header[i], i);
        if (!col.ContainsKey("id")) throw new SpreadsheetException("The sheet has no 'id' column. Export the library first and edit that file.");
        var editable = SheetColumns.Where(c => c.Editable).Select(c => c.Name).Where(col.ContainsKey).ToList();
        if (editable.Count == 0) throw new SpreadsheetException("The sheet has none of the editable columns (title_native, artists, language, …).");
        var known = SheetColumns.Select(c => c.Name).ToHashSet();
        var ignored = col.Keys.Where(k => !known.Contains(k)).ToList();

        var current = (await Rows().ToListAsync(ct)).Select(ToRow).ToDictionary(s => s.Id);
        var changes = new List<SheetRowChange>();
        var errors = new List<SheetRowError>();
        var edits = new List<(int Id, SongEdit Edit)>();
        var seen = new HashSet<int>();
        var unchanged = 0;
        var dataRows = 0;

        for (var r = 1; r < table.Count; r++)
        {
            var cells = table[r];
            string Cell(string name) => col.TryGetValue(name, out var i) && i < cells.Length ? cells[i].Trim() : "";
            if (cells.All(string.IsNullOrWhiteSpace)) continue;
            dataRows++;
            var rowNo = r + 1;   // as Excel numbers it

            if (!TryInt(Cell("id"), out var id)) { errors.Add(new(rowNo, null, "id is missing or not a number")); continue; }
            if (!seen.Add(id)) { errors.Add(new(rowNo, id, "this id appears more than once")); continue; }
            if (!current.TryGetValue(id, out var song)) { errors.Add(new(rowNo, id, "no song has this id (deleted?)")); continue; }

            var problems = new List<string>();
            var edit = new SongEdit(song.TitleNative, song.TitleLatin, song.TitleEnglish, song.Language, song.Genre,
                song.ReleaseYear, song.ProviderId, song.IsEnabled, song.Artists);
            var fields = new List<SheetFieldChange>();
            void Text(string name, string? before, Func<string?, SongEdit> set)
            {
                if (!col.ContainsKey(name)) return;
                var after = Clean(Cell(name), 500);
                if (string.Equals(after, before, StringComparison.Ordinal)) return;
                edit = set(after);
                fields.Add(new(name, before ?? "", after ?? ""));
            }

            Text("title_native", song.TitleNative, v => edit with { TitleNative = v ?? "" });
            Text("title_latin", song.TitleLatin, v => edit with { TitleLatin = v });
            Text("title_english", song.TitleEnglish, v => edit with { TitleEnglish = v });
            Text("language", song.Language, v => edit with { Language = v });
            Text("genre", song.Genre, v => edit with { Genre = v });
            if (col.ContainsKey("artists"))
            {
                var parsed = ParseArtists(Cell("artists"));
                string before = FormatArtists(song.Artists), after = FormatArtists(parsed);
                if (before != after) { edit = edit with { Artists = parsed }; fields.Add(new("artists", before, after)); }
            }
            if (col.ContainsKey("release_year"))
            {
                var raw = Cell("release_year");
                int? year = null;
                if (raw.Length > 0 && TryInt(raw, out var y)) year = y;
                else if (raw.Length > 0) problems.Add($"release_year '{raw}' is not a year");
                if (raw.Length == 0 || year is not null)
                    if (year != song.ReleaseYear)
                    {
                        edit = edit with { ReleaseYear = year };
                        fields.Add(new("release_year", song.ReleaseYear?.ToString(CultureInfo.InvariantCulture) ?? "", year?.ToString(CultureInfo.InvariantCulture) ?? ""));
                    }
            }
            if (col.ContainsKey("visible") && Cell("visible") is { Length: > 0 } vis)
            {
                bool? visible = vis.ToLowerInvariant() switch
                {
                    "yes" or "y" or "true" or "1" or "visible" or "shown" => true,
                    "no" or "n" or "false" or "0" or "hidden" => false,
                    _ => null,
                };
                if (visible is null) problems.Add($"visible '{vis}' should be yes or no");
                else if (visible != song.IsEnabled)
                {
                    edit = edit with { IsEnabled = visible.Value };
                    fields.Add(new("visible", song.IsEnabled ? "yes" : "no", visible.Value ? "yes" : "no"));
                }
            }

            if (fields.Count == 0 && problems.Count == 0) { unchanged++; continue; }
            if (fields.Count > 0 && Validate(edit) is { } invalid) problems.Add(invalid);
            if (problems.Count > 0) { errors.Add(new(rowNo, id, string.Join("; ", problems))); continue; }
            changes.Add(new(rowNo, id, edit.TitleNative, fields));
            edits.Add((id, edit));
        }

        var updated = 0;
        if (apply && edits.Count > 0)
        {
            foreach (var (id, edit) in edits)
            {
                db.ChangeTracker.Clear();
                var (row, error) = await UpdateAsync(id, edit, notify: false, ct);
                if (row is not null) updated++;
                else errors.Add(new(changes.First(c => c.Id == id).Row, id, error ?? "the song was deleted meanwhile"));
            }
            events.Publish(AdminEvents.LibraryChanged, new { bulk = true, updated });
        }
        return new SheetImportResult(dataRows, unchanged, changes, errors, ignored, apply, updated);
    }

    /// <summary>"Native / Latin; ft. Native / Latin" (the same text the edit dialog uses, on one line).</summary>
    public static string FormatArtists(IEnumerable<DraftArtist> artists) =>
        string.Join("; ", artists
            .Where(a => !string.IsNullOrWhiteSpace(a.NameNative))
            .OrderBy(a => a.Role)
            .Select(a => (a.Role == ArtistRole.Featured ? "ft. " : "") + a.NameNative.Trim()
                         + (string.IsNullOrWhiteSpace(a.NameLatin) ? "" : " / " + a.NameLatin.Trim())));

    public static IReadOnlyList<DraftArtist> ParseArtists(string? text)
    {
        var list = new List<DraftArtist>();
        foreach (var raw in (text ?? "").Split(ArtistSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var s = raw;
            var role = ArtistRole.Primary;
            foreach (var prefix in FeaturedPrefixes)
                if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { role = ArtistRole.Featured; s = s[prefix.Length..].Trim(); break; }
            var slash = s.IndexOf(" / ", StringComparison.Ordinal);
            var native = (slash < 0 ? s : s[..slash]).Trim();
            var latin = slash < 0 ? null : s[(slash + 3)..].Trim();
            if (native.Length > 0) list.Add(new DraftArtist(native, string.IsNullOrEmpty(latin) ? null : latin, role));
        }
        return list;
    }

    private static bool TryInt(string s, out int value)
    {
        value = 0;
        if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) || d != Math.Floor(d) || d is < int.MinValue or > int.MaxValue) return false;
        value = (int)d;
        return true;
    }

    private static string Camel(string s) => s.Length == 0 ? s : char.ToLowerInvariant(s[0]) + s[1..];
}
