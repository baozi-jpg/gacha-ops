using System.Windows;
using GachaOps.Core.Models;
using GachaOps.Core.Services;

namespace GachaOps.App;

public partial class MainWindow : IWorkflowRunHost
{
    AppSettings IWorkflowRunHost.CurrentSettings => _settings;
    bool IWorkflowRunHost.IsStartBlocked => _isWorkflowLifecycleLocked || _isClosePending || _isClosing;
    bool IWorkflowRunHost.IsClosePending => _isClosePending;
    bool IWorkflowRunHost.IsClosing => _isClosing;
    bool IWorkflowRunHost.HasShutdownStarted => Dispatcher.HasShutdownStarted;

    Task<AppSettings?> IWorkflowRunHost.SaveSettingsForRunAsync() =>
        SaveSettingsFromControlsAsync(SettingsRunSaveFailureFooterText);

    Task IWorkflowRunHost.WaitForCloseConfirmationAsync() => _closeConfirmation?.Task ?? Task.CompletedTask;

    AppSettings IWorkflowRunHost.ReadCurrentRunPreferences() => ReadNormalizedSettingsFromControls();

    string? IWorkflowRunHost.CheckDesktop(bool requireIdleForeground) =>
        ScheduledDesktopGuard.Check(requireIdleForeground);

    Task<bool> IWorkflowRunHost.WaitForCountdownAsync(IReadOnlyList<string> toolNames) => WaitForStartupRunDelayAsync(toolNames);

    void IWorkflowRunHost.InteractionChanged() => UpdateWorkflowInteractionState();

    void IWorkflowRunHost.RoundStarting()
    {
        LastRunDetailsButton.IsEnabled = false;
        ResetLiveLog();
        foreach (var row in _workflow.Rows)
            row.ApplyStatus(new(row.ToolId, RunState.Idle, string.Empty));
        _runningTools.Clear();
        UpdateDurationTimer();
        _activityItems.Clear();
        UpdateActivityEmptyState();
        RoundStartedTimeText.Text = $"{DateTime.Now:HH:mm:ss} 开始";
        RoundStartedTimeText.Visibility = Visibility.Visible;
        CopyLogButton.IsEnabled = false;
        UpdateStopAfterCurrentButton(busy: false);
    }

    void IWorkflowRunHost.SummaryChanged() => LastRunDetailsButton.IsEnabled = true;

    void IWorkflowRunHost.QueueControlsChanged(bool canStop) => UpdateStopAfterCurrentButton(canStop);

    void IWorkflowRunHost.SetStatus(string message, WorkflowRunTone tone) =>
        SetFooter(message, tone switch
        {
            WorkflowRunTone.Warning => RunStatePresentation.ToneWarningColor,
            WorkflowRunTone.Error => RunStatePresentation.ToneErrorColor,
            WorkflowRunTone.Success => RunStatePresentation.ToneSuccessColor,
            _ => RunStatePresentation.ToneInfoColor
        });

    void IWorkflowRunHost.SetScheduledStatus(string message) => ScheduleStatusText.Text = message;

    void IWorkflowRunHost.OnToolStatus(ToolStatusUpdate update) => DispatchToUi(() => ApplyStatus(update));

    void IWorkflowRunHost.OnToolLog(ToolId toolId, string message) => QueueLogLine(toolId, message);

    void IWorkflowRunHost.OnToolUpdateActivity(ToolUpdateActivity activity) => Dispatcher.BeginInvoke(() =>
    {
        if (!_isClosing && _runner.IsPreparing && !_isShowingToolUpdateCompletion)
            ShowToolUpdateActivity(activity);
    });

    Task IWorkflowRunHost.ShowToolUpdateCompletionAsync(IReadOnlyList<string> updatedItems) =>
        ShowToolUpdateCompletionAsync(updatedItems);

    void IWorkflowRunHost.HideToolUpdateOverlay() => HideToolUpdateOverlay();

    void IWorkflowRunHost.LogToolUpdateWarnings(IReadOnlyList<ToolPreparationWarning> warnings) =>
        LogToolUpdateWarnings(warnings);

    Task IWorkflowRunHost.RefreshHistoryAsync() => RefreshHistoryAsync();

    void IWorkflowRunHost.Minimize() => WindowState = WindowState.Minimized;
    void IWorkflowRunHost.Restore()
    {
        if (!_isClosePending && !_isClosing) RestoreWindowForInteraction();
    }
    void IWorkflowRunHost.Close()
    {
        if (_isWorkflowLifecycleLocked || _isClosing) return;
        if (!HasScheduleChanges())
        {
            Close();
            return;
        }

        RestoreWindowForInteraction();
        ShowUnsavedScheduleEditor(focusHour: false);
        SetFooter("定时修改尚未保存，已保留窗口", RunStatePresentation.ToneWarningColor);
    }

    bool IWorkflowRunHost.ShowMessage(string title, string message, bool warning, bool offerRerun) =>
        !_isClosePending && !_isClosing && AppDialog.ShowModal(this, title, message, warning ? AppDialogKind.Warning : AppDialogKind.Information,
            confirmAction: offerRerun ? "临时补做" : null) == true;

    IReadOnlyList<WorkflowTaskSetting> IWorkflowRunHost.SelectRerunTasks(IReadOnlyList<WorkflowTaskSetting> tasks) =>
        AppDialog.SelectRerunTasks(this, tasks);

    private void StopAfterCurrentButton_Click(object sender, RoutedEventArgs e) => _runner.StopAfterCurrent();
}
