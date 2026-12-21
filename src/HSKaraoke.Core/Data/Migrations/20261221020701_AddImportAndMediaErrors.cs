using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HSKaraoke.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddImportAndMediaErrors : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "MediaError",
                table: "songs",
                type: "TEXT",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Title",
                table: "import_jobs",
                type: "TEXT",
                maxLength: 500,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MediaError",
                table: "songs");

            migrationBuilder.DropColumn(
                name: "Title",
                table: "import_jobs");
        }
    }
}
