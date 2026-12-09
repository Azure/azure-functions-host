// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf.WellKnownTypes;
using Microsoft.AspNetCore.Http;
using Microsoft.Azure.WebJobs.Script;
using Microsoft.Azure.WebJobs.Script.AppCapabilities;
using Microsoft.Azure.WebJobs.Script.Config;
using Microsoft.Azure.WebJobs.Script.Description;
using Microsoft.Azure.WebJobs.Script.Diagnostics;
using Microsoft.Azure.WebJobs.Script.Eventing;
using Microsoft.Azure.WebJobs.Script.Grpc;
using Microsoft.Azure.WebJobs.Script.Grpc.Messages;
using Microsoft.Azure.WebJobs.Script.Http;
using Microsoft.Azure.WebJobs.Script.Workers;
using Microsoft.Azure.WebJobs.Script.Workers.Rpc;
using Microsoft.Azure.WebJobs.Script.Workers.SharedMemoryDataTransfer;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Azure.Functions.Rpc.Client;

/// <summary>
/// Runs the shared worker protocol over a client-owned FunctionRpc channel.
/// </summary>
/// <remarks>
/// Concurrent and repeated starts share one initialization attempt. A token already canceled when <see cref="StartAsync"/> is called does not
/// begin initialization. Once initialization begins, cancellation only stops the individual caller's wait; shared initialization continues
/// until it succeeds, fails, times out, or the channel is disposed.
/// </remarks>
internal sealed partial class RpcClientWorkerChannel : WorkerChannel
{
    internal const string FunctionGroupNameCapability = "FunctionGroupName";
    internal const string IsAlwaysReadyCapability = "IsAlwaysReady";
    internal const string MaxHttpConcurrencyCapability = "MaxHttpConcurrency";

    private static readonly TimeSpan InitialIdleThreshold = TimeSpan.FromMinutes(5);
    private readonly TaskCompletionSource<Exception> _functionLoadFailure = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _lifecycleLock = new();
    private readonly ILogger _logger;
    private readonly TaskCompletionSource _startCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _drainTask;
    private LifecycleState _lifecycleState;
    private TimeProvider _activityTimeProvider = TimeProvider.System;
    private long? _idleSince;
    private int _ongoingRequests;
    private bool _hasReceivedRequest;
    private bool _runtimeDrainSelected;
    private volatile bool _draining;

    public RpcClientWorkerChannel(
        string workerId,
        DuplexChannel<StreamingMessage> ownedChannel,
        IScriptEventManager eventManager,
        IScriptHostManager hostManager,
        RpcWorkerConfig workerConfig,
        ILogger logger,
        IMetricsLogger metricsLogger,
        int attemptCount,
        IEnvironment environment,
        IOptionsMonitor<ScriptApplicationHostOptions> applicationHostOptions,
        ISharedMemoryManager sharedMemoryManager,
        IOptions<WorkerConcurrencyOptions> workerConcurrencyOptions,
        IOptions<FunctionsHostingConfigOptions> hostingConfigOptions,
        IAppCapabilitiesStore appCapabilitiesStore,
        IHttpProxyService httpProxyService)
        : base(
            workerId,
            ownedChannel,
            eventManager,
            hostManager,
            workerConfig,
            logger,
            metricsLogger,
            attemptCount,
            environment,
            applicationHostOptions,
            sharedMemoryManager,
            workerConcurrencyOptions,
            hostingConfigOptions,
            appCapabilitiesStore,
            httpProxyService)
    {
        _logger = logger;
        Completion = ownedChannel.Reader.Completion;
    }

    private enum LifecycleState
    {
        NotStarted,
        Started,
        Disposed,
    }

    internal Task Completion { get; }

    internal HostConfiguration HostConfiguration { get; private set; }

    /// <summary>
    /// Gets the assigned group captured from the initial successful response, or null before initialization.
    /// </summary>
    internal string FunctionGroupName { get; private set; }

