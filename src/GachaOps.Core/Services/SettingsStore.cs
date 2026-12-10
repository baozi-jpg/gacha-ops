using System.Text.Json;
using System.Text.Json.Serialization;
using GachaOps.Core.Models;

namespace GachaOps.Core.Services;

public sealed record SettingsLoadResult(AppSettings Settings, bool RecoveredFromCorruptSettings);

public sealed class SettingsStore
{
    private readonly string _settingsPath;
    private readonly string _corruptSettingsPath;

    public SettingsStore(string? appDataRoot = null)
    {
        var root = appDataRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GachaOps");
        _settingsPath = Path.Combine(root, "settings.json");
        _corruptSettingsPath = Path.Combine(root, "settings.corrupt.json");
    }

    public string SettingsPath => _settingsPath;

    public async Task<SettingsLoadResult> LoadAsync(CancellationToken cancellationToken = default, bool recoverCorrupt = true)
    {
        try
        {
            AppSettings? settings;
            await using (var stream = new FileStream(_settingsPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                settings = await JsonSerializer.DeserializeAsync(stream, GachaOpsJsonContext.Indented.AppSettings, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (settings is null || !HasValidStructure(settings))
            {
                if (!recoverCorrupt) throw new JsonException("设置文件结构无效。");
                return RecoverFromCorruptSettings();
            }

            settings.Normalize();
            if (settings.Bark is { } bark)
            {
                var value = NotificationCredentialProtection.Load(bark.ProtectedDeviceKey, bark.DeviceKey);
                settings.Bark = bark with { DeviceKey = value ?? string.Empty, CredentialUnavailable = value is null };
            }
            if (settings.Ntfy is { } ntfy)
            {
                var value = NotificationCredentialProtection.Load(ntfy.ProtectedAccessToken, ntfy.AccessToken);
                settings.Ntfy = ntfy with { AccessToken = value ?? string.Empty, CredentialUnavailable = value is null };
            }
            if (settings.QqEmail is { } email)
                settings.QqEmail = EmailCredentialProtection.Load(email);
            if (settings.Qq is { } qq)
                settings.Qq = QqCredentialProtection.Load(qq);
            return new SettingsLoadResult(settings, RecoveredFromCorruptSettings: false);
        }
        catch (FileNotFoundException)
        {
            return new SettingsLoadResult(CreateDefaultSettings(), RecoveredFromCorruptSettings: false);
        }
        catch (DirectoryNotFoundException)
        {
            return new SettingsLoadResult(CreateDefaultSettings(), RecoveredFromCorruptSettings: false);
        }
        catch (JsonException) when (recoverCorrupt)
        {
            return RecoverFromCorruptSettings();
        }
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        settings.Normalize();
        if (settings.Bark is { } bark && (!bark.CredentialUnavailable || bark.DeviceKey.Length > 0))
            settings.Bark = bark with
            {
                ProtectedDeviceKey = NotificationCredentialProtection.Protect(bark.DeviceKey, "Bark 设备密钥"),
                CredentialUnavailable = false
            };
        if (settings.Ntfy is { } ntfy && (!ntfy.CredentialUnavailable || ntfy.AccessToken.Length > 0))
            settings.Ntfy = ntfy with
            {
                ProtectedAccessToken = NotificationCredentialProtection.Protect(ntfy.AccessToken, "ntfy 访问令牌"),
                CredentialUnavailable = false
            };
        if (settings.QqEmail is { } email)
            settings.QqEmail = EmailCredentialProtection.PrepareForSave(email);
        if (settings.Qq is { } qq)
            settings.Qq = QqCredentialProtection.PrepareForSave(qq);
        var directory = Path.GetDirectoryName(_settingsPath)
            ?? throw new InvalidOperationException("设置路径没有父目录。");
        Directory.CreateDirectory(directory);
        var temporaryPath = $"{_settingsPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, settings, GachaOpsJsonContext.Indented.AppSettings, cancellationToken)
                    .ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, _settingsPath, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporaryPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    private static AppSettings CreateDefaultSettings()
    {
        var settings = new AppSettings { WorkflowTasks = [] };
        settings.Normalize();
        return settings;
    }

    private static bool HasValidStructure(AppSettings settings) =>
        settings is
        {
            BetterGiPath: not null,
            BetterGiMode: not null,
            BetterGiProfile: not null,
            MaaPath: not null,
            MaaProfile: not null,
            MaaEndPath: not null,
            MaaEndInstance: not null
        };

    private SettingsLoadResult RecoverFromCorruptSettings()
    {
        File.Move(_settingsPath, _corruptSettingsPath, overwrite: true);
        return new SettingsLoadResult(CreateDefaultSettings(), RecoveredFromCorruptSettings: true);
    }
}
