using System.Security.Cryptography;
using System.Text;

namespace MCPanel;

/// <summary>
/// Administrator sign-in for the panel. The credential is hard-coded for now;
/// replace <see cref="Verify"/> with a cloud request later and keep callers unchanged.
/// </summary>
internal static class AdminAuthService
{
    private const string AdminUser = "Admin";
    private const string AdminPassword = "heheda";

    public static bool Verify(string? username, string? password)
    {
        var userOk = FixedTimeEquals(AdminUser.ToLowerInvariant(), (username ?? string.Empty).Trim().ToLowerInvariant());
        var passOk = FixedTimeEquals(AdminPassword, password ?? string.Empty);
        return userOk & passOk;
    }

    private static bool FixedTimeEquals(string expected, string actual)
    {
        using var sha = SHA256.Create();
        var a = sha.ComputeHash(Encoding.UTF8.GetBytes(expected));
        var b = sha.ComputeHash(Encoding.UTF8.GetBytes(actual));
        var diff = 0;
        for (var i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
        return diff == 0;
    }
}
