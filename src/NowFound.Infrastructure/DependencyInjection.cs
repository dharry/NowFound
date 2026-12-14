using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NowFound.Application.FileKinds;
using NowFound.Application.Information;
using NowFound.Application.Logging;
using NowFound.Application.Search;
using NowFound.Application.Settings;
using NowFound.Application.Users;
using NowFound.Infrastructure.Data;
using NowFound.Infrastructure.Identity;
using NowFound.Infrastructure.Information;
using NowFound.Infrastructure.Logging;
using NowFound.Infrastructure.Search;
using NowFound.Infrastructure.Settings;

namespace NowFound.Infrastructure;

public static class DependencyInjection
{
    /// <summary>Web が検索対象フォルダごとの DB（folder-{Id}.db）を読むときの mmap_size の既定値（256 MB）。</summary>
    public const long DefaultFilesDbMmapSizeBytes = 256L * 1024 * 1024;

    /// <param name="filesDirectory">検索対象フォルダごとの DB（folder-{Id}.db）を置くディレクトリ。</param>
    /// <param name="filesDbMmapSizeBytes">フォルダごとの DB の接続に設定する mmap_size（バイト）。0 で無効。</param>
    /// <param name="passwordHashIterations">PBKDF2 の反復回数。テストの高速化用で、本番は既定値のままにする。</param>
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services, string mainDbConnectionString, string filesDirectory = "files",
        string operationLogDbConnectionString = "Data Source=ope.db", long filesDbMmapSizeBytes = DefaultFilesDbMmapSizeBytes,
        int passwordHashIterations = Pbkdf2Sha256PasswordHasher.DefaultIterations)
    {
        services.AddSingleton<SqlitePragmaInterceptor>();

        services.AddDbContext<AppDbContext>((sp, options) => options
            .UseSqlite(mainDbConnectionString)
            .AddInterceptors(sp.GetRequiredService<SqlitePragmaInterceptor>()));

        // フォルダごとの DB は件数が多く読み取り中心のため、mmap で読む（main.db / ope.db は小さいので不要）。
        // DB はフォルダの Id から開くので、DbContext は登録せず、ファクトリから開く。
        services.AddSingleton<IFilesDbFactory>(new FilesDbFactory(filesDirectory, filesDbMmapSizeBytes));

        services.AddDbContext<OperationLogDbContext>((sp, options) => options
            .UseSqlite(operationLogDbConnectionString)
            .AddInterceptors(sp.GetRequiredService<SqlitePragmaInterceptor>()));

        // パスワードの規則（最小文字数・複雑性）とロック回数は、管理者が実行中に変えられるアカウントポリシーで決める。
        // そのため Identity 標準のパスワード規則は無効にし、PolicyPasswordValidator で検証する。
        services.AddSingleton<AccountPolicyStore>();
        services.AddSingleton<IAccountPolicyStore>(sp => sp.GetRequiredService<AccountPolicyStore>());
        services.AddScoped<IAccountPolicyService, AccountPolicyService>();

        services.AddIdentity<AppUser, IdentityRole>(options =>
            {
                // ActiveDirectory のユーザーは Email 欄に sAMAccountName を入れるため、Identity による形式検証は行わない。
                // 標準ユーザーのメールアドレスの検証と重複防止は UserAdminService（UserName の一意性）が担う。
                options.User.RequireUniqueEmail = false;
                // 'ad:' 接頭辞や '$' など、既定の許可文字に無い文字を UserName に使う。形式は UserAdminService が検証する。
                options.User.AllowedUserNameCharacters = string.Empty;
                options.Password.RequiredLength = 1;
                options.Password.RequiredUniqueChars = 1;
                options.Password.RequireDigit = false;
                options.Password.RequireLowercase = false;
                options.Password.RequireUppercase = false;
                options.Password.RequireNonAlphanumeric = false;
                options.Lockout.AllowedForNewUsers = true;
                options.Lockout.DefaultLockoutTimeSpan = AccountPolicy.LockoutDuration;
            })
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders()
            .AddErrorDescriber<AppIdentityErrorDescriber>()
            .AddPasswordValidator<PolicyPasswordValidator>();

        // ロック回数だけは実行中に変わるため、リクエスト（スコープ）ごとに現在のポリシーを反映した設定を作る。
        services.AddScoped<IOptions<IdentityOptions>>(sp =>
        {
            var options = sp.GetRequiredService<IOptionsFactory<IdentityOptions>>().Create(Options.DefaultName);
            var attempts = sp.GetRequiredService<IAccountPolicyStore>().Current.MaxFailedAttempts;
            options.Lockout.MaxFailedAccessAttempts = attempts > 0 ? attempts : int.MaxValue;
            return new OptionsWrapper<IdentityOptions>(options);
        });

        services.AddSingleton<IPasswordHasher<AppUser>>(new Pbkdf2Sha256PasswordHasher(passwordHashIterations));
        services.AddScoped<IUserAdminService, UserAdminService>();
        services.AddScoped<IActiveDirectorySettingsService, ActiveDirectorySettingsService>();
        services.AddSingleton<IDirectoryAuthenticator, LdapDirectoryAuthenticator>();
        services.AddScoped<IAdminSettingsService, AdminSettingsService>();
        services.AddScoped<IFileKindService, FileKindService>();
        services.AddScoped<ISettingsTransferService, SettingsTransferService>();
        services.AddScoped<ISearchService, SearchService>();
        services.AddScoped<ISavedSearchService, SavedSearchService>();
        services.AddSingleton<IOperationLogQueue, OperationLogQueue>();
        services.AddHostedService<OperationLogBackgroundService>();
        services.AddScoped<IOperationLogService, OperationLogService>();
        services.AddScoped<IHostInfoService, HostInfoService>();
        services.AddMemoryCache();
        services.AddSingleton<IAccountStatusCache, MemoryAccountStatusCache>();
        services.AddScoped<IFooterInfoService, FooterInfoService>();
        return services;
    }
}
