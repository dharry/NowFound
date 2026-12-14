using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NowFound.Domain;
using NowFound.Infrastructure.Data;
using NowFound.Infrastructure.Identity;

namespace NowFound.UnitTests;

public class DataSeederTests
{
    [Fact]
    public async Task Seed_CreatesAdminWithRoleAndMustChangePassword()
    {
        await using var host = await TestHost.CreateAsync();
        using var scope = host.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();

        var admin = await users.FindByEmailAsync(DataSeeder.AdminEmail);

        Assert.NotNull(admin);
        Assert.True(admin.MustChangePassword);
        Assert.True(await users.IsInRoleAsync(admin, AppRoles.Admin));
        Assert.True(await users.CheckPasswordAsync(admin, DataSeeder.AdminPassword));
    }

    [Fact]
    public async Task Seed_IsIdempotent()
    {
        await using var host = await TestHost.CreateAsync();
        using var scope = host.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();

        await DataSeeder.SeedAsync(users, roles, scope.ServiceProvider.GetRequiredService<AppDbContext>(), TestContext.Current.CancellationToken);

        Assert.Single(users.Users.Where(u => u.Email == DataSeeder.AdminEmail));
        Assert.Equal(AppRoles.All.Count, roles.Roles.Count());
    }

    [Fact]
    public async Task Seed_DoesNotRecreateTheAdmin_AfterItWasDeleted()
    {
        await using var host = await TestHost.CreateAsync();
        using var scope = host.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var users = sp.GetRequiredService<UserManager<AppUser>>();
        var roles = sp.GetRequiredService<RoleManager<IdentityRole>>();
        var db = sp.GetRequiredService<AppDbContext>();

        // 別の管理者へ移行して、初期管理者を削除する。
        var other = new AppUser { UserName = "other@example.com", Email = "other@example.com" };
        Assert.True((await users.CreateAsync(other, "Passw0rd!x")).Succeeded);
        await users.AddToRoleAsync(other, AppRoles.Admin);
        Assert.True((await users.DeleteAsync((await users.FindByEmailAsync(DataSeeder.AdminEmail))!)).Succeeded);

        await DataSeeder.SeedAsync(users, roles, db, TestContext.Current.CancellationToken);

        Assert.Null(await users.FindByEmailAsync(DataSeeder.AdminEmail));
    }

    [Fact]
    public async Task Seed_DoesNotCreateTheAdmin_WhenUsersAlreadyExistWithoutTheMark()
    {
        await using var host = await TestHost.CreateAsync();
        using var scope = host.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var users = sp.GetRequiredService<UserManager<AppUser>>();
        var db = sp.GetRequiredService<AppDbContext>();

        // 印を導入する前から動いていた環境（初期管理者は削除済みで、印だけがない）を作る。
        await users.DeleteAsync((await users.FindByEmailAsync(DataSeeder.AdminEmail))!);
        var other = new AppUser { UserName = "other@example.com", Email = "other@example.com" };
        Assert.True((await users.CreateAsync(other, "Passw0rd!x")).Succeeded);
        db.SystemSettings.RemoveRange(db.SystemSettings.Where(s => s.Key == NowFound.Domain.Entities.SystemSetting.InitialAdminSeededKey));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        await DataSeeder.SeedAsync(users, sp.GetRequiredService<RoleManager<IdentityRole>>(), db, TestContext.Current.CancellationToken);

        Assert.Null(await users.FindByEmailAsync(DataSeeder.AdminEmail));
        Assert.True(await db.SystemSettings.AnyAsync(
            s => s.Key == NowFound.Domain.Entities.SystemSetting.InitialAdminSeededKey, TestContext.Current.CancellationToken));
    }
}
