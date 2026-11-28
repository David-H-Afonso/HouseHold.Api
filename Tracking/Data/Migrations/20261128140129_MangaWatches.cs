using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchboard.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class MangaWatches : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Manga",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    OwnerId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Provider = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    SourceId = table.Column<string>(type: "TEXT", maxLength: 36, nullable: false),
                    Title = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    SourceUrl = table.Column<string>(type: "TEXT", nullable: false),
                    CoverPath = table.Column<string>(type: "TEXT", nullable: true),
                    LatestChapterKey = table.Column<string>(type: "TEXT", nullable: true),
                    LatestChapterLabel = table.Column<string>(type: "TEXT", nullable: true),
                    LatestChapterUrl = table.Column<string>(type: "TEXT", nullable: true),
                    LatestChapterPublishedAt = table.Column<long>(type: "INTEGER", nullable: true),
                    RecentChapterKeysJson = table.Column<string>(type: "TEXT", nullable: true),
                    HasNewChapter = table.Column<bool>(type: "INTEGER", nullable: false),
                    LastAttemptAt = table.Column<long>(type: "INTEGER", nullable: false),
                    LastSuccessAt = table.Column<long>(type: "INTEGER", nullable: false),
                    Error = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Manga", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Manga_Users_OwnerId",
                        column: x => x.OwnerId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Manga_OwnerId_Provider_SourceId",
                table: "Manga",
                columns: new[] { "OwnerId", "Provider", "SourceId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Manga_Provider_LastAttemptAt",
                table: "Manga",
                columns: new[] { "Provider", "LastAttemptAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("A downgrade would discard manga follows and chapter state. Stop Watchboard and restore the complete pre-migration data/runtime snapshot instead.");
        }
    }
}
