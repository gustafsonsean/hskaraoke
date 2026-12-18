using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HSKaraoke.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class InitialSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "artists",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    NameNative = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    NameLatin = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
                    SortName = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_artists", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "providers",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    YoutubeChannelId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    TitlePattern = table.Column<string>(type: "TEXT", nullable: true),
                    FeaturedSeparators = table.Column<string>(type: "TEXT", nullable: true),
                    DefaultLanguage = table.Column<string>(type: "TEXT", maxLength: 20, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_providers", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "settings",
                columns: table => new
                {
                    Key = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    Value = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_settings", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "import_jobs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    SourceUrl = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: false),
                    ProviderId = table.Column<int>(type: "INTEGER", nullable: true),
                    Status = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    Total = table.Column<int>(type: "INTEGER", nullable: false),
                    Done = table.Column<int>(type: "INTEGER", nullable: false),
                    Failed = table.Column<int>(type: "INTEGER", nullable: false),
                    Message = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    FinishedAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_import_jobs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_import_jobs_providers_ProviderId",
                        column: x => x.ProviderId,
                        principalTable: "providers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "songs",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    TitleNative = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    TitleLatin = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    TitleEnglish = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    Language = table.Column<string>(type: "TEXT", maxLength: 20, nullable: true),
                    ProviderId = table.Column<int>(type: "INTEGER", nullable: true),
                    YoutubeVideoId = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    YoutubeTitleRaw = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    DurationSeconds = table.Column<int>(type: "INTEGER", nullable: true),
                    ThumbnailUrl = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: true),
                    Genre = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    ReleaseYear = table.Column<int>(type: "INTEGER", nullable: true),
                    MediaPath = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: true),
                    MediaStatus = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    SpectrumPath = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: true),
                    LoudnessLufs = table.Column<double>(type: "REAL", nullable: true),
                    MetadataStatus = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    IsEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_songs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_songs_providers_ProviderId",
                        column: x => x.ProviderId,
                        principalTable: "providers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "import_items",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    JobId = table.Column<Guid>(type: "TEXT", nullable: false),
                    YoutubeVideoId = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    RawTitle = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    ParsedJson = table.Column<string>(type: "TEXT", nullable: true),
                    Action = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    Error = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    SongId = table.Column<int>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_import_items", x => x.Id);
                    table.ForeignKey(
                        name: "FK_import_items_import_jobs_JobId",
                        column: x => x.JobId,
                        principalTable: "import_jobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "play_history",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    SongId = table.Column<int>(type: "INTEGER", nullable: false),
                    Nickname = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    PlayedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Completed = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_play_history", x => x.Id);
                    table.ForeignKey(
                        name: "FK_play_history_songs_SongId",
                        column: x => x.SongId,
                        principalTable: "songs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "queue_entries",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    SongId = table.Column<int>(type: "INTEGER", nullable: false),
                    Nickname = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    GuestToken = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    Position = table.Column<int>(type: "INTEGER", nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    EndedAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_queue_entries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_queue_entries_songs_SongId",
                        column: x => x.SongId,
                        principalTable: "songs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "song_artists",
                columns: table => new
                {
                    SongId = table.Column<int>(type: "INTEGER", nullable: false),
                    ArtistId = table.Column<int>(type: "INTEGER", nullable: false),
                    Role = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    Position = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_song_artists", x => new { x.SongId, x.ArtistId, x.Role });
                    table.ForeignKey(
                        name: "FK_song_artists_artists_ArtistId",
                        column: x => x.ArtistId,
                        principalTable: "artists",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_song_artists_songs_SongId",
                        column: x => x.SongId,
                        principalTable: "songs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "song_stats",
                columns: table => new
                {
                    SongId = table.Column<int>(type: "INTEGER", nullable: false),
                    ViewsLatest = table.Column<long>(type: "INTEGER", nullable: false),
                    ViewsDelta1d = table.Column<long>(type: "INTEGER", nullable: true),
                    ViewsDelta7d = table.Column<long>(type: "INTEGER", nullable: true),
                    ViewsDelta30d = table.Column<long>(type: "INTEGER", nullable: true),
                    LocalPlays30d = table.Column<int>(type: "INTEGER", nullable: false),
                    LocalReserves30d = table.Column<int>(type: "INTEGER", nullable: false),
                    HotnessScore = table.Column<double>(type: "REAL", nullable: false),
                    HotRank = table.Column<int>(type: "INTEGER", nullable: true),
                    HotRankPrev = table.Column<int>(type: "INTEGER", nullable: true),
                    ComputedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_song_stats", x => x.SongId);
                    table.ForeignKey(
                        name: "FK_song_stats_songs_SongId",
                        column: x => x.SongId,
                        principalTable: "songs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "view_snapshots",
                columns: table => new
                {
                    SongId = table.Column<int>(type: "INTEGER", nullable: false),
                    CapturedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ViewCount = table.Column<long>(type: "INTEGER", nullable: false),
                    LikeCount = table.Column<long>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_view_snapshots", x => new { x.SongId, x.CapturedAt });
                    table.ForeignKey(
                        name: "FK_view_snapshots_songs_SongId",
                        column: x => x.SongId,
                        principalTable: "songs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_artists_NameLatin",
                table: "artists",
                column: "NameLatin");

            migrationBuilder.CreateIndex(
                name: "IX_artists_NameNative",
                table: "artists",
                column: "NameNative",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_import_items_JobId_YoutubeVideoId",
                table: "import_items",
                columns: new[] { "JobId", "YoutubeVideoId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_import_jobs_CreatedAt",
                table: "import_jobs",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_import_jobs_ProviderId",
                table: "import_jobs",
                column: "ProviderId");

            migrationBuilder.CreateIndex(
                name: "IX_play_history_PlayedAt",
                table: "play_history",
                column: "PlayedAt");

            migrationBuilder.CreateIndex(
                name: "IX_play_history_SongId_PlayedAt",
                table: "play_history",
                columns: new[] { "SongId", "PlayedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_providers_Name",
                table: "providers",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_providers_YoutubeChannelId",
                table: "providers",
                column: "YoutubeChannelId");

            migrationBuilder.CreateIndex(
                name: "IX_queue_entries_SongId",
                table: "queue_entries",
                column: "SongId");

            migrationBuilder.CreateIndex(
                name: "IX_queue_entries_Status_Position",
                table: "queue_entries",
                columns: new[] { "Status", "Position" });

            migrationBuilder.CreateIndex(
                name: "IX_song_artists_ArtistId",
                table: "song_artists",
                column: "ArtistId");

            migrationBuilder.CreateIndex(
                name: "IX_song_stats_HotRank",
                table: "song_stats",
                column: "HotRank");

            migrationBuilder.CreateIndex(
                name: "IX_songs_CreatedAt",
                table: "songs",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_songs_Language",
                table: "songs",
                column: "Language");

            migrationBuilder.CreateIndex(
                name: "IX_songs_MediaStatus",
                table: "songs",
                column: "MediaStatus");

            migrationBuilder.CreateIndex(
                name: "IX_songs_MetadataStatus",
                table: "songs",
                column: "MetadataStatus");

            migrationBuilder.CreateIndex(
                name: "IX_songs_ProviderId",
                table: "songs",
                column: "ProviderId");

            migrationBuilder.CreateIndex(
                name: "IX_songs_YoutubeVideoId",
                table: "songs",
                column: "YoutubeVideoId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_view_snapshots_CapturedAt",
                table: "view_snapshots",
                column: "CapturedAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "import_items");

            migrationBuilder.DropTable(
                name: "play_history");

            migrationBuilder.DropTable(
                name: "queue_entries");

            migrationBuilder.DropTable(
                name: "settings");

            migrationBuilder.DropTable(
                name: "song_artists");

            migrationBuilder.DropTable(
                name: "song_stats");

            migrationBuilder.DropTable(
                name: "view_snapshots");

            migrationBuilder.DropTable(
                name: "import_jobs");

            migrationBuilder.DropTable(
                name: "artists");

            migrationBuilder.DropTable(
                name: "songs");

            migrationBuilder.DropTable(
                name: "providers");
        }
    }
}
