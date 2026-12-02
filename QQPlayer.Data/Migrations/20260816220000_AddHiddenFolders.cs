using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using QQPlayer.Data;

#nullable disable

namespace QQPlayer.Data.Migrations
{
    [DbContext(typeof(QplayerDbContext))]
    [Migration("20260816220000_AddHiddenFolders")]
    public partial class AddHiddenFolders : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "HiddenFolder",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    LibraryId = table.Column<int>(type: "INTEGER", nullable: false),
                    Path = table.Column<string>(type: "TEXT", nullable: false),
                    HiddenAt = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HiddenFolder", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_HiddenFolder_LibraryId_Path",
                table: "HiddenFolder",
                columns: new[] { "LibraryId", "Path" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "HiddenFolder");
        }
    }
}
