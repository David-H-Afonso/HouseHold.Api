using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Watchboard.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class KomgaLibrary : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "KomgaOrigin",
                table: "Users",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "KomgaProtectedKey",
                table: "Users",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "KomgaSeriesId",
                table: "Manga",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "KomgaReadings",
                columns: table => new
                {
                    OwnerId = table.Column<Guid>(type: "TEXT", nullable: false),
                    SeriesId = table.Column<string>(type: "TEXT", nullable: false),
                    Title = table.Column<string>(type: "TEXT", nullable: false),
                    LatestLabel = table.Column<string>(type: "TEXT", nullable: true),
                    LatestBookTitle = table.Column<string>(type: "TEXT", nullable: true),
                    LastAttemptAt = table.Column<long>(type: "INTEGER", nullable: true),
                    LastSuccessAt = table.Column<long>(type: "INTEGER", nullable: true),
                    Error = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KomgaReadings", x => new { x.OwnerId, x.SeriesId });
                    table.ForeignKey(
                        name: "FK_KomgaReadings_Users_OwnerId",
                        column: x => x.OwnerId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Manga_OwnerId_KomgaSeriesId",
                table: "Manga",
                columns: new[] { "OwnerId", "KomgaSeriesId" });

            migrationBuilder.AddForeignKey(
                name: "FK_Manga_KomgaReadings_OwnerId_KomgaSeriesId",
                table: "Manga",
                columns: new[] { "OwnerId", "KomgaSeriesId" },
                principalTable: "KomgaReadings",
                principalColumns: new[] { "OwnerId", "SeriesId" },
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("A downgrade would discard Komga connections and series links. Restore the complete pre-migration snapshot with its corresponding Watchboard build instead.");
        }
    }
}
