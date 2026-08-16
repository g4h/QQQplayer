using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace QQPlayer.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddLibraries : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Library",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Library", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Library_Name",
                table: "Library",
                column: "Name",
                unique: true);

            // Seed a default library so existing folders have a valid parent.
            migrationBuilder.InsertData(
                table: "Library",
                columns: new[] { "Id", "Name", "CreatedAt" },
                values: new object[] { 1, "默认媒体库", "2026-01-01 00:00:00" });

            migrationBuilder.AddColumn<int>(
                name: "LibraryId",
                table: "LibraryFolder",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            // Attach legacy folders (LibraryId=0) to the default library.
            migrationBuilder.Sql("UPDATE LibraryFolder SET LibraryId = 1 WHERE LibraryId = 0;");

            migrationBuilder.DropIndex(
                name: "IX_LibraryFolder_Path",
                table: "LibraryFolder");

            migrationBuilder.CreateIndex(
                name: "IX_LibraryFolder_LibraryId_Path",
                table: "LibraryFolder",
                columns: new[] { "LibraryId", "Path" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_LibraryFolder_Library_LibraryId",
                table: "LibraryFolder",
                column: "LibraryId",
                principalTable: "Library",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_LibraryFolder_Library_LibraryId",
                table: "LibraryFolder");

            migrationBuilder.DropIndex(
                name: "IX_LibraryFolder_LibraryId_Path",
                table: "LibraryFolder");

            migrationBuilder.CreateIndex(
                name: "IX_LibraryFolder_Path",
                table: "LibraryFolder",
                column: "Path",
                unique: true);

            migrationBuilder.DropColumn(
                name: "LibraryId",
                table: "LibraryFolder");

            migrationBuilder.DropTable(
                name: "Library");
        }
    }
}
