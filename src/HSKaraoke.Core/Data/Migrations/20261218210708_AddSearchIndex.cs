using HSKaraoke.Core.Search;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HSKaraoke.Core.Data.Migrations
{
    /// <summary>
    /// Hand-written: creates the FTS5 search table (EF Core can't model virtual tables).
    /// The index is maintained by <see cref="SearchIndex"/>, not triggers, because it also
    /// carries artist names from other tables.
    /// </summary>
    public partial class AddSearchIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Frozen copy of the DDL at the time of this migration; later changes need a new migration.
            migrationBuilder.Sql(
                "CREATE VIRTUAL TABLE song_search USING fts5(" +
                "title_native, title_latin, title_english, artists, latin_compact, " +
                "tokenize = 'trigram remove_diacritics 1')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TABLE IF EXISTS song_search");
        }
    }
}
