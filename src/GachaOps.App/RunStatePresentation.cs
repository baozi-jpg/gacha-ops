using System.Windows.Media;
using GachaOps.Core.Models;

namespace GachaOps.App;

internal static class RunStatePresentation
{
    private const string CompletedMessage = "任务已完成。";
    private const string CompletedAndExitedMessage = "任务已完成，且程序已正常退出。";

    // v4 统一桌面语义色（供状态徽标、时间轴、页脚与弹窗共用）
    public static readonly Color ToneInfoColor = Color.FromRgb(30, 104, 200);      // #1E68C8
    public static readonly Color ToneSuccessColor = Color.FromRgb(31, 122, 69);    // #1F7A45
    public static readonly Color ToneWarningColor = Color.FromRgb(194, 130, 27);   // #C2821B
    public static readonly Color ToneErrorColor = Color.FromRgb(198, 40, 40);      // #C62828
    public static readonly Color ToneNeutralColor = Color.FromRgb(161, 161, 170);  // #A1A1AA

    private const int MaxCachedBrushes = 64;
    private static readonly Dictionary<Color, SolidColorBrush> FrozenBrushes = new();
    private static readonly StateBrushes[] BrushesByState = Enum.GetValues<RunState>()
        .Select(state => new StateBrushes(
            GetFrozenBrush(StateAccentColor(state)),
            GetFrozenBrush(StateBackgroundColor(state)),
            GetFrozenBrush(StateBorderColor(state)),
            GetFrozenBrush(StateTextColor(state))))
        .ToArray();

    public static string ChannelText(int? channel) => channel switch
    {
        1 => "通道 1",
        2 => "通道 2",
        null => string.Empty,
        _ => $"通道 {channel}"
    };

    public static string StateName(RunState state) => state switch
    {
        RunState.Idle => "空闲",
        RunState.Queued => "等待",
        RunState.Starting => "启动中",
        RunState.Running => "运行中",
        RunState.Succeeded => "成功",
        RunState.CompletedWithErrors => "执行异常",
        RunState.Failed => "失败",
        RunState.TimedOut => "超时",
        RunState.Cancelled => "已取消",
        RunState.Skipped => "已跳过",
        _ => state.ToString()
    };

    public static string StateName(ToolStatusUpdate update) =>
        IsAlreadyRunning(update) ? "已在运行" : StateName(update.State);

    public static string TaskCardMessage(ToolStatusUpdate update)
    {
        if (IsAlreadyRunning(update))
        {
            return string.Empty;
        }

        return update.State switch
        {
            RunState.CompletedWithErrors => "请检查运行历史",
            RunState.Failed => "任务失败",
            RunState.TimedOut => "任务超时",
            _ => string.Empty
        };
    }

    public static string ActivityMessage(ToolStatusUpdate update)
    {
        if (IsAlreadyRunning(update))
        {
            return string.Empty;
        }

        return update.State switch
        {
            RunState.Succeeded => "任务已完成",
            RunState.CompletedWithErrors => "请检查运行历史",
            RunState.Failed => "任务失败",
            RunState.TimedOut => "任务超时",
            _ => string.Empty
        };
    }

    public static string FooterMessage(ToolStatusUpdate update)
    {
        if (IsAlreadyRunning(update))
        {
            return "已在运行";
        }

        return update.State switch
        {
            RunState.Idle => "空闲",
            RunState.Queued => "等待",
            RunState.Starting => "正在启动",
            RunState.Running => "正在运行",
            RunState.Succeeded => "任务已完成",
            RunState.CompletedWithErrors => "任务完成，存在执行异常",
            RunState.Failed => "任务失败",
            RunState.TimedOut => "任务超时",
            RunState.Cancelled => "任务已取消",
            RunState.Skipped => "任务已跳过",
            _ => StateName(update.State)
        };
    }

    public static string HistoryMessage(RunRecord record)
    {
        if (record.State != RunState.Succeeded)
        {
            return record.State switch
            {
                RunState.Failed => record.Message.Contains("已经在运行", StringComparison.Ordinal)
                    ? "已在运行" : "运行失败",
                RunState.TimedOut => "运行超时",
                RunState.CompletedWithErrors => "执行异常",
                RunState.Cancelled => "已取消",
                RunState.Skipped => "未运行",
                _ => StateName(record.State)
            };
        }

        return string.Equals(record.Message, CompletedAndExitedMessage, StringComparison.Ordinal)
            ? CompletedAndExitedMessage
            : CompletedMessage;
    }

