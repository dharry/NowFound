using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;

namespace NowFound.Infrastructure.Identity;

/// <summary>PBKDF2-SHA256（ランダムソルト）によるパスワードハッシュ。検証は定数時間比較。</summary>
public class Pbkdf2Sha256PasswordHasher(int iterations = Pbkdf2Sha256PasswordHasher.DefaultIterations) : IPasswordHasher<AppUser>
{
    /// <summary>本番で使う反復回数。</summary>
    public const int DefaultIterations = 210_000;

    private const int SaltSize = 16;
    private const int KeySize = 32;

    private readonly int _iterations = iterations > 0
        ? iterations
        : throw new ArgumentOutOfRangeException(nameof(iterations), "反復回数は 1 以上にしてください。");

    public string HashPassword(AppUser user, string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, _iterations, HashAlgorithmName.SHA256, KeySize);
        return $"{_iterations}.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(key)}";
    }

    public PasswordVerificationResult VerifyHashedPassword(AppUser user, string hashedPassword, string providedPassword)
    {
        var parts = hashedPassword.Split('.');
        if (parts.Length != 3 || !int.TryParse(parts[0], out var iterations) || iterations <= 0)
        {
            return PasswordVerificationResult.Failed;
        }

        try
        {
            var salt = Convert.FromBase64String(parts[1]);
            var expected = Convert.FromBase64String(parts[2]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(providedPassword, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            if (!CryptographicOperations.FixedTimeEquals(actual, expected))
            {
                return PasswordVerificationResult.Failed;
            }

            return iterations < _iterations
                ? PasswordVerificationResult.SuccessRehashNeeded
                : PasswordVerificationResult.Success;
        }
        catch (FormatException)
        {
            return PasswordVerificationResult.Failed;
        }
    }
}
