using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NowFound.Infrastructure.FilesMigrations
{
    /// <summary>
    /// 作成日時・サイズの検索用の索引を追加する。
    /// 既存の files.db（数千万件）では作成に 1 分前後かかるため、Web の起動時には適用せず、
    /// Indexer の差分実行で適用する（フル再作成では作り直す DB に最初から含まれる）。<see cref="Data.FilesDbSchema"/> を参照。
    /// </summary>
    public partial class AddCreatedAtAndSizeIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_Files_CreatedAt",
                table: "Files",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_Files_Size",
                table: "Files",
                column: "Size");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Files_CreatedAt",
                table: "Files");

            migrationBuilder.DropIndex(
                name: "IX_Files_Size",
                table: "Files");
        }
    }
}
