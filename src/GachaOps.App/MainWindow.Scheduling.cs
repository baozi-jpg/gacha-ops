using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using GachaOps.Core.Models;
using GachaOps.Core.Services;

namespace GachaOps.App;

public partial class MainWindow
{
    internal static string DataRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GachaOps");
    private readonly ScheduledRequest? _initialScheduledRequest;
    private readonly string? _initialScheduledForegroundBlock;
    private ScheduledTaskRegistration.SynchronizationResult? _scheduleRegistration;
    private readonly object _scheduledRequestGate = new();
    private int _pendingScheduledRequests;
    private TaskCompletionSource? _scheduledRequestsDrained;
    private bool _initializationComplete;
    private string? _editingScheduleTime;
    private bool _scheduleToolChoicesEdited;

    private void ApplySavedScheduleToControls()
    {
        ScheduledLaunchCheckBox.IsChecked = _settings.ScheduledLaunchEnabled;
        ScheduleList.Children.Clear();
        var template = (DataTemplate)SchedulePage.FindResource("ScheduleRow");
        foreach (var item in _settings.DailySchedules)
        {
            var row = new ContentPresenter { Content = item, ContentTemplate = template };
            ScheduleList.Children.Add(row);
            row.ApplyTemplate();
            var icons = (ItemsControl)template.FindName("Icons", row);
            icons.ItemsSource = (item.ToolIds ?? []).Join(_workflow.Rows, id => id, tool => tool.ToolId, (_, tool) => tool).ToArray();
            icons.IsEnabled = item.IsEnabled && _settings.ScheduledLaunchEnabled;
        }
        PlaceScheduleEditor();
        if (ScheduleEditor.Visibility == Visibility.Visible) ValidateScheduleEditor();
    }

    private void PlaceScheduleEditor()
    {
        var editing = ScheduleEditor.Visibility == Visibility.Visible;
        var adding = editing && _editingScheduleTime is null;
        var empty = !editing && _settings.DailySchedules.Count == 0;
        ScheduleHeadings.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        ScheduleEmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        AddScheduleButton.Visibility = empty || adding ? Visibility.Collapsed : Visibility.Visible;
        ScheduleList.Children.Remove(ScheduleEditor);
        var position = 0;
        foreach (var row in ScheduleList.Children.OfType<ContentPresenter>())
        {
            var selected = editing && ((DailySchedule)row.Content).Time == _editingScheduleTime;
            row.Visibility = selected ? Visibility.Collapsed : Visibility.Visible;
            if (selected) position = ScheduleList.Children.IndexOf(row);
        }
        ScheduleList.Children.Insert(position, ScheduleEditor);
    }

    private bool CanEditSchedule() => CanAutoSaveSettings() && ScheduleSettingsPanel.IsEnabled;

    private async void ScheduledLaunchToggle_Click(object sender, RoutedEventArgs e)
    {
        var enabled = ScheduledLaunchCheckBox.IsChecked == true;
        ScheduledLaunchCheckBox.IsChecked = _settings.ScheduledLaunchEnabled;
        if (CanEditSchedule() && enabled != _settings.ScheduledLaunchEnabled)
            await SaveScheduleEditAsync(enabled: enabled);
    }

    private void AddScheduleButton_Click(object sender, RoutedEventArgs e) => OpenScheduleEditor(null);

