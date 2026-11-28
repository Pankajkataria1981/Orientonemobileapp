using System.Security.Cryptography;

namespace Orient.Admin.Security;

/// <summary>
/// Password policy shared with the mobile app: minimum length (PasswordMinLength setting, ≥ 8), at least one upper-case
/// letter, one lower-case letter, one digit and one special character; must not contain the employee code;
/// must not reuse any of the last 5 passwords (checked by the caller against AppPasswordHistory).
/// </summary>
public static class PasswordPolicy
{
    public const int HistoryDepth = 5;
    public const int MaxLength = 128;

    public static IReadOnlyList<string> Validate(string? password, int minLength, string? employeeCode)
    {
        var errors = new List<string>();
        minLength = Math.Max(8, minLength);
        if (string.IsNullOrEmpty(password))
        {
            errors.Add("Password is required.");
            return errors;
        }
        if (password.Length < minLength) errors.Add($"Password must be at least {minLength} characters long.");
        if (password.Length > MaxLength) errors.Add($"Password must not be longer than {MaxLength} characters.");
        if (!password.Any(char.IsUpper)) errors.Add("Password must contain an upper-case letter.");
        if (!password.Any(char.IsLower)) errors.Add("Password must contain a lower-case letter.");
        if (!password.Any(char.IsDigit)) errors.Add("Password must contain a digit.");
        if (!password.Any(c => !char.IsLetterOrDigit(c) && !char.IsWhiteSpace(c))) errors.Add("Password must contain a special character.");
        if (password.Any(char.IsWhiteSpace)) errors.Add("Password must not contain spaces.");
        if (!string.IsNullOrWhiteSpace(employeeCode) && password.Contains(employeeCode, StringComparison.OrdinalIgnoreCase))
            errors.Add("Password must not contain the employee code.");
        return errors;
    }
}

/// <summary>Temporary passwords generated with a CSPRNG (RandomNumberGenerator), satisfying <see cref="PasswordPolicy"/>.</summary>
public static class TemporaryPassword
{
    /// <summary>The fixed default temporary password handed to a new (or password-reset) user. The account is always
    /// flagged MustChangePassword, so the employee must set their own password on first sign-in before using the app.
    /// A known default keeps onboarding simple; a stricter configured policy falls back to a random password instead.</summary>
    public const string Default = "Orient@123";

    /// <summary>The default temporary password when it satisfies the configured policy; otherwise a random one.</summary>
    public static string ForNewUser(int minLength, string? employeeCode = null) =>
        PasswordPolicy.Validate(Default, minLength, employeeCode).Count == 0 ? Default : Generate(Math.Max(12, minLength));

    private const string Upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
    private const string Lower = "abcdefghijkmnopqrstuvwxyz";
    private const string Digits = "23456789";
    private const string Special = "@#$%&*!?+=";

    public static string Generate(int length = 12)
    {
        length = Math.Clamp(length, 12, 64);
        var all = Upper + Lower + Digits + Special;
        var chars = new char[length];
        chars[0] = Pick(Upper);
        chars[1] = Pick(Lower);
        chars[2] = Pick(Digits);
        chars[3] = Pick(Special);
        for (var i = 4; i < length; i++) chars[i] = Pick(all);
        // Fisher–Yates shuffle with CSPRNG
        for (var i = chars.Length - 1; i > 0; i--)
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }
        return new string(chars);
    }

    private static char Pick(string set) => set[RandomNumberGenerator.GetInt32(set.Length)];
}
