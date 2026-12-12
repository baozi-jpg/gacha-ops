using GachaOps.Core.Models;

namespace GachaOps.Core.Services;

public static class ScheduledRunReport
{
    internal const string ResultSaveFailure = "定时结果保存失败";

    internal static WorkflowRunSummary WithResultSaveFailure(WorkflowRunSummary summary) => summary with
    {
        Body = $"{summary.Body}{Environment.NewLine}{ResultSaveFailure}",
        Details = $"{ResultSaveFailure}{Environment.NewLine}{summary.Details}"
    };

    public static async Task<(WorkflowRunSummary Summary, bool Persisted, NotificationDeliveryResult Delivery)> SkipAsync(
        AppSettings settings, ScheduledRequest request, string reason, string root, HistoryStore history,
        NotificationService notifications)
    {
        var now = DateTimeOffset.Now;
        var id = Guid.NewGuid();
        var planned = ScheduledLaunch.GetWorkflowTasks(settings, request.Time);
        var records = planned.Select(task => new RunRecord
        {
            ToolId = task.ToolId, ToolName = ToolCatalog.Get(task.ToolId).DisplayName, Channel = task.Channel,
            WorkflowRunId = id, TaskExecutionId = Guid.NewGuid(), StartedAt = now, EndedAt = now,
            State = RunState.Skipped, Message = $"定时 {request.Time}：{reason}"
        }).ToArray();
        var resultSaved = true;
        try
        {
            new ScheduledLaunchStore(root).Record(request, reason);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            resultSaved = false;
            new CrashLogStore(root).TryWrite("ScheduledHistory", exception);
        }
        var historySaved = true;
        foreach (var record in records)
        {
            try { await history.AppendAsync(record); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                historySaved = false;
                new CrashLogStore(root).TryWrite("History", exception);
            }
        }
        var summary = WorkflowRunSummary.Create(id, now, now, planned, records,
            QueueRunResult.NotAllPlannedTasksCompleted, historySaved, $"定时 {request.Time} 已跳过：{reason}",
            tasksStarted: false, skippedScheduledTime: request.Time);
        if (!resultSaved) summary = WithResultSaveFailure(summary);
        var delivery = await notifications.SendAsync(settings, RunNotificationKind.Result, summary.Title, summary.Body);
        NotificationService.RecordDelivery(RunNotificationKind.Result, delivery, root, request.Time);
        return (summary, resultSaved && historySaved, delivery);
    }
}