    /// <summary>
    /// Gets the validated startup HTTP concurrency, or null for a non-HTTP worker.
    /// </summary>
    internal int? MaxHttpConcurrency { get; private set; }

    // Assigned WorkerProxy instances advertise this. Null means missing or malformed handshake metadata.
    // Only explicit true exempts a worker from idle retirement.
    internal bool? IsAlwaysReady { get; private set; }

    /// <summary>
    /// Gets a value indicating whether the captured startup assignment belongs to the HTTP function group.
    /// </summary>
    internal bool IsHttpFunctionGroup => string.Equals(FunctionGroupName, FunctionGroups.Http, StringComparison.OrdinalIgnoreCase);

    internal Task<Exception> FunctionLoadFailure => _functionLoadFailure.Task;

    internal Lock LifecycleLock => _lifecycleLock;

    internal int OngoingRequests
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _ongoingRequests;
            }
        }

        set
        {
            lock (_lifecycleLock)
            {
                _ongoingRequests = value;
                if (value > 0)
                {
                    _hasReceivedRequest = true;
                }

                _idleSince = null;
            }
        }
    }

    internal bool IsTerminated => Completion.IsCompleted || FunctionLoadFailure.IsCompleted;

    internal bool IsDraining
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _draining;
            }
        }
    }

    // Keep readiness snapshots nonblocking; dispatch and retirement recheck under the lifecycle lock.
    internal bool IsReadyForInvocations => !_draining && !IsTerminated && IsChannelReadyForInvocations();

    internal bool IsHttpCapacityAvailable
    {
        get
        {
            return IsReadyForInvocations;
        }
    }

    internal bool TryStartFunctionMetadataRequest(out Task<List<RawFunctionMetadata>> metadataTask)
    {
        lock (_lifecycleLock)
        {
            if (_draining || IsTerminated)
            {
                metadataTask = null;
                return false;
            }

            try
            {
                metadataTask = GetFunctionMetadata();
            }
            catch (Exception exception) when (!Utility.IsFatal(exception))
            {
                metadataTask = Task.FromException<List<RawFunctionMetadata>>(exception);
            }

            return true;
        }
    }

    internal bool TryDispatchInvocation(ScriptInvocationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        lock (_lifecycleLock)
        {
            if (!IsReadyForInvocationsLocked())
            {
                return false;
            }

            if (!TryPostInvocation(context))
            {
                context.ResultSource.TrySetException(
                    new InvalidOperationException($"Worker '{Id}' is no longer accepting invocations."));
            }
        }

        return true;
    }

    internal bool IsScaleInCandidate(string functionGroup, bool isAlwaysReady)
    {
        lock (_lifecycleLock)
        {
            return IsScaleInEligibleLocked(functionGroup, isAlwaysReady);
        }
    }

    internal bool TryBeginScaleIn(string functionGroup, bool isAlwaysReady, out Task drainTask)
    {
        lock (_lifecycleLock)
        {
            if (!IsScaleInEligibleLocked(functionGroup, isAlwaysReady))
            {
                drainTask = Task.CompletedTask;
                return false;
            }

            drainTask = BeginDrainLocked();
            return true;
        }
    }

    internal void StartIdleTracking(TimeProvider timeProvider)
    {
        lock (_lifecycleLock)
        {
            _activityTimeProvider = timeProvider;
            _idleSince = null;
            RecordIdleTime();
        }
    }

    internal bool TryClaimIdleRetirement(TimeSpan threshold, out TimeSpan idleDuration, out Task drainTask)
    {
        lock (_lifecycleLock)
        {
            idleDuration = _idleSince is long since ? _activityTimeProvider.GetElapsedTime(since) : TimeSpan.Zero;
            TimeSpan idleThreshold = _hasReceivedRequest ? threshold : InitialIdleThreshold;
            if (!IsHttpFunctionGroup || IsAlwaysReady is true || !IsReadyForInvocationsLocked() ||
                _ongoingRequests != 0 || idleDuration <= idleThreshold)
            {
                drainTask = null;
                return false;
            }

            drainTask = BeginDrainLocked();
            return true;
        }
    }

    private Task BeginDrainLocked()
    {
        _draining = true;
        Task drainTask = DrainInvocationsAsync();
        Task notificationTask = NotifyWorkerProxyDrainingAsync();
        _drainTask = Task.WhenAll(drainTask, notificationTask);
        return _drainTask;
    }

    internal async Task TerminateWorkerAsync()
    {
        if (string.IsNullOrEmpty(GetCapabilityState(RpcWorkerConstants.HandlesWorkerTerminateMessage)))
        {
            return;
        }

        int gracePeriodSeconds = WorkerConstants.WorkerTerminateGracePeriodInSeconds;
        try
        {
            await SendStreamingMessageAsync(new()
            {
                WorkerTerminate = new()
                {
                    GracePeriod = Duration.FromTimeSpan(TimeSpan.FromSeconds(gracePeriodSeconds))
                }
            }).ConfigureAwait(false);
        }
        catch (Exception exception) when (!Utility.IsFatal(exception))
        {
            LogMessages.WorkerTerminateSendFailed(_logger, exception, Id);
            return;
        }

        Task channelCompletion = Completion;
        Task timeout = Task.Delay(TimeSpan.FromSeconds(gracePeriodSeconds));
        if (await Task.WhenAny(channelCompletion, timeout).ConfigureAwait(false) != channelCompletion)
        {
            LogMessages.WorkerTerminateGracePeriodElapsed(_logger, Id, gracePeriodSeconds);
            return;
        }

        try
        {
            await channelCompletion.ConfigureAwait(false);
        }
        catch (Exception exception) when (!Utility.IsFatal(exception))
        {
            LogMessages.WorkerTerminateConnectionClosed(_logger, exception, Id);
        }
    }

    private async Task NotifyWorkerProxyDrainingAsync()
    {
        try
        {
            await SendStreamingMessageAsync(new() { WorkerDraining = new() }).ConfigureAwait(false);
        }
        catch (Exception exception) when (!Utility.IsFatal(exception))
        {
            LogMessages.DrainingNotificationFailed(_logger, exception, Id);
        }
    }

    internal void StopAcceptingInvocations()
    {
        lock (_lifecycleLock)
        {
            _draining = true;
        }
    }

    /// <summary>
    /// Selects this channel for Runtime drain once, joining an existing scale-in or idle-retirement drain when one is active.
    /// </summary>
    /// <param name="drainTask">The channel's shared drain task.</param>
    /// <param name="drainStarted"><see langword="true"/> when this call began the drain and the caller owns its unlink.</param>
    /// <returns><see langword="false"/> when the channel was already selected, or is terminated without an active drain.</returns>
    internal bool TryBeginRuntimeDrain(out Task drainTask, out bool drainStarted)
    {
        lock (_lifecycleLock)
        {
            drainStarted = false;
            if (_runtimeDrainSelected || (_drainTask is null && IsTerminated))
            {
                drainTask = null;
                return false;
            }

            _runtimeDrainSelected = true;
            if (_drainTask is null)
            {
                BeginDrainLocked();
                drainStarted = true;
            }

            drainTask = _drainTask;
            return true;
        }
    }

    internal void ExpireRuntimeDrain(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        lock (_lifecycleLock)
        {
            _draining = true;
        }

        Shutdown(exception);
    }

    /// <summary>
    /// Starts inbound protocol processing and waits for the worker initialization handshake.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels this caller's wait without canceling shared initialization.</param>
    /// <returns>A task that completes after a successful WorkerInitResponse, is canceled for this caller, or faults when initialization cannot complete.</returns>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_lifecycleState is LifecycleState.Disposed, this);

            if (_lifecycleState is LifecycleState.NotStarted)
            {
                _lifecycleState = LifecycleState.Started;

                try
                {
                    MarkWorkerInitializing();
                    BeginInboundProcessing(ValidateStartStreamTimeout(WorkerConfig.CountOptions.ProcessStartupTimeout));
                    _ = CompleteStartAsync();
                }
                catch (Exception exception)
                {
                    _startCompletion.TrySetException(exception);
                }
            }
        }

        return _startCompletion.Task.WaitAsync(cancellationToken);
    }

    protected override void OnWorkerInitRequest(WorkerInitRequest request)
        => request.Capabilities["HostConfiguration"] = "1";

    protected override void OnWorkerInitResponse(WorkerInitResponse response)
    {
        // WorkerProxy finalizes assignment-owned capabilities only for explicit successful initialization.
        if (response.Result is not { Status: StatusResult.Types.Status.Success })
        {
            throw new WorkerLinkException(WorkerLinkFailureReason.Unavailable,
                "The worker did not report successful initialization.");
        }

        lock (_lifecycleLock)
        {
            if (FunctionGroupName is not null)
            {
                return;
            }

            if (!response.Capabilities.TryGetValue(FunctionGroupNameCapability, out string functionGroupName)
                || string.IsNullOrWhiteSpace(functionGroupName))
            {
                throw new WorkerLinkException(WorkerLinkFailureReason.Unavailable,
                    "A client-backed worker must advertise its assigned FunctionGroupName.");
            }

            int? maxHttpConcurrency = null;
            if (string.Equals(functionGroupName, FunctionGroups.Http, StringComparison.OrdinalIgnoreCase))
            {
                response.Capabilities.TryGetValue(MaxHttpConcurrencyCapability, out string suppliedConcurrency);
                if (!int.TryParse(suppliedConcurrency, NumberStyles.None, CultureInfo.InvariantCulture, out int concurrency)
                    || concurrency is < 1 or > 1000)
                {
                    throw new WorkerLinkException(WorkerLinkFailureReason.Unavailable,
                        "An HTTP worker must advertise MaxHttpConcurrency as an integer between 1 and 1000.");
                }

                maxHttpConcurrency = concurrency;
            }

            // Read only the original response: capability updates must not reassign an initialized channel.
            HostConfiguration = response.HostConfiguration?.Clone();
            FunctionGroupName = functionGroupName;
            MaxHttpConcurrency = maxHttpConcurrency;
            IsAlwaysReady = response.Capabilities.TryGetValue(IsAlwaysReadyCapability, out string alwaysReady)
                && bool.TryParse(alwaysReady, out bool parsed) ? parsed : null;
        }
    }

    protected override void OnFunctionLoadError(Exception exception) => _functionLoadFailure.TrySetResult(exception);

    protected override void OnMetadataRequestError(Exception exception) => FailPendingMetadataRequest(exception);

    protected override void OnChannelFailure(Exception exception) => FailPendingMetadataRequest(exception);

    protected override void Dispose(bool disposing)
    {
        lock (_lifecycleLock)
        {
            _lifecycleState = LifecycleState.Disposed;
        }

        if (disposing)
        {
            ObjectDisposedException exception = new(GetType().FullName);
            // Metadata callers did not request cancellation; fail so host startup can retry.
            FailPendingMetadataRequest(exception);
            StopAcceptingInvocations();
            Shutdown(exception);
        }

        base.Dispose(disposing);
    }

    private async Task CompleteStartAsync()
    {
        try
        {
            if (!await WorkerInitialization.ConfigureAwait(false))
            {
                throw new InvalidOperationException("The worker reported unsuccessful initialization.");
            }

            Log.WorkerAssignmentCaptured(_logger, Id, FunctionGroupName, MaxHttpConcurrency);
            if (IsHttpFunctionGroup && IsAlwaysReady is null)
            {
                Log.AlwaysReadyMetadataMissing(_logger, Id);
            }

            _startCompletion.TrySetResult();
        }
        catch (OperationCanceledException exception)
        {
            _startCompletion.TrySetCanceled(exception.CancellationToken);
        }
        catch (Exception exception)
        {
            _startCompletion.TrySetException(exception);
        }
    }

    internal static Task GetHttpResponseCompletionTask(ScriptInvocationContext context)
    {
        HttpRequest request = context.Inputs?.Select(input => input.Val).OfType<HttpRequest>()
            .FirstOrDefault(request => request.HttpContext.Items.ContainsKey(ScriptConstants.AzureFunctionsHttpTriggerContext));
        if (request is null)
        {
            return Task.CompletedTask;
        }

        TaskCompletionSource responseCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        request.HttpContext.Response.OnCompleted(() =>
        {
            responseCompleted.TrySetResult();
            return Task.CompletedTask;
        });
        return responseCompleted.Task;
    }

    internal async Task ObserveRequestCompletionAsync(ScriptInvocationContext context, Task responseCompleted)
    {
        try
        {
            try
            {
                await context.ResultSource.Task.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The invoker owns failure reporting; this observer only tracks request lifetime.
            }

            if (context.Properties.TryGetValue(ScriptConstants.HttpProxyTask, out object value) && value is Task forwarding)
            {
                try
                {
                    await forwarding.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // The proxy/invoker owns failure reporting; still wait for response completion.
                }
            }

            await responseCompleted.ConfigureAwait(false);
        }
        finally
        {
            lock (_lifecycleLock)
            {
                _ongoingRequests--;
                RecordIdleTime();
            }
        }
    }

    private void RecordIdleTime()
    {
        if (_ongoingRequests == 0 && _idleSince is null)
        {
            _idleSince = _activityTimeProvider.GetTimestamp();
        }
    }

    private bool IsScaleInEligibleLocked(string functionGroup, bool isAlwaysReady)
        => IsReadyForInvocationsLocked() &&
            string.Equals(FunctionGroupName, functionGroup,
                IsHttpFunctionGroup ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
            IsAlwaysReady == isAlwaysReady;

    private bool IsReadyForInvocationsLocked() => !_draining && !IsTerminated && IsChannelReadyForInvocations();

    private static TimeSpan ValidateStartStreamTimeout(TimeSpan startStreamTimeout)
    {
        if (startStreamTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(startStreamTimeout), "The StartStream timeout must be greater than zero.");
        }

        return startStreamTimeout;
    }

    private static partial class Log
    {
        [LoggerMessage(906, LogLevel.Debug,
            "Worker {WorkerId} initialized with function group {FunctionGroupName} and max HTTP concurrency {MaxHttpConcurrency}.")]
        public static partial void WorkerAssignmentCaptured(
            ILogger logger, string workerId, string functionGroupName, int? maxHttpConcurrency);

        [LoggerMessage(907, LogLevel.Warning,
            "Worker {WorkerId} did not advertise valid IsAlwaysReady metadata; treating this worker as on-demand for idle retirement.")]
        public static partial void AlwaysReadyMetadataMissing(ILogger logger, string workerId);
    }

    private static partial class LogMessages
    {
        [LoggerMessage(1000, LogLevel.Warning, "Failed to notify WorkerProxy that worker {WorkerId} is draining.")]
        public static partial void DrainingNotificationFailed(ILogger logger, Exception exception, string workerId);

        [LoggerMessage(1001, LogLevel.Warning, "Failed to send WorkerTerminate to worker {WorkerId}; closing the Host channel.")]
        public static partial void WorkerTerminateSendFailed(ILogger logger, Exception exception, string workerId);

        [LoggerMessage(1002, LogLevel.Warning, "Worker {WorkerId} did not disconnect within {GracePeriodSeconds} seconds after WorkerTerminate; closing the Host channel.")]
        public static partial void WorkerTerminateGracePeriodElapsed(ILogger logger, string workerId, int gracePeriodSeconds);

        [LoggerMessage(1003, LogLevel.Debug, "Worker {WorkerId} disconnected while handling WorkerTerminate.")]
        public static partial void WorkerTerminateConnectionClosed(ILogger logger, Exception exception, string workerId);
    }
}
