using GachaOps.Core.Models;

namespace GachaOps.Core.Services;

internal static class QqCredentialProtection
{
    public static QqNotificationSettings Load(QqNotificationSettings settings)
    {
        var value = NotificationCredentialProtection.Load(settings.ProtectedAppSecret);
        return settings with { AppSecret = value ?? string.Empty, CredentialUnavailable = value is null };
    }

    public static QqNotificationSettings PrepareForSave(QqNotificationSettings settings)
    {
        if (settings.CredentialUnavailable && string.IsNullOrEmpty(settings.AppSecret)) return settings;
        return settings with
        {
            ProtectedAppSecret = NotificationCredentialProtection.Protect(settings.AppSecret, "QQ AppSecret"),
            CredentialUnavailable = false
        };
    }
}
