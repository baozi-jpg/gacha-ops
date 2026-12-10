using GachaOps.Core.Models;

namespace GachaOps.Core.Services;

internal static class EmailCredentialProtection
{
    public static QqEmailNotificationSettings Load(QqEmailNotificationSettings settings)
    {
        var value = NotificationCredentialProtection.Load(settings.ProtectedAuthorizationCode);
        return settings with { AuthorizationCode = value ?? string.Empty, CredentialUnavailable = value is null };
    }

    public static QqEmailNotificationSettings PrepareForSave(QqEmailNotificationSettings settings)
    {
        if (settings.CredentialUnavailable && string.IsNullOrEmpty(settings.AuthorizationCode)) return settings;
        return settings with
        {
            ProtectedAuthorizationCode = NotificationCredentialProtection.Protect(settings.AuthorizationCode, "邮件授权码"),
            CredentialUnavailable = false
        };
    }
}
