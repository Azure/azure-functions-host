// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Azure.Functions.Rpc.Client;

internal sealed partial class RuntimeDrainManager : IRuntimeDrainManager, IAsyncDisposable
{
    private static readonly TimeSpan[] NonHttpBatchOffsets =
    [
        TimeSpan.Zero,
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(20),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(40),
    ];

    private static readonly TimeSpan HttpSelectionOffset = TimeSpan.FromSeconds(35);

    private readonly ILogger<RuntimeDrainManager> _logger;
    private readonly Lock _operationLock = new();
    private readonly CancellationTokenSource _shutdownSource;
    private readonly TimeProvider _timeProvider;
    private readonly IRuntimeDrainWorkerManager _workerManager;
    private DrainOperation _operation;
    private Task _scheduleTask = Task.CompletedTask;
    private Task _disposeTask;

    public RuntimeDrainManager(
        IRuntimeDrainWorkerManager workerManager,
        IHostApplicationLifetime applicationLifetime,
        TimeProvider timeProvider,
        ILogger<RuntimeDrainManager> logger)
    {
        _workerManager = workerManager ?? throw new ArgumentNullException(nameof(workerManager));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        ArgumentNullException.ThrowIfNull(applicationLifetime);
        _shutdownSource = CancellationTokenSource.CreateLinkedTokenSource(applicationLifetime.ApplicationStopping);
    }

    // Assigned once under the operation lock when a phased schedule starts.
    internal Task ScheduleCompletion => _scheduleTask;

    public RuntimeDrainReceipt BeginDrain(RuntimeDrainMode drainMode)
    {
        if (!Enum.IsDefined(drainMode))
        {
            throw new ArgumentOutOfRangeException(nameof(drainMode), drainMode, "The Runtime drain mode is unsupported.");
        }

        DrainOperation operation;
        RuntimeDrainReceipt receipt;
        bool created = false;
        bool escalated = false;
        // Selection is synchronous and irreversible; serialize it with the mode and failure state.
        lock (_operationLock)
        {
            ObjectDisposedException.ThrowIf(_disposeTask is not null, this);
            if (_operation is not null)
            {
                operation = _operation;
                receipt = ResolveExistingOperationLocked(operation, drainMode, out escalated);
            }
            else
            {
                if (_shutdownSource.IsCancellationRequested)
                {
                    throw new WorkerLinkException(WorkerLinkFailureReason.RuntimeStopping, "The runtime is stopping.");
                }

                RuntimeDrainStart start = _workerManager.CloseAdmission();
                operation = new(drainMode, _timeProvider.GetUtcNow(), _timeProvider.GetTimestamp(), start, _shutdownSource.Token);
                _operation = operation;
                created = true;

                // Immediate selects the whole snapshot; Phased starts with its time-zero batch.
                IReadOnlyList<string> workerIds = drainMode is RuntimeDrainMode.Immediate
                    ? operation.AllWorkerIds
                    : operation.PhasedSteps[0].WorkerIds;
                BeginDrainingWorkersLocked(operation, workerIds);
                if (drainMode is RuntimeDrainMode.Phased && operation.PhasedSteps.Count > 1)
                {
                    _scheduleTask = RunPhasedScheduleAsync(operation);
                    operation.Failure?.Throw();
                }

                receipt = operation.CreateReceipt();
            }
        }

        if (created)
        {
            Log.Accepted(_logger, drainMode, operation.AcceptedAtUtc);
        }
        else if (escalated)
        {
            Log.Escalated(_logger, operation.AcceptedAtUtc);
        }

        return receipt;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        lock (_operationLock)
        {
            return new(_disposeTask ??= DisposeCoreAsync(_scheduleTask));
        }
    }

    private RuntimeDrainReceipt ResolveExistingOperationLocked(DrainOperation operation, RuntimeDrainMode drainMode, out bool escalated)
    {
        escalated = false;
        operation.Failure?.Throw();
        if (operation.ActiveMode == drainMode)
        {
            return operation.CreateReceipt();
        }

        if (operation.ActiveMode is RuntimeDrainMode.Immediate)
        {
            throw new RuntimeDrainConflictException("The Runtime is already draining with the Immediate mode.");
        }

        operation.ActiveMode = RuntimeDrainMode.Immediate;
        operation.ScheduleCancellation.Cancel();
        BeginDrainingWorkersLocked(operation, operation.AllWorkerIds);
        escalated = true;
        return operation.CreateReceipt();
    }

    private async Task DisposeCoreAsync(Task scheduleTask)
    {
        await _shutdownSource.CancelAsync().ConfigureAwait(false);
        await scheduleTask.ConfigureAwait(false);
        _operation?.ScheduleCancellation.Dispose();
        _shutdownSource.Dispose();
    }

