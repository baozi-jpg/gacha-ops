using GachaOps.Core.Models;

namespace GachaOps.Core.Abstractions;

public interface IToolUpdateProvider
{
    ToolId Id { get; }

    string DisplayName { get; }

    ValidationResult ValidateUpdate(AppSettings settings);

    Task<ToolVersionFingerprint> CaptureInstallationFingerprintAsync(
        AppSettings settings,
        CancellationToken cancellationToken);

    Task<ToolUpdateCheckResult> CheckAsync(
        AppSettings settings,
        CancellationToken cancellationToken);

    Task<ToolUpdateExecutionResult> UpdateAsync(
        AppSettings settings,
        ToolUpdateCheckResult check,
        ToolUpdateExecutionContext context,
        CancellationToken cancellationToken);

    Task<ToolUpdateRecoveryResult> RecoverAsync(
        AppSettings settings,
        ToolUpdatePendingState pending,
        CancellationToken cancellationToken);
}

public sealed class ToolUpdateExecutionContext
{
    private readonly Func<int, string, CancellationToken, Task> _processStarted;
    private readonly Func<IReadOnlyList<string>, CancellationToken, Task> _updateItemsChanged;
    private readonly Func<ToolVersionFingerprint, string?, string?, CancellationToken, Task>? _pendingStateAdvanced;

    internal ToolUpdateExecutionContext(
        Func<int, string, CancellationToken, Task> processStarted,
        Func<IReadOnlyList<string>, CancellationToken, Task> updateItemsChanged,
        CancellationToken shutdownCancellationToken = default,
        Func<ToolVersionFingerprint, string?, string?, CancellationToken, Task>? pendingStateAdvanced = null)
    {
        _processStarted = processStarted;
        _updateItemsChanged = updateItemsChanged;
        ShutdownCancellationToken = shutdownCancellationToken;
        _pendingStateAdvanced = pendingStateAdvanced;
    }

    // Cancelling a run must not abandon an already started external update.
    internal CancellationToken ShutdownCancellationToken { get; }

    internal Task ProcessStartedAsync(
        int processId,
        string processPath,
        CancellationToken cancellationToken = default) =>
        _processStarted(processId, processPath, cancellationToken);

    internal Task AdvancePendingStateAsync(
        ToolVersionFingerprint beforeFingerprint,
        string? targetVersion,
        string? providerData,
        CancellationToken cancellationToken = default) =>
        _pendingStateAdvanced?.Invoke(beforeFingerprint, targetVersion, providerData, cancellationToken)
        ?? Task.CompletedTask;

    public Task ReportUpdateItemsAsync(
        IReadOnlyList<string> items,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        return _updateItemsChanged(items, cancellationToken);
    }
}
