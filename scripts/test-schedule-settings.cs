#:property TargetFramework=net10.0-windows
#:property UseWPF=true
#:property OutputType=Exe
#:property AssemblyName=GachaOps.ScheduleSettings.Tests
#:property PublishAot=false
#:property PublishTrimmed=false
#:project ../src/GachaOps.App/GachaOps.App.csproj

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using System.Xml.Linq;
using GachaOps.App;
using GachaOps.Core.Models;
using GachaOps.Core.Services;

internal static class ScheduleSettingsTests
{
    [STAThread]
    public static void Main()
    {
        // Load the production resources without running App.OnStartup against user data.
        var hooks = Dispatcher.CurrentDispatcher.Hooks;
        var queuedStartup = new List<DispatcherOperation>();
        DispatcherHookEventHandler captureStartup = (_, e) =>
        {
            if (e.Operation.Priority == DispatcherPriority.Send)
                queuedStartup.Add(e.Operation);
        };
        hooks.OperationPosted += captureStartup;
        App app;
        try
        {
            app = new App();
        }
        finally
        {
            hooks.OperationPosted -= captureStartup;
        }
        Check(queuedStartup.Single().Abort(), "应用启动必须在进入测试消息循环前取消");
        app.InitializeComponent();
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var task = RunAsync();
        var frame = new DispatcherFrame();
        task.GetAwaiter().OnCompleted(() => frame.Continue = false);
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    private static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("GachaOpsScheduleSettings-").FullName;
        var store = new SettingsStore(root);
        var crashPath = Path.Combine(root, "crashes", "crash.jsonl");
        try
        {
            await CheckEditsAsync(root, store);
        }
        finally
        {
            File.Delete(store.SettingsPath);
            if (File.Exists(crashPath)) File.Delete(crashPath);
        }
    }