    private void EditScheduleButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DailySchedule item }) OpenScheduleEditor(item);
    }

    private bool HasScheduleChanges()
    {
        if (ScheduleEditor.Visibility != Visibility.Visible) return false;
        var original = _settings.DailySchedules.FirstOrDefault(row => row.Time == _editingScheduleTime);
        var ids = original?.ToolIds ?? ReadSelectedWorkflow().Where(task => task.IsEnabled).Select(task => task.ToolId).Order().ToArray();
        return !ScheduledLaunch.TryTime($"{ScheduleHour.Text}:{ScheduleMinute.Text}", out var time)
            || FormatScheduleTime(time) != (original?.Time ?? "08:00")
            || !ReadScheduleToolChoices().SequenceEqual(ids);
    }

    private void ShowUnsavedScheduleEditor(bool focusHour)
    {
        SchedulePage.IsSelected = true;
        Dispatcher.BeginInvoke(() =>
        {
            if (_isClosing || !ScheduleEditor.IsVisible) return;
            ScheduleScroll.UpdateLayout();
            ScheduleEditor.BringIntoView();
            if (focusHour && ScheduleHour.IsEnabled) ScheduleHour.Focus();
        }, DispatcherPriority.Loaded);
    }

    private bool ConfirmDiscardScheduleChanges() =>
        !HasScheduleChanges() || AppDialog.ShowModal(this, "放弃未保存的修改？",
            $"{_editingScheduleTime ?? "新增时刻"} 的修改尚未保存。", AppDialogKind.Warning,
            confirmAction: "放弃修改", cancelAction: "继续编辑") == true;

    private void OpenScheduleEditor(DailySchedule? item)
    {
        if (!CanEditSchedule() || !ConfirmDiscardScheduleChanges()) return;
        if (!CanEditSchedule()) return;

        _editingScheduleTime = item?.Time;
        _scheduleToolChoicesEdited = item is not null;
        ScheduleActionStatus.Text = string.Empty;
        ScheduleEditor.Visibility = Visibility.Collapsed;
        var time = (item?.Time ?? "08:00").Split(':');
        ScheduleHour.Text = time[0];
        ScheduleMinute.Text = time[1];
        ScheduleEditorTitle.Text = item is null ? "添加时刻" : $"编辑 {item.Time}";
        SaveScheduleButton.Content = item is null ? "添加" : "保存";
        ScheduleEditor.Visibility = Visibility.Visible;
        PlaceScheduleEditor();
        RefreshScheduleToolChoices(item?.ToolIds);
        ScheduleHour.Focus();
        ScheduleHour.SelectAll();
        ScheduleScroll.UpdateLayout();
        if (item is null) ScheduleScroll.ScrollToTop();
        else ScheduleEditor.BringIntoView();
    }

    private void ScheduleEditor_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.HeightChanged && ScheduleEditor.IsKeyboardFocusWithin) ScheduleEditor.BringIntoView();
    }

    private void CloseScheduleEditor()
    {
        _editingScheduleTime = null;
        _scheduleToolChoicesEdited = false;
        ScheduleEditor.Visibility = Visibility.Collapsed;
        ScheduleEditorStatus.Text = string.Empty;
        MarkScheduleConflict(null);
        PlaceScheduleEditor();
    }

    private ToolId[] ReadScheduleToolChoices() => ScheduleToolChoices.Children.OfType<CheckBox>()
        .Where(check => check.IsChecked == true).Select(check => (ToolId)check.Tag).Order().ToArray();

    private void RefreshScheduleToolChoices(IReadOnlyList<ToolId>? selection = null)
    {
        if (ScheduleEditor.Visibility != Visibility.Visible) return;
        selection ??= _scheduleToolChoicesEdited ? ReadScheduleToolChoices()
            : ReadSelectedWorkflow().Where(task => task.IsEnabled).Select(task => task.ToolId).ToArray();
        ScheduleToolChoices.Children.Clear();
        foreach (var tool in _workflow.Rows)
        {
            var check = new CheckBox
            {
                Style = (Style)SchedulePage.FindResource("ScheduleToolChoice"),
                Content = tool,
                ToolTip = tool.ToolName,
                Tag = tool.ToolId,
                IsChecked = selection.Contains(tool.ToolId)
            };
            System.Windows.Automation.AutomationProperties.SetName(check, tool.ToolName);
            check.Click += (_, _) =>
            {
                _scheduleToolChoicesEdited = true;
                ValidateScheduleEditor();
            };
            ScheduleToolChoices.Children.Add(check);
        }
        ValidateScheduleEditor();
    }

    private static string FormatScheduleTime(TimeOnly time) =>
        time.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    private static string AdjacentTimePart(TextBox input, bool hour, int direction)
    {
        int.TryParse(input.Text, out var value);
        var limit = hour ? 24 : 60;
        var step = hour ? 1 : 5;
        var next = direction > 0 ? value + step - value % step : value - 1 - (value + step - 1) % step;
        return ((next + limit) % limit).ToString("D2");
    }

    private void StepScheduleTime(TextBox input, int direction)
    {
        if (!CanEditSchedule()) return;
        input.Text = AdjacentTimePart(input, input == ScheduleHour, direction);
        input.SelectAll();
    }

    private void ScheduleStep_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        StepScheduleTime(button.Parent == ScheduleHourWheel ? ScheduleHour : ScheduleMinute, button.Tag is "Down" ? -1 : 1);
    }

    private void ScheduleWheel_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0 || Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
        StepScheduleTime(sender == ScheduleHourWheel ? ScheduleHour : ScheduleMinute, Math.Sign(e.Delta));
        e.Handled = true;
    }

    private void ScheduleTime_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Up or Key.Down)
            StepScheduleTime((TextBox)sender, e.Key == Key.Up ? 1 : -1);
        else if (e.Key == Key.Enter && SaveScheduleButton.IsEnabled)
            SaveScheduleButton_Click(sender, e);
        else if (e.Key == Key.Escape && CanEditSchedule())
            CloseScheduleEditor();
        else return;
        e.Handled = true;
    }

    private void ScheduleTime_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox { Text.Length: 1 } input && char.IsAsciiDigit(input.Text[0]))
            input.Text = "0" + input.Text;
    }

    private void ScheduleTime_Changed(object sender, TextChangedEventArgs e)
    {
        if (ScheduleEditor?.Visibility == Visibility.Visible) ValidateScheduleEditor();
    }

    private void MarkScheduleConflict(string? time)
    {
        foreach (var row in ScheduleList.Children.OfType<ContentPresenter>())
        {
            var border = (Border)row.ContentTemplate.FindName("Row", row);
            border.Tag = ((DailySchedule)row.Content).Time == time ? "Conflict" : null;
        }
    }

    private DailySchedule? ValidateScheduleEditor()
    {
        ScheduleHourUp.Content = AdjacentTimePart(ScheduleHour, true, 1);
        ScheduleHourDown.Content = AdjacentTimePart(ScheduleHour, true, -1);
        ScheduleMinuteUp.Content = AdjacentTimePart(ScheduleMinute, false, 1);
        ScheduleMinuteDown.Content = AdjacentTimePart(ScheduleMinute, false, -1);

        var rows = _settings.DailySchedules;
        var original = rows.FirstOrDefault(row => row.Time == _editingScheduleTime);
        var others = rows.Where(row => row != original);
        var enabled = original?.IsEnabled ?? true;
        var ids = ReadScheduleToolChoices();
        var hourValid = ScheduledLaunch.TryTime($"{ScheduleHour.Text}:00", out _);
        var minuteValid = ScheduledLaunch.TryTime($"00:{ScheduleMinute.Text}", out _);
        string? conflict = null;
        string error = string.Empty;
        string text = string.Empty;
        if (!hourValid) error = "小时请输入 0–23";
        else if (!minuteValid) error = "分钟请输入 0–59";
        else if (!ScheduledLaunch.TryTime($"{ScheduleHour.Text}:{ScheduleMinute.Text}", out var time)) error = "请输入有效时间";
        else if (_editingScheduleTime is not null && original is null) error = "原时刻已移除，请重新添加";
        else
        {
            text = FormatScheduleTime(time);
            if (others.Any(row => row.Time == text))
            {
                conflict = text;
                error = $"{text} 已添加，请编辑已有时刻";
            }
            else if (enabled && ScheduledLaunch.FindConflictingTime(others, text) is { } other)
            {
                conflict = other;
                error = $"与 {other} 间隔不足 1 小时，请调整时间";
            }
            else if (ids.Length == 0) error = "请至少选择一个工具";
        }
        var danger = (System.Windows.Media.Brush)FindResource("DangerBrush");
        ScheduleHourErrorBorder.BorderBrush = !hourValid || conflict is not null ? danger : null;
        ScheduleMinuteErrorBorder.BorderBrush = !minuteValid || conflict is not null ? danger : null;
        MarkScheduleConflict(conflict);
        ScheduleEditorStatus.Text = error;
        SaveScheduleButton.IsEnabled = error.Length == 0;
        return error.Length == 0 ? new DailySchedule(text, enabled, ids) : null;
    }

    private void CancelScheduleButton_Click(object sender, RoutedEventArgs e)
    {
        if (CanEditSchedule()) CloseScheduleEditor();
    }

    private async void SaveScheduleButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEditSchedule() || ValidateScheduleEditor() is not { } edited) return;
        var others = _settings.DailySchedules.Where(row => row.Time != _editingScheduleTime);
        if (await SaveScheduleEditAsync(rows: [.. others, edited])) CloseScheduleEditor();
    }

    private async void ScheduleRowToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: DailySchedule item } check) return;

        var rows = _settings.DailySchedules;
        var current = rows.FirstOrDefault(row => row.Time == item.Time);
        var enabled = check.IsChecked == true;
        check.SetCurrentValue(CheckBox.IsCheckedProperty, current?.IsEnabled ?? item.IsEnabled);
        if (!CanEditSchedule() || current is null || enabled == current.IsEnabled) return;
        if (enabled && current.ToolIds is not { Length: > 0 })
        {
            ScheduleActionStatus.Text = $"请先编辑 {item.Time} 并选择工具";
            return;
        }
        if (enabled && ScheduledLaunch.FindConflictingTime(rows, item.Time) is { } conflict)
        {
            ScheduleActionStatus.Text = $"无法启用：与 {conflict} 间隔不足一小时";
            return;
        }
        await SaveScheduleEditAsync(rows: rows.Select(row => row == current ? row with { IsEnabled = enabled } : row).ToList());
    }

    private async void RemoveScheduleButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEditSchedule() || sender is not Button { DataContext: DailySchedule item }) return;
        if (AppDialog.ShowModal(this, "移除定时时刻", $"确定移除每天 {item.Time} 的定时任务吗？",
                AppDialogKind.Warning, confirmAction: "移除", cancelAction: "取消") != true) return;
        if (CanEditSchedule() && _settings.DailySchedules.Any(row => row.Time == item.Time))
            await SaveScheduleEditAsync(rows: _settings.DailySchedules.Where(row => row.Time != item.Time).ToList());
    }

    private bool ConfirmToolRemoval(CheckBox toggle, ToolId tool)
    {
        var affected = _settings.DailySchedules.Where(row => row.ToolIds?.Contains(tool) == true).ToArray();
        if (affected.Length == 0) return true;

        // Other saves can run inside the modal dispatcher. Keep the saved choice until confirmed.
        toggle.IsChecked = true;
        var times = string.Join("、", affected.Select(row => row.Time));
        var disabled = affected.Where(row => row.IsEnabled && row.ToolIds!.Length == 1).Select(row => row.Time).ToArray();
        var message = $"将从 {times} 的定时任务中移除 {ToolName(tool)}。";
        if (disabled.Length > 0) message += $"\n{string.Join("、", disabled)} 将因没有工具而停用。";
        message += "\n重新勾选“使用”不会恢复这些安排。";
        if (AppDialog.ShowModal(this, $"取消使用 {ToolName(tool)}？", message, AppDialogKind.Warning,
                confirmAction: "取消使用", cancelAction: "保留工具") != true || !CanAutoSaveSettings()) return false;
        toggle.IsChecked = false;
        return true;
    }

    // Tool membership and schedule edits both replace the saved schedule lists.
    private void SetScheduleAndToolEditingEnabled(bool enabled)
    {
        ScheduleSettingsPanel.IsEnabled = enabled;
        UseBetterGiCheckBox.IsEnabled = UseMaaCheckBox.IsEnabled = UseMaaEndCheckBox.IsEnabled = enabled;
    }

    private async Task<bool> SaveScheduleEditAsync(bool? enabled = null, List<DailySchedule>? rows = null)
    {
        SetScheduleAndToolEditingEnabled(false);
        try
        {
            if (await SaveSettingsFromControlsAsync(scheduleChange: (enabled, rows)) is not null)
            {
                ScheduleActionStatus.Text = string.Empty;
                return true;
            }
            ScheduleActionStatus.Text = "定时设置未保存，请重试";
            return false;
        }
        finally
        {
            SetScheduleAndToolEditingEnabled(true);
        }
    }

    private static bool ScheduleRegistrationEqual(AppSettings left, AppSettings right) =>
        left.ScheduledLaunchEnabled == right.ScheduledLaunchEnabled
        && left.DailySchedules.Select(row => (row.Time, row.IsEnabled))
            .SequenceEqual(right.DailySchedules.Select(row => (row.Time, row.IsEnabled)))
        && left.NotificationsEnabled == right.NotificationsEnabled
        && left.NotifyBeforeScheduledRun == right.NotifyBeforeScheduledRun;

    private static bool ScheduleSettingsEqual(AppSettings left, AppSettings right) =>
        ScheduleRegistrationEqual(left, right)
        && left.DailySchedules.Zip(right.DailySchedules)
            .All(pair => (pair.First.ToolIds ?? []).SequenceEqual(pair.Second.ToolIds ?? []));

    private async Task RefreshScheduledRegistrationAsync(bool settingsSaved = false)
    {
        var settings = _settings;
        _scheduleRegistration = null;
        try
        {
            var registration = await Task.Run(() => _synchronizeScheduledTasks(settings));
            if (_isClosing) return;
            if (registration.Failures.Count > 0)
            {
                _scheduleRegistration = registration;
                var failures = string.Join("、", registration.Failures.Select(failure => $"{failure.Task}{failure.Operation}失败"));
                ScheduleStatusText.Text = $"{(settingsSaved ? "设置已保存。" : "")}{failures}。请重新打开程序重试。";
                foreach (var failure in registration.Failures)
                    _crashLogStore.TryWrite($"ScheduledRegistration {failure.Task}", failure.Error);
                return;
            }
            if (settings.ScheduledLaunchEnabled && ScheduledLaunch.SpacingBlock(settings.DailySchedules) is { } conflict)
            {
                ScheduleStatusText.Text = $"定时已暂停：{conflict}";
                return;
            }
            _scheduleRegistration = registration;
            ScheduleStatusText.Text = settings.DailySchedules.Count == 0 ? string.Empty
                : !settings.ScheduledLaunchEnabled ? "已暂停"
                : settings.DailySchedules.Any(item => item.IsEnabled) ? string.Empty : "尚无已启用的时刻";
        }
        catch (Exception exception) when (exception is COMException or UnauthorizedAccessException or InvalidOperationException or IOException
            or System.Xml.XmlException or System.Security.SecurityException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            const string failure = "计划任务未能同步，请检查权限后重新打开程序";
            ScheduleStatusText.Text = settingsSaved ? $"设置已保存。{failure}" : failure;
            _crashLogStore.TryWrite("ScheduledRegistration", exception);
        }
    }

    private static ScheduledTaskRegistration.SynchronizationResult SynchronizeWindowsScheduledTasks(AppSettings settings)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定程序路径");
        var sid = WindowsIdentity.GetCurrent().User?.Value ?? throw new InvalidOperationException("无法确认当前用户");
        return ScheduledTaskRegistration.Synchronize(settings, executable, sid);
    }

    internal void BeginScheduledRequest()
    {
        lock (_scheduledRequestGate) _pendingScheduledRequests++;
    }

    private void EndScheduledRequest()
    {
        lock (_scheduledRequestGate)
        {
            if (--_pendingScheduledRequests != 0) return;
            _scheduledRequestsDrained?.TrySetResult();
            _scheduledRequestsDrained = null;
        }
    }

    private Task WaitForPendingScheduledRequestsAsync()
    {
        lock (_scheduledRequestGate)
        {
            if (_pendingScheduledRequests == 0) return Task.CompletedTask;
            _scheduledRequestsDrained ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _scheduledRequestsDrained.Task;
        }
    }

    internal void PostScheduledRequest(ScheduledRequest request)
    {
        // The pipe acknowledges receipt as soon as this callback returns.
        BeginScheduledRequest();
        if (Dispatcher.HasShutdownStarted)
        {
            EndScheduledRequest();
            return;
        }
        Dispatcher.BeginInvoke(() => _ = ProcessScheduledRequestAsync(request, ScheduledDesktopGuard.Check()),
            DispatcherPriority.Background);
    }

    internal Task HandleScheduledRequestAsync(ScheduledRequest request, string? foregroundBlock)
    {
        BeginScheduledRequest();
        return ProcessScheduledRequestAsync(request, foregroundBlock);
    }

    private async Task ProcessScheduledRequestAsync(ScheduledRequest request, string? foregroundBlock)
    {
        try
        {
            // Wait for both the settings write and its registration, then let the runner save independently.
            if (_initializationComplete)
            {
                await _settingsSaveGate.WaitAsync();
                _settingsSaveGate.Release();
            }
            await _runner.HandleScheduledRequestAsync(request, foregroundBlock, _initializationComplete,
                _scheduleRegistration?.RegisteredRunTimes.Contains(request.Time) == true);
        }
        finally
        {
            EndScheduledRequest();
        }
    }
}
