using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using GachaOps.Core.Models;
using GachaOps.Core.Services;

namespace GachaOps.App;

internal sealed class WorkflowTaskCoordinator
{
    private bool _isUpdatingLayout;

    public ObservableCollection<WorkflowTaskRow> Rows { get; } = [];

    public event EventHandler? WorkflowChanged;

    public void Load(IReadOnlyList<WorkflowTaskSetting> tasks, AppSettings settings)
    {
        var existingRows = Rows.ToDictionary(row => row.ToolId);
        foreach (var row in Rows)
        {
            row.PropertyChanged -= Row_PropertyChanged;
        }
        Rows.Clear();
        foreach (var task in WorkflowTaskPlan.CreateSnapshot(tasks))
        {
            var definition = ToolCatalog.Get(task.ToolId);
            var row = existingRows.GetValueOrDefault(task.ToolId) ?? new WorkflowTaskRow(
                task.ToolId,
                definition.GameName,
                definition.Name,
                definition.FallbackGlyph,
                definition.FallbackBackground,
                definition.FallbackForeground,
                task.IsEnabled,
                task.Channel);
            row.IsEnabled = task.IsEnabled;
            row.Channel = task.Channel;
            row.PropertyChanged += Row_PropertyChanged;
            Rows.Add(row);
        }

        UpdatePresentation(settings);
        UpdateSerialConnectors();
    }

    public IReadOnlyList<WorkflowTaskSetting> CreateSnapshot() =>
        WorkflowTaskPlan.CreateSnapshot(Rows.Select(row => new WorkflowTaskSetting
        {
            ToolId = row.ToolId,
            IsEnabled = row.IsEnabled,
            Channel = row.Channel
        }));

    public List<WorkflowTaskRow> RowsForChannel(int channel)
    {
        var normalizedChannel = WorkflowTaskPlan.NormalizeChannel(channel);
        return Rows.Where(row => row.Channel == normalizedChannel).ToList();
    }

    public bool MoveToChannel(WorkflowTaskRow row, int targetChannel, int targetIndex)
    {
        if (!Rows.Contains(row))
        {
            return false;
        }

        var current = CreateSnapshot();
        var target = WorkflowTaskPlan.MoveToChannel(current, row.ToolId, targetChannel, targetIndex);
        if (current.SequenceEqual(target))
        {
            return false;
        }

        _isUpdatingLayout = true;
        try
        {
            row.Channel = target.First(task => task.ToolId == row.ToolId).Channel;
            for (var targetGlobalIndex = 0; targetGlobalIndex < target.Count; targetGlobalIndex++)
            {
                var targetRow = Rows.First(item => item.ToolId == target[targetGlobalIndex].ToolId);
                var currentGlobalIndex = Rows.IndexOf(targetRow);
                if (currentGlobalIndex != targetGlobalIndex)
                {
                    Rows.Move(currentGlobalIndex, targetGlobalIndex);
                }
            }
            UpdateSerialConnectors();
        }
        finally
        {
            _isUpdatingLayout = false;
        }

        WorkflowChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void UpdatePresentation(AppSettings settings)
    {
        foreach (var row in Rows)
        {
            var (profile, path) = row.ToolId switch
            {
                ToolId.BetterGi => (
                    $"{(settings.BetterGiMode == "ScriptGroups" ? "配置组" : "一条龙")}：{settings.BetterGiProfile}",
                    settings.BetterGiPath),
                ToolId.Maa => ($"配置：{settings.MaaProfile}", settings.MaaPath),
                ToolId.MaaEnd => ($"实例：{settings.MaaEndInstance}", settings.MaaEndPath),
                _ => throw new ArgumentOutOfRangeException(nameof(row.ToolId), row.ToolId, null)
            };
            row.Profile = profile;
            _ = row.UpdateIconAsync(path);
        }
    }

    public void ApplyStatus(ToolStatusUpdate update)
    {
        foreach (var row in Rows)
        {
            if (row.ToolId != update.ToolId) continue;
            row.ApplyStatus(update);
            break;
        }
    }

    public void UpdateDurations(DateTimeOffset now)
    {
        foreach (var row in Rows)
        {
            row.UpdateDuration(now);
        }
    }

    public void SetBusy(bool busy)
    {
        foreach (var row in Rows)
        {
            row.IsWorkflowEditable = !busy;
        }
    }

    public int? ChannelFor(ToolId toolId) =>
        Rows.FirstOrDefault(item => item.ToolId == toolId)?.Channel;

    private void UpdateSerialConnectors()
    {
        for (var channel = 1; channel <= 2; channel++)
        {
            var index = 0;
            foreach (var row in Rows)
            {
                if (row.Channel != channel)
                {
                    continue;
                }

                row.ShowSerialConnector = index > 0;
                index++;
            }
        }
    }

    private void Row_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_isUpdatingLayout
            && e.PropertyName is (nameof(WorkflowTaskRow.IsEnabled) or nameof(WorkflowTaskRow.Channel)))
        {
            WorkflowChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}

internal sealed class WorkflowTaskRow : INotifyPropertyChanged
{
    private readonly Dispatcher _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
    private bool _isEnabled;
    private int _channel;
    private string _profile = string.Empty;
    private string _iconPath = string.Empty;
    private ImageSource? _icon;
    private Task<ImageSource?>? _iconLoad;
    private string _status = "空闲";
    private string _message = string.Empty;
    private string _duration = string.Empty;
    private Brush _statusBackground = RunStatePresentation.StateBackgroundBrush(RunState.Idle);
    private Brush _statusBorder = RunStatePresentation.StateBorderBrush(RunState.Idle);
    private Brush _statusDotBrush = RunStatePresentation.StateAccentBrush(RunState.Idle);
    private Brush _statusForeground = RunStatePresentation.StateTextBrush(RunState.Idle);
    private DateTimeOffset? _startedAt;
    private bool _isWorkflowEditable = true;
    private bool _isRunning;
    private bool _isQueued;
    private bool _showSerialConnector;

