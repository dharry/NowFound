using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NowFound.Infrastructure.Data;

namespace NowFound.UnitTests;

/// <summary>
/// 「OrderBy なしの Skip/Take」警告は files.db でだけ出さない（検索の件数判定で意図して使うため）。
/// 警告を例外にする設定で、出るか出ないかを確かめる。
/// </summary>
public sealed class RowLimitingWarningTests : IAsyncDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    public async ValueTask DisposeAsync() => await _connection.DisposeAsync();

    private static void ThrowOnRowLimitingWarning(WarningsConfigurationBuilder w) =>
        w.Throw(CoreEventId.RowLimitingOperationWithoutOrderByWarning);

    [Fact]
    public async Task FilesDb_TakeWithoutOrderBy_DoesNotRaiseTheWarning()
    {
        var ct = TestContext.Current.CancellationToken;
        await _connection.OpenAsync(ct);
        await using var db = new FilesDbContext(new DbContextOptionsBuilder<FilesDbContext>()
            .UseSqlite(_connection)
            .ConfigureWarnings(ThrowOnRowLimitingWarning)
            .Options);
        await db.Database.MigrateAsync(ct);

        var counted = await db.Files.Take(11).CountAsync(ct);

        Assert.Equal(0, counted);
    }

    [Fact]
    public async Task MainDb_TakeWithoutOrderBy_StillRaisesTheWarning()
    {
        var ct = TestContext.Current.CancellationToken;
        await _connection.OpenAsync(ct);
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .ConfigureWarnings(ThrowOnRowLimitingWarning)
            .Options);

        // 警告は問い合わせの変換時に出るため、テーブルを作らなくても確かめられる。
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => db.Users.Take(11).CountAsync(ct));

        Assert.Contains(CoreEventId.RowLimitingOperationWithoutOrderByWarning.Name!, ex.Message);
    }
}