    private static async Task CheckEditsAsync(string root, SettingsStore store)
    {
        var saved = new AppSettings
        {
            DailySchedules =
            [
                new("08:00", ToolIds: [ToolId.Maa]),
                new("12:00", ToolIds: [ToolId.BetterGi]),
                new("18:00", false, [ToolId.MaaEnd]),
                new("23:45", ToolIds: [ToolId.Maa])
            ],
            WorkflowTasks =
            [
                new() { ToolId = ToolId.BetterGi },
                new() { ToolId = ToolId.Maa, IsEnabled = false },
                new() { ToolId = ToolId.MaaEnd, IsEnabled = false }
            ],
            Qq = new() { AppId = "fixture" }
        };
        await store.SaveAsync(saved);
        TaskCompletionSource? pendingSave = null;
        FileStream? failOnlyNextWrite = null;
        var failRegistration = false;
        var failMorningRegistration = false;
        var registrations = 0;
        var writes = 0;
        var completedWrites = 0;
        var window = new MainWindow(saved, root, async (settings, token) =>
        {
            writes++;
            if (pendingSave is { } gate) await gate.Task.WaitAsync(token);
            try
            {
                await store.SaveAsync(settings, token);
                completedWrites++;
            }
            finally
            {
                failOnlyNextWrite?.Dispose();
                failOnlyNextWrite = null;
            }
        }, settings =>
        {
            registrations++;
            var onDisk = store.LoadAsync().GetAwaiter().GetResult().Settings;
            Check(onDisk.ScheduledLaunchEnabled == settings.ScheduledLaunchEnabled
                && SameSchedules(onDisk.DailySchedules, settings.DailySchedules), "计划任务同步读取到本次已落盘的配置");
            if (failRegistration) throw new IOException("模拟计划任务同步失败");
            return ScheduledTaskRegistration.Reconcile(settings, Path.Combine(root, "GachaOps.exe"), "test",
                new Dictionary<string, XDocument>(), _ => { }, (name, _) =>
                {
                    if (failMorningRegistration && name == "GachaOps-test-Daily-0800-Run")
                        throw new UnauthorizedAccessException("模拟单个时刻注册失败");
                });
        });

        var panel = Control<Grid>("ScheduleSettingsPanel");
        var list = Control<StackPanel>("ScheduleList");
        var add = Control<Button>("AddScheduleButton");
        var actionStatus = Control<TextBlock>("ScheduleActionStatus");
        var launch = Control<CheckBox>("ScheduledLaunchCheckBox");
        var status = Control<TextBlock>("ScheduleStatusText");
        var retryPreference = Control<CheckBox>("AutoRerunFailedTasksCheckBox");
        var save = Control<Button>("SaveScheduleButton");
        var cancelEdit = Control<Button>("CancelScheduleButton");
        var editor = Control<Border>("ScheduleEditor");
        var editorStatus = Control<TextBlock>("ScheduleEditorStatus");
        var initial = saved.DailySchedules.ToArray();

        bool showedSafeConfirmation = false;
        var dismissDialog = window.Dispatcher.InvokeAsync(() =>
        {
            var dialog = Application.Current.Windows.OfType<AppDialog>().Single();
            var cancel = (Button)dialog.FindName("CancelButton");
            var remove = (Button)dialog.FindName("ConfirmButton");
            showedSafeConfirmation = cancel.IsVisible && cancel.IsCancel && Equals(cancel.Content, "取消")
                && Equals(remove.Content, "移除") && !remove.IsDefault;
            dialog.DialogResult = false;
        }, DispatcherPriority.ApplicationIdle);
        Click(Control<Button>("QqRemoveChannelButton"));
        await dismissDialog;
        Check(showedSafeConfirmation && writes == 0 && (await store.LoadAsync()).Settings.Qq?.AppId == "fixture",
            "取消移除渠道后不保存且渠道仍存在");
        Console.WriteLine("PASS: cancelling channel removal preserves the saved channel");

        Check(editor.Visibility == Visibility.Collapsed && add.Visibility == Visibility.Visible, "默认只显示已保存的时刻");
        Click(add);
        Check(list.Children[0] == editor && editor.Visibility == Visibility.Visible && ToolChoice(ToolId.BetterGi).IsChecked == true
            && ToolChoice(ToolId.Maa).IsChecked == false && ToolChoice(ToolId.MaaEnd).IsChecked == false,
            "新增默认使用总览勾选");
        SetTime("06", "30");
        await CheckFailedWriteAsync(() => Click(save), initial);
        Check(editor.Visibility == Visibility.Visible && Control<TextBox>("ScheduleHour").Text == "06"
            && ToolChoice(ToolId.BetterGi).IsChecked == true, "新增写入失败后保留草稿");
        var middle = Row<CheckBox>("12:00");
        await CheckFailedWriteAsync(() => Toggle(middle, false), initial);
        Check(middle.IsChecked == true, "禁用写入失败后保留原勾选");
        var evening = Row<CheckBox>("18:00");
        await CheckFailedWriteAsync(() => Toggle(evening, true), initial);
        Check(evening.IsChecked == false, "启用写入失败后保留原勾选");
        var beforeCancelledRemoval = writes;
        Remove("12:00", confirm: false);
        Check(writes == beforeCancelledRemoval, "取消移除不写入");
        await CheckFailedWriteAsync(() => Remove("12:00"), initial);
        await CheckFailedWriteAsync(() => Toggle(launch, true), initial);
        Check(!launch.IsChecked.GetValueOrDefault(), "定时总开关写入失败后仍为关闭");
        Console.WriteLine("PASS: failed add, enable, disable, remove and master toggle keep the saved settings");

        using (File.Open(store.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Toggle(retryPreference, true);
            await WaitForAsync(() => retryPreference.IsEnabled);
            Check(retryPreference.IsChecked == false && !(await store.LoadAsync()).Settings.AutoRerunFailedTasks,
                "普通开关写入失败后界面与磁盘一致");
        }

        // Delay the first write while a second schedule click and an ordinary save arrive.
        SetTime("06", "30");
        var writesBeforeConcurrency = writes;
        using (var fileLock = File.Open(store.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            failOnlyNextWrite = fileLock;
            pendingSave = new TaskCompletionSource();
            Click(save);
            Check(!panel.IsEnabled && SameSchedules(Displayed(), initial), "等待写入时仍显示原时刻");
            var concurrentToggle = Row<CheckBox>("12:00");
            Toggle(concurrentToggle, false);
            Check(concurrentToggle.IsChecked == true, "同一时段的第二个编辑被拦截");
            Toggle(retryPreference, true);
            pendingSave.SetResult();
            pendingSave = null;
            await WaitForAsync(() => panel.IsEnabled && completedWrites == 1);
            Check(writes == writesBeforeConcurrency + 2 && (await store.LoadAsync()).Settings.AutoRerunFailedTasks,
                "仅第一次定时编辑和排队的普通保存尝试写入，普通设置保存成功");
            await CheckSavedAsync(initial, launchEnabled: false, expectedRegistrations: 0);
            Check(SameSchedules(Displayed(), initial) && registrations == 0, "失败的时刻没有进入排队的普通保存");
        }

        var writesBeforeValidation = writes;
        SetTime("23", "59");
        Click(Control<Button>("ScheduleMinuteUp"));
        Check(Control<TextBox>("ScheduleMinute").Text == "00" && Control<TextBox>("ScheduleHour").Text == "23", "分钟独立循环");
        Click(Control<Button>("ScheduleMinuteDown"));
        Click(Control<Button>("ScheduleHourUp"));
        Check(Control<TextBox>("ScheduleMinute").Text == "55" && Control<TextBox>("ScheduleHour").Text == "00", "跨边界步进");
        SetTime("07", "00");
        Check(save.IsEnabled, "恰好间隔一小时可以保存");
        SetTime("07", "30");
        Check(!save.IsEnabled && RowBorder("08:00").Tag is "Conflict" && editorStatus.Text.Contains("08:00") && editor.Visibility == Visibility.Visible
            && Control<TextBox>("ScheduleMinute").Text == "30"
            && ToolChoice(ToolId.BetterGi).IsChecked == true, "添加冲突时刻保留草稿并提示冲突");
        SetTime("18", "00");
        Check(!save.IsEnabled && RowBorder("08:00").Tag is null && editorStatus.Text.Contains("已添加"), "停用时刻也参与重复检查");
        SetTime("00", "15");
        Check(!save.IsEnabled && editorStatus.Text.Contains("23:45"), "间隔检查跨越午夜");
        SetTime("06", "30");
        Toggle(ToolChoice(ToolId.BetterGi), false);
        Check(!save.IsEnabled && writes == writesBeforeValidation,
            "空选或冲突不写入设置");
        await CheckSavedAsync(initial, launchEnabled: false, expectedRegistrations: 0);

        Toggle(ToolChoice(ToolId.BetterGi), true);
        Click(save);
        await WaitForAsync(() => panel.IsEnabled);
        var added = new DailySchedule("06:30", ToolIds: [ToolId.BetterGi]);
        await CheckSavedAsync([added, .. initial], launchEnabled: false, expectedRegistrations: 1);
        Check(editor.Visibility == Visibility.Collapsed && editorStatus.Visibility == Visibility.Collapsed, "添加成功后收起编辑器和提示");

        Click(RowButton("08:00", "编辑"));
        Check(list.Children.IndexOf(editor) == 1 && ToolChoice(ToolId.Maa).IsChecked == true
            && ToolChoice(ToolId.BetterGi).IsChecked == false && !ToolChoice(ToolId.MaaEnd).IsChecked.GetValueOrDefault(),
            "编辑载入已保存工具");
        SetTime("07", "00");
        Toggle(ToolChoice(ToolId.MaaEnd), true);
        var writesBeforeCancel = writes;
        Check(!save.IsEnabled && editorStatus.Text.Contains("06:30") && ToolChoice(ToolId.MaaEnd).IsChecked == true
            && Control<TextBox>("ScheduleHour").Text == "07" && writes == writesBeforeCancel,
            "冲突的编辑保留时间和工具草稿");
        AnswerDialog(false, "放弃修改", () => Click(add));
        Check(Control<TextBox>("ScheduleHour").Text == "07" && ToolChoice(ToolId.MaaEnd).IsChecked == true,
            "继续编辑保留草稿");
        AnswerDialog(true, "放弃修改", () => Click(add));
        Check(list.Children[0] == editor && Control<TextBox>("ScheduleHour").Text == "08" && !ToolChoice(ToolId.MaaEnd).IsChecked.GetValueOrDefault(),
            "确认放弃后切换到新增");
        Click(cancelEdit);
        await CheckSavedAsync([added, .. initial], launchEnabled: false, expectedRegistrations: 1);
        Check(editor.Visibility == Visibility.Collapsed && writes == writesBeforeCancel, "取消编辑不写入设置");
        Console.WriteLine("PASS: concurrent save failure, retry, defaults, validation, ordering, and edit cancellation");

        Toggle(Row<CheckBox>("12:00"), false);
        await WaitForAsync(() => panel.IsEnabled);
        var disabledMiddle = initial[1] with { IsEnabled = false };
        await CheckSavedAsync([added, initial[0], disabledMiddle, initial[2], initial[3]], launchEnabled: false, expectedRegistrations: 2);
        Toggle(Row<CheckBox>("18:00"), true);
        await WaitForAsync(() => panel.IsEnabled);
        var enabledEvening = initial[2] with { IsEnabled = true };
        await CheckSavedAsync([added, initial[0], disabledMiddle, enabledEvening, initial[3]],
            launchEnabled: false, expectedRegistrations: 3);
        Remove("12:00");
        await WaitForAsync(() => panel.IsEnabled);
        DailySchedule[] remaining = [added, initial[0], enabledEvening, initial[3]];
        await CheckSavedAsync(remaining, launchEnabled: false, expectedRegistrations: 4);
        Toggle(launch, true);
        await WaitForAsync(() => panel.IsEnabled);
        await CheckSavedAsync(remaining, launchEnabled: true, expectedRegistrations: 5);

        Check(status.Text == string.Empty, "正常启用时不显示冗余说明");
        Click(RowButton("08:00", "编辑"));
        Toggle(ToolChoice(ToolId.MaaEnd), true);
        var writesBeforeToolEdit = writes;
        Click(save);
        await WaitForAsync(() => panel.IsEnabled);
        var morningWithTwoTools = initial[0] with { ToolIds = [ToolId.Maa, ToolId.MaaEnd] };
        remaining = [added, morningWithTwoTools, enabledEvening, initial[3]];
        await CheckSavedAsync(remaining, launchEnabled: true, expectedRegistrations: 5);
        Check(writes == writesBeforeToolEdit + 1, "仅修改工具只保存一次且不同步计划任务");

        failMorningRegistration = true;
        Click(RowButton("18:00", "编辑"));
        SetTime("19", "00");
        Toggle(ToolChoice(ToolId.BetterGi), true);
        var writesBeforeBatchEdit = writes;
        Click(save);
        await WaitForAsync(() => panel.IsEnabled);
        var editedEvening = enabledEvening with { Time = "19:00", ToolIds = [ToolId.BetterGi, ToolId.MaaEnd] };
        var stillSaved = new[] { added, morningWithTwoTools, editedEvening, initial[3] };
        await CheckSavedAsync(stillSaved, launchEnabled: true, expectedRegistrations: 6);
        Check(writes == writesBeforeBatchEdit + 1, "时间和工具成批保存一次");
        Check(status.Text.Contains("设置已保存") && status.Text.Contains("08:00 运行任务注册失败")
            && !status.Text.Contains("19:00"), "部分注册失败只提示对应时刻和任务类型");
        failMorningRegistration = false;

        failRegistration = true;
        Remove("19:00");
        await WaitForAsync(() => panel.IsEnabled);
        remaining = [added, morningWithTwoTools, initial[3]];
        await CheckSavedAsync(remaining, launchEnabled: true, expectedRegistrations: 7);
        Check(status.Text.Contains("设置已保存") && status.Text.Contains("计划任务未能同步"), "同步失败优先显示，且不回退已保存的设置");
        failRegistration = false;
        Toggle(launch, false);
        await WaitForAsync(() => panel.IsEnabled);
        await CheckSavedAsync(remaining, launchEnabled: false, expectedRegistrations: 8);
        Check(status.Text == "已暂停", "下一次定时改动重新同步");
        Console.WriteLine("PASS: enable, disable, batch edit, removal, and registration failure after commit");

        var workflow = (WorkflowTaskCoordinator)typeof(MainWindow)
            .GetField("_workflow", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        var maa = workflow.Rows.Single(row => row.ToolId == ToolId.Maa);
        var betterGi = workflow.Rows.Single(row => row.ToolId == ToolId.BetterGi);
        var useEnd = Control<CheckBox>("UseMaaEndCheckBox");
        await CheckPendingEditAsync(retryPreference, false, maa, 1, true,
            [new() { ToolId = ToolId.Maa }, new() { ToolId = ToolId.BetterGi }, new() { ToolId = ToolId.MaaEnd, IsEnabled = false }]);
        await CheckPendingEditAsync(useEnd, false, betterGi, 2, false,
            [new() { ToolId = ToolId.Maa, IsEnabled = false }, new() { ToolId = ToolId.BetterGi, Channel = 2 }]);
        await CheckPendingEditAsync(useEnd, true, betterGi, 1, true,
            [new() { ToolId = ToolId.BetterGi }, new() { ToolId = ToolId.Maa }, new() { ToolId = ToolId.MaaEnd }]);
        Console.WriteLine("PASS: pending saves preserve workflow order, channels, enabled state and tool selection");

        async Task CheckPendingEditAsync(CheckBox toggle, bool selected, WorkflowTaskRow moved, int channel,
            bool enableMaa, WorkflowTaskSetting[] expected)
        {
            var before = completedWrites;
            pendingSave = new TaskCompletionSource();
            Toggle(toggle, selected);
            Check(!toggle.IsEnabled && workflow.MoveToChannel(moved, channel, 0), "设置尚未保存时重排工作流");
            maa.IsEnabled = enableMaa;
            pendingSave.SetResult();
            pendingSave = null;
            await WaitForAsync(() => toggle.IsEnabled && completedWrites >= before + 2);
            var disk = (await store.LoadAsync()).Settings;
            Check(workflow.CreateSnapshot().SequenceEqual(expected) && disk.WorkflowTasks!.SequenceEqual(expected)
                && !disk.AutoRerunFailedTasks, "保留保存期间的新顺序、通道与勾选，并按使用开关增删工具");
        }

        T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        IEnumerable<DailySchedule> Displayed() => list.Children.OfType<ContentPresenter>().Select(row => (DailySchedule)row.Content);
        void Remove(string time, bool confirm = true) =>
            AnswerDialog(confirm, "移除", () => Click(Row<Button>(time, button => Equals(button.ToolTip, "移除时刻"))));
        void AnswerDialog(bool confirm, string action, Action click)
        {
            var handled = false;
            var answer = window.Dispatcher.InvokeAsync(() =>
            {
                var dialog = Application.Current.Windows.OfType<AppDialog>().Single();
                var primary = (Button)dialog.FindName("ConfirmButton");
                handled = Equals(primary.Content, action) && !primary.IsDefault;
                dialog.DialogResult = confirm;
            }, DispatcherPriority.ApplicationIdle);
            click();
            Check(handled && answer.Status == DispatcherOperationStatus.Completed, "应显示带取消选项的确认框");
        }
        void SetTime(string hour, string minute)
        {
            Control<TextBox>("ScheduleHour").Text = hour;
            Control<TextBox>("ScheduleMinute").Text = minute;
        }
        CheckBox ToolChoice(ToolId id) => Control<WrapPanel>("ScheduleToolChoices").Children.OfType<CheckBox>()
            .Single(check => Equals(check.Tag, id));
        Button RowButton(string time, string content) => Row<Button>(time, button => Equals(button.Content, content));
        Border RowBorder(string time)
        {
            var presenter = list.Children.OfType<ContentPresenter>().Single(row => ((DailySchedule)row.Content).Time == time);
            return (Border)presenter.ContentTemplate.FindName("Row", presenter);
        }
        T Row<T>(string time, Func<T, bool>? match = null) where T : ButtonBase =>
            Descendants(RowBorder(time)).OfType<T>().Single(match ?? (_ => true));
        async Task CheckFailedWriteAsync(Action edit, DailySchedule[] expected)
        {
            using var fileLock = File.Open(store.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var writesBefore = writes;
            var synchronizationStatus = status.Text;
            edit();
            await WaitForAsync(() => panel.IsEnabled);
            Check(writes == writesBefore + 1, "编辑实际尝试写入设置");
            await CheckSavedAsync(expected, launchEnabled: false, expectedRegistrations: 0);
            Check(actionStatus.Text.Contains("未保存") && status.Text == synchronizationStatus, "写入失败显示操作错误并保留同步状态");
        }
        async Task CheckSavedAsync(DailySchedule[] expected, bool launchEnabled, int expectedRegistrations)
        {
            var disk = (await store.LoadAsync()).Settings;
            Check(SameSchedules(Displayed(), expected) && SameSchedules(disk.DailySchedules, expected), "定时时刻及顺序在界面和磁盘一致");
            Check(launch.IsChecked == launchEnabled && disk.ScheduledLaunchEnabled == launchEnabled, "定时总开关在界面和磁盘一致");
            Check(registrations == expectedRegistrations, "只在设置落盘后同步");
        }
    }

    private static bool SameSchedules(IEnumerable<DailySchedule> actual, IEnumerable<DailySchedule> expected)
    {
        var actualSchedules = actual.ToArray();
        var expectedSchedules = expected.ToArray();
        return actualSchedules.Length == expectedSchedules.Length
            && actualSchedules.Zip(expectedSchedules).All(pair => pair.First.Time == pair.Second.Time
                && pair.First.IsEnabled == pair.Second.IsEnabled
                && (pair.First.ToolIds ?? []).SequenceEqual(pair.Second.ToolIds ?? []));
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root) =>
        LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>()
            .SelectMany(child => Descendants(child).Prepend(child));

    private static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static void Toggle(CheckBox check, bool enabled)
    {
        check.SetCurrentValue(ToggleButton.IsCheckedProperty, enabled);
        Click(check);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
