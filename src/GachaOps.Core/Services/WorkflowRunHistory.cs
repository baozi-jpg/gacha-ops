using GachaOps.Core.Models;

namespace GachaOps.Core.Services;

public sealed class WorkflowRunHistory(
    HistoryStore historyStore,
    CrashLogStore crashLogStore,
    Func<RunRecord, Task>? onRecordSaved = null,
    Func<Task>? onSaveFailed = null)
{
    private readonly object _gate = new();
    private Task<bool> _lastWrite = Task.FromResult(true);
    private readonly List<RunRecord> _records = [];
    private Guid? _parentWorkflowRunId;

    public void BeginRun(Guid? parentWorkflowRunId)
    {
        lock (_gate)
        {
            _lastWrite = Task.FromResult(true);
            _records.Clear();
            _parentWorkflowRunId = parentWorkflowRunId;
        }
    }

    public void Record(RunRecord record)
    {
        lock (_gate)
        {
            if (_parentWorkflowRunId is { } parent)
                record = record with { ParentWorkflowRunId = parent };

            _records.Add(record);
            var previous = _lastWrite;
            _lastWrite = Task.Run(async () =>
            {
                var previousSaved = await previous.ConfigureAwait(false);
                return await PersistAsync(record).ConfigureAwait(false) && previousSaved;
            });
        }
    }

    public IReadOnlyList<RunRecord> GetRecords()
    {
        lock (_gate)
        {
            return _records.ToArray();
        }
    }

    public Task<bool> WaitForWritesAsync()
    {
        lock (_gate)
        {
            return _lastWrite;
        }
    }

    public async Task WaitForShutdownAsync(Task? activeWorkflow)
    {
        if (activeWorkflow is not null)
        {
            try
            {
                // The workflow can publish final records while it unwinds.
                await activeWorkflow.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                crashLogStore.TryWrite("WorkflowShutdown", exception);
            }
        }

        await WaitForWritesAsync().ConfigureAwait(false);
    }

    private async Task<bool> PersistAsync(RunRecord record)
    {
        try
        {
            // Monitoring cancellation must leave final cancellation and skipped records intact.
            await historyStore.AppendAsync(record).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception exception)
        {
            crashLogStore.TryWrite("History", exception);
            if (onSaveFailed is not null)
            {
                try
                {
                    await onSaveFailed().ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception callbackException)
                {
                    crashLogStore.TryWrite("HistoryCallback", callbackException);
                }
            }
            return false;
        }

        if (onRecordSaved is not null)
        {
            try
            {
                await onRecordSaved(record).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception callbackException)
            {
                crashLogStore.TryWrite("HistoryCallback", callbackException);
            }
        }

        return true;
    }
}
