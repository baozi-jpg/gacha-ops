using System.Diagnostics;
using GachaOps.Core.Abstractions;
using GachaOps.Core.Models;
using GachaOps.Core.Services;

namespace GachaOps.Core.Adapters;

public abstract class ProcessAutomationAdapter : IAutomationAdapter
{
    private readonly LogMonitor _logMonitor;

    protected ProcessAutomationAdapter(LogMonitor? logMonitor = null)
    {
        _logMonitor = logMonitor ?? new LogMonitor();
    }

    public abstract ToolId Id { get; }

    public abstract string DisplayName { get; }

    public ValidationResult Validate(AppSettings settings)
    {
        var issues = new List<string>();
        var executablePath = GetExecutablePath(settings);
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
        {
            issues.Add($"找不到 {DisplayName} 程序：{executablePath}");
        }

        if (IsProcessRunning(settings))
        {
            issues.Add($"{DisplayName} 已经在运行，为避免重复任务不会再次启动。");
        }

        ValidateAdditional(settings, issues);
        return issues.Count == 0 ? ValidationResult.Success() : new ValidationResult(false, issues);
    }

    public bool IsProcessRunning(AppSettings settings)
    {
        var configuredName = Path.GetFileNameWithoutExtension(GetExecutablePath(settings));
        var defaultName = Path.GetFileNameWithoutExtension(ToolCatalog.Get(Id).Name);
        return IsProcessAlreadyRunning(configuredName)
            || (!string.Equals(configuredName, defaultName, StringComparison.OrdinalIgnoreCase)
                && IsProcessAlreadyRunning(defaultName));
    }

    public bool CanContinueAfterUnstartedFailure(AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(GetExecutablePath(settings)))
            return false;
        try
        {
            // No launch was attempted by this run. Reject any existing tool, including
            // another installation with the same name; absence is not game-exit evidence.
            return !IsProcessRunning(settings);
        }
        catch (Exception exception) when (exception is InvalidOperationException
            or System.ComponentModel.Win32Exception or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    public ProcessStartInfo BuildStartInfo(AppSettings settings)
    {
        var executablePath = GetExecutablePath(settings);
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = Path.GetDirectoryName(executablePath) ?? Environment.CurrentDirectory,
            UseShellExecute = false,
            CreateNoWindow = false
        };

        AddArguments(startInfo, settings);
        return startInfo;
    }

    public Task<AutomationRunHandle> StartAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var validation = Validate(settings);
        if (!validation.IsValid)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, validation.Issues));
        }

        var source = GetLogSource(settings);
        var checkpoint = _logMonitor.Capture(source);
        var startedAt = DateTimeOffset.Now;
        var process = Process.Start(BuildStartInfo(settings))
            ?? throw new InvalidOperationException($"Windows 未能启动 {DisplayName}。");
        return Task.FromResult(new AutomationRunHandle(process, startedAt, source, checkpoint));
    }

    public Task<RunResult> MonitorAsync(
        AutomationRunHandle handle,
        AppSettings settings,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var observeLogLine = CreateLogObserver(settings);
        return _logMonitor.MonitorAsync(
            handle.Process,
            handle.StartedAt,
            handle.LogSource,
            handle.Checkpoint,
            observeLogLine,
            settings.NoLogTimeout,
            settings.HardTimeout,
            progress,
            cancellationToken,
            GetCompletionFinalizationPolicy(settings));
    }

    protected abstract string GetExecutablePath(AppSettings settings);

    protected abstract LogSource GetLogSource(AppSettings settings);

    protected abstract void AddArguments(ProcessStartInfo startInfo, AppSettings settings);

    protected abstract Func<string, LogObservation> CreateLogObserver(AppSettings settings);

    protected abstract CompletionFinalizationPolicy GetCompletionFinalizationPolicy(AppSettings settings);

    protected virtual void ValidateAdditional(AppSettings settings, ICollection<string> issues)
    {
    }

    private static bool IsProcessAlreadyRunning(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return false;
        }

        var processes = Process.GetProcessesByName(processName);
        try
        {
            foreach (var process in processes)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        return true;
                    }
                }
                catch (InvalidOperationException)
                {
                    // The process exited during the check.
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    // Conservatively treat an inaccessible matching process as still running.
                    return true;
                }
            }

            return false;
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }
}
