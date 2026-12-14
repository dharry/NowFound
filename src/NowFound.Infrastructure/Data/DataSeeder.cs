using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using NowFound.Domain;
using NowFound.Domain.Entities;
using NowFound.Infrastructure.Identity;

namespace NowFound.Infrastructure.Data;

/// <summary>初期データ（ロール・初期管理者）の投入。</summary>
public static class DataSeeder
{
    public const string AdminEmail = "admin@nowfound.invalid";
    public const string AdminPassword = "password123!";

    /// <summary>
    /// ロールと、初期管理者を投入する。初期管理者はユーザーが 1 人もいない最初の 1 回だけ作る。
    /// 投入を済ませた印を残すので、あとで初期管理者を削除しても（投入の設定が残っていても）再作成しない。
    /// </summary>
    public static async Task SeedAsync(
        UserManager<AppUser> users, RoleManager<IdentityRole> roles, AppDbContext db, CancellationToken ct = default)
    {
        foreach (var role in AppRoles.All)
        {
            if (!await roles.RoleExistsAsync(role))
            {
                await roles.CreateAsync(new IdentityRole(role));
            }
        }

        if (await db.SystemSettings.AnyAsync(s => s.Key == SystemSetting.InitialAdminSeededKey, ct))
        {
            return;
        }

        // 既にユーザーがいる環境（印のない既存の導入）では、作らずに印だけを付ける。
        if (await users.Users.AnyAsync(ct))
        {
            await MarkSeededAsync(db, ct);
            return;
        }

        var admin = new AppUser
        {
            UserName = AdminEmail,
            Email = AdminEmail,
            EmailConfirmed = true,
            MustChangePassword = true,
        };

        var created = await users.CreateAsync(admin, AdminPassword);
        if (!created.Succeeded)
        {
            throw new InvalidOperationException(
                "初期管理者の作成に失敗しました: " + string.Join(", ", created.Errors.Select(e => e.Description)));
        }

        await users.AddToRoleAsync(admin, AppRoles.Admin);
        await MarkSeededAsync(db, ct);
    }

    private static async Task MarkSeededAsync(AppDbContext db, CancellationToken ct)
    {
        db.SystemSettings.Add(new SystemSetting { Key = SystemSetting.InitialAdminSeededKey, Value = "true" });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// 既定のグループ（デフォルトグループ）を用意する。既にあれば何もしない。
    /// 同名のグループが手動で作られていた場合は、それを既定のグループにする。作成時は既存ユーザー全員を所属させる。
    /// </summary>
    public static async Task SeedDefaultGroupAsync(AppDbContext db, CancellationToken ct = default)
    {
        if (await db.Groups.AnyAsync(g => g.IsDefault, ct))
        {
            return;
        }

        var group = await db.Groups.SingleOrDefaultAsync(g => g.Name == Group.DefaultName, ct);
        if (group is null)
        {
            group = new Group { Name = Group.DefaultName, Description = Group.DefaultDescription };
            db.Groups.Add(group);
            var userIds = await db.Users.Select(u => u.Id).ToListAsync(ct);
            group.UserGroups.AddRange(userIds.Select(id => new UserGroup { UserId = id }));
        }

        group.IsDefault = true;
        await db.SaveChangesAsync(ct);
    }
}
