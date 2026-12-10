using System.Security.Cryptography;
using System.Text;

namespace GachaOps.Core.Services;

internal static class NotificationCredentialProtection
{
    // Older Bark and ntfy settings have only the plaintext field. Ciphertext takes precedence.
    public static string? Load(string ciphertext, string legacyValue = "")
    {
        if (string.IsNullOrEmpty(ciphertext)) return legacyValue;
        try
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(ciphertext), null, DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    public static string Protect(string value, string fieldName)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var bytes = Encoding.UTF8.GetBytes(value);
        try
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            return Convert.ToBase64String(ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
        }
        catch (Exception exception) when (exception is CryptographicException or PlatformNotSupportedException)
        {
            throw new IOException($"{fieldName}加密失败，设置未保存");
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