    public static bool IsAlreadyRunning(ToolStatusUpdate update) =>
        update.State == RunState.Failed
        && update.Message.Contains("已经在运行", StringComparison.Ordinal);

    public static bool IsTerminal(RunState state) => state is
        RunState.Succeeded or RunState.CompletedWithErrors or RunState.Failed or RunState.TimedOut
        or RunState.Cancelled or RunState.Skipped;

    public static Color StateBackgroundColor(RunState state) => state switch
    {
        RunState.Running => Color.FromRgb(235, 243, 252),                      // #EBF3FC
        RunState.Queued or RunState.CompletedWithErrors => Color.FromRgb(250, 245, 234), // #FAF5EA
        RunState.Succeeded => Color.FromRgb(236, 247, 240),                    // #ECF7F0
        RunState.Failed or RunState.TimedOut => Color.FromRgb(253, 240, 240),  // #FDF0F0
        _ => Color.FromRgb(244, 244, 245)                                      // #F4F4F5
    };

    public static Color StateBorderColor(RunState state) => state switch
    {
        RunState.Running => Color.FromRgb(212, 228, 247),                      // #D4E4F7
        RunState.Queued or RunState.CompletedWithErrors => Color.FromRgb(234, 224, 202), // #EAE0CA
        RunState.Succeeded => Color.FromRgb(203, 230, 212),                    // #CBE6D4
        RunState.Failed or RunState.TimedOut => Color.FromRgb(243, 208, 208),  // #F3D0D0
        _ => Color.FromRgb(228, 228, 231)                                      // #E4E4E7
    };

    public static Color StateAccentColor(RunState state) => state switch
    {
        RunState.Running => ToneInfoColor,
        RunState.Queued or RunState.CompletedWithErrors => ToneWarningColor,
        RunState.Succeeded => ToneSuccessColor,
        RunState.Failed or RunState.TimedOut => ToneErrorColor,
        RunState.Starting => Color.FromRgb(113, 113, 122),                     // #71717A
        _ => ToneNeutralColor
    };

    private static Color StateTextColor(RunState state) => state switch
    {
        RunState.Running => Color.FromRgb(22, 82, 162),                        // #1652A2
        RunState.Queued or RunState.CompletedWithErrors => Color.FromRgb(125, 85, 20), // #7D5514
        RunState.Succeeded => Color.FromRgb(22, 101, 52),                     // #166534
        RunState.Failed or RunState.TimedOut => Color.FromRgb(180, 35, 24),    // #B42318
        _ => Color.FromRgb(82, 82, 91)                                        // #52525B
    };

    public static SolidColorBrush StateAccentBrush(RunState state) => GetStateBrushes(state).Accent;

    public static SolidColorBrush StateBackgroundBrush(RunState state) => GetStateBrushes(state).Background;

    public static SolidColorBrush StateBorderBrush(RunState state) => GetStateBrushes(state).Border;

    public static SolidColorBrush StateTextBrush(RunState state) => GetStateBrushes(state).Text;

    private static ref readonly StateBrushes GetStateBrushes(RunState state)
    {
        var index = (uint)state < (uint)BrushesByState.Length ? (int)state : (int)RunState.Idle;
        return ref BrushesByState[index];
    }

    public static string FormatDuration(TimeSpan duration) => duration.TotalHours >= 1
        ? $"{(int)duration.TotalHours}:{duration.Minutes:00}:{duration.Seconds:00}"
        : $"{duration.Minutes:00}:{duration.Seconds:00}";

    public static SolidColorBrush GetFrozenBrush(Color color)
    {
        lock (FrozenBrushes)
        {
            if (FrozenBrushes.TryGetValue(color, out var brush)) return brush;

            brush = new SolidColorBrush(color);
            brush.Freeze();
            if (FrozenBrushes.Count < MaxCachedBrushes) FrozenBrushes.Add(color, brush);
            return brush;
        }
    }

    private readonly record struct StateBrushes(
        SolidColorBrush Accent, SolidColorBrush Background, SolidColorBrush Border, SolidColorBrush Text);
}
