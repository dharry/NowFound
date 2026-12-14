using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NowFound.Infrastructure.FilesMigrations
{
    /// <inheritdoc />
    public partial class AddDirectoryPartialIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_Files_Directories",
                table: "Files",
                columns: new[] { "DirectoryId", "Name", "ModifiedAt" },
                filter: "\"IsDirectory\"");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Files_Directories",
                table: "Files");
        }
    }
}
