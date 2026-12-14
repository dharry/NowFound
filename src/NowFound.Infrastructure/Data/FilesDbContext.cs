using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NowFound.Domain.Entities;

namespace NowFound.Infrastructure.Data;

/// <summary>検索対象フォルダごとの DB（folder-{Id}.db）。Indexer が書き込み、Web は参照のみ行う。</summary>
public class FilesDbContext(DbContextOptions<FilesDbContext> options) : DbContext(options)
{
    public DbSet<FileEntry> Files => Set<FileEntry>();

    public DbSet<DirectoryEntry> Directories => Set<DirectoryEntry>();

    public DbSet<OwnerEntry> Owners => Set<OwnerEntry>();

    public DbSet<IndexState> IndexStates => Set<IndexState>();

    /// <summary>
    /// 「OrderBy なしの Skip/Take」警告を files.db でだけ出さない。
    /// 検索の件数判定（上限 + 1 件まで数える Take().Count()）は並び順で結果が変わらず、並べ替えると打ち切れなくなるため
    /// 意図して OrderBy を付けていない。検索のたびに警告がログに出て肥大するのを防ぐ。
    /// main.db・ope.db では付け忘れに気づけるよう警告を残す。
    /// </summary>
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
        optionsBuilder.ConfigureWarnings(w => w.Ignore(CoreEventId.RowLimitingOperationWithoutOrderByWarning));

    protected override void OnModelCreating(ModelBuilder builder)
    {
        builder.Entity<DirectoryEntry>(e =>
        {
            e.ToTable("Directories");
            e.HasKey(x => x.Id);
            e.Property(x => x.Path).IsRequired();
            e.HasIndex(x => x.Path).IsUnique();
        });

        builder.Entity<OwnerEntry>(e =>
        {
            e.ToTable("Owners");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).IsRequired();
            e.HasIndex(x => x.Name).IsUnique();
        });

        builder.Entity<FileEntry>(e =>
        {
            e.ToTable("Files");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).IsRequired();
            e.Property(x => x.Extension).IsRequired();

            // FTS のトリガーや一括削除の順序を明示するため、連鎖削除（CASCADE）にはしない。ファイルを先に消してからフォルダを消す。
            e.HasOne(x => x.Directory).WithMany().HasForeignKey(x => x.DirectoryId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.Owner).WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Restrict);

            e.HasIndex(x => new { x.DirectoryId, x.Name }).IsUnique();
            e.HasIndex(x => x.Extension);
            e.HasIndex(x => x.ModifiedAt);

            // 作成日時・サイズの条件で、ヒットが少ないときに全件を読まないための索引（数千万件規模で数秒 → 数 ms）。
            e.HasIndex(x => x.CreatedAt);
            e.HasIndex(x => x.Size);

            // 差分更新の開始時に、ディレクトリのエントリだけを取り出すための部分索引（表全体を走査しない）。
            e.HasIndex(x => new { x.DirectoryId, x.Name, x.ModifiedAt }, "IX_Files_Directories")
                .HasFilter("\"IsDirectory\"");
        });

        builder.Entity<IndexState>(e =>
        {
            e.ToTable("IndexState");
            e.HasKey(x => x.SearchFolderId);
            e.Property(x => x.SearchFolderId).ValueGeneratedNever();
            e.Property(x => x.SettingsHash).IsRequired();
        });
    }
}

public class FilesDbContextFactory : Microsoft.EntityFrameworkCore.Design.IDesignTimeDbContextFactory<FilesDbContext>
{
    public FilesDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<FilesDbContext>().UseSqlite("Data Source=files.db").Options);
}