    public WorkflowTaskRow(
        ToolId toolId,
        string gameName,
        string toolName,
        string fallbackGlyph,
        string fallbackBackground,
        string fallbackForeground,
        bool isEnabled,
        int channel)
    {
        ToolId = toolId;
        GameName = gameName;
        ToolName = toolName;
        FallbackGlyph = fallbackGlyph;
        FallbackBackground = fallbackBackground;
        FallbackForeground = fallbackForeground;
        _isEnabled = isEnabled;
        _channel = WorkflowTaskPlan.NormalizeChannel(channel);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ToolId ToolId { get; }

    public string GameName { get; }

    public string ToolName { get; }

    public string FallbackGlyph { get; }

    public string FallbackBackground { get; }

    public string FallbackForeground { get; }

    public bool IsEnabled
    {
        get => _isEnabled;
        set => SetField(ref _isEnabled, value);
    }

    public int Channel
    {
        get => _channel;
        set => SetField(ref _channel, WorkflowTaskPlan.NormalizeChannel(value));
    }

    public string Profile
    {
        get => _profile;
        set => SetField(ref _profile, value);
    }

    public ImageSource? Icon
    {
        get => _icon;
        set => SetField(ref _icon, value);
    }

    public bool HasActiveDuration => _startedAt.HasValue;

    public Task UpdateIconAsync(string path)
    {
        var normalizedPath = path?.Trim() ?? string.Empty;
        if (string.Equals(normalizedPath, _iconPath, StringComparison.OrdinalIgnoreCase)
            && (_icon is not null || _iconLoad is not null))
        {
            return Task.CompletedTask;
        }

        _iconPath = normalizedPath;
        var load = ToolIconLoader.LoadAsync(normalizedPath);
        _iconLoad = load;
        if (load.IsCompletedSuccessfully)
        {
            _iconLoad = null;
            Icon = load.Result;
            return Task.CompletedTask;
        }

        Icon = null;
        return ApplyIconWhenLoadedAsync(load);
    }

    private async Task ApplyIconWhenLoadedAsync(Task<ImageSource?> load)
    {
        ImageSource? icon = null;
        try
        {
            icon = await load.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Trace.TraceError("Failed to load a workflow task icon: {0}", error);
        }

        void ApplyIcon()
        {
            if (!ReferenceEquals(load, _iconLoad)) return;
            _iconLoad = null;
            Icon = icon;
        }

        if (_dispatcher.CheckAccess()) ApplyIcon();
        else await _dispatcher.BeginInvoke(DispatcherPriority.Normal, (Action)ApplyIcon).Task.ConfigureAwait(false);
    }

    public string Status
    {
        get => _status;
        private set => SetField(ref _status, value);
    }

    public string Message
    {
        get => _message;
        private set
        {
            if (SetField(ref _message, value))
            {
                OnPropertyChanged(nameof(MessageVisibility));
            }
        }
    }

    public Visibility MessageVisibility => string.IsNullOrWhiteSpace(_message)
        ? Visibility.Collapsed
        : Visibility.Visible;

    public string Duration
    {
        get => _duration;
        private set
        {
            if (SetField(ref _duration, value))
            {
                OnPropertyChanged(nameof(DurationVisibility));
            }
        }
    }

    public Visibility DurationVisibility => string.IsNullOrWhiteSpace(_duration)
        ? Visibility.Collapsed
        : Visibility.Visible;

    public Brush StatusBackground
    {
        get => _statusBackground;
        private set => SetField(ref _statusBackground, value);
    }

    public Brush StatusBorder
    {
        get => _statusBorder;
        private set => SetField(ref _statusBorder, value);
    }

    public Brush StatusDotBrush
    {
        get => _statusDotBrush;
        private set => SetField(ref _statusDotBrush, value);
    }

    public Brush StatusForeground
    {
        get => _statusForeground;
        private set => SetField(ref _statusForeground, value);
    }

    public bool IsWorkflowEditable
    {
        get => _isWorkflowEditable;
        set => SetField(ref _isWorkflowEditable, value);
    }

    public bool IsRunning
    {
        get => _isRunning;
        private set => SetField(ref _isRunning, value);
    }

    public bool IsQueued
    {
        get => _isQueued;
        private set => SetField(ref _isQueued, value);
    }

    public bool ShowSerialConnector
    {
        get => _showSerialConnector;
        set
        {
            if (SetField(ref _showSerialConnector, value))
            {
                OnPropertyChanged(nameof(SerialConnectorVisibility));
            }
        }
    }

    public Visibility SerialConnectorVisibility => _showSerialConnector
        ? Visibility.Visible
        : Visibility.Collapsed;

    public void ApplyStatus(ToolStatusUpdate update)
    {
        var isAlreadyRunning = RunStatePresentation.IsAlreadyRunning(update);
        Status = RunStatePresentation.StateName(update);
        Message = RunStatePresentation.TaskCardMessage(update);
        StatusBackground = RunStatePresentation.StateBackgroundBrush(update.State);
        StatusBorder = RunStatePresentation.StateBorderBrush(update.State);
        StatusDotBrush = RunStatePresentation.StateAccentBrush(update.State);
        StatusForeground = RunStatePresentation.StateTextBrush(update.State);
        IsRunning = update.State == RunState.Running;
        IsQueued = update.State == RunState.Queued;

        if (update.StartedAt is { } startedAt && update.State is RunState.Starting or RunState.Running)
        {
            _startedAt = startedAt;
            Duration = RunStatePresentation.FormatDuration(DateTimeOffset.Now - startedAt);
        }
        else if (update.State is RunState.Queued or RunState.Idle)
        {
            Duration = string.Empty;
            _startedAt = null;
        }

        if (isAlreadyRunning)
        {
            Duration = string.Empty;
            _startedAt = null;
        }
        else if (RunStatePresentation.IsTerminal(update.State) && _startedAt is { } start)
        {
            Duration = RunStatePresentation.FormatDuration(DateTimeOffset.Now - start);
            _startedAt = null;
        }
    }

    public void UpdateDuration(DateTimeOffset now)
    {
        if (_startedAt is { } startedAt)
        {
            Duration = RunStatePresentation.FormatDuration(now - startedAt);
        }
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
