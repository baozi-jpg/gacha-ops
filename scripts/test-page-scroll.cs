#:property TargetFramework=net10.0-windows
#:property UseWPF=true
#:property OutputType=Exe
#:property AssemblyName=GachaOps.PageScroll.Tests
#:property PublishAot=false
#:property PublishTrimmed=false
#:project ../src/GachaOps.App/GachaOps.App.csproj

using System;
using System.IO;
using System.Linq;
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

        tabs.SelectedIndex = 2;
        var settingsScroll = (ScrollViewer)((TabItem)tabs.Items[2]).Content;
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

    private static T? Find<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) return match;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            if (Find<T>(VisualTreeHelper.GetChild(root, index)) is { } child) return child;
        }
        return null;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