    private async Task RunPhasedScheduleAsync(DrainOperation operation)
    {
        try
        {
            foreach ((TimeSpan offset, IReadOnlyList<string> workerIds) in operation.PhasedSteps.Skip(1))
            {
                TimeSpan remaining = offset - _timeProvider.GetElapsedTime(operation.AcceptedTimestamp);
                if (remaining > TimeSpan.Zero)
                {
                    await Task.Delay(remaining, _timeProvider, operation.ScheduleCancellation.Token);
                }

                // Keep due batches from selecting workers inline when their delay has already elapsed.
                await Task.Yield();

                lock (_operationLock)
                {
                    if (operation.ScheduleCancellation.IsCancellationRequested ||
                        operation.Failure is not null ||
                        operation.ActiveMode is not RuntimeDrainMode.Phased)
                    {
                        return;
                    }

                    BeginDrainingWorkersLocked(operation, workerIds);
                }
            }
        }
        catch (OperationCanceledException) when (operation.ScheduleCancellation.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (_shutdownSource.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            lock (_operationLock)
            {
                if (operation.ActiveMode is RuntimeDrainMode.Phased)
                {
                    operation.Failure ??= ExceptionDispatchInfo.Capture(exception);
                }
            }

            // Defer logging so a synchronous scheduling failure never logs under the operation lock.
            await Task.Yield();
            Log.ScheduleFailed(_logger, exception);
        }
    }

    private void BeginDrainingWorkersLocked(DrainOperation operation, IReadOnlyList<string> workerIds)
    {
        try
        {
            _workerManager.BeginDrainingWorkers(workerIds);
        }
        catch (Exception exception)
        {
            // Selection can partially drain a batch; later requests replay the failure instead of selecting again.
            operation.Failure ??= ExceptionDispatchInfo.Capture(exception);
            throw;
        }
    }

    // Builds the non-empty phased steps: non-HTTP workers in five batches, with HTTP workers before the last batch.
    private static List<(TimeSpan Offset, IReadOnlyList<string> WorkerIds)> CreatePhasedSteps(RuntimeDrainStart start)
    {
        int workerCount = start.NonHttpWorkerIds.Count;
        int baseBatchSize = workerCount / NonHttpBatchOffsets.Length;
        int largerBatchCount = workerCount % NonHttpBatchOffsets.Length;
        List<(TimeSpan Offset, IReadOnlyList<string> WorkerIds)> steps = [];
        int startIndex = 0;
        for (int batchIndex = 0; batchIndex < NonHttpBatchOffsets.Length; batchIndex++)
        {
            int batchSize = baseBatchSize + (batchIndex < largerBatchCount ? 1 : 0);
            steps.Add((NonHttpBatchOffsets[batchIndex], [.. start.NonHttpWorkerIds.Skip(startIndex).Take(batchSize)]));
            startIndex += batchSize;
        }

        steps.Insert(NonHttpBatchOffsets.Length - 1, (HttpSelectionOffset, start.HttpWorkerIds));

        // The first step always runs at acceptance; later empty steps are skipped.
        return [steps[0], .. steps.Skip(1).Where(step => step.WorkerIds.Count > 0)];
    }

    private sealed class DrainOperation(
        RuntimeDrainMode activeMode,
        DateTimeOffset acceptedAtUtc,
        long acceptedTimestamp,
        RuntimeDrainStart start,
        CancellationToken shutdownToken)
    {
        public DateTimeOffset AcceptedAtUtc { get; } = acceptedAtUtc;

        public long AcceptedTimestamp { get; } = acceptedTimestamp;

        // Phased selects workers in batches. Escalation sets Immediate before selecting all remaining workers.
        public RuntimeDrainMode ActiveMode { get; set; } = activeMode;

        // The first selection or scheduling failure is replayed without retrying a potentially partial selection.
        public ExceptionDispatchInfo Failure { get; set; }

        public IReadOnlyList<string> AllWorkerIds { get; } = [.. start.NonHttpWorkerIds, .. start.HttpWorkerIds];

        public IReadOnlyList<(TimeSpan Offset, IReadOnlyList<string> WorkerIds)> PhasedSteps { get; } = CreatePhasedSteps(start);

        public CancellationTokenSource ScheduleCancellation { get; } = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);

        public RuntimeDrainReceipt CreateReceipt() => new(ActiveMode, AcceptedAtUtc);
    }

    private static partial class Log
    {
        [LoggerMessage(0, LogLevel.Information,
            "Accepted Runtime drain with {DrainMode} at {AcceptedAtUtc}.")]
        public static partial void Accepted(
            ILogger logger,
            RuntimeDrainMode drainMode,
            DateTimeOffset acceptedAtUtc);

        [LoggerMessage(1, LogLevel.Information,
            "Escalated Runtime drain to Immediate; original acceptance was {AcceptedAtUtc}.")]
        public static partial void Escalated(
            ILogger logger,
            DateTimeOffset acceptedAtUtc);

        [LoggerMessage(2, LogLevel.Error, "Runtime phased drain schedule failed.")]
        public static partial void ScheduleFailed(
            ILogger logger,
            Exception exception);
    }
}
