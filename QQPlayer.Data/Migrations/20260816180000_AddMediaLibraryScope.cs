using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace QQPlayer.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddMediaLibraryScope : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "LibraryId",
                table: "MediaFile",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "Directory",
                table: "MediaFile",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateIndex(
                name: "IX_MediaFile_LibraryId_Directory",
                table: "MediaFile",
                columns: new[] { "LibraryId", "Directory" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_MediaFile_LibraryId_Directory",
                table: "MediaFile");

            migrationBuilder.DropColumn(
                name: "LibraryId",
                table: "MediaFile");

            migrationBuilder.DropColumn(
                name: "Directory",
                table: "MediaFile");
        }
    }
}
