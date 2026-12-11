using System.Text.Json.Serialization;
using GachaOps.Core.Services;

namespace GachaOps.Core.Models;

public sealed class AppSettings
{
    public bool ScheduledLaunchEnabled { get; set; }

    public List<DailySchedule> DailySchedules { get; set; } = [];

    public string BetterGiPath { get; set; } = string.Empty;

    public string BetterGiMode { get; set; } = "OneDragon";

    public string BetterGiProfile { get; set; } = "默认配置";

    public string MaaPath { get; set; } = string.Empty;

    public string MaaProfile { get; set; } = "Default";

    public string MaaEndPath { get; set; } = string.Empty;

    public string MaaEndInstance { get; set; } = "快速日常";

    public bool MinimizeOnStartup { get; set; }

    public bool RunWorkflowOnStartup { get; set; }

    public bool ExitAfterWorkflowCompletes { get; set; }

    public bool AutoRerunFailedTasks { get; set; }

    public bool UpdateToolsBeforeLaunch { get; set; }

    public bool NotificationsEnabled { get; set; }

    public bool NotifyBeforeScheduledRun { get; set; } = true;

    public bool NotifyRunStarted { get; set; }

    public bool NotifyRunResult { get; set; } = true;

    public string BarkAddress { get; set; } = string.Empty;

    public BarkNotificationSettings? Bark { get; set; }

    public NtfyNotificationSettings? Ntfy { get; set; }

    public QqEmailNotificationSettings? QqEmail { get; set; }

    public QqNotificationSettings? Qq { get; set; }

    public List<WorkflowTaskSetting>? WorkflowTasks { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ToolId>? QueueOrder { get; set; }

    public int NoLogTimeoutMinutes { get; set; } = 10;

    public int HardTimeoutMinutes { get; set; } = 180;

    [JsonIgnore]
    public TimeSpan NoLogTimeout => TimeSpan.FromMinutes(Math.Clamp(NoLogTimeoutMinutes, 1, 180));

    [JsonIgnore]
    public TimeSpan HardTimeout => TimeSpan.FromMinutes(Math.Clamp(HardTimeoutMinutes, 5, 720));

    public AppSettings WithWorkflowTasks(List<WorkflowTaskSetting> tasks)
    {
        var snapshot = (AppSettings)MemberwiseClone();
        snapshot.WorkflowTasks = tasks;
        return snapshot;
    }

    internal AppSettings CreateRunSnapshot(AppSettings? originalToolSettings)
    {
        var snapshot = (AppSettings)MemberwiseClone();
        if (originalToolSettings is not null)
        {
            snapshot.BetterGiPath = originalToolSettings.BetterGiPath;
            snapshot.BetterGiMode = originalToolSettings.BetterGiMode;
            snapshot.BetterGiProfile = originalToolSettings.BetterGiProfile;
            snapshot.MaaPath = originalToolSettings.MaaPath;
            snapshot.MaaProfile = originalToolSettings.MaaProfile;
            snapshot.MaaEndPath = originalToolSettings.MaaEndPath;
            snapshot.MaaEndInstance = originalToolSettings.MaaEndInstance;
        }
        snapshot.Normalize();
        return snapshot;
    }

    public void Normalize()
    {
        BarkAddress = BarkAddress?.Trim() ?? string.Empty;
        if (Bark is null && BarkAddress.Length > 0)
            Bark = NotificationService.MigrateBarkAddress(BarkAddress);
        // Clear the legacy credential after migration so removing Bark stays removed.
        BarkAddress = string.Empty;
        if (Bark is { } bark)
            Bark = bark with { ServerAddress = bark.ServerAddress?.Trim() ?? string.Empty,
                DeviceKey = bark.DeviceKey?.Trim() ?? string.Empty };
        if (Ntfy is { } ntfy)
            Ntfy = ntfy with { ServerAddress = ntfy.ServerAddress?.Trim() ?? string.Empty,
                Topic = ntfy.Topic?.Trim() ?? string.Empty, AccessToken = ntfy.AccessToken?.Trim() ?? string.Empty };
        if (QqEmail is { } email)
            QqEmail = email with { SenderAddress = email.SenderAddress?.Trim() ?? string.Empty,
                RecipientAddress = email.RecipientAddress?.Trim() ?? string.Empty,
                AuthorizationCode = email.AuthorizationCode?.Trim() ?? string.Empty };
        if (Qq is { } qq)
            Qq = qq with { AppId = qq.AppId?.Trim() ?? string.Empty,
                UserOpenId = qq.UserOpenId?.Trim() ?? string.Empty, AppSecret = qq.AppSecret?.Trim() ?? string.Empty };
        BetterGiMode = string.Equals(BetterGiMode, "ScriptGroups", StringComparison.OrdinalIgnoreCase)
            ? "ScriptGroups"
            : "OneDragon";
        NoLogTimeoutMinutes = Math.Clamp(NoLogTimeoutMinutes, 1, 180);
        HardTimeoutMinutes = Math.Clamp(HardTimeoutMinutes, 5, 720);

        var normalizedWorkflow = new List<WorkflowTaskSetting>();
        var seen = new HashSet<ToolId>();

        if (WorkflowTasks is not null)
        {
            normalizedWorkflow.AddRange(WorkflowTaskPlan.CreateSnapshot(WorkflowTasks));
        }
        else if (QueueOrder is not null)
        {
            foreach (var id in QueueOrder)
            {
                if (!Enum.IsDefined(id) || !seen.Add(id))
                {
                    continue;
                }

                normalizedWorkflow.Add(new WorkflowTaskSetting
                {
                    ToolId = id,
                    IsEnabled = true,
                    Channel = 1
                });
            }
        }

        if (WorkflowTasks is null)
        {
            foreach (var id in Enum.GetValues<ToolId>())
            {
                if (seen.Add(id))
                    normalizedWorkflow.Add(new WorkflowTaskSetting { ToolId = id });
            }
        }

        WorkflowTasks = normalizedWorkflow;
        QueueOrder = null;
        var availableToolIds = normalizedWorkflow.Select(task => task.ToolId).ToHashSet();
        var overviewToolIds = normalizedWorkflow.Where(task => task.IsEnabled).Select(task => task.ToolId).Order().ToArray();
        DailySchedules = (DailySchedules ?? []).Where(item => item is not null && ScheduledLaunch.TryTime(item.Time, out _))
            .Select(item =>
            {
                ScheduledLaunch.TryTime(item.Time, out var time);
                var toolIds = item.ToolIds is null ? overviewToolIds : item.ToolIds.Where(availableToolIds.Contains).Distinct().Order().ToArray();
                return item with
                {
                    Time = time.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                    ToolIds = toolIds,
                    IsEnabled = item.IsEnabled && toolIds.Length > 0
                };
            })
            .DistinctBy(item => item.Time).OrderBy(item => item.Time).ToList();
    }
}
