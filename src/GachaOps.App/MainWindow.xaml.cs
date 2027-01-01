using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using GachaOps.Core.Abstractions;
using GachaOps.Core.Adapters;
using GachaOps.Core.Models;
using GachaOps.Core.Services;
using Microsoft.Win32;

namespace GachaOps.App;

public partial class MainWindow : Window
{
    private readonly Func<AppSettings, CancellationToken, Task> _saveSettings;
    private readonly Func<AppSettings, ScheduledTaskRegistration.SynchronizationResult> _synchronizeScheduledTasks;
    private readonly string _dataRoot;
    private readonly HistoryStore _historyStore;
    private readonly CrashLogStore _crashLogStore;
    private readonly NotificationService _notifications = new();
    private readonly WorkflowRunner _runner;
    private readonly Dictionary<ToolId, IAutomationAdapter> _adapters;
    private readonly WorkflowTaskCoordinator _workflow = new();
    private readonly BulkObservableCollection<HistoryRow> _historyRows = new();
    private readonly BulkObservableCollection<ActivityItem> _activityItems;
    private readonly Queue<ActivityItem> _pendingActivities = new(MaxActivityItems);
    private readonly List<ToolId> _runningTools = [];
    private readonly object _logBufferLock = new();
    private readonly Queue<string> _pendingLogLines = new(MaxDisplayedLogLines);
    private readonly Queue<string> _displayedLogLines = new(MaxDisplayedLogLines);
    private readonly StringBuilder _logBatchBuilder = new();
    private readonly CancellationTokenSource _appCancellation = new();
    private readonly DispatcherTimer _durationTimer;
    private readonly DispatcherTimer _workflowSaveTimer;
    private readonly SemaphoreSlim _settingsSaveGate = new(1, 1);
    private static readonly KeySpline TabMotionSpline = new(0.77, 0, 0.175, 1);
    private static readonly KeySpline RevealMotionSpline = new(0.23, 1, 0.32, 1);
    private static readonly TimeSpan DragReorderDuration = TimeSpan.FromMilliseconds(180);
    private static readonly TimeSpan DragFeedbackDuration = TimeSpan.FromMilliseconds(140);
    private static readonly TimeSpan StartupRunDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ToolUpdateCompletionDisplayDuration = TimeSpan.FromSeconds(1);
    private const string StopAfterCurrentReadyText = "停止后续任务";
    private const string StopAfterCurrentAcceptedText = "已停止后续任务";
    private const string SettingsSaveFailureFooterText = "设置未保存，本次改动未生效";
    private const string SettingsRunSaveFailureFooterText = WorkflowRunner.SettingsSaveFailureReason;
    private const string SettingsCloseSaveFailureFooterText = "设置未保存，请重试后关闭";
    private const int MinNoLogTimeoutMinutes = 1;
    private const int MaxNoLogTimeoutMinutes = 180;
    private const int MinHardTimeoutMinutes = 5;
    private const int MaxHardTimeoutMinutes = 720;
    private const int MaxHistoryRows = 500;
    private const int MaxActivityItems = 100;
    private const int MaxDisplayedLogLines = 500;
    private const int MaxDisplayedLogCharacters = 512 * 1024;
    private const int MaxDisplayedLogLineCharacters = 4000;
    private const double DragActivationDistance = 3;
    private AppSettings _settings;
    private string _betterGiProfilesPath;
    private string _maaProfilesPath;
    private string _maaEndInstancesPath;
    private Task? _startupInitializationTask;
    private CancellationTokenSource? _startupCountdownCancellation;
    private WorkflowTaskRow? _draggedRow;
    private Point _dragStartPoint;
    private int _workflowRevision;
    private int _savedWorkflowRevision;
    private bool _isLoadingSettings;
    private volatile bool _isClosing;
    private bool _isClosePending;
    private TaskCompletionSource? _closeConfirmation;
    private bool _allowClose;
    private bool _isWorkflowLifecycleLocked;
    private bool _isShowingToolUpdateCompletion;
    private bool _activityFlushPending;
    private bool _logFlushScheduled;
    private int _pendingLogCharacters;
    private int _displayedLogCharacters;
    private int _droppedPendingLogLines;
    private int _historyRevision;
    private long _activityTimestampSecond = -1;
    private string _activityTimestamp = string.Empty;
    private long _logTimestampSecond = -1;
    private string _logTimestamp = string.Empty;
    private string? _footerMessage;
    private Color? _footerColor;

    public MainWindow(AppSettings settings, ScheduledRequest? scheduledRequest = null,
        string? initialScheduledForegroundBlock = null)
        : this(settings, DataRoot, new SettingsStore(DataRoot).SaveAsync, SynchronizeWindowsScheduledTasks,
            scheduledRequest, initialScheduledForegroundBlock)
    {
    }

    internal MainWindow(AppSettings settings, string dataRoot, Func<AppSettings, CancellationToken, Task> saveSettings,
        Func<AppSettings, ScheduledTaskRegistration.SynchronizationResult> synchronizeScheduledTasks, ScheduledRequest? scheduledRequest = null,
        string? initialScheduledForegroundBlock = null)
    {
        _initialScheduledRequest = scheduledRequest;
        _initialScheduledForegroundBlock = initialScheduledForegroundBlock;
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _saveSettings = saveSettings;
        _synchronizeScheduledTasks = synchronizeScheduledTasks;
        _dataRoot = dataRoot;
        _historyStore = new(dataRoot);
        _crashLogStore = new(dataRoot);
        _betterGiProfilesPath = settings.BetterGiPath.Trim();
        _maaProfilesPath = settings.MaaPath.Trim();
        _maaEndInstancesPath = settings.MaaEndPath.Trim();
        _activityItems = new(_pendingActivities.Clear);
        _adapters = ToolCatalog.CreateAdapters().ToDictionary(adapter => adapter.Id);
        var preparation = new ToolUpdateCoordinator(
        [
            new BetterGiUpdateProvider(),
            new MaaUpdateProvider(appDataRoot: dataRoot),
            new MaaEndUpdateProvider()
        ], new ToolUpdateStateStore(dataRoot));

        var runHistory = new WorkflowRunHistory(_historyStore, _crashLogStore,
            ShowSavedHistoryRecordAsync, ShowHistorySaveFailureAsync);
        _runner = new WorkflowRunner(this, _adapters.Values.ToArray(), preparation, runHistory,
            _historyStore, _crashLogStore, _notifications, dataRoot, _appCancellation.Token);

        InitializeComponent();
        HistoryGrid.ItemsSource = _historyRows;
        HistoryGrid.MouseDoubleClick += HistoryGrid_MouseDoubleClick;
        HistoryGrid.PreviewKeyDown += HistoryGrid_PreviewKeyDown;
        ActivityListBox.ItemsSource = _activityItems;
        _workflow.WorkflowChanged += Workflow_WorkflowChanged;
        _isLoadingSettings = true;
        try
        {
            ApplySettingsToControls();
            ApplySavedScheduleToControls();
        }
        finally
        {
            _isLoadingSettings = false;
        }

        _durationTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _durationTimer.Tick += (_, _) => UpdateDurations();
        _workflowSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _workflowSaveTimer.Tick += WorkflowSaveTimer_Tick;
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
    }

    private void DispatchToUi(Action action)
    {
        if (_isClosing || Dispatcher.HasShutdownStarted)
        {
            return;
        }

        if (Dispatcher.CheckAccess())
        {
            action();
            return;
        }

        _ = Dispatcher.BeginInvoke(() =>
        {
            if (!_isClosing && !Dispatcher.HasShutdownStarted)
            {
                action();
            }
        }, DispatcherPriority.Normal);
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _startupInitializationTask ??= InitializeAfterLoadedAsync();
    }

    private async Task InitializeAfterLoadedAsync()
    {
        try
        {
            UpdateTabIndicator(animate: false);
            // Keep the initial registration ordered ahead of any settings writes.
            await _settingsSaveGate.WaitAsync(_appCancellation.Token);
            try
            {
                var profileRefresh = RefreshStartupProfilesAsync();
                var historyRefresh = RefreshHistoryAsync();
                var registration = RefreshScheduledRegistrationAsync();
                await Task.WhenAll(profileRefresh, historyRefresh, registration);
                if (_isClosing) return;

                if (await historyRefresh)
                {
                    var profileError = await profileRefresh;
                    SetFooter(profileError ?? "准备就绪", profileError is null
                        ? RunStatePresentation.ToneSuccessColor : RunStatePresentation.ToneWarningColor);
                }
                _initializationComplete = true;
            }
            finally
            {
                _settingsSaveGate.Release();
            }
            if (_initialScheduledRequest is not null)
                await HandleScheduledRequestAsync(_initialScheduledRequest, _initialScheduledForegroundBlock);
            else await _runner.RunStartupIfEnabledAsync();
        }
        catch (OperationCanceledException) when (_appCancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _crashLogStore.TryWrite("Initialization", exception);
            if (_isClosing || _isClosePending) return;
            RestoreWindowForInteraction();
            SetFooter("初始化失败", RunStatePresentation.ToneErrorColor);
            AppDialog.ShowModal(this, "初始化失败", "请重新打开 GachaOps。", AppDialogKind.Error);
        }
    }

