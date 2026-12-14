using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NowFound.Infrastructure.FilesMigrations
{
    /// <summary>
    /// 検索対象フォルダごとの DB（folder-{Id}.db）のスキーマ。
    ///   - フルパス列はなく、フォルダパス（Directories）とオーナー名（Owners）を別表に 1 回だけ保存する。
    ///   - DB は 1 つのフォルダだけを持つので、エントリにフォルダの Id は持たない。
    ///   - FTS5（trigram: 部分一致検索）は、ファイル名（Files）とフォルダパス（Directories）に分ける。
    /// DB は Indexer が再生成できる派生データのため、スキーマを変えるときは段階的なマイグレーションを足さず、作り直す。
    /// </summary>
    public partial class InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Directories",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Path = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Directories", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "IndexState",
                columns: table => new
                {
                    SearchFolderId = table.Column<int>(type: "INTEGER", nullable: false),
                    SettingsHash = table.Column<string>(type: "TEXT", nullable: false),
                    LastScanUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    LastFullScanUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IndexState", x => x.SearchFolderId);
                });

            migrationBuilder.CreateTable(
                name: "Owners",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Owners", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Files",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    DirectoryId = table.Column<int>(type: "INTEGER", nullable: false),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    IsDirectory = table.Column<bool>(type: "INTEGER", nullable: false),
                    Size = table.Column<long>(type: "INTEGER", nullable: true),
                    Extension = table.Column<string>(type: "TEXT", nullable: false),
                    OwnerId = table.Column<int>(type: "INTEGER", nullable: true),
                    ModifiedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Files", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Files_Directories_DirectoryId",
                        column: x => x.DirectoryId,
                        principalTable: "Directories",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Files_Owners_OwnerId",
                        column: x => x.OwnerId,
                        principalTable: "Owners",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Directories_Path",
                table: "Directories",
                column: "Path",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Files_CreatedAt",
                table: "Files",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_Files_DirectoryId_Name",
                table: "Files",
                columns: new[] { "DirectoryId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Files_Extension",
                table: "Files",
                column: "Extension");

            migrationBuilder.CreateIndex(
                name: "IX_Files_ModifiedAt",
                table: "Files",
                column: "ModifiedAt");

            migrationBuilder.CreateIndex(
                name: "IX_Files_OwnerId",
                table: "Files",
                column: "OwnerId");

            migrationBuilder.CreateIndex(
                name: "IX_Files_Size",
                table: "Files",
                column: "Size");

            migrationBuilder.CreateIndex(
                name: "IX_Owners_Name",
                table: "Owners",
                column: "Name",
                unique: true);

            // FTS5（trigram: 部分一致検索）。ファイル名は Files、フォルダパスは Directories を外部コンテンツとして参照する。
            // フォルダパスは Directories に 1 回だけ保存しているので、FTS のキーもフォルダごとに 1 回で済む。
            migrationBuilder.Sql(@"CREATE VIRTUAL TABLE FilesFts USING fts5(
                Name, content='Files', content_rowid='Id', tokenize='trigram');");
            migrationBuilder.Sql(@"CREATE TRIGGER Files_ai AFTER INSERT ON Files BEGIN
                INSERT INTO FilesFts(rowid, Name) VALUES (new.Id, new.Name);
            END;");
            migrationBuilder.Sql(@"CREATE TRIGGER Files_ad AFTER DELETE ON Files BEGIN
                INSERT INTO FilesFts(FilesFts, rowid, Name) VALUES ('delete', old.Id, old.Name);
            END;");
            // Indexer の更新（サイズ・日時・オーナー）では名前は変わらないため、名前が変わるときだけ作り直す。
            migrationBuilder.Sql(@"CREATE TRIGGER Files_au AFTER UPDATE OF Name ON Files BEGIN
                INSERT INTO FilesFts(FilesFts, rowid, Name) VALUES ('delete', old.Id, old.Name);
                INSERT INTO FilesFts(rowid, Name) VALUES (new.Id, new.Name);
            END;");

            migrationBuilder.Sql(@"CREATE VIRTUAL TABLE DirectoriesFts USING fts5(
                Path, content='Directories', content_rowid='Id', tokenize='trigram');");
            migrationBuilder.Sql(@"CREATE TRIGGER Directories_ai AFTER INSERT ON Directories BEGIN
                INSERT INTO DirectoriesFts(rowid, Path) VALUES (new.Id, new.Path);
            END;");
            migrationBuilder.Sql(@"CREATE TRIGGER Directories_ad AFTER DELETE ON Directories BEGIN
                INSERT INTO DirectoriesFts(DirectoriesFts, rowid, Path) VALUES ('delete', old.Id, old.Path);
            END;");
            migrationBuilder.Sql(@"CREATE TRIGGER Directories_au AFTER UPDATE OF Path ON Directories BEGIN
                INSERT INTO DirectoriesFts(DirectoriesFts, rowid, Path) VALUES ('delete', old.Id, old.Path);
                INSERT INTO DirectoriesFts(rowid, Path) VALUES (new.Id, new.Path);
            END;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS Directories_au;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS Directories_ad;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS Directories_ai;");
            migrationBuilder.Sql("DROP TABLE IF EXISTS DirectoriesFts;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS Files_au;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS Files_ad;");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS Files_ai;");
            migrationBuilder.Sql("DROP TABLE IF EXISTS FilesFts;");

            migrationBuilder.DropTable(
                name: "Files");

            migrationBuilder.DropTable(
                name: "IndexState");

            migrationBuilder.DropTable(
                name: "Directories");

            migrationBuilder.DropTable(
                name: "Owners");
        }
    }
}
