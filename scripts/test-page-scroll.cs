#:property TargetFramework=net10.0-windows
#:property UseWPF=true
#:property OutputType=Exe
#:property AssemblyName=GachaOps.PageScroll.Tests
#:property PublishAot=false
#:property PublishTrimmed=false
#:project ../src/GachaOps.App/GachaOps.App.csproj

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using GachaOps.App;
using GachaOps.Core.Models;
using GachaOps.Core.Services;

internal static class PageScrollTests
{
    [STAThread]
    public static void Main()
    {
        // Use the real WPF trees with an isolated data root and no application startup.
        var dispatcher = Dispatcher.CurrentDispatcher;
        DispatcherOperation? startup = null;
        DispatcherHookEventHandler captureStartup = (_, e) => startup = e.Operation;
        dispatcher.Hooks.OperationPosted += captureStartup;
        var app = new App();
        dispatcher.Hooks.OperationPosted -= captureStartup;
        Check(startup is { Priority: DispatcherPriority.Send } && startup.Abort(), "Unable to stop app startup.");
        app.InitializeComponent();

        var root = Path.Combine(Path.GetTempPath(), "GachaOpsPageScroll-" + Guid.NewGuid().ToString("N"));
        var settings = new AppSettings
        {
            WorkflowTasks = Enum.GetValues<ToolId>().Select(tool => new WorkflowTaskSetting { ToolId = tool }).ToList()
        };
        var window = new MainWindow(settings, root, (_, _) => Task.CompletedTask, _ => throw new InvalidOperationException());
        var content = (Grid)window.Content;
        window.Content = null;
        using var host = new HwndSource(new HwndSourceParameters("GachaOps page scroll tests")
        {
            WindowStyle = 0x800000, // Hidden, captionless test host.
            Width = 1140,
            Height = 650
        });
        CheckWorkflowTaskIcons(host, dispatcher, root);
        host.RootVisual = content;

        var tabs = (TabControl)window.FindName("MainTabControl");
        void Layout()
        {
            content.UpdateLayout();
            dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            content.UpdateLayout();
        }

        void Wheel(UIElement source, int delta)
        {
            var preview = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, delta) { RoutedEvent = Mouse.PreviewMouseWheelEvent };
            source.RaiseEvent(preview);
            if (!preview.Handled)
            {
                source.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, delta) { RoutedEvent = Mouse.MouseWheelEvent });
            }
            Layout();
        }

        void UpFrom(UIElement source, ScrollViewer outer, string scenario)
        {
            outer.ScrollToEnd();
            Layout();
            var before = outer.VerticalOffset;
            Check(before > 0, scenario + " needs room for the outer scroll.");
            Wheel(source, 120);
            Check(outer.VerticalOffset < before, scenario + " blocked the outer scroll.");
        }

        var activity = (ListBox)window.FindName("ActivityListBox");
        var channels = new[] { "WorkflowChannel1ListBox", "WorkflowChannel2ListBox" }
            .Select(name => (ListBox)window.FindName(name)).ToArray();
        var runHost = (IWorkflowRunHost)window;
        var row = channels.SelectMany(channel => channel.Items.OfType<WorkflowTaskRow>()).First();
        runHost.OnToolStatus(new(row.ToolId, RunState.Running, "running", DateTimeOffset.Now.AddMinutes(-1)));
        runHost.OnToolStatus(new(row.ToolId, RunState.Failed, "failed"));
        Check(row.Status == "失败" && row.Duration.Length > 0, "Previous result must be visible before a new round.");
        runHost.RoundStarting();
        Check(row.Status == "空闲" && row.Duration.Length == 0 && row.Message.Length == 0,
            "A new round must clear previous results even for tools outside this run.");
        var expander = (Expander)window.FindName("TechnicalLogExpander");
        var log = (TextBox)window.FindName("LiveLogTextBox");
        Layout();
        expander.IsExpanded = true;
        // Use the expanded layout immediately to keep the assertions independent of the animation clock.
        Layout();
        var logSite = (Border)expander.Template.FindName("ExpandSite", expander);
        logSite.BeginAnimation(FrameworkElement.MaxHeightProperty, null);
        logSite.MaxHeight = double.PositiveInfinity;
        Layout();
        var overview = (ScrollViewer)((TabItem)tabs.Items[0]).Content;
        foreach (var channel in channels)
            UpFrom(Find<ScrollContentPresenter>(channel)!, overview, "Overview channel");

        activity.ItemsSource = Enumerable.Repeat("A completed task", 3).ToArray();
        Layout();
        var progress = Find<ScrollViewer>(activity)!;
        Check(progress.ScrollableHeight == 0, "The short timeline should fit.");
        var progressSource = Find<ScrollContentPresenter>(progress)!;
        UpFrom(progressSource, overview, "Short overview timeline");
        for (var index = 0; index < 20 && overview.VerticalOffset > 0; index++)
            Wheel(progressSource, 120);
        Check(overview.VerticalOffset == 0, "The overview must reach the top over the short timeline.");

        activity.ItemsSource = Enumerable.Repeat("A completed task", 40).ToArray();
        Layout();
        overview.ScrollToTop();
        progress.ScrollToTop();
        Layout();
        Wheel(progressSource, -120);
        Check(progress.VerticalOffset > 0 && overview.VerticalOffset == 0, "The long timeline must scroll first.");
        progress.ScrollToEnd();
        Layout();
        Wheel(progressSource, -120);
        Check(overview.VerticalOffset > 0, "The page must scroll once the timeline reaches the bottom.");
        for (var i = 0; i < 497; i++) runHost.OnToolLog(row.ToolId, $"entry-{i:D3}");
        runHost.OnToolLog(row.ToolId, new string('x', 400) + "right-edge");
        Layout();
        var logScroll = Find<ScrollViewer>(log)!;
        Check(logScroll.VerticalOffset > 0, "Technical log should follow new output initially.");
        log.ScrollToHorizontalOffset(200);
        Layout();
        var left = log.HorizontalOffset;
        runHost.OnToolLog(row.ToolId, "entry-498");
        Layout();
        Check(left > 0 && log.HorizontalOffset == left && log.VerticalOffset == logScroll.ScrollableHeight,
            "Following appended output must preserve horizontal scrolling.");
        logScroll.ScrollToTop();
        Layout();
        var logSource = Find<ScrollContentPresenter>(log)!;
        var pageOffset = overview.VerticalOffset;
        Wheel(logSource, -120);
        Check(logScroll.VerticalOffset > 0 && overview.VerticalOffset == pageOffset, "Technical log must scroll first.");
        var beforeAppend = logScroll.VerticalOffset;
        runHost.OnToolLog(row.ToolId, "entry-499");
        Layout();
        Check(logScroll.VerticalOffset == beforeAppend, "New logs must not interrupt reading earlier output.");
        log.Select(log.Text.IndexOf("entry-010", StringComparison.Ordinal), 9);
        Layout();
        var readingOffset = logScroll.VerticalOffset;
        runHost.OnToolLog(row.ToolId, "more output");
        Layout();
        Check(log.SelectedText == "entry-010" && logScroll.VerticalOffset <= readingOffset
            && logScroll.VerticalOffset > 0, "Rolling logs must preserve selection and reading position.");
        log.Select(0, 0);
        log.ScrollToEnd();
        Layout();
        log.ScrollToHorizontalOffset(left);
        Layout();
        runHost.OnToolLog(row.ToolId, "latest output");
        Layout();
        Check(logScroll.VerticalOffset == logScroll.ScrollableHeight && log.HorizontalOffset == left,
            "Returning to the bottom must resume following without resetting horizontal position on trim.");
        log.Select(log.Text.IndexOf("right-edge", StringComparison.Ordinal), "right-edge".Length);
        Layout();
        log.ScrollToHorizontalOffset(0);
        Layout();
        Check(log.HorizontalOffset == 0, "The right-hand selection should be scrolled off screen.");
        runHost.OnToolLog(row.ToolId, "trim with selection");
        Layout();
        Check(log.SelectedText == "right-edge" && log.HorizontalOffset == 0,
            "Restoring a selection after trimming must not scroll horizontally to the selection.");
        log.Select(0, 0);
        log.ScrollToVerticalOffset(250);
        Layout();
        Check(log.VerticalOffset > 0 && log.VerticalOffset < logScroll.ScrollableHeight, "Read above the tail before eviction.");
        for (var i = 0; i < 520; i++) runHost.OnToolLog(row.ToolId, $"burst-{i:D3}");
        Layout();
        Check(log.VerticalOffset == 0 && !log.Text.Contains("right-edge") && log.Text.Contains("burst-020")
            && log.Text.Contains("burst-519"), "Evicting the entire old buffer should anchor to the first retained line.");
        logScroll.ScrollToTop();
        Layout();
        UpFrom(logSource, overview, "Technical log at the top");
        Console.WriteLine("PASS: overview wheel, technical log horizontal scrolling, selection and full eviction");
        CheckCollapsedLog(dispatcher, root);

        tabs.SelectedIndex = 1;
        Layout();
        Check(Equals(((TabItem)tabs.SelectedItem).Header, "定时"), "Schedule tab must follow the overview.");
        var empty = (StackPanel)window.FindName("ScheduleEmptyState");
        Check(empty.IsVisible && !((Border)window.FindName("ScheduleHeadings")).IsVisible, "Empty schedule must hide column headings.");
        ((Button)window.FindName("AddFirstScheduleButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Layout();
        var minute = (TextBox)window.FindName("ScheduleMinute");
        minute.Text = "32";
        Wheel(Find<ScrollContentPresenter>(minute)!, 120);
        Check(minute.Text == "35", "Wheel up should snap to the next five-minute mark.");
        minute.Text = "32";
        Wheel(minute, -120);
        Check(minute.Text == "30", "Wheel down should snap to the previous five-minute mark.");
        Wheel(minute, -120);
        Check(minute.Text == "25", "An aligned minute should advance by five.");
        ((Button)window.FindName("CancelScheduleButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Layout();
        Check(empty.IsVisible, "Cancelling the first schedule should restore the empty state.");
        Console.WriteLine("PASS: empty schedule and minute wheel snapping");

        tabs.SelectedIndex = 2;
        var history = (DataGrid)window.FindName("HistoryGrid");
        var store = new HistoryStore(root);
        try
        {
            var now = DateTimeOffset.Now;
            var record = new RunRecord
            {
                ToolId = ToolId.Maa, ToolName = "MAA", StartedAt = now.AddMinutes(-2), EndedAt = now.AddMinutes(-1),
                State = RunState.Failed, Message = "first result", WorkflowRunId = Guid.NewGuid()
            };
            void AddRecord(RunRecord item)
            {
                store.AppendAsync(item).GetAwaiter().GetResult();
                var refresh = dispatcher.InvokeAsync(runHost.RefreshHistoryAsync).Task.Unwrap();
                var timer = Stopwatch.StartNew();
                while (!refresh.IsCompleted && timer.Elapsed < TimeSpan.FromSeconds(5)) Layout();
                Check(refresh.IsCompletedSuccessfully, "Failed to load fixture history.");
                Layout();
            }
            AddRecord(record);
            history.SelectedIndex = 0;
            AddRecord(record with { Id = Guid.NewGuid(), WorkflowRunId = Guid.NewGuid(), StartedAt = now,
                EndedAt = now, Message = "second result" });
            Check(history.SelectedIndex == 1, "Refreshing history must retain the selected record.");
            var cell = Find<DataGridCell>(history.ItemContainerGenerator.ContainerFromIndex(1))!;
            void CheckDetails(Action open)
            {
                var close = dispatcher.InvokeAsync(() =>
                {
                    var dialog = app.Windows.OfType<AppDialog>().Single();
                    var text = ((TextBlock)dialog.FindName("DialogMessageText")).Text;
                    dialog.DialogResult = false;
                    return text;
                }, DispatcherPriority.ApplicationIdle);
                open();
                Check(close.Task.IsCompletedSuccessfully && close.Result.Contains("first result")
                    && !close.Result.Contains("second result"), "History shortcuts should show the intended round.");
            }
            CheckDetails(() => cell.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, host, 0, Key.Enter)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent }));
            history.SelectedIndex = 0;
            CheckDetails(() => history.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = Control.MouseDoubleClickEvent, Source = cell }));
            Console.WriteLine("PASS: history selection survives refresh and keyboard/mouse open the correct round");
        }
        finally
        {
            File.Delete(store.HistoryPath);
        }
        ((UIElement)window.FindName("HistoryEmptyState")).Visibility = Visibility.Collapsed;
        history.ItemsSource = Enumerable.Range(0, 35).Select(index => new
        {
            StartedAt = "12:00", ToolName = "Test", State = "Failed", Duration = "1s", Message = "Details",
            StateBackground = Brushes.White, StateBorder = Brushes.Gray, StateDot = Brushes.Gray, StateForeground = Brushes.Black,
            HasDetails = index <= 1,
            Record = new { Message = index == 0 ? "Short detail" : string.Join("\n", Enumerable.Range(0, 100)) }
        }).ToArray();
        Layout();
        var historyScroll = Find<ScrollViewer>(history)!;
        var shortDetail = OpenDetails(0);
        Check(shortDetail.ScrollableHeight == 0, "Short history detail should fit.");
        Wheel((UIElement)shortDetail.Content, -120);
        Check(historyScroll.VerticalOffset > 0, "Short history detail blocked the table scroll.");
        historyScroll.ScrollToTop();
        Layout();
        var longDetail = OpenDetails(1);
        Wheel((UIElement)longDetail.Content, -120);
        Check(longDetail.VerticalOffset > 0 && historyScroll.VerticalOffset == 0, "Long history detail must scroll first.");
        longDetail.ScrollToEnd();
        Layout();
        Wheel((UIElement)longDetail.Content, -120);
        Check(historyScroll.VerticalOffset > 0, "The history table must scroll once details reach the bottom.");
        Console.WriteLine("PASS: history wheel over short details and past a long detail's bottom");

        tabs.SelectedIndex = 3;
        var settingsScroll = (ScrollViewer)((TabItem)tabs.SelectedItem).Content;
        ((Panel)settingsScroll.Content).Children.OfType<Expander>()
            .Single(section => Equals(section.Header, "外部通知")).IsExpanded = true;
        Layout();
        var combo = (ComboBox)window.FindName("NotificationChannelComboBox");
        combo.SelectedIndex = 1;
        combo.Focus();
        Keyboard.Focus(combo);
        Check(combo.IsKeyboardFocusWithin, "Could not focus the closed settings combo box.");
        UpFrom(combo, settingsScroll, "Focused closed settings combo box");
        Check(combo.SelectedIndex == 1, "Scrolling the settings page changed the closed selection.");
        Console.WriteLine("PASS: settings wheel over a focused closed selection");

        ScrollViewer OpenDetails(int index)
        {
            var row = history.ItemContainerGenerator.ContainerFromIndex(index);
            var details = Find<Expander>(row)!;
            details.IsExpanded = true;
            Layout();
            return Find<ScrollViewer>(details)!;
        }
    }

    private static void CheckCollapsedLog(Dispatcher dispatcher, string root)
    {
        // A detached visual tree never raises MainWindow.Loaded, which guards the real expansion handler.
        var window = new MainWindow(new AppSettings { WorkflowTasks = [] }, root, (_, _) => Task.CompletedTask,
            _ => new(new System.Collections.Generic.HashSet<string>(), []))
            { ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
        window.Show();
        dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        var expander = (Expander)window.FindName("TechnicalLogExpander");
        var log = (TextBox)window.FindName("LiveLogTextBox");
        Check(window.IsLoaded && !expander.IsExpanded, "The real window should start with the log collapsed.");
        for (var i = 0; i < 100; i++) ((IWorkflowRunHost)window).OnToolLog(ToolId.Maa, $"collapsed-{i}");
        dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Check(log.Text.Contains("collapsed-99"), "Output should be buffered while collapsed.");
        expander.IsExpanded = true;
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(5))
        {
            dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            if (log.IsVisible && log.VerticalOffset > 0 && log.VerticalOffset + log.ViewportHeight >= log.ExtentHeight - 1) break;
            Thread.Sleep(10);
        }
        Check(log.IsVisible && log.VerticalOffset > 0 && log.VerticalOffset + log.ViewportHeight >= log.ExtentHeight - 1,
            "Expanding the log must scroll to the last line written while collapsed.");
        window.Hide();
        Console.WriteLine("PASS: real log expansion follows output accumulated while collapsed");
    }

    private static void CheckWorkflowTaskIcons(HwndSource host, Dispatcher dispatcher, string root)
    {
        var betterGiExe = Path.Combine(root, "BetterGI.exe");
        var maaExe = Path.Combine(root, "MAA.exe");
        Directory.CreateDirectory(root);
        try
        {
            File.Copy(Path.Combine(Environment.SystemDirectory, "notepad.exe"), betterGiExe);
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), maaExe);
            for (var round = 1; round <= 3; round++)
            {
                ToolIconLoader.Invalidate(betterGiExe);
                ToolIconLoader.Invalidate(maaExe);
                var settings = new AppSettings
                {
                    BetterGiPath = betterGiExe,
                    MaaPath = maaExe,
                    MaaEndPath = string.Empty,
                    ScheduledLaunchEnabled = true,
                    DailySchedules = [new("07:00", ToolIds: [ToolId.BetterGi, ToolId.Maa, ToolId.MaaEnd])],
                    WorkflowTasks =
                    [
                        new() { ToolId = ToolId.BetterGi, Channel = 1 },
                        new() { ToolId = ToolId.Maa, Channel = 2 },
                        new() { ToolId = ToolId.MaaEnd, Channel = 1 }
                    ]
                };
                var window = new MainWindow(settings, root, (_, _) => Task.CompletedTask,
                    _ => throw new InvalidOperationException());
                var content = (Grid)window.Content;
                window.Content = null;
                host.RootVisual = content;

                var channel1 = (ListBox)window.FindName("WorkflowChannel1ListBox");
                var channel2 = (ListBox)window.FindName("WorkflowChannel2ListBox");
                var betterGi = channel1.Items.OfType<WorkflowTaskRow>().Single(row => row.ToolId == ToolId.BetterGi);
                var maa = channel2.Items.OfType<WorkflowTaskRow>().Single(row => row.ToolId == ToolId.Maa);
                var maaEnd = channel1.Items.OfType<WorkflowTaskRow>().Single(row => row.ToolId == ToolId.MaaEnd);
                var timer = Stopwatch.StartNew();
                while ((betterGi.Icon is null || maa.Icon is null) && timer.Elapsed < TimeSpan.FromSeconds(5))
                {
                    dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    Thread.Sleep(10);
                }
                dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                content.UpdateLayout();

                Check(betterGi.Icon is { IsFrozen: true }, $"Round {round}: BetterGI did not load a frozen executable icon.");
                Check(maa.Icon is { IsFrozen: true }, $"Round {round}: MAA did not load a frozen executable icon.");
                Check(maaEnd.Icon is null && maaEnd.FallbackGlyph == "末", $"Round {round}: MaaEnd should use its fallback glyph.");
                CheckIconCard(channel1, betterGi, round, hasIcon: true);
                CheckIconCard(channel2, maa, round, hasIcon: true);
                CheckIconCard(channel1, maaEnd, round, hasIcon: false);

                ((TabControl)window.FindName("MainTabControl")).SelectedIndex = 1;
                ((Button)window.FindName("AddScheduleButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                content.UpdateLayout();
                var list = (StackPanel)window.FindName("ScheduleList");
                var saved = list.Children.OfType<ContentPresenter>().Single();
                var choices = (WrapPanel)window.FindName("ScheduleToolChoices");
                foreach (var row in new[] { betterGi, maa, maaEnd })
                {
                    CheckScheduleIcon(saved, row, "saved schedule");
                    CheckScheduleIcon(choices, row, "schedule editor");
                }
                betterGi.UpdateIconAsync(maaExe).GetAwaiter().GetResult();
                content.UpdateLayout();
                Check(ReferenceEquals(betterGi.Icon, maa.Icon), "The changed path should reuse the cached icon.");
                CheckScheduleIcon(saved, betterGi, "changed schedule icon");
                CheckScheduleIcon(choices, betterGi, "changed editor icon");
            }
        }
        finally
        {
            host.RootVisual = null;
            File.Delete(betterGiExe);
            File.Delete(maaExe);
            Directory.Delete(root);
        }

        Console.WriteLine("PASS: overview and schedule list/editor share executable icons, path changes and fallback glyphs");
    }

    private static void CheckScheduleIcon(DependencyObject root, WorkflowTaskRow row, string scenario)
    {
        var image = Find<Image>(root, icon => ReferenceEquals(icon.DataContext, row));
        var glyph = Find<TextBlock>(root, text => text.Text == row.FallbackGlyph);
        Check(image is not null && ReferenceEquals(image.Source, row.Icon)
            && image.Visibility == (row.Icon is null ? Visibility.Collapsed : Visibility.Visible),
            $"{scenario}: {row.ToolName} must display the overview icon.");
        Check(glyph?.Visibility == (row.Icon is null ? Visibility.Visible : Visibility.Collapsed),
            $"{scenario}: {row.ToolName} must show the glyph only when no icon is available.");
    }

    private static void CheckIconCard(ListBox channel, WorkflowTaskRow row, int round, bool hasIcon)
    {
        var scenario = $"Round {round}, {row.ToolId}";
        var card = channel.ItemContainerGenerator.ContainerFromItem(row)
            ?? throw new InvalidOperationException(scenario + " card was not realized.");
        var image = Find<Image>(card);
        var glyph = Find<TextBlock>(card, text => text.Text == row.FallbackGlyph);
        Check(image is not null && ReferenceEquals(image.Source, row.Icon)
            && image.Visibility == (hasIcon ? Visibility.Visible : Visibility.Collapsed),
            scenario + " card has an incorrect image source or visibility.");
        Check(glyph?.Visibility == (hasIcon ? Visibility.Collapsed : Visibility.Visible),
            scenario + " card has incorrect fallback glyph visibility.");
    }

    private static T? Find<T>(DependencyObject root, Func<T, bool>? matches = null) where T : DependencyObject
    {
        if (root is T match && (matches is null || matches(match))) return match;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            if (Find(VisualTreeHelper.GetChild(root, index), matches) is { } child) return child;
        }
        return null;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