    private void MainTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || !ReferenceEquals(e.OriginalSource, MainTabControl))
        {
            return;
        }

        Dispatcher.BeginInvoke(() => UpdateTabIndicator(animate: true), DispatcherPriority.Loaded);
    }

    private void Page_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0) return;

        ScrollViewer? target = null;
        var bypassInnerScroll = false;
        var overClosedComboBox = false;
        var element = e.OriginalSource as DependencyObject;
        for (; element is not null; element = GetInputParent(element))
        {
            if (element is ComboBox comboBox)
            {
                if (comboBox.IsDropDownOpen) return;
                target = null;
                bypassInnerScroll = true;
                overClosedComboBox = true;
            }

            if (target is null && element is ScrollViewer viewer)
            {
                var canScroll = e.Delta > 0 ? viewer.VerticalOffset > 0 : viewer.VerticalOffset < viewer.ScrollableHeight;
                if (canScroll) target = viewer;
                else bypassInnerScroll = true;
            }

            if (ReferenceEquals(element, sender)) break;
        }

        // A drop-down's popup can route preview events here through a separate visual tree.
        if (element is null || !bypassInnerScroll) return;
        if (target is null)
        {
            e.Handled = overClosedComboBox;
            return;
        }

        // A nested ScrollViewer can handle the wheel even when it cannot move.
        e.Handled = true;
        target.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = Mouse.MouseWheelEvent
        });
    }

    private static DependencyObject? GetInputParent(DependencyObject element) => element switch
    {
        Visual visual => VisualTreeHelper.GetParent(visual),
        FrameworkContentElement content => content.Parent,
        _ => null
    };

    private void UpdateTabIndicator(bool animate)
    {
        MainTabControl.ApplyTemplate();
        if (MainTabControl.Template.FindName("TabIndicatorHost", MainTabControl) is not FrameworkElement host
            || MainTabControl.Template.FindName("SlidingTabIndicator", MainTabControl) is not Border indicator
            || MainTabControl.SelectedItem is not TabItem selectedTab)
        {
            return;
        }

        var transform = EnsureMutableTranslateTransform(indicator);
        selectedTab.ApplyTemplate();
        var targetX = selectedTab.TranslatePoint(new Point(0, 0), host).X;
        if (!animate || !SystemParameters.ClientAreaAnimation)
        {
            transform.BeginAnimation(TranslateTransform.XProperty, null);
            transform.X = targetX;
            return;
        }

        AnimateDouble(transform, TranslateTransform.XProperty, targetX,
            TimeSpan.FromMilliseconds(250), TabMotionSpline);
    }

    private void TechnicalLogExpander_Expanded(object sender, RoutedEventArgs e)
    {
        if (IsLoaded)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_isClosing || !TechnicalLogExpander.IsExpanded) return;
                AnimateTechnicalLog(expanded: true);
                if (LiveLogTextBox.SelectionLength == 0) LiveLogTextBox.ScrollToEnd();
            }, DispatcherPriority.Loaded);
        }
    }

    private void TechnicalLogExpander_Collapsed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded)
        {
            AnimateTechnicalLog(expanded: false);
        }
    }

    private void AnimateTechnicalLog(bool expanded)
    {
        TechnicalLogExpander.ApplyTemplate();
        if (TechnicalLogExpander.Template.FindName("ExpandSite", TechnicalLogExpander) is not Border site
            || TechnicalLogExpander.Template.FindName("ExpandContent", TechnicalLogExpander) is not FrameworkElement content)
        {
            return;
        }

        var transform = EnsureMutableTranslateTransform(site);
        site.BeginAnimation(UIElement.VisibilityProperty, null);
        var targetHeight = 0d;
        if (expanded)
        {
            content.Measure(new Size(Math.Max(TechnicalLogExpander.ActualWidth, 1), double.PositiveInfinity));
            targetHeight = content.DesiredSize.Height;
        }

        if (!SystemParameters.ClientAreaAnimation)
        {
            site.BeginAnimation(FrameworkElement.MaxHeightProperty, null);
            site.BeginAnimation(UIElement.OpacityProperty, null);
            transform.BeginAnimation(TranslateTransform.YProperty, null);
            site.MaxHeight = targetHeight;
            site.Opacity = expanded ? 1 : 0;
            transform.Y = expanded ? 0 : -6;
            return;
        }

        var duration = TimeSpan.FromMilliseconds(200);
        if (!expanded)
        {
            // Keep the site visible only for the closing animation, then restore the template trigger.
            var visibility = new ObjectAnimationUsingKeyFrames { Duration = duration, FillBehavior = FillBehavior.Stop };
            visibility.KeyFrames.Add(new DiscreteObjectKeyFrame(Visibility.Visible, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            site.BeginAnimation(UIElement.VisibilityProperty, visibility);
        }
        AnimateDouble(site, FrameworkElement.MaxHeightProperty, targetHeight, duration, RevealMotionSpline);
        AnimateDouble(site, UIElement.OpacityProperty, expanded ? 1 : 0, duration, RevealMotionSpline);
        AnimateDouble(transform, TranslateTransform.YProperty, expanded ? 0 : -6, duration, RevealMotionSpline);
    }

    private static TranslateTransform EnsureMutableTranslateTransform(UIElement element)
    {
        if (element.RenderTransform is TranslateTransform transform)
        {
            if (!transform.IsFrozen)
            {
                return transform;
            }

            transform = transform.Clone();
            element.RenderTransform = transform;
            return transform;
        }

        transform = new TranslateTransform();
        element.RenderTransform = transform;
        return transform;
    }

    private static void AnimateDouble(DependencyObject target, DependencyProperty property,
        double targetValue, TimeSpan duration, KeySpline spline)
    {
        if (target is not IAnimatable animatable)
        {
            target.SetValue(property, targetValue);
            return;
        }

        var currentValue = (double)target.GetValue(property);
        animatable.BeginAnimation(property, null);
        target.SetValue(property, targetValue);

        if (Math.Abs(currentValue - targetValue) < 0.01)
        {
            return;
        }

        var animation = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(currentValue, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        animation.KeyFrames.Add(new SplineDoubleKeyFrame(targetValue, KeyTime.FromTimeSpan(duration), spline));
        animatable.BeginAnimation(property, animation, HandoffBehavior.SnapshotAndReplace);
    }

    private async void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowClose)
        {
            _isClosing = true;
            _workflowSaveTimer.Stop();
            _durationTimer.Stop();
            _appCancellation.Cancel();
            // In-flight UI continuations may still observe cancellation or release the gate.
            return;
        }

        e.Cancel = true;
        if (_isWorkflowLifecycleLocked || _isClosePending || _isClosing)
        {
            return;
        }

        // A draft confirmation can stay open while a run finishes. Keep its result notifications active.
        var closeConfirmation = HasScheduleChanges()
            ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        _closeConfirmation = closeConfirmation;
        _isClosePending = closeConfirmation is null;
        _isWorkflowLifecycleLocked = true;
        AppSettings? settings = null;
        try
        {
            UpdateWorkflowInteractionState();
            _workflowSaveTimer.Stop();
            settings = await SaveSettingsFromControlsAsync(SettingsCloseSaveFailureFooterText);
            if (settings is null || !ConfirmDiscardScheduleChanges()) return;

            _isClosePending = true;
            _isClosing = true;
        }
        finally
        {
            _closeConfirmation = null;
            if (!_isClosing)
            {
                _isClosePending = false;
                _isWorkflowLifecycleLocked = false;
                UpdateWorkflowInteractionState();
                if (settings is not null) ShowUnsavedScheduleEditor(focusHour: true);
            }
            closeConfirmation?.TrySetResult();
        }

        _durationTimer.Stop();
        _appCancellation.Cancel();
        if (Application.Current is App app) await app.StopScheduledPipeAsync();
        await WaitForPendingScheduledRequestsAsync();
        await _runner.WaitForShutdownAsync();

        _allowClose = true;
        Application.Current.Shutdown();
    }

    private async void RunAllButton_Click(object sender, RoutedEventArgs e) =>
        await _runner.RunManualAsync();

    private async Task<bool> WaitForStartupRunDelayAsync(IReadOnlyList<string> toolNames)
    {
        using var countdown = CancellationTokenSource.CreateLinkedTokenSource(_appCancellation.Token);
        _startupCountdownCancellation = countdown;
        var displayedSeconds = (int)StartupRunDelay.TotalSeconds;
        CancelStartupRunButton.IsEnabled = true;
        StartupCountdownSecondsText.Text = displayedSeconds.ToString();
        StartupCountdownToolsText.Visibility = toolNames.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (toolNames.Count > 0) StartupCountdownToolsText.Text = $"即将运行 {string.Join("、", toolNames)}";
        StartupCountdownOverlay.Visibility = Visibility.Visible;
        SetFooter("自动运行即将开始，可打开窗口取消", RunStatePresentation.ToneWarningColor);

        if (SystemParameters.ClientAreaAnimation)
        {
            var rotation = new DoubleAnimation
            {
                From = 0,
                To = 360,
                Duration = TimeSpan.FromSeconds(1),
                RepeatBehavior = RepeatBehavior.Forever
            };
            StartupCountdownRingRotation.BeginAnimation(RotateTransform.AngleProperty, rotation);
        }

        var stopwatch = Stopwatch.StartNew();
        try
        {
            while (true)
            {
                var remaining = StartupRunDelay - stopwatch.Elapsed;
                if (remaining <= TimeSpan.Zero) return !countdown.IsCancellationRequested;

                var seconds = (int)Math.Ceiling(remaining.TotalSeconds);
                if (seconds != displayedSeconds)
                {
                    StartupCountdownSecondsText.Text = seconds.ToString();
                    displayedSeconds = seconds;
                }

                var untilNextSecond = remaining - TimeSpan.FromSeconds(seconds - 1);
                await Task.Delay((int)Math.Ceiling(untilNextSecond.TotalMilliseconds), countdown.Token);
            }
        }
        catch (OperationCanceledException) when (countdown.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            _startupCountdownCancellation = null;
            StartupCountdownRingRotation.BeginAnimation(RotateTransform.AngleProperty, null);
            StartupCountdownRingRotation.Angle = 0;
            StartupCountdownOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private void CancelStartupRunButton_Click(object sender, RoutedEventArgs e)
    {
        if (_startupCountdownCancellation is not { } countdown) return;
        CancelStartupRunButton.IsEnabled = false;
        countdown.Cancel();
    }

    private void CancelToolUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_runner.CancelPreparation())
        {
            return;
        }

        CancelToolUpdateButton.IsEnabled = false;
        ToolUpdateStatusText.Text = "正在取消本次启动";
        SetFooter("正在取消本次启动", RunStatePresentation.ToneWarningColor);
    }

    private void ShowToolUpdateActivity(ToolUpdateActivity activity)
    {
        if (!_runner.CanCancelPreparation)
        {
            return;
        }
        var action = activity.Phase == ToolUpdateActivityPhase.Checking
            ? "正在检查更新"
            : "正在更新";
        ToolUpdateStatusText.Text = $"{action}：{string.Join("、", activity.Items)}";
        ToolUpdateProgressBar.Visibility = Visibility.Visible;
        CancelToolUpdateButton.Visibility = Visibility.Visible;
        CancelToolUpdateButton.IsEnabled = _runner.CanCancelPreparation;
        ToolUpdateOverlay.Visibility = Visibility.Visible;
    }

    private async Task ShowToolUpdateCompletionAsync(IReadOnlyList<string> updatedItems)
    {
        if (updatedItems.Count == 0 || _isClosing)
        {
            HideToolUpdateOverlay();
            return;
        }

        _isShowingToolUpdateCompletion = true;
        ToolUpdateStatusText.Text = $"更新完成：{string.Join("、", updatedItems)}";
        ToolUpdateProgressBar.Visibility = Visibility.Collapsed;
        CancelToolUpdateButton.Visibility = Visibility.Collapsed;
        ToolUpdateOverlay.Visibility = Visibility.Visible;
        try
        {
            await Task.Delay(ToolUpdateCompletionDisplayDuration, _appCancellation.Token);
        }
        catch (OperationCanceledException) when (_appCancellation.IsCancellationRequested)
        {
        }
        finally
        {
            _isShowingToolUpdateCompletion = false;
            HideToolUpdateOverlay();
        }
    }

    private void LogToolUpdateWarnings(IReadOnlyList<ToolPreparationWarning> warnings)
    {
        foreach (var warning in warnings)
        {
            QueueLogLine(warning.ToolId, string.IsNullOrWhiteSpace(warning.Detail)
                ? warning.Message : $"{warning.Message}。技术原因：{warning.Detail}");
        }
    }

    private void HideToolUpdateOverlay()
    {
        ToolUpdateOverlay.Visibility = Visibility.Collapsed;
        ToolUpdateProgressBar.Visibility = Visibility.Visible;
        CancelToolUpdateButton.Visibility = Visibility.Visible;
        CancelToolUpdateButton.IsEnabled = false;
    }

    private async void SettingsToggle_Click(object sender, RoutedEventArgs e)
    {
        if (CanAutoSaveSettings() && sender is CheckBox toggle)
        {
            var requested = toggle.IsChecked == true;
            ToolId? tool = toggle == UseBetterGiCheckBox ? ToolId.BetterGi
                : toggle == UseMaaCheckBox ? ToolId.Maa
                : toggle == UseMaaEndCheckBox ? ToolId.MaaEnd : null;
            if (!requested && tool is { } removed && !ConfirmToolRemoval(toggle, removed)) return;
            if (requested)
            {
                Func<(int Count, string? Error)>? refresh = tool switch
                {
                    ToolId.BetterGi => RefreshBetterGiProfiles,
                    ToolId.Maa => RefreshMaaProfiles,
                    ToolId.MaaEnd => RefreshMaaEndInstances,
                    _ => null
                };
                if (refresh is not null)
                {
                    var result = RunWithSettingsAutoSaveSuppressed(refresh);
                    if (result.Error is not null)
                    {
                        SetFooter(result.Error, RunStatePresentation.ToneErrorColor);
                    }
                }
            }
            if (tool is not null) SetScheduleAndToolEditingEnabled(false);
            else toggle.IsEnabled = false;
            try
            {
                if (await SaveSettingsFromControlsAsync() is null) ApplySavedToggles(toggle);
            }
            finally
            {
                if (tool is not null) SetScheduleAndToolEditingEnabled(true);
                else toggle.IsEnabled = true;
            }
        }
    }

    private async void SettingsComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { SelectedItem: not null } && CanAutoSaveSettings())
        {
            await SaveSettingsFromControlsAsync();
        }
    }

    private async void SettingsTextInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && CanAutoSaveSettings())
        {
            await SaveSettingsFromControlsAsync();
        }
    }

    private async void SettingsTextInput_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is UIElement { IsKeyboardFocusWithin: false } && CanAutoSaveSettings())
        {
            await SaveSettingsFromControlsAsync();
        }
    }

    private bool CanAutoSaveSettings() =>
        !_isLoadingSettings
        && !_runner.IsBusy
        && !_isClosePending
        && !_isClosing
        && SettingsControlsPanel.IsEnabled;

    private async Task<AppSettings?> SaveSettingsFromControlsAsync(
        string failureFooterText = SettingsSaveFailureFooterText,
        (NotificationChannel Channel, NotificationChannelEdit Edit)? channelChange = null,
        (bool? Enabled, List<DailySchedule>? Rows)? scheduleChange = null)
    {
        _workflowSaveTimer.Stop();
        await _settingsSaveGate.WaitAsync();
        AppSettings settings;
        try
        {
            if (_isClosing) return null;
            // Read the controls and saved settings after earlier saves have finished.
            var profileError = RunWithSettingsAutoSaveSuppressed(RefreshChangedProfilePaths);
            if (profileError is not null)
            {
                SetFooter(profileError, RunStatePresentation.ToneErrorColor);
            }
            var targetWorkflowRevision = _workflowRevision;
            settings = ReadNormalizedSettingsFromControls();
            if (scheduleChange is { } scheduleEdit)
            {
                settings.ScheduledLaunchEnabled = scheduleEdit.Enabled ?? settings.ScheduledLaunchEnabled;
                settings.DailySchedules = scheduleEdit.Rows ?? settings.DailySchedules;
                settings.Normalize();
            }
            if (channelChange is { } change)
                EditNotificationChannel(settings, change.Channel, change.Edit);

            if (!SettingsAreEquivalent(settings, _settings)
                || targetWorkflowRevision > _savedWorkflowRevision)
            {
                await _saveSettings(settings, _appCancellation.Token);
                var scheduleChanged = !ScheduleSettingsEqual(settings, _settings);
                var registrationChanged = !ScheduleRegistrationEqual(settings, _settings);
                _settings = settings;
                if (scheduleChanged) ApplySavedScheduleToControls();
                if (registrationChanged) await RefreshScheduledRegistrationAsync(settingsSaved: true);
                _savedWorkflowRevision = targetWorkflowRevision;
            }
            else
            {
                settings = _settings;
            }
            if (channelChange is { } savedChange)
            {
                ApplyNotificationChannelToControls(savedChange.Channel,
                    loadFields: savedChange.Edit is NotificationChannelEdit.Add or NotificationChannelEdit.Remove);
                if (savedChange.Edit is NotificationChannelEdit.Add or NotificationChannelEdit.Remove)
                    RefreshNotificationChannelChoices();
                if (savedChange is (NotificationChannel.Qq, NotificationChannelEdit.Remove))
                    QqBindingStatus.Text = string.Empty;
            }
        }
        catch (OperationCanceledException) when (_appCancellation.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (channelChange is { } failedChange)
                ApplyNotificationChannelToControls(failedChange.Channel, loadFields: false);
            SetFooter(failureFooterText, RunStatePresentation.ToneErrorColor);
            return null;
        }
        finally
        {
            _settingsSaveGate.Release();
            if (_workflowRevision > _savedWorkflowRevision && !_isClosePending && !_isClosing)
            {
                _workflowSaveTimer.Stop();
                _workflowSaveTimer.Start();
            }
        }

        // A newer drag or checkbox edit owns the layout, but only saved tool selections may change membership.
        var tasks = _workflowRevision > _savedWorkflowRevision
            ? BuildSelectedWorkflow(settings.WorkflowTasks!.Select(task => task.ToolId).ToArray())
            : settings.WorkflowTasks!;
        if (!_workflow.Rows.Select(row => row.ToolId).SequenceEqual(tasks.Select(task => task.ToolId)))
        {
            _workflow.Load(tasks, settings);
            RefreshWorkflowChannelLists();
            RefreshScheduleToolChoices();
        }
        else
        {
            _workflow.UpdatePresentation(settings);
        }
        ClearSettingsSaveFailureFooter();
        BarkCredentialError.Visibility = settings.Bark?.CredentialUnavailable == true ? Visibility.Visible : Visibility.Collapsed;
        NtfyCredentialError.Visibility = settings.Ntfy?.CredentialUnavailable == true ? Visibility.Visible : Visibility.Collapsed;
        QqEmailCredentialError.Visibility = settings.QqEmail?.CredentialUnavailable == true ? Visibility.Visible : Visibility.Collapsed;
        QqCredentialError.Visibility = settings.Qq?.CredentialUnavailable == true ? Visibility.Visible : Visibility.Collapsed;
        return settings;
    }

    private AppSettings ReadNormalizedSettingsFromControls()
    {
        var noLogMinutes = NormalizeTimeoutInput(
            NoLogTimeoutTextBox,
            _settings.NoLogTimeoutMinutes,
            MinNoLogTimeoutMinutes,
            MaxNoLogTimeoutMinutes);
        var hardMinutes = NormalizeTimeoutInput(
            HardTimeoutTextBox,
            _settings.HardTimeoutMinutes,
            MinHardTimeoutMinutes,
            MaxHardTimeoutMinutes);
        return ReadSettings(noLogMinutes, hardMinutes);
    }

    private static int NormalizeTimeoutInput(TextBox textBox, int lastSavedValue, int minimum, int maximum)
    {
        var normalized = int.TryParse(textBox.Text, out var enteredValue)
            ? Math.Clamp(enteredValue, minimum, maximum)
            : lastSavedValue;
        textBox.Text = normalized.ToString();
        return normalized;
    }

    private static bool SettingsAreEquivalent(AppSettings left, AppSettings right)
    {
        return ScheduleSettingsEqual(left, right)
               && string.Equals(left.BetterGiPath, right.BetterGiPath, StringComparison.Ordinal)
               && string.Equals(left.BetterGiMode, right.BetterGiMode, StringComparison.Ordinal)
               && string.Equals(left.BetterGiProfile, right.BetterGiProfile, StringComparison.Ordinal)
               && string.Equals(left.MaaPath, right.MaaPath, StringComparison.Ordinal)
               && string.Equals(left.MaaProfile, right.MaaProfile, StringComparison.Ordinal)
               && string.Equals(left.MaaEndPath, right.MaaEndPath, StringComparison.Ordinal)
               && string.Equals(left.MaaEndInstance, right.MaaEndInstance, StringComparison.Ordinal)
               && left.MinimizeOnStartup == right.MinimizeOnStartup
               && left.RunWorkflowOnStartup == right.RunWorkflowOnStartup
               && left.AutoRerunFailedTasks == right.AutoRerunFailedTasks
               && left.ExitAfterWorkflowCompletes == right.ExitAfterWorkflowCompletes
               && left.UpdateToolsBeforeLaunch == right.UpdateToolsBeforeLaunch
               && left.NotificationsEnabled == right.NotificationsEnabled
               && left.NotifyBeforeScheduledRun == right.NotifyBeforeScheduledRun
               && left.NotifyRunStarted == right.NotifyRunStarted
               && left.NotifyRunResult == right.NotifyRunResult
               && left.Bark == right.Bark
               && left.Ntfy == right.Ntfy
               && left.QqEmail == right.QqEmail
               && left.Qq == right.Qq
               && left.NoLogTimeoutMinutes == right.NoLogTimeoutMinutes
               && left.HardTimeoutMinutes == right.HardTimeoutMinutes
               && (left.WorkflowTasks ?? []).SequenceEqual(right.WorkflowTasks ?? []);
    }

    private void ClearSettingsSaveFailureFooter()
    {
        if (FooterText.Text is SettingsSaveFailureFooterText
            or SettingsRunSaveFailureFooterText
            or SettingsCloseSaveFailureFooterText)
        {
            SetFooter("准备就绪", RunStatePresentation.ToneSuccessColor);
        }
    }

    private AppSettings ReadSettings(int noLogMinutes, int hardMinutes)
    {
        var settings = new AppSettings
        {
            ScheduledLaunchEnabled = _settings.ScheduledLaunchEnabled,
            DailySchedules = _settings.DailySchedules,
            BetterGiPath = BetterGiPathTextBox.Text.Trim(),
            BetterGiMode = SelectedBetterGiMode(),
            BetterGiProfile = (BetterGiProfileComboBox.SelectedItem as string ?? BetterGiProfileComboBox.Text).Trim(),
            MaaPath = MaaPathTextBox.Text.Trim(),
            MaaProfile = (MaaProfileComboBox.SelectedItem as string ?? MaaProfileComboBox.Text).Trim(),
            MaaEndPath = MaaEndPathTextBox.Text.Trim(),
            MaaEndInstance = (MaaEndInstanceComboBox.SelectedItem as string ?? MaaEndInstanceComboBox.Text).Trim(),
            MinimizeOnStartup = MinimizeOnStartupCheckBox.IsChecked == true,
            RunWorkflowOnStartup = RunWorkflowOnStartupCheckBox.IsChecked == true,
            AutoRerunFailedTasks = AutoRerunFailedTasksCheckBox.IsChecked == true,
            ExitAfterWorkflowCompletes = ExitAfterWorkflowCompletesCheckBox.IsChecked == true,
            UpdateToolsBeforeLaunch = UpdateToolsBeforeLaunchCheckBox.IsChecked == true,
            NotificationsEnabled = NotificationsEnabledCheckBox.IsChecked == true,
            NotifyBeforeScheduledRun = NotifyBeforeScheduledRunCheckBox.IsChecked == true,
            NotifyRunStarted = NotifyRunStartedCheckBox.IsChecked == true,
            NotifyRunResult = NotifyRunResultCheckBox.IsChecked == true,
            Bark = _settings.Bark is { } bark ? bark with
            {
                ServerAddress = BarkServerTextBox.Text,
                DeviceKey = BarkDeviceKeyPasswordBox.Password,
                CredentialUnavailable = bark.CredentialUnavailable && string.IsNullOrWhiteSpace(BarkDeviceKeyPasswordBox.Password)
            } : null,
            Ntfy = _settings.Ntfy is { } ntfy ? ntfy with
            {
                ServerAddress = NtfyServerTextBox.Text,
                Topic = NtfyTopicTextBox.Text,
                AccessToken = NtfyTokenPasswordBox.Password,
                CredentialUnavailable = ntfy.CredentialUnavailable && string.IsNullOrWhiteSpace(NtfyTokenPasswordBox.Password)
            } : null,
            QqEmail = _settings.QqEmail is { } email ? email with
            {
                SenderAddress = QqEmailSenderTextBox.Text,
                RecipientAddress = QqEmailRecipientTextBox.Text,
                AuthorizationCode = QqEmailCodePasswordBox.Password,
                CredentialUnavailable = email.CredentialUnavailable
                    && string.IsNullOrEmpty(QqEmailCodePasswordBox.Password)
            } : null,
            Qq = _settings.Qq is { } qq ? qq with
            {
                AppId = QqAppIdTextBox.Text,
                UserOpenId = QqUserOpenIdTextBox.Text,
                AppSecret = QqAppSecretPasswordBox.Password,
                CredentialUnavailable = qq.CredentialUnavailable
                    && string.IsNullOrWhiteSpace(QqAppSecretPasswordBox.Password)
            } : null,
            WorkflowTasks = ReadSelectedWorkflow(),
            NoLogTimeoutMinutes = noLogMinutes,
            HardTimeoutMinutes = hardMinutes
        };
        settings.Normalize();
        return settings;
    }

    private List<WorkflowTaskSetting> ReadSelectedWorkflow()
    {
        var selected = new List<ToolId>();
        if (UseBetterGiCheckBox.IsChecked == true) selected.Add(ToolId.BetterGi);
        if (UseMaaCheckBox.IsChecked == true) selected.Add(ToolId.Maa);
        if (UseMaaEndCheckBox.IsChecked == true) selected.Add(ToolId.MaaEnd);
        return BuildSelectedWorkflow(selected);
    }

    private List<WorkflowTaskSetting> BuildSelectedWorkflow(IReadOnlyCollection<ToolId> selected)
    {
        var tasks = _workflow.CreateSnapshot().Where(task => selected.Contains(task.ToolId)).ToList();
        foreach (var id in selected)
        {
            if (!tasks.Any(task => task.ToolId == id))
            {
                tasks.Add(new WorkflowTaskSetting { ToolId = id, IsEnabled = true, Channel = 1 });
            }
        }
        return tasks;
    }

    private void Workflow_WorkflowChanged(object? sender, EventArgs e)
    {
        if (_isLoadingSettings || IsWorkflowEditingLocked)
        {
            return;
        }

        _workflowRevision++;
        if (!_scheduleToolChoicesEdited) RefreshScheduleToolChoices();
        _workflowSaveTimer.Stop();
        _workflowSaveTimer.Start();
    }

    private async void WorkflowSaveTimer_Tick(object? sender, EventArgs e)
    {
        _workflowSaveTimer.Stop();
        await PersistWorkflowAsync();
    }

    private async Task<bool> PersistWorkflowAsync()
    {
        await _settingsSaveGate.WaitAsync();
        try
        {
            if (_isClosing || _isClosePending) return false;
            var targetRevision = _workflowRevision;
            var snapshot = _settings.WithWorkflowTasks(_workflow.CreateSnapshot().ToList());
            await _saveSettings(snapshot, _appCancellation.Token);
            _settings = snapshot;
            _savedWorkflowRevision = targetRevision;
            if (_workflowRevision > targetRevision && !_isClosing && !_isClosePending)
                _workflowSaveTimer.Start();
            return true;
        }
        catch (OperationCanceledException) when (_appCancellation.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            SetFooter("工作流自动保存失败", RunStatePresentation.ToneErrorColor);
            _crashLogStore.TryWrite("WorkflowSettings", exception);
        }
        finally
        {
            _settingsSaveGate.Release();
        }
        if (!_isClosing && !_isClosePending)
            AppDialog.ShowModal(this, "工作流保存失败", "请检查文件访问权限。", AppDialogKind.Error);
        return false;
    }

    private void ValidateButton_Click(object sender, RoutedEventArgs e)
    {
        _ = int.TryParse(NoLogTimeoutTextBox.Text, out var noLogMinutes);
        _ = int.TryParse(HardTimeoutTextBox.Text, out var hardMinutes);
        var preview = ReadSettings(noLogMinutes == 0 ? 10 : noLogMinutes, hardMinutes == 0 ? 180 : hardMinutes);
        var lines = preview.WorkflowTasks!.Select(task => _adapters[task.ToolId]).Select(adapter =>
        {
            var result = adapter.Validate(preview);
            foreach (var issue in result.Issues) QueueLogLine(adapter.Id, issue);
            return result.IsValid ? $"✓ {ToolName(adapter.Id)}：可用"
                : $"✗ {ToolName(adapter.Id)}{Environment.NewLine}" + string.Join(Environment.NewLine, result.Issues);
        }).ToArray();

        AppDialog.ShowModal(this, "连接检查",
            lines.Length == 0 ? "请先选择使用的工具" : string.Join(Environment.NewLine + Environment.NewLine, lines),
            lines.Any(line => line.StartsWith('✗')) ? AppDialogKind.Warning : AppDialogKind.Information);
    }

    private void ApplySavedToggles(CheckBox? changed = null)
    {
        Set(UseBetterGiCheckBox, _settings.WorkflowTasks!.Any(task => task.ToolId == ToolId.BetterGi));
        Set(UseMaaCheckBox, _settings.WorkflowTasks!.Any(task => task.ToolId == ToolId.Maa));
        Set(UseMaaEndCheckBox, _settings.WorkflowTasks!.Any(task => task.ToolId == ToolId.MaaEnd));
        Set(MinimizeOnStartupCheckBox, _settings.MinimizeOnStartup);
        Set(RunWorkflowOnStartupCheckBox, _settings.RunWorkflowOnStartup);
        Set(AutoRerunFailedTasksCheckBox, _settings.AutoRerunFailedTasks);
        Set(ExitAfterWorkflowCompletesCheckBox, _settings.ExitAfterWorkflowCompletes);
        Set(UpdateToolsBeforeLaunchCheckBox, _settings.UpdateToolsBeforeLaunch);
        Set(NotificationsEnabledCheckBox, _settings.NotificationsEnabled);
        Set(NotifyBeforeScheduledRunCheckBox, _settings.NotifyBeforeScheduledRun);
        Set(NotifyRunStartedCheckBox, _settings.NotifyRunStarted);
        Set(NotifyRunResultCheckBox, _settings.NotifyRunResult);

        void Set(CheckBox control, bool value)
        {
            if (changed is null || control == changed) control.IsChecked = value;
        }
    }

    private void ApplySettingsToControls()
    {
        ApplySavedToggles();
        BetterGiPathTextBox.Text = _settings.BetterGiPath;
        MaaPathTextBox.Text = _settings.MaaPath;
        MaaEndPathTextBox.Text = _settings.MaaEndPath;
        BetterGiModeComboBox.SelectedIndex = _settings.BetterGiMode == "ScriptGroups" ? 1 : 0;
        SetSavedProfile(BetterGiProfileComboBox, _settings.BetterGiProfile);
        SetSavedProfile(MaaProfileComboBox, _settings.MaaProfile);
        SetSavedProfile(MaaEndInstanceComboBox, _settings.MaaEndInstance);
        LoadNotificationChannels();
        NoLogTimeoutTextBox.Text = _settings.NoLogTimeoutMinutes.ToString();
        HardTimeoutTextBox.Text = _settings.HardTimeoutMinutes.ToString();
        _workflow.Load(_settings.WorkflowTasks!, _settings);
        RefreshWorkflowChannelLists();
    }

    private async void RefreshProfilesButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CanAutoSaveSettings()) return;
        var result = RunWithSettingsAutoSaveSuppressed(RefreshProfiles);
        if (await SaveSettingsFromControlsAsync() is null) return;
        if (result.Error is not null)
        {
            SetFooter(result.Error, RunStatePresentation.ToneErrorColor);
            return;
        }

        if (result.BetterGi + result.Maa + result.MaaEnd == 0)
        {
            SetFooter("未找到配置", RunStatePresentation.ToneWarningColor);
            return;
        }

        SetFooter("配置已重新扫描", RunStatePresentation.ToneSuccessColor);
    }

    private async void BetterGiModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || !CanAutoSaveSettings())
        {
            return;
        }

        var refresh = RunWithSettingsAutoSaveSuppressed(RefreshBetterGiProfiles);
        if (refresh.Error is not null)
        {
            SetFooter(refresh.Error, RunStatePresentation.ToneErrorColor);
        }
        await SaveSettingsFromControlsAsync();
    }

    private (int BetterGi, int Maa, int MaaEnd, string? Error) RefreshProfiles()
    {
        var betterGi = UseBetterGiCheckBox.IsChecked == true ? RefreshBetterGiProfiles() : (Count: 0, Error: (string?)null);
        var maa = UseMaaCheckBox.IsChecked == true ? RefreshMaaProfiles() : (Count: 0, Error: (string?)null);
        var maaEnd = UseMaaEndCheckBox.IsChecked == true ? RefreshMaaEndInstances() : (Count: 0, Error: (string?)null);
        return (
            betterGi.Count,
            maa.Count,
            maaEnd.Count,
            betterGi.Error ?? maa.Error ?? maaEnd.Error);
    }

    private async Task<string?> RefreshStartupProfilesAsync()
    {
        var betterGiPath = BetterGiPathTextBox.Text.Trim();
        var maaPath = MaaPathTextBox.Text.Trim();
        var maaEndPath = MaaEndPathTextBox.Text.Trim();
        var mode = SelectedBetterGiMode();
        var useBetterGi = UseBetterGiCheckBox.IsChecked == true;
        var useMaa = UseMaaCheckBox.IsChecked == true;
        var useMaaEnd = UseMaaEndCheckBox.IsChecked == true;
        if (_initialScheduledRequest is { } request)
        {
            var tasks = _settings.ScheduledLaunchEnabled && _settings.DailySchedules.Any(row => row.Time == request.Time && row.IsEnabled)
                ? ScheduledLaunch.GetWorkflowTasks(_settings, request.Time) : [];
            useBetterGi &= tasks.Any(task => task.ToolId == ToolId.BetterGi);
            useMaa &= tasks.Any(task => task.ToolId == ToolId.Maa);
            useMaaEnd &= tasks.Any(task => task.ToolId == ToolId.MaaEnd);
        }
        var profiles = await Task.Run(() => (
            BetterGi: useBetterGi && betterGiPath.Length != 0
                ? ToolDiscoveryService.DiscoverBetterGiProfiles(betterGiPath, mode) : null,
            Maa: useMaa && maaPath.Length != 0 ? ToolDiscoveryService.DiscoverMaaProfiles(maaPath) : null,
            MaaEnd: useMaaEnd && maaEndPath.Length != 0 ? ToolDiscoveryService.DiscoverMaaEndInstances(maaEndPath) : null),
            _appCancellation.Token);
        if (_isClosing) return null;

        return RunWithSettingsAutoSaveSuppressed(() =>
        {
            var betterGiError = useBetterGi && UseBetterGiCheckBox.IsChecked == true && mode == SelectedBetterGiMode()
                ? ApplyStartupDiscovery(BetterGiProfileComboBox, BetterGiPathTextBox, betterGiPath, profiles.BetterGi) : null;
            var maaError = useMaa && UseMaaCheckBox.IsChecked == true
                ? ApplyStartupDiscovery(MaaProfileComboBox, MaaPathTextBox, maaPath, profiles.Maa) : null;
            var maaEndError = useMaaEnd && UseMaaEndCheckBox.IsChecked == true
                ? ApplyStartupDiscovery(MaaEndInstanceComboBox, MaaEndPathTextBox, maaEndPath, profiles.MaaEnd) : null;
            return betterGiError ?? maaError ?? maaEndError;
        });
    }

    private static string? ApplyStartupDiscovery(ComboBox comboBox, TextBox pathBox, string path, DiscoveryOutcome? outcome)
    {
        if (!string.Equals(path, pathBox.Text.Trim(), StringComparison.OrdinalIgnoreCase)) return null;
        if (outcome is not null) return ApplyDiscovery(comboBox, outcome).Error;
        RefreshCombo(comboBox, []);
        return null;
    }

    private string? RefreshChangedProfilePaths()
    {
        string? error = null;
        if (!string.Equals(BetterGiPathTextBox.Text.Trim(), _betterGiProfilesPath, StringComparison.OrdinalIgnoreCase))
        {
            error = RefreshBetterGiProfiles().Error;
        }
        if (!string.Equals(MaaPathTextBox.Text.Trim(), _maaProfilesPath, StringComparison.OrdinalIgnoreCase))
        {
            error = RefreshMaaProfiles().Error ?? error;
        }
        if (!string.Equals(MaaEndPathTextBox.Text.Trim(), _maaEndInstancesPath, StringComparison.OrdinalIgnoreCase))
        {
            error = RefreshMaaEndInstances().Error ?? error;
        }
        return error;
    }

    private static void ResetProfilesForChangedPath(ComboBox comboBox, string path, ref string previousPath)
    {
        if (string.Equals(path, previousPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Even a matching profile name belongs to a different installation. Require a new selection.
        ToolIconLoader.Invalidate(path);
        RefreshCombo(comboBox, []);
        previousPath = path;
    }

    private (int Count, string? Error) RefreshMaaProfiles()
    {
        var maaPath = MaaPathTextBox.Text.Trim();
        ResetProfilesForChangedPath(MaaProfileComboBox, maaPath, ref _maaProfilesPath);
        if (string.IsNullOrWhiteSpace(maaPath))
        {
            RefreshCombo(MaaProfileComboBox, []);
            return (0, null);
        }

        return ApplyDiscovery(MaaProfileComboBox, ToolDiscoveryService.DiscoverMaaProfiles(maaPath));
    }

    private (int Count, string? Error) RefreshMaaEndInstances()
    {
        var maaEndPath = MaaEndPathTextBox.Text.Trim();
        ResetProfilesForChangedPath(MaaEndInstanceComboBox, maaEndPath, ref _maaEndInstancesPath);
        if (string.IsNullOrWhiteSpace(maaEndPath))
        {
            RefreshCombo(MaaEndInstanceComboBox, []);
            return (0, null);
        }

        return ApplyDiscovery(
            MaaEndInstanceComboBox,
            ToolDiscoveryService.DiscoverMaaEndInstances(maaEndPath));
    }

    private (int Count, string? Error) RefreshBetterGiProfiles()
    {
        var betterGiPath = BetterGiPathTextBox.Text.Trim();
        ResetProfilesForChangedPath(BetterGiProfileComboBox, betterGiPath, ref _betterGiProfilesPath);
        if (string.IsNullOrWhiteSpace(betterGiPath))
        {
            RefreshCombo(BetterGiProfileComboBox, []);
            return (0, null);
        }

        return ApplyDiscovery(
            BetterGiProfileComboBox,
            ToolDiscoveryService.DiscoverBetterGiProfiles(betterGiPath, SelectedBetterGiMode()));
    }

    private static (int Count, string? Error) ApplyDiscovery(
        ComboBox comboBox,
        DiscoveryOutcome outcome)
    {
        if (outcome is DiscoveryOutcome.Failure failure)
        {
            return (0, failure.Error);
        }

        var values = ((DiscoveryOutcome.Success)outcome).Candidates;
        RefreshCombo(comboBox, values);
        return (values.Count, null);
    }

    private static void SetSavedProfile(ComboBox comboBox, string profile)
    {
        // Keep the saved choice visible until discovery succeeds for this installation.
        var hasProfile = !string.IsNullOrEmpty(profile);
        comboBox.ItemsSource = hasProfile ? new[] { profile } : Array.Empty<string>();
        comboBox.SelectedItem = hasProfile ? profile : null;
    }

    private static void RefreshCombo(ComboBox comboBox, IReadOnlyList<string> values)
    {
        var selected = comboBox.Text;
        comboBox.ItemsSource = values;
        if (values.Contains(selected, StringComparer.Ordinal))
        {
            comboBox.SelectedItem = selected;
            comboBox.Text = selected;
            return;
        }

        comboBox.SelectedItem = null;
        comboBox.Text = string.Empty;
    }

    private async void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CanAutoSaveSettings() || sender is not Button { Tag: string tag })
        {
            return;
        }
        var dialog = new OpenFileDialog { Filter = "Windows 程序 (*.exe)|*.exe", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true || !CanAutoSaveSettings())
        {
            return;
        }
        ToolIconLoader.Invalidate(dialog.FileName);
        var refresh = RunWithSettingsAutoSaveSuppressed(() =>
        {
            switch (tag)
            {
                case "BetterGi":
                    BetterGiPathTextBox.Text = dialog.FileName;
                    return RefreshBetterGiProfiles();
                case "Maa":
                    MaaPathTextBox.Text = dialog.FileName;
                    return RefreshMaaProfiles();
                case "MaaEnd":
                    MaaEndPathTextBox.Text = dialog.FileName;
                    return RefreshMaaEndInstances();
                default:
                    return (Count: 0, Error: (string?)null);
            }
        });
        if (refresh.Error is not null)
        {
            SetFooter(refresh.Error, RunStatePresentation.ToneErrorColor);
        }
        await SaveSettingsFromControlsAsync();
    }

    private T RunWithSettingsAutoSaveSuppressed<T>(Func<T> action)
    {
        var wasLoadingSettings = _isLoadingSettings;
        _isLoadingSettings = true;
        try
        {
            return action();
        }
        finally
        {
            _isLoadingSettings = wasLoadingSettings;
        }
    }

    private void RunWithSettingsAutoSaveSuppressed(Action action) =>
        RunWithSettingsAutoSaveSuppressed(() =>
        {
            action();
            return true;
        });

    private void WorkflowTaskItem_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem item && !IsWorkflowEditingLocked)
        {
            item.IsSelected = true;
            item.Focus();
        }
    }

    private void DragHandle_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsWorkflowEditingLocked || sender is not FrameworkElement { DataContext: WorkflowTaskRow row })
        {
            return;
        }

        _draggedRow = row;
        _dragStartPoint = e.GetPosition(WorkflowChannelsGrid);
    }

    private void WorkflowChannelsGrid_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) => _draggedRow = null;

    private void WorkflowChannelsGrid_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _draggedRow = null;
            return;
        }

        if (_draggedRow is null || IsWorkflowEditingLocked)
        {
            return;
        }

        var current = e.GetPosition(WorkflowChannelsGrid);
        if (Math.Abs(current.X - _dragStartPoint.X) < DragActivationDistance
            && Math.Abs(current.Y - _dragStartPoint.Y) < DragActivationDistance)
        {
            return;
        }

        var row = _draggedRow;
        _draggedRow = null;
        var container = FindWorkflowContainer(row);
        SetDragVisual(container, isDragging: true);
        try
        {
            _ = DragDrop.DoDragDrop(WorkflowChannelsGrid, row, DragDropEffects.Move);
        }
        finally
        {
            ClearLaneDropHighlights();
            container = FindWorkflowContainer(row) ?? container;
            SetDragVisual(container, isDragging: false);
        }
    }

    private void WorkflowChannelLane_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (IsWorkflowEditingLocked || e.Data.GetData(typeof(WorkflowTaskRow)) is not WorkflowTaskRow source
            || !TryGetLaneChannel(sender, out var channel))
        {
            e.Effects = DragDropEffects.None;
            ClearLaneDropHighlights();
            return;
        }

        SetLaneDropHighlight(channel);
        TryReorderDraggedTask(source, channel, e);
        e.Effects = DragDropEffects.Move;
        e.Handled = true;
    }

    private void WorkflowChannelLane_Drop(object sender, DragEventArgs e)
    {
        if (IsWorkflowEditingLocked || e.Data.GetData(typeof(WorkflowTaskRow)) is not WorkflowTaskRow source
            || !TryGetLaneChannel(sender, out var channel))
        {
            e.Effects = DragDropEffects.None;
            ClearLaneDropHighlights();
            return;
        }

        TryReorderDraggedTask(source, channel, e);
        SelectWorkflowRow(source, focus: false);
        ClearLaneDropHighlights();
        e.Handled = true;
    }

    private void TryReorderDraggedTask(WorkflowTaskRow source, int targetChannel, DragEventArgs e)
    {
        var targetRows = _workflow.RowsForChannel(targetChannel);
        var targetListBox = ChannelListBox(targetChannel);
        var pointerY = e.GetPosition(targetListBox).Y;
        var targetIndex = 0;
        foreach (var row in targetRows)
        {
            if (ReferenceEquals(row, source))
            {
                continue;
            }

            if (FindWorkflowContainer(row) is { } container
                && VisualTreeHelper.GetParent(container) is UIElement parent)
            {
                // Hit testing follows RenderTransform during reorder animations; use the layout slot instead.
                var offset = VisualTreeHelper.GetOffset(container);
                var top = parent.TranslatePoint(new Point(offset.X, offset.Y), targetListBox).Y;
                if (pointerY < top + container.ActualHeight / 2)
                {
                    break;
                }
            }

            targetIndex++;
        }

        if (source.Channel == targetChannel && targetRows.IndexOf(source) == targetIndex)
        {
            return;
        }

        var previousPositions = CaptureWorkflowRowPositions();
        ResetWorkflowRowTransforms();
        if (!_workflow.MoveToChannel(source, targetChannel, targetIndex))
        {
            return;
        }

        RefreshWorkflowChannelLists();
        WorkflowChannelsGrid.UpdateLayout();
        AnimateWorkflowRowReorder(previousPositions);
        SetDragVisual(FindWorkflowContainer(source), isDragging: true);
        SelectWorkflowRow(source, focus: false);
    }

    private Dictionary<WorkflowTaskRow, Point> CaptureWorkflowRowPositions()
    {
        var positions = new Dictionary<WorkflowTaskRow, Point>();
        foreach (var row in _workflow.Rows)
        {
            if (FindWorkflowContainer(row) is { } container)
            {
                positions[row] = container.TranslatePoint(new Point(0, 0), WorkflowChannelsGrid);
            }
        }

        return positions;
    }

    private void ResetWorkflowRowTransforms()
    {
        foreach (var row in _workflow.Rows)
        {
            if (FindWorkflowContainer(row) is not { } container)
            {
                continue;
            }

            var transform = EnsureMutableTranslateTransform(container);
            transform.BeginAnimation(TranslateTransform.XProperty, null);
            transform.BeginAnimation(TranslateTransform.YProperty, null);
            transform.X = 0;
            transform.Y = 0;
        }
    }

    private void AnimateWorkflowRowReorder(IReadOnlyDictionary<WorkflowTaskRow, Point> previousPositions)
    {
        if (!SystemParameters.ClientAreaAnimation)
        {
            return;
        }

        foreach (var (row, previousPosition) in previousPositions)
        {
            if (FindWorkflowContainer(row) is not { } container)
            {
                continue;
            }

            var currentPosition = container.TranslatePoint(new Point(0, 0), WorkflowChannelsGrid);
            var offsetX = previousPosition.X - currentPosition.X;
            var offsetY = previousPosition.Y - currentPosition.Y;
            if (Math.Abs(offsetX) < 0.5 && Math.Abs(offsetY) < 0.5)
            {
                continue;
            }

            var transform = EnsureMutableTranslateTransform(container);
            transform.X = offsetX;
            transform.Y = offsetY;
            AnimateDouble(transform, TranslateTransform.XProperty, 0, DragReorderDuration, TabMotionSpline);
            AnimateDouble(transform, TranslateTransform.YProperty, 0, DragReorderDuration, TabMotionSpline);
        }
    }

    private void RefreshWorkflowChannelLists()
    {
        WorkflowChannel1ListBox.ItemsSource = _workflow.RowsForChannel(1);
        WorkflowChannel2ListBox.ItemsSource = _workflow.RowsForChannel(2);
        UpdateEmptyChannelPrompts();
    }

    private void UpdateEmptyChannelPrompts()
    {
        var emptyText = _workflow.Rows.Count == 0
            ? "在设置中选择使用的工具"
            : IsWorkflowEditingLocked ? string.Empty : "拖动任务到这里";
        WorkflowChannel1EmptyText.Text = emptyText;
        WorkflowChannel2EmptyText.Text = emptyText;
    }

    private IEnumerable<ListBox> WorkflowChannelListBoxes()
    {
        yield return WorkflowChannel1ListBox;
        yield return WorkflowChannel2ListBox;
    }

    private ListBox ChannelListBox(int channel) => channel switch
    {
        1 => WorkflowChannel1ListBox,
        2 => WorkflowChannel2ListBox,
        _ => throw new ArgumentOutOfRangeException(nameof(channel), channel, null)
    };

    private ListBoxItem? FindWorkflowContainer(WorkflowTaskRow row)
    {
        foreach (var listBox in WorkflowChannelListBoxes())
        {
            if (listBox.ItemContainerGenerator.ContainerFromItem(row) is ListBoxItem container)
            {
                return container;
            }
        }

        return null;
    }

    private void SelectWorkflowRow(WorkflowTaskRow row, bool focus)
    {
        foreach (var listBox in WorkflowChannelListBoxes())
        {
            listBox.SelectedItem = null;
        }

        var targetListBox = ChannelListBox(row.Channel);
        targetListBox.SelectedItem = row;
        targetListBox.ScrollIntoView(row);
        if (focus)
        {
            targetListBox.Focus();
        }
    }

    private static bool TryGetLaneChannel(object sender, out int channel)
    {
        channel = 0;
        return sender is FrameworkElement { Tag: string tag }
               && int.TryParse(tag, out channel)
               && channel is 1 or 2;
    }

    private void SetLaneDropHighlight(int activeChannel)
    {
        SetLaneDropHighlight(WorkflowChannel1DropHighlight, activeChannel == 1);
        SetLaneDropHighlight(WorkflowChannel2DropHighlight, activeChannel == 2);
    }

    private void ClearLaneDropHighlights()
    {
        SetLaneDropHighlight(WorkflowChannel1DropHighlight, active: false);
        SetLaneDropHighlight(WorkflowChannel2DropHighlight, active: false);
    }

    private static void SetLaneDropHighlight(UIElement highlight, bool active) =>
        highlight.Opacity = active ? 1 : 0;

    private static void SetDragVisual(ListBoxItem? container, bool isDragging)
    {
        if (container is null)
        {
            return;
        }

        Panel.SetZIndex(container, isDragging ? 10 : 0);
        var opacity = isDragging ? 0.62 : 1;
        if (!SystemParameters.ClientAreaAnimation)
        {
            container.BeginAnimation(UIElement.OpacityProperty, null);
            container.Opacity = opacity;
            return;
        }

        AnimateDouble(container, UIElement.OpacityProperty, opacity, DragFeedbackDuration, RevealMotionSpline);
    }

    private void WorkflowChannelListBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (IsWorkflowEditingLocked || Keyboard.Modifiers != ModifierKeys.Alt
            || sender is not ListBox { SelectedItem: WorkflowTaskRow row })
        {
            return;
        }

        var currentRows = _workflow.RowsForChannel(row.Channel);
        var currentIndex = currentRows.IndexOf(row);
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var moved = key switch
        {
            Key.Up => _workflow.MoveToChannel(row, row.Channel, currentIndex - 1),
            Key.Down => _workflow.MoveToChannel(row, row.Channel, currentIndex + 1),
            Key.Left when row.Channel > 1 => _workflow.MoveToChannel(row, row.Channel - 1,
                Math.Min(currentIndex, _workflow.RowsForChannel(row.Channel - 1).Count)),
            Key.Right when row.Channel < 2 => _workflow.MoveToChannel(row, row.Channel + 1,
                Math.Min(currentIndex, _workflow.RowsForChannel(row.Channel + 1).Count)),
            _ => false
        };

        if (key is Key.Up or Key.Down or Key.Left or Key.Right)
        {
            e.Handled = true;
            if (moved)
            {
                RefreshWorkflowChannelLists();
                SelectWorkflowRow(row, focus: true);
            }
        }
    }

    private async void RefreshHistoryButton_Click(object sender, RoutedEventArgs e) => await RefreshHistoryAsync();

    private async void TestNotificationButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CanAutoSaveSettings() || sender is not Button button || !Enum.TryParse<NotificationChannel>(button.Tag as string, out var channel)) return;
        if (channel == NotificationChannel.Qq && _qqBindingCancellation is not null) return;
        button.IsEnabled = false;
        try
        {
            var settings = await SaveSettingsFromControlsAsync();
            if (settings is null) return;
            var name = NotificationChannelName(channel);
            var result = await _notifications.SendAsync(settings, RunNotificationKind.Test,
                "GachaOps · 测试通知", channel switch
                {
                    NotificationChannel.QqEmail => NotificationService.EmailTestBody,
                    NotificationChannel.Qq => NotificationService.QqTestBody,
                    _ => name
                },
                _appCancellation.Token, channel);
            NotificationService.RecordDelivery(RunNotificationKind.Test, result, _dataRoot);
            if (!_isClosing && !_isClosePending)
                AppDialog.ShowModal(this, "测试通知", result.Sent ? (channel == NotificationChannel.QqEmail
                    ? "邮件服务器已接收，请检查收件箱" : $"{name} 服务已接收，请检查手机。")
                    : result.Error ?? result.SkippedReason ?? "请先启用通知。", result.Sent ? AppDialogKind.Information : AppDialogKind.Warning);
        }
        catch (OperationCanceledException) when (_appCancellation.IsCancellationRequested) { }
        finally { button.IsEnabled = channel != NotificationChannel.Qq || _qqBindingCancellation is null; }
    }

    private static string NotificationChannelName(NotificationChannel channel) => channel switch
    {
        NotificationChannel.Bark => "Bark",
        NotificationChannel.Ntfy => "ntfy",
        NotificationChannel.QqEmail => "QQ 邮箱",
        NotificationChannel.Qq => "QQ",
        _ => throw new ArgumentOutOfRangeException(nameof(channel))
    };

    private enum NotificationChannelEdit { Add, Remove, Enable, Disable }

    private static void EditNotificationChannel(AppSettings settings, NotificationChannel channel,
        NotificationChannelEdit edit)
    {
        var enabled = edit == NotificationChannelEdit.Enable;
        switch (channel)
        {
            case NotificationChannel.Bark:
                settings.Bark = edit switch
                {
                    NotificationChannelEdit.Add => settings.Bark ?? new(),
                    NotificationChannelEdit.Remove => null,
                    _ => settings.Bark is { } bark ? bark with { IsEnabled = enabled } : null
                };
                break;
            case NotificationChannel.Ntfy:
                settings.Ntfy = edit switch
                {
                    NotificationChannelEdit.Add => settings.Ntfy ?? new(),
                    NotificationChannelEdit.Remove => null,
                    _ => settings.Ntfy is { } ntfy ? ntfy with { IsEnabled = enabled } : null
                };
                break;
            case NotificationChannel.QqEmail:
                settings.QqEmail = edit switch
                {
                    NotificationChannelEdit.Add => settings.QqEmail ?? new(),
                    NotificationChannelEdit.Remove => null,
                    _ => settings.QqEmail is { } email ? email with { IsEnabled = enabled } : null
                };
                break;
            case NotificationChannel.Qq:
                settings.Qq = edit switch
                {
                    NotificationChannelEdit.Add => settings.Qq ?? new(),
                    NotificationChannelEdit.Remove => null,
                    _ => settings.Qq is { } qq ? qq with { IsEnabled = enabled } : null
                };
                break;
        }
    }

    private void LoadNotificationChannels()
    {
        foreach (var channel in Enum.GetValues<NotificationChannel>())
            ApplyNotificationChannelToControls(channel, loadFields: true);
        RefreshNotificationChannelChoices();
    }

    private void ApplyNotificationChannelToControls(NotificationChannel channel, bool loadFields)
    {
        switch (channel)
        {
            case NotificationChannel.Bark:
                var bark = _settings.Bark ?? new();
                BarkChannelPanel.Visibility = _settings.Bark is null ? Visibility.Collapsed : Visibility.Visible;
                BarkEnabledCheckBox.IsChecked = bark.IsEnabled;
                BarkCredentialError.Visibility = bark.CredentialUnavailable ? Visibility.Visible : Visibility.Collapsed;
                if (!loadFields) break;
                BarkServerTextBox.Text = bark.ServerAddress;
                BarkDeviceKeyPasswordBox.Password = bark.DeviceKey;
                break;
            case NotificationChannel.Ntfy:
                var ntfy = _settings.Ntfy ?? new();
                NtfyChannelPanel.Visibility = _settings.Ntfy is null ? Visibility.Collapsed : Visibility.Visible;
                NtfyEnabledCheckBox.IsChecked = ntfy.IsEnabled;
                NtfyCredentialError.Visibility = ntfy.CredentialUnavailable ? Visibility.Visible : Visibility.Collapsed;
                if (!loadFields) break;
                NtfyServerTextBox.Text = ntfy.ServerAddress;
                NtfyTopicTextBox.Text = ntfy.Topic;
                NtfyTokenPasswordBox.Password = ntfy.AccessToken;
                break;
            case NotificationChannel.QqEmail:
                var email = _settings.QqEmail ?? new();
                QqEmailChannelPanel.Visibility = _settings.QqEmail is null ? Visibility.Collapsed : Visibility.Visible;
                QqEmailEnabledCheckBox.IsChecked = email.IsEnabled;
                QqEmailCredentialError.Visibility = email.CredentialUnavailable ? Visibility.Visible : Visibility.Collapsed;
                if (!loadFields) break;
                QqEmailSenderTextBox.Text = email.SenderAddress;
                QqEmailRecipientTextBox.Text = email.RecipientAddress;
                QqEmailCodePasswordBox.Password = email.AuthorizationCode;
                break;
            case NotificationChannel.Qq:
                var qq = _settings.Qq ?? new();
                QqChannelPanel.Visibility = _settings.Qq is null ? Visibility.Collapsed : Visibility.Visible;
                QqEnabledCheckBox.IsChecked = qq.IsEnabled;
                QqCredentialError.Visibility = qq.CredentialUnavailable ? Visibility.Visible : Visibility.Collapsed;
                if (!loadFields) break;
                QqAppIdTextBox.Text = qq.AppId;
                QqAppSecretPasswordBox.Password = qq.AppSecret;
                QqUserOpenIdTextBox.Text = qq.UserOpenId;
                break;
        }
    }

    private void RefreshNotificationChannelChoices()
    {
        AddBarkChannelItem.IsEnabled = _settings.Bark is null;
        AddNtfyChannelItem.IsEnabled = _settings.Ntfy is null;
        AddQqEmailChannelItem.IsEnabled = _settings.QqEmail is null;
        AddQqChannelItem.IsEnabled = _settings.Qq is null;
        // IsEnabled also reflects the parent panel, which is disabled while saving.
        NotificationChannelComboBox.SelectedItem = _settings.Bark is null ? AddBarkChannelItem
            : _settings.Ntfy is null ? AddNtfyChannelItem
            : _settings.QqEmail is null ? AddQqEmailChannelItem
            : _settings.Qq is null ? AddQqChannelItem : null;
        AddNotificationChannelButton.IsEnabled = NotificationChannelComboBox.SelectedItem is not null;
        NotificationChannelComboBox.IsEnabled = NotificationChannelComboBox.SelectedItem is not null;
    }

    private async void AddNotificationChannel_Click(object sender, RoutedEventArgs e)
    {
        if (!CanAutoSaveSettings() || !NotificationSettingsPanel.IsEnabled
            || NotificationChannelComboBox.SelectedItem is not ComboBoxItem item
            || !Enum.TryParse<NotificationChannel>(item.Tag as string, out var channel)) return;
        await SaveNotificationChannelEditAsync(channel, NotificationChannelEdit.Add);
    }

    private async void NotificationChannelEnabled_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox checkBox
            || !Enum.TryParse<NotificationChannel>(checkBox.Tag as string, out var channel)) return;
        if (!CanAutoSaveSettings() || !NotificationSettingsPanel.IsEnabled)
        {
            ApplyNotificationChannelToControls(channel, loadFields: false);
            return;
        }
        await SaveNotificationChannelEditAsync(channel, checkBox.IsChecked == true
            ? NotificationChannelEdit.Enable : NotificationChannelEdit.Disable);
    }

    private async void RemoveNotificationChannel_Click(object sender, RoutedEventArgs e)
    {
        if (!CanAutoSaveSettings() || !NotificationSettingsPanel.IsEnabled || sender is not Button button) return;
        if (!Enum.TryParse<NotificationChannel>(button.Tag as string, out var channel)) return;
        if (AppDialog.ShowModal(this, "移除渠道", $"移除 {NotificationChannelName(channel)} 渠道及其保存的凭据？",
            AppDialogKind.Warning, confirmAction: "移除", cancelAction: "取消") != true) return;
        if (!CanAutoSaveSettings() || !NotificationSettingsPanel.IsEnabled) return;
        if (channel == NotificationChannel.Qq)
            _qqBindingCancellation?.Cancel();
        await SaveNotificationChannelEditAsync(channel, NotificationChannelEdit.Remove);
    }

    private async Task SaveNotificationChannelEditAsync(NotificationChannel channel, NotificationChannelEdit edit)
    {
        NotificationSettingsPanel.IsEnabled = false;
        try
        {
            await SaveSettingsFromControlsAsync(channelChange: (channel, edit));
        }
        finally
        {
            NotificationSettingsPanel.IsEnabled = true;
        }
    }

    private async void LastRunDetailsButton_Click(object sender, RoutedEventArgs e) => await _runner.ShowLastRunDetailsAsync();

    private void HistoryRunDetailsButton_Click(object sender, RoutedEventArgs e)
    {
        if (HistoryGrid.SelectedItem is HistoryRow row) ShowHistoryDetails(row);
    }

    private void HistoryGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        for (var element = e.OriginalSource as DependencyObject; element is not null && element != HistoryGrid;
             element = GetInputParent(element))
        {
            if (element is Expander) return;
            if (element is not DataGridRow { Item: HistoryRow row }) continue;
            e.Handled = true;
            ShowHistoryDetails(row);
            return;
        }
    }

    private void HistoryGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None || e.OriginalSource is not DataGridCell
            || HistoryGrid.SelectedItem is not HistoryRow row) return;
        e.Handled = true;
        if (!e.IsRepeat) ShowHistoryDetails(row);
    }

    private void ShowHistoryDetails(HistoryRow row)
    {
        var records = row.Record.WorkflowRunId is { } id
            ? _historyRows.Select(item => item.Record).Where(record => record.WorkflowRunId == id).ToArray()
            : [row.Record];
        var details = string.Join(Environment.NewLine + Environment.NewLine, records.Select(record =>
            $"{record.ToolName} · {RunStatePresentation.StateName(record.State)} · {RunStatePresentation.FormatDuration(record.Duration)}{Environment.NewLine}"
            + (record.WorkflowRunId is { } runId ? $"工作流 ID：{runId}{Environment.NewLine}" : string.Empty)
            + $"记录 ID：{record.Id}{Environment.NewLine}"
            + (record.ParentWorkflowRunId is { } parent ? $"补做来源：{parent}{Environment.NewLine}" : string.Empty)
            + record.Message + Environment.NewLine
            + (record.ExitDetails is { } exitDetails ? exitDetails + Environment.NewLine : string.Empty)
            + string.Join(Environment.NewLine, record.LogExcerpt)));
        var version = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "未知";
        AppDialog.ShowModal(this, "选中轮次详情", details, AppDialogKind.Information,
            feedbackSummary: WorkflowRunSummary.FormatFeedbackSummary(version, records));
    }

    private async Task<bool> RefreshHistoryAsync()
    {
        IReadOnlyList<RunRecord> records;
        try
        {
            int revision;
            do
            {
                revision = _historyRevision;
                records = await Task.Run(() => _historyStore.ReadLatestAsync(MaxHistoryRows, _appCancellation.Token));
                if (_isClosing) return false;
            } while (revision != _historyRevision);
        }
        catch (OperationCanceledException) when (_appCancellation.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            SetFooter("历史读取失败，请稍后重试", RunStatePresentation.ToneErrorColor);
            return false;
        }

        ApplyHistoryRows(records);
        return true;
    }

    private void ApplyHistoryRows(IReadOnlyList<RunRecord> records)
    {
        if (_historyRows.Count == records.Count)
        {
            var index = 0;
            while (index < records.Count && HistoryRecordsMatch(_historyRows[index].Record, records[index])) index++;
            if (index == records.Count)
            {
                UpdateHistoryEmptyState();
                return;
            }
        }

        var existingRows = new Dictionary<Guid, HistoryRow>(_historyRows.Count);
        foreach (var row in _historyRows) existingRows.TryAdd(row.Record.Id, row);

        var nextRows = new HistoryRow[records.Count];
        for (var index = 0; index < records.Count; index++)
        {
            var record = records[index];
            nextRows[index] = existingRows.Remove(record.Id, out var row) && HistoryRecordsMatch(row.Record, record)
                ? row : HistoryRow.From(record);
        }
        _historyRevision++;
        var selectedId = (HistoryGrid.SelectedItem as HistoryRow)?.Record.Id;
        _historyRows.ReplaceAll(nextRows);
        if (selectedId is not null)
            HistoryGrid.SelectedItem = nextRows.FirstOrDefault(row => row.Record.Id == selectedId);
        UpdateHistoryEmptyState();
    }

    private static bool HistoryRecordsMatch(RunRecord left, RunRecord right) =>
        ReferenceEquals(left, right) || (left.Id == right.Id && left.State == right.State
            && left.EndedAt.EqualsExact(right.EndedAt) && left.Message == right.Message && left.ExitCode == right.ExitCode
            && left.ToolId == right.ToolId && left.ToolName == right.ToolName && left.StartedAt.EqualsExact(right.StartedAt)
            && left.WorkflowRunId == right.WorkflowRunId && left.ParentWorkflowRunId == right.ParentWorkflowRunId
            && left.TaskExecutionId == right.TaskExecutionId && left.Channel == right.Channel
            && left.LogExcerpt.Count == right.LogExcerpt.Count && left.LogExcerpt.SequenceEqual(right.LogExcerpt));

    private Task ShowSavedHistoryRecordAsync(RunRecord record)
    {
        if (_isClosing || Dispatcher.HasShutdownStarted) return Task.CompletedTask;
        return Dispatcher.InvokeAsync(() =>
        {
            var insertionIndex = 0;
            while (insertionIndex < _historyRows.Count &&
                   HistoryStore.LatestFirstComparer.Compare(_historyRows[insertionIndex].Record, record) <= 0)
            {
                insertionIndex++;
            }

            _historyRevision++;
            _historyRows.Insert(insertionIndex, HistoryRow.From(record));
            while (_historyRows.Count > MaxHistoryRows)
            {
                _historyRows.RemoveAt(_historyRows.Count - 1);
            }
            UpdateHistoryEmptyState();
        }).Task;
    }

    private Task ShowHistorySaveFailureAsync() => Dispatcher.HasShutdownStarted
        ? Task.CompletedTask
        : Dispatcher.InvokeAsync(() => SetFooter("历史保存失败", RunStatePresentation.ToneErrorColor)).Task;

    private void RestoreWindowForInteraction()
    {
        if (_isClosing || Dispatcher.HasShutdownStarted)
        {
            return;
        }

        ShowActivated = true;
        if (!IsVisible)
        {
            Show();
        }
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        _ = Activate();
    }

    private void ApplyStatus(ToolStatusUpdate update)
    {
        if (update.State is RunState.Failed or RunState.TimedOut or RunState.CompletedWithErrors)
            QueueLogLine(update.ToolId, update.Message);
        _workflow.ApplyStatus(update);
        AddActivity(update);

        if (update.State == RunState.Running)
        {
            if (!_runningTools.Contains(update.ToolId))
            {
                _runningTools.Add(update.ToolId);
            }
        }
        else
        {
            _runningTools.Remove(update.ToolId);
        }
        UpdateDurationTimer();

        if (_runner.StopAfterCurrentRequested)
        {
            SetFooter(WorkflowRunner.StopAfterCurrentMessage, RunStatePresentation.ToneWarningColor);
        }
        else if (update.State is RunState.Failed or RunState.TimedOut or RunState.CompletedWithErrors)
        {
            SetFooter(
                $"{ToolName(update.ToolId)}：{RunStatePresentation.FooterMessage(update)}",
                RunStatePresentation.StateAccentColor(update.State));
        }
        else if (_runningTools.Count > 0)
        {
            SetFooter(
                $"运行中：{string.Join("、", _runningTools.Select(ToolDisplayName))}",
                RunStatePresentation.ToneInfoColor);
        }
        else
        {
            SetFooter(
                $"{ToolName(update.ToolId)}：{RunStatePresentation.FooterMessage(update)}",
                RunStatePresentation.StateAccentColor(update.State));
        }
    }

    private void QueueLogLine(ToolId toolId, string line)
    {
        if (_isClosing || Dispatcher.HasShutdownStarted)
        {
            return;
        }

        var compactLine = line.Length <= MaxDisplayedLogLineCharacters
            ? line
            : string.Concat(line.AsSpan(0, MaxDisplayedLogLineCharacters - 3), "...");
        var scheduleFlush = false;
        lock (_logBufferLock)
        {
            var timestamp = GetTimestamp(ref _logTimestampSecond, ref _logTimestamp);
            var formatted = $"[{timestamp}] [{ToolName(toolId)}] {compactLine}{Environment.NewLine}";
            while (_pendingLogLines.Count >= MaxDisplayedLogLines
                   || _pendingLogCharacters + formatted.Length > MaxDisplayedLogCharacters)
            {
                _pendingLogCharacters -= _pendingLogLines.Dequeue().Length;
                _droppedPendingLogLines++;
            }
            _pendingLogLines.Enqueue(formatted);
            _pendingLogCharacters += formatted.Length;

            if (!_logFlushScheduled)
            {
                _logFlushScheduled = true;
                scheduleFlush = true;
            }
        }

        if (scheduleFlush && !Dispatcher.HasShutdownStarted)
        {
            _ = Dispatcher.BeginInvoke(FlushPendingLogs, DispatcherPriority.Background);
        }
    }

    private void FlushPendingLogs()
    {
        List<string> batch;
        lock (_logBufferLock)
        {
            _logFlushScheduled = false;
            if (_isClosing || _pendingLogLines.Count == 0)
            {
                _pendingLogLines.Clear();
                _pendingLogCharacters = 0;
                _droppedPendingLogLines = 0;
                return;
            }

            batch = new List<string>(_pendingLogLines.Count + (_droppedPendingLogLines > 0 ? 1 : 0));
            if (_droppedPendingLogLines > 0)
            {
                var timestamp = GetTimestamp(ref _logTimestampSecond, ref _logTimestamp);
                batch.Add($"[{timestamp}] [GachaOps] 高频日志已省略 {_droppedPendingLogLines} 行，完整内容请查看原工具日志。{Environment.NewLine}");
            }

            while (_pendingLogLines.TryDequeue(out var line)) batch.Add(line);
            _pendingLogCharacters = 0;
            _droppedPendingLogLines = 0;
        }

        AppendLogBatch(batch);
    }

    private void AppendLogBatch(IReadOnlyList<string> batch)
    {
        var removedCharacters = 0;
        var appendedCharacters = 0;
        foreach (var line in batch)
        {
            while (_displayedLogLines.Count >= MaxDisplayedLogLines
                   || _displayedLogCharacters + line.Length > MaxDisplayedLogCharacters)
            {
                var length = _displayedLogLines.Dequeue().Length;
                _displayedLogCharacters -= length;
                removedCharacters += length;
            }
            _displayedLogLines.Enqueue(line);
            _displayedLogCharacters += line.Length;
            appendedCharacters += line.Length;
        }

        var trimmed = removedCharacters > 0;
        _logBatchBuilder.Clear();
        _logBatchBuilder.EnsureCapacity(trimmed ? _displayedLogCharacters : appendedCharacters);
        var lines = trimmed ? (IEnumerable<string>)_displayedLogLines : batch;
        foreach (var line in lines) _logBatchBuilder.Append(line);

        var text = _logBatchBuilder.ToString();
        var log = LiveLogTextBox;
        var left = log.HorizontalOffset;
        var follow = log.SelectionLength == 0 && log.VerticalOffset + log.ViewportHeight >= log.ExtentHeight - 1;
        if (trimmed)
        {
            // A rolling buffer replaces the text. Anchor selection and viewport to the retained lines.
            var start = Math.Max(0, log.SelectionStart - removedCharacters);
            var end = Math.Max(0, log.SelectionStart + log.SelectionLength - removedCharacters);
            var top = log.VerticalOffset;
            if (!follow)
            {
                if (removedCharacters >= log.Text.Length) top = 0;
                else
                {
                    var lineCount = log.LineCount;
                    if (lineCount > 0)
                    {
                        var removedLines = log.GetLineIndexFromCharacterIndex(removedCharacters);
                        if (removedLines > 0) top = Math.Max(0, top - removedLines * log.ExtentHeight / lineCount);
                    }
                }
            }
            log.Text = text;
            if (end > start) log.Select(start, end - start);
            if (!follow)
            {
                log.ScrollToVerticalOffset(top);
                log.ScrollToHorizontalOffset(left);
            }
        }
        else log.AppendText(text);

        if (TechnicalLogExpander.IsExpanded && follow)
        {
            log.ScrollToEnd();
            if (left > 0) log.ScrollToHorizontalOffset(left);
        }
        CopyLogButton.IsEnabled = true;
    }

    private void ResetLiveLog()
    {
        lock (_logBufferLock)
        {
            _pendingLogLines.Clear();
            _pendingLogCharacters = 0;
            _droppedPendingLogLines = 0;
        }

        _displayedLogLines.Clear();
        _displayedLogCharacters = 0;
        _logBatchBuilder.Clear();
        LiveLogTextBox.Clear();
    }

    private void CopyLogButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(LiveLogTextBox.Text))
        {
            return;
        }

        try
        {
            Clipboard.SetText(LiveLogTextBox.Text);
            SetFooter("技术日志已复制", RunStatePresentation.ToneSuccessColor);
        }
        catch (ExternalException)
        {
            SetFooter("暂时无法访问剪贴板，请稍后再试", RunStatePresentation.ToneErrorColor);
        }
    }

    private void AddActivity(ToolStatusUpdate update)
    {
        var channel = update.Channel ?? _workflow.ChannelFor(update.ToolId);
        var isHighlighted = update.State is RunState.Running
            or RunState.Failed
            or RunState.TimedOut
            or RunState.CompletedWithErrors;

        if (_pendingActivities.Count == MaxActivityItems) _pendingActivities.Dequeue();
        _pendingActivities.Enqueue(new ActivityItem(
            GetTimestamp(ref _activityTimestampSecond, ref _activityTimestamp),
            RunStatePresentation.ChannelText(channel),
            ToolDisplayName(update.ToolId),
            RunStatePresentation.StateName(update),
            RunStatePresentation.ActivityMessage(update),
            RunStatePresentation.StateAccentBrush(update.State),
            RunStatePresentation.StateBackgroundBrush(update.State),
            RunStatePresentation.StateBorderBrush(update.State),
            RunStatePresentation.StateTextBrush(update.State),
            isHighlighted));

        if (_activityFlushPending) return;
        _activityFlushPending = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(FlushPendingActivities));
    }

    private void FlushPendingActivities()
    {
        _activityFlushPending = false;
        if (_isClosing || _pendingActivities.Count == 0)
        {
            _pendingActivities.Clear();
            return;
        }

        var batch = _pendingActivities.ToArray();
        _pendingActivities.Clear();
        _activityItems.AppendCapped(batch, MaxActivityItems);
        UpdateActivityEmptyState();
        if (_activityItems.Count > 0) ActivityListBox.ScrollIntoView(_activityItems[^1]);
    }

    private static string GetTimestamp(ref long cachedSecond, ref string timestamp)
    {
        var now = DateTime.Now;
        var second = now.Ticks / TimeSpan.TicksPerSecond;
        if (second != cachedSecond)
        {
            timestamp = now.ToString("HH:mm:ss");
            cachedSecond = second;
        }
        return timestamp;
    }

    private void UpdateActivityEmptyState() =>
        ActivityEmptyState.Visibility = _activityItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void UpdateHistoryEmptyState() =>
        HistoryEmptyState.Visibility = _historyRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void SetFooter(string message, Color color)
    {
        if (_footerMessage != message)
        {
            FooterText.Text = message;
            _footerMessage = message;
        }
        if (_footerColor != color)
        {
            FooterStatusDot.Fill = RunStatePresentation.GetFrozenBrush(color);
            _footerColor = color;
        }
    }

    private void UpdateDurations() => _workflow.UpdateDurations(DateTimeOffset.Now);

    private void UpdateDurationTimer()
    {
        var active = !_isClosing && (_runningTools.Count > 0
            || (_runner.IsBusy && _workflow.Rows.Any(static row => row.HasActiveDuration)));
        if (active) _durationTimer.Start();
        else _durationTimer.Stop();
    }

    private bool IsWorkflowEditingLocked =>
        _isWorkflowLifecycleLocked || _isClosePending || _isClosing || _runner.IsBusy;

    private void UpdateWorkflowInteractionState()
    {
        var locked = IsWorkflowEditingLocked;
        if (locked)
        {
            _draggedRow = null;
            ClearLaneDropHighlights();
        }

        if (!_runner.IsBusy)
        {
            _runningTools.Clear();
        }
        UpdateDurationTimer();

        RunAllButton.IsEnabled = !locked;
        WorkflowLockedBadge.Visibility = _runner.IsBusy ? Visibility.Visible : Visibility.Collapsed;

        _workflow.SetBusy(locked);
        UpdateEmptyChannelPrompts();
        UpdateSettingsControlsEnabled();
    }

    private void UpdateSettingsControlsEnabled()
    {
        SettingsControlsPanel.IsEnabled = !IsWorkflowEditingLocked;
        ScheduleSurface.IsEnabled = !IsWorkflowEditingLocked;
    }

    private void UpdateStopAfterCurrentButton(bool busy)
    {
        StopAfterCurrentButton.Content = _runner.StopAfterCurrentRequested
            ? StopAfterCurrentAcceptedText
            : StopAfterCurrentReadyText;
        StopAfterCurrentButton.IsEnabled = busy && !_runner.StopAfterCurrentRequested;
    }

    private string SelectedBetterGiMode() =>
        BetterGiModeComboBox.SelectedItem is ComboBoxItem { Tag: string mode } ? mode : "OneDragon";

    private static string ToolName(ToolId id) => ToolCatalog.Get(id).Name;

    private static string ToolDisplayName(ToolId id) => ToolCatalog.Get(id).DisplayName;

    private sealed record ActivityItem(
        string Time,
        string ChannelText,
        string ToolName,
        string State,
        string Message,
        Brush Accent,
        Brush StateBackground,
        Brush StateBorder,
        Brush StateForeground,
        bool IsHighlighted)
    {
        private static readonly Brush ActiveToolBrush = RunStatePresentation.GetFrozenBrush(Color.FromRgb(24, 24, 27));
        private static readonly Brush PastToolBrush = RunStatePresentation.GetFrozenBrush(Color.FromRgb(82, 82, 91));

        public Visibility ChannelVisibility => string.IsNullOrWhiteSpace(ChannelText)
            ? Visibility.Collapsed
            : Visibility.Visible;

        public Visibility MessageVisibility => string.IsNullOrWhiteSpace(Message)
            ? Visibility.Collapsed
            : Visibility.Visible;

        public FontWeight ToolFontWeight => IsHighlighted ? FontWeights.SemiBold : FontWeights.Medium;

        public Brush ToolForeground => IsHighlighted ? ActiveToolBrush : PastToolBrush;
    }

    private sealed record HistoryRow(
        RunRecord Record,
        string StartedAt,
        string ToolName,
        string State,
        string Duration,
        string Message,
        Brush StateBackground,
        Brush StateBorder,
        Brush StateDot,
        Brush StateForeground)
    {
        public bool IsDetailsExpanded { get; set; }
        public bool HasDetails => !string.Equals(Message, Record.Message, StringComparison.Ordinal);

        public static HistoryRow From(RunRecord record) => new(
            record,
            record.StartedAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"), record.ToolName,
            RunStatePresentation.StateName(record.State),
            RunStatePresentation.FormatDuration(record.Duration),
            RunStatePresentation.HistoryMessage(record),
            RunStatePresentation.StateBackgroundBrush(record.State),
            RunStatePresentation.StateBorderBrush(record.State),
            RunStatePresentation.StateAccentBrush(record.State),
            RunStatePresentation.StateTextBrush(record.State));
    }
}
