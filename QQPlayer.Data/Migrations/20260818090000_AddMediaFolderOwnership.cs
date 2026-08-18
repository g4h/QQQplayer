using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using QQPlayer.Data;

#nullable disable

namespace QQPlayer.Data.Migrations
{
    [DbContext(typeof(QplayerDbContext))]
    [Migration("20260818090000_AddMediaFolderOwnership")]
    public partial class AddMediaFolderOwnership : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "LibraryFolderId",
                table: "MediaFile",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_MediaFile_LibraryFolderId",
                table: "MediaFile",
                column: "LibraryFolderId");

            migrationBuilder.CreateIndex(
                name: "IX_PlaybackHistory_Completed_LastPlayedAt",
                table: "PlaybackHistory",
                columns: new[] { "Completed", "LastPlayedAt" });


            migrationBuilder.Sql("""
                UPDATE MediaFile
                SET LibraryFolderId = (
                    SELECT lf.Id
                    FROM LibraryFolder AS lf
                    WHERE lf.LibraryId = MediaFile.LibraryId
                      AND (
                          MediaFile.Path = RTRIM(lf.Path, '\\/')
                          OR MediaFile.Path LIKE RTRIM(lf.Path, '\\/') || '\\%'
                          OR MediaFile.Path LIKE RTRIM(lf.Path, '\\/') || '/%'
                      )
                    ORDER BY LENGTH(RTRIM(lf.Path, '\\/')) DESC, lf.Id ASC
                    LIMIT 1
                );
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_MediaFile_LibraryFolderId",
                table: "MediaFile");


            migrationBuilder.DropIndex(
                name: "IX_PlaybackHistory_Completed_LastPlayedAt",
                table: "PlaybackHistory");

            migrationBuilder.DropColumn(
                name: "LibraryFolderId",
                table: "MediaFile");
        }
    }
}
