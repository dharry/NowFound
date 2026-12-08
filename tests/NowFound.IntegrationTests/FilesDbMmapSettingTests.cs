using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NowFound.Infrastructure;
using NowFound.Infrastructure.Data;

namespace NowFound.IntegrationTests;

/// <summary>Web が files.db を読むときの mmap_size（Database:FilesDbMmapSizeMB）。</summary>
public sealed class FilesDbMmapSettingTests : IDisposable
{
    private readonly WebAppFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private static async Task<long> FilesDbMmapSizeAsync(WebApplicationFactory<Program> factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FilesDbContext>();
        return (await db.Database.SqlQueryRaw<long>("PRAGMA mmap_size").ToListAsync(TestContext.Current.CancellationToken)).Single();
    }

    private WebApplicationFactory<Program> WithSetting(string value) =>
        _factory.WithWebHostBuilder(builder => builder.UseSetting("Database:FilesDbMmapSizeMB", value));

    [Fact]
    public async Task Default_Is256MB()
    {
        Assert.Equal(DependencyInjection.DefaultFilesDbMmapSizeBytes, await FilesDbMmapSizeAsync(_factory));
    }

    [Theory]
    [InlineData("8", 8L * 1024 * 1024)]
    [InlineData("0", 0L)]
    [InlineData("99999", DependencyInjection.DefaultFilesDbMmapSizeBytes)]
    [InlineData("-5", DependencyInjection.DefaultFilesDbMmapSizeBytes)]
    public async Task Setting_IsAppliedOrFallsBackToDefault(string value, long expected)
    {
        await using var factory = WithSetting(value);

        Assert.Equal(expected, await FilesDbMmapSizeAsync(factory));
    }
}
