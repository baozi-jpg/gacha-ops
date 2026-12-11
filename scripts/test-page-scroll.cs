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
        log.Text = string.Join("\n", Enumerable.Range(0, 100));
        Layout();
        var logScroll = Find<ScrollViewer>(log)!;
        var logSource = Find<ScrollContentPresenter>(log)!;
        var pageOffset = overview.VerticalOffset;
        Wheel(logSource, -120);
        Check(logScroll.VerticalOffset > 0 && overview.VerticalOffset == pageOffset, "Technical log must scroll first.");
        logScroll.ScrollToTop();
        Layout();
        UpFrom(logSource, overview, "Technical log at the top");
        Console.WriteLine("PASS: overview wheel over both channels, short and long progress, and technical log");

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
