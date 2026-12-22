// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Azure.Functions.Mtls;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Azure.Functions.WorkerProxy.State;

/// <summary>
/// Owns single-worker assignment and readiness for the lifetime of a WorkerProxy pod.
/// </summary>
/// <remarks>
/// Lifecycle notifications use the relay's monotonically increasing session IDs.
/// Assignment is synchronous bookkeeping; it never initializes or specializes a worker.
/// Both startup modes are retained as identity; mode-specific preparation is not implemented.
/// All state decisions and snapshot replacements share one lock, including assignment racing with termination.
/// Readers can retain a snapshot after releasing the lock because subsequent transitions replace rather than mutate it.
/// </remarks>
internal sealed partial class WorkerPodStateManager : IDisposable
{
    private static readonly TimeSpan PollTimeout = TimeSpan.FromSeconds(60);
    private readonly Lock _stateLock = new();
    private readonly HashSet<TaskCompletionSource<WorkerPodState>> _waiters = [];
    private readonly TaskCompletionSource<WorkerAssignment> _assigned = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<WorkerPodStateManager> _logger;
    private readonly TimeSpan _neverLinkedTimeout;
    private readonly long _startupTimestamp;
    private readonly TaskCompletionSource _neverLinkedSettled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WorkerPodState _state;
    private WorkerAssignment? _assignment;
    private MtlsCredentials? _mtlsCredentials;
    private NeverLinkedOutcome _neverLinkedOutcome;
    private bool _neverLinkedRemovalLogPending;
    private TimeSpan _neverLinkedRemovalElapsed;
    private bool _applicationStopping;
    private bool _disposed;

    // High-water mark for accepted or terminated sessions, including sessions that never had a worker.
    private long _lastSessionId;
    private int _assignmentClaimed;

    /// <summary>
    /// Initializes a new instance of the <see cref="WorkerPodStateManager"/> class.
    /// Creates the pod's initial state and captures its startup time.
    /// </summary>
    /// <param name="options">The worker proxy configuration containing the pod identity and never-linked timeout.</param>
    /// <param name="timeProvider">The clock used for startup time, the never-linked deadline, and state-poll deadlines.</param>
    public WorkerPodStateManager(IOptions<WorkerProxyOptions> options, TimeProvider timeProvider)
        : this(options, timeProvider, NullLogger<WorkerPodStateManager>.Instance)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="WorkerPodStateManager"/> class.
    /// </summary>
    /// <param name="options">The worker proxy configuration containing the pod identity and never-linked timeout.</param>
    /// <param name="timeProvider">The clock used for startup time, the never-linked deadline, and state-poll deadlines.</param>
    /// <param name="logger">The logger used for deadline transition diagnostics.</param>
    public WorkerPodStateManager(IOptions<WorkerProxyOptions> options, TimeProvider timeProvider, ILogger<WorkerPodStateManager> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        string podName = options.Value.PodName;
        ArgumentException.ThrowIfNullOrWhiteSpace(podName);

        _timeProvider = timeProvider;
        _logger = logger;
        _neverLinkedTimeout = options.Value.NeverLinkedTimeout;
        _startupTimestamp = timeProvider.GetTimestamp();
        _state = WorkerPodState.CreateUnassigned(podName, timeProvider.GetUtcNow());
        if (_neverLinkedTimeout == TimeSpan.Zero)
        {
            _neverLinkedOutcome = NeverLinkedOutcome.RuntimeLinkAccepted;
            _neverLinkedSettled.TrySetResult();
        }
    }

    private enum NeverLinkedOutcome
    {
        Pending,
        RuntimeLinkAccepted,
        RemovalRequested
    }

    /// <summary>
    /// Gets the function app name from the accepted assignment for this process.
    /// </summary>
    public string? AcceptedFunctionAppName =>
        _assigned.Task.IsCompletedSuccessfully ? _assigned.Task.GetAwaiter().GetResult().FunctionAppName : null;

    /// <summary>
    /// Gets the current immutable state without incrementing its revision.
    /// </summary>
    public WorkerPodState State
    {
        get
        {
            lock (_stateLock)
            {
                return _state;
            }
        }
    }

    internal int PendingWaiterCount
    {
        get
        {
            lock (_stateLock)
            {
                return _waiters.Count;
            }
        }
    }

    /// <summary>
    /// Captures the pod state and effective HTTP origin for one worker session under the assignment lock.
    /// </summary>
    public (WorkerPodState State, string? HttpProxyEndpoint) GetWorkerCapabilitySnapshot(long sessionId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sessionId);

        lock (_stateLock)
        {
            string? httpProxyEndpoint = _state.SessionId == sessionId
                && !_state.RemovalRequested
                && _state.AssignmentState is WorkerAssignmentState.Unassigned or WorkerAssignmentState.Ready
                    ? _assignment?.ResolvedHttpProxyEndpoint?.AbsoluteUri
                    : null;

            return (_state, httpProxyEndpoint);
        }
    }

    /// <summary>
    /// Gets the assigned in-memory mTLS credentials for Runtime-facing listeners, or <see langword="false"/>
    /// before assignment, after removal has been requested, or after disposal.
    /// </summary>
    public bool TryGetMtlsCredentials([NotNullWhen(true)] out MtlsCredentials? credentials)
    {
        lock (_stateLock)
        {
            if (_disposed || _mtlsCredentials is null || _state.RemovalRequested)
            {
                credentials = null;
                return false;
            }

            credentials = _mtlsCredentials;
            return true;
        }
    }

    /// <summary>
    /// Waits for the pod's worker assignment to be accepted.
    /// </summary>
    public Task<WorkerAssignment> WaitForAssignmentAsync(CancellationToken cancellationToken = default)
        => _assigned.Task.WaitAsync(cancellationToken);

    /// <summary>
    /// Returns a newer snapshot immediately, or waits up to 60 seconds for a state change.
    /// </summary>
    /// <returns>A changed snapshot, or <see cref="WorkerStatePollResult.NoChange"/> on timeout.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The last known revision is negative or greater than the current revision.
    /// </exception>
    /// <exception cref="OperationCanceledException">The caller canceled the poll.</exception>
    public async Task<WorkerStatePollResult> WaitForChangeAsync(
        long lastKnownRevision,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(lastKnownRevision);
        cancellationToken.ThrowIfCancellationRequested();

        TaskCompletionSource<WorkerPodState> waiter;
        lock (_stateLock)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(lastKnownRevision, _state.Revision);
            if (lastKnownRevision < _state.Revision)
            {
                return new WorkerStatePollResult(_state);
            }

            // Compare and register under the publication lock so a transition cannot slip between them.
            waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add(waiter);
        }

        try
        {
            WorkerPodState state = await waiter.Task.WaitAsync(PollTimeout, _timeProvider, cancellationToken).ConfigureAwait(false);
            return new WorkerStatePollResult(state);
        }
        catch (TimeoutException)
        {
            // A transition may have won the publication lock just as the timer expired.
            lock (_stateLock)
            {
                return _state.Revision > lastKnownRevision
                    ? new WorkerStatePollResult(_state)
                    : WorkerStatePollResult.NoChange;
            }
        }
        finally
        {
            lock (_stateLock)
            {
                _waiters.Remove(waiter);
            }
        }
    }

    /// <summary>
    /// Records an accepted worker attachment. Returns false for old sessions or a terminal assignment.
    /// </summary>
    public bool OnWorkerAttached(long sessionId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sessionId);

        lock (_stateLock)
        {
            // A pre-assignment session may be replaced after Worker-first termination; Runtime loss and an assigned pod's termination are terminal.
            if (sessionId <= _lastSessionId ||
                _state.AssignmentState is WorkerAssignmentState.Failed or WorkerAssignmentState.Terminated ||
                _state.RemovalRequested)
            {
                return false;
            }

            if (_state.IsWorkerAttached)
            {
                throw new InvalidOperationException("The current worker session must terminate before another worker attaches.");
            }

            UpdateStateAndNotifyWaitersLocked(_state with
            {
                Revision = checked(_state.Revision + 1),
                SessionId = sessionId,
                IsWorkerAttached = true,
                WorkerId = null
            });
            _lastSessionId = sessionId;
            return true;
        }
    }

    /// <summary>
    /// Records the validated first StartStream. Returns false for stale, detached, or repeated notifications.
    /// </summary>
    /// <remarks>
    /// The relay must validate the first message's type before calling this method.
    /// This manager validates the worker ID but does not parse FunctionRpc messages.
    /// </remarks>
    public bool OnWorkerStartStream(long sessionId, string workerId, CancellationToken applicationStopping = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);

        lock (_stateLock)
        {
            if (_applicationStopping || applicationStopping.IsCancellationRequested ||
                _state.SessionId != sessionId || !_state.IsWorkerAttached || _state.RemovalRequested)
            {
                return false;
            }

            if (_state.WorkerId is not null)
            {
                if (!string.Equals(_state.WorkerId, workerId, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("A worker session cannot change its StartStream identity.");
                }

                return false;
            }

            UpdateStateAndNotifyWaitersLocked(_state with
            {
                Revision = checked(_state.Revision + 1),
                WorkerId = workerId,
                AssignmentState = _assignment is null
                    ? WorkerAssignmentState.Unassigned
                    : WorkerAssignmentState.Ready
            });
            return true;
        }
    }

    /// <summary>
    /// Records that the Host has removed the current worker from its invocation rotation.
    /// </summary>
    /// <param name="sessionId">The relay session that received the drain notification.</param>
    /// <returns>Whether the current pod snapshot changed.</returns>
    public bool OnWorkerDraining(long sessionId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sessionId);

        lock (_stateLock)
        {
            if (_state.SessionId != sessionId || !_state.IsWorkerReady ||
                _state.AssignmentState != WorkerAssignmentState.Ready || _state.IsDraining)
            {
                return false;
            }

            UpdateStateAndNotifyWaitersLocked(_state with
            {
                Revision = checked(_state.Revision + 1),
                IsDraining = true
            });
            return true;
        }
    }

    /// <summary>
    /// Records an accepted Runtime-facing FunctionRpc connection and its optional identity.
    /// </summary>
    /// <param name="sessionId">The attaching relay session identifier.</param>
    /// <param name="identity">The optional Runtime identity supplied in stream metadata.</param>
    /// <returns>Whether the Runtime attachment is accepted for the current pod state.</returns>
    public bool OnRuntimeAttached(long sessionId, PodIdentity? identity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sessionId);

        lock (_stateLock)
        {
            if (_applicationStopping)
            {
                return false;
            }

            if (sessionId < _lastSessionId ||
                _state.AssignmentState is WorkerAssignmentState.Failed or WorkerAssignmentState.Terminated ||
                _state.RemovalRequested)
            {
                return false;
            }

            if (identity is not null &&
                _state.FunctionAppName is { } app &&
                !string.Equals(app, identity.App.AppName, StringComparison.Ordinal))
            {
                return false;
            }

            if (_neverLinkedTimeout > TimeSpan.Zero &&
                _neverLinkedOutcome == NeverLinkedOutcome.Pending &&
                GetNeverLinkedElapsedLocked() >= _neverLinkedTimeout)
            {
                _neverLinkedRemovalLogPending = TrySelectRemovalRequestedLocked();
                if (_neverLinkedRemovalLogPending)
                {
                    _neverLinkedRemovalElapsed = GetNeverLinkedElapsedLocked();
                }
            }

            if (_neverLinkedOutcome == NeverLinkedOutcome.Pending)
            {
                _neverLinkedOutcome = NeverLinkedOutcome.RuntimeLinkAccepted;
                _neverLinkedSettled.TrySetResult();
            }

            if (_neverLinkedOutcome != NeverLinkedOutcome.RuntimeLinkAccepted)
            {
                return false;
            }

            if (identity is null)
            {
                return true;
            }

            UpdateStateAndNotifyWaitersLocked(_state with
            {
                Revision = checked(_state.Revision + 1),
                RuntimeIdentity = identity
            });
            return true;
        }
    }

    /// <summary>
    /// Publishes a correlated successful WorkerInit handshake for the current identified Runtime.
    /// </summary>
    /// <param name="sessionId">The relay session that wrote the response to the Runtime.</param>
    /// <returns>Whether Runtime initialization was published.</returns>
    public bool OnRuntimeInitialized(long sessionId)
    {
        lock (_stateLock)
        {
            if (_state.SessionId != sessionId ||
                _assignment is null || !_state.IsWorkerReady ||
                _state.RuntimeIdentity is null || _state.RuntimeInitialized)
            {
                return false;
            }

            UpdateStateAndNotifyWaitersLocked(_state with
            {
                Revision = checked(_state.Revision + 1),
                RuntimeInitialized = true
            });
            return true;
        }
    }

    /// <summary>
    /// Records a delivered initialization failure or a Worker protocol fault observed after removal.
    /// </summary>
    /// <param name="sessionId">The relay session that observed the failure.</param>
    /// <param name="initializationFailure">Whether this is a delivered initialization failure, which requires an accepted assignment.</param>
    /// <returns>Whether the current pod snapshot changed.</returns>
    public bool OnWorkerFailureObserved(long sessionId, bool initializationFailure)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sessionId);

        lock (_stateLock)
        {
            bool activeInitialization = initializationFailure && _state.SessionId == sessionId && _assignment is not null && _state.IsWorkerReady;
            // Runtime removal clears the session and assignment; Worker retirement retains both.
            bool retiredSession = _state.SessionId == sessionId && _state.IsDraining && _state.AssignmentState is WorkerAssignmentState.Terminated;
            bool removedSession = _state.RemovalRequested && (_state.SessionId is null || retiredSession) &&
                (!initializationFailure || _assigned.Task.IsCompletedSuccessfully);
            if (_lastSessionId != sessionId ||
                _state.AssignmentState is WorkerAssignmentState.Failed ||
                _state.RuntimeInitialized ||
                (!activeInitialization && !removedSession))
            {
                return false;
            }

            UpdateStateAndNotifyWaitersLocked(_state with
            {
                Revision = checked(_state.Revision + 1),
                AssignmentState = WorkerAssignmentState.Failed
            });
            return true;
        }
    }

    /// <summary>
    /// Withdraws readiness on relay termination or worker detachment. Old notifications have no effect.
    /// </summary>
    /// <param name="sessionId">The terminating relay session identifier.</param>
    /// <param name="assignmentFailed">Whether a worker protocol violation establishes an assignment health failure.</param>
    /// <param name="workerStreamFailed">Whether the worker stream ended unexpectedly.</param>
    /// <param name="allowExpectedRetirement">Whether peer closure or cancellation may complete an observed drain.</param>
    /// <returns>Whether the current pod snapshot changed.</returns>
    public bool OnSessionTerminated(
        long sessionId,
        bool assignmentFailed = false,
        bool workerStreamFailed = false,
        bool allowExpectedRetirement = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sessionId);

        lock (_stateLock)
        {
            if (_state.RemovalRequested)
            {
                return false;
            }

            if (sessionId < _lastSessionId)
            {
                return false;
            }

            if (_state.IsWorkerAttached && _state.SessionId != sessionId)
            {
                throw new InvalidOperationException("A different worker session is still attached.");
            }

            bool establishedWorkerSession = _state.IsWorkerAttached &&
                _state.SessionId == sessionId &&
                _state.WorkerId is not null;

            // A runtime-only session can terminate before any worker attaches. Fence off its late notifications.
            _lastSessionId = sessionId;
            if (!_state.IsWorkerAttached)
            {
                if (_state.RuntimeIdentity is not null)
                {
                    UpdateStateAndNotifyWaitersLocked(_state with
                    {
                        Revision = checked(_state.Revision + 1),
                        RuntimeIdentity = null,
                        RuntimeInitialized = false
                    });
                    return true;
                }

                return false;
            }

            bool unexpectedWorkerExit = workerStreamFailed && establishedWorkerSession && !_applicationStopping &&
                (!allowExpectedRetirement || !_state.IsDraining);
            bool workerFailed = unexpectedWorkerExit || _state.AssignmentState is WorkerAssignmentState.Failed ||
                (assignmentFailed && _assignment is not null);
            WorkerAssignmentState assignmentState = workerFailed
                ? WorkerAssignmentState.Failed
                : _assignment is null ? WorkerAssignmentState.Unassigned : WorkerAssignmentState.Terminated;

            UpdateStateAndNotifyWaitersLocked(_state with
            {
                Revision = checked(_state.Revision + 1),
                IsWorkerAttached = false,
                RuntimeIdentity = null,
                RuntimeInitialized = false,
                RemovalRequested = _state.RemovalRequested ||
                    (workerStreamFailed && establishedWorkerSession && !_applicationStopping),
                // Preserve assignment identity so equivalent retries report termination and different assignments still conflict.
                AssignmentState = assignmentState
            });
            if (_state.RemovalRequested && _neverLinkedOutcome == NeverLinkedOutcome.Pending)
            {
                _neverLinkedOutcome = NeverLinkedOutcome.RemovalRequested;
                _neverLinkedSettled.TrySetResult();
            }

            return true;
        }
    }

    /// <summary>
    /// Publishes sticky removal and clears live worker and assignment identity.
    /// </summary>
    public bool RequestRemoval()
    {
        lock (_stateLock)
        {
            if (_state.RemovalRequested)
            {
                return false;
            }

            _assignment = null;
            _assignmentClaimed = 0;
            if (_neverLinkedOutcome == NeverLinkedOutcome.Pending)
            {
                _neverLinkedOutcome = NeverLinkedOutcome.RemovalRequested;
                _neverLinkedSettled.TrySetResult();
            }

            UpdateStateAndNotifyWaitersLocked(_state with
            {
                Revision = checked(_state.Revision + 1),
                SessionId = null,
                IsWorkerAttached = false,
                WorkerId = null,
                AssignmentState = _state.AssignmentState is WorkerAssignmentState.Failed
                    ? WorkerAssignmentState.Failed
                    : WorkerAssignmentState.Unassigned,
                StartupMode = null,
                FunctionAppName = null,
                MaxHttpConcurrency = null,
                IsAlwaysReady = null,
                RuntimeIdentity = null,
                RuntimeInitialized = false,
                RemovalRequested = true
            });
            return true;
        }
    }

    /// <summary>
    /// Records or replays assignment atomically with worker readiness and terminal state.
    /// </summary>
    /// <remarks>
    /// Ownership of <paramref name="loadedMtls"/> transfers to this manager on acceptance and is disposed
    /// otherwise. When omitted (unit tests constructing <see cref="WorkerAssignment"/> directly), credentials
    /// are loaded once from <see cref="WorkerAssignment.Mtls"/>.
    /// </remarks>
    public WorkerAssignmentResult Assign(WorkerAssignment assignment, MtlsCredentials? loadedMtls = null)
    {
        ArgumentNullException.ThrowIfNull(assignment);

        try
        {
            lock (_stateLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (TryResolveExistingAssignmentLocked(assignment, out WorkerAssignmentResult existingResult))
                {
                    return existingResult;
                }
            }

            if (loadedMtls is null && !MtlsCredentials.TryLoad(
                assignment.Mtls.LeafCertificatePem,
                assignment.Mtls.LeafPrivateKeyPem,
                assignment.Mtls.CaTrustBundlePem,
                assignment.Mtls.ExpectedPeerSpiffeId,
                out loadedMtls,
                out string? invalidField))
            {
                throw new ArgumentException($"Assignment mtls.{invalidField} is invalid.", nameof(assignment));
            }

            lock (_stateLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (TryResolveExistingAssignmentLocked(assignment, out WorkerAssignmentResult racedResult))
                {
                    return racedResult;
                }

                // Accept either startup order; assignment acceptance alone does not make the Worker ready.
                WorkerPodState assigned = _state with
                {
                    Revision = checked(_state.Revision + 1),
                    AssignmentState = _state.IsWorkerReady
                        ? WorkerAssignmentState.Ready
                        : WorkerAssignmentState.Assigned,
                    StartupMode = assignment.StartupMode,
                    FunctionAppName = assignment.FunctionAppName,
                    FunctionGroupName = assignment.FunctionGroupName,
                    MaxHttpConcurrency = assignment.MaxHttpConcurrency,
                    IsAlwaysReady = assignment.IsAlwaysReady,
                    ConfigLastModifiedTime = assignment.ConfigLastModifiedTime,
                    ContentLastModifiedTime = assignment.ContentLastModifiedTime
                };

                // The gate and publication share the lifecycle lock so only one identity is reserved.
                if (Interlocked.CompareExchange(ref _assignmentClaimed, 1, 0) != 0)
                {
                    throw new InvalidOperationException("Assignment identity was claimed without a recorded assignment.");
                }

                _assignment = assignment;
                _mtlsCredentials = loadedMtls;
                loadedMtls = null;
                _assigned.TrySetResult(assignment);
                UpdateStateAndNotifyWaitersLocked(assigned);
                return WorkerAssignmentResult.Created;
            }
        }
        finally
        {
            loadedMtls?.Dispose();
        }
    }

    private bool TryResolveExistingAssignmentLocked(WorkerAssignment assignment, out WorkerAssignmentResult result)
    {
        // Replay/conflict takes precedence over current readiness, including after the assigned stream terminates.
        if (_assignment is not null)
        {
            if (!_assignment.IsEquivalentTo(assignment))
            {
                result = WorkerAssignmentResult.AssignmentConflict;
                return true;
            }

            result = _state.AssignmentState is WorkerAssignmentState.Failed or WorkerAssignmentState.Terminated
                ? WorkerAssignmentResult.WorkerTerminated
                : WorkerAssignmentResult.AlreadyAssigned;
            return true;
        }

        if (_state.RemovalRequested)
        {
            result = WorkerAssignmentResult.WorkerNotReady;
            return true;
        }

        if (_neverLinkedTimeout > TimeSpan.Zero &&
            _neverLinkedOutcome == NeverLinkedOutcome.Pending &&
            GetNeverLinkedElapsedLocked() >= _neverLinkedTimeout)
        {
            _neverLinkedRemovalLogPending = TrySelectRemovalRequestedLocked();
            if (_neverLinkedRemovalLogPending)
            {
                _neverLinkedRemovalElapsed = GetNeverLinkedElapsedLocked();
            }
        }

        if (_state.RemovalRequested)
        {
            result = WorkerAssignmentResult.WorkerNotReady;
            return true;
        }

        if (_state.RuntimeIdentity is { } runtime &&
            !string.Equals(runtime.App.AppName, assignment.FunctionAppName, StringComparison.Ordinal))
        {
            result = WorkerAssignmentResult.AssignmentConflict;
            return true;
        }

        result = default;
        return false;
    }

    /// <summary>
    /// Waits for the fixed startup deadline or an accepted Runtime connection.
    /// </summary>
    public async Task WatchNeverLinkedAsync(CancellationToken cancellationToken)
    {
        if (_neverLinkedTimeout == TimeSpan.Zero)
        {
            return;
        }

        while (true)
        {
            TimeSpan remaining = default;
            bool deadlineExpired = false;
            bool returnNow = false;
            bool waitForSettlement = false;
            TimeSpan deadlineElapsed = default;
            lock (_stateLock)
            {
                if (_applicationStopping || _neverLinkedOutcome != NeverLinkedOutcome.Pending)
                {
                    deadlineExpired = TryConsumeNeverLinkedRemovalLogPendingLocked(out deadlineElapsed);
                    returnNow = true;
                }
                else
                {
                    remaining = _neverLinkedTimeout - GetNeverLinkedElapsedLocked();
                    if (remaining <= TimeSpan.Zero)
                    {
                        deadlineExpired = TrySelectRemovalRequestedLocked();
                        if (deadlineExpired)
                        {
                            deadlineElapsed = GetNeverLinkedElapsedLocked();
                        }

                        returnNow = true;
                    }
                    else
                    {
                        waitForSettlement = true;
                    }
                }
            }

            if (deadlineExpired)
            {
                Log.NeverLinkedDeadlineExpired(_logger, _neverLinkedTimeout, deadlineElapsed);
            }

            if (returnNow)
            {
                return;
            }

            if (!waitForSettlement)
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await _neverLinkedSettled.Task.WaitAsync(remaining, _timeProvider, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Recheck the original monotonic deadline in case the timer completed early.
            }
        }
    }

    private bool TrySelectRemovalRequestedLocked()
    {
        if (_applicationStopping)
        {
            return false;
        }

        if (_neverLinkedOutcome == NeverLinkedOutcome.Pending)
        {
            _neverLinkedOutcome = NeverLinkedOutcome.RemovalRequested;
            _neverLinkedSettled.TrySetResult();
            if (_state.RemovalRequested)
            {
                return false;
            }

            UpdateStateAndNotifyWaitersLocked(_state with
            {
                Revision = checked(_state.Revision + 1),
                RemovalRequested = true,
                MaxHttpConcurrency = 0
            });

            return true;
        }

        return false;
    }

    private TimeSpan GetNeverLinkedElapsedLocked()
    {
        TimeSpan elapsed = _timeProvider.TimestampFrequency > 0
            ? _timeProvider.GetElapsedTime(_startupTimestamp)
            : _timeProvider.GetUtcNow() - _state.StartupTime;

        return elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed;
    }

    private bool TryConsumeNeverLinkedRemovalLogPendingLocked(out TimeSpan elapsed)
    {
        elapsed = default;
        if (!_neverLinkedRemovalLogPending)
        {
            return false;
        }

        elapsed = _neverLinkedRemovalElapsed;
        _neverLinkedRemovalLogPending = false;
        _neverLinkedRemovalElapsed = default;
        return true;
    }

    /// <summary>
    /// Prevents intentional application shutdown from being classified as worker loss.
    /// </summary>
    public void OnApplicationStopping()
    {
        lock (_stateLock)
        {
            _applicationStopping = true;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        MtlsCredentials? credentials;
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            credentials = _mtlsCredentials;
            _mtlsCredentials = null;
        }

        credentials?.Dispose();
    }

    /// <summary>
    /// Stores the new state and completes all pending polls with that snapshot, then clears the waiters.
    /// </summary>
    /// <remarks>
    /// The caller must hold <see cref="_stateLock"/>. Waiting callers resume asynchronously,
    /// rather than running inline when their tasks are completed.
    /// <para>
    /// Every published change must advance <see cref="WorkerPodState.Revision"/>. Polls that start after this update,
    /// or that time out concurrently with it, detect changes only by revision, and the platform checkpoint publishes the
    /// revision as its version. A change published without a new revision can therefore be missed until the next one.
    /// </para>
    /// </remarks>
    private void UpdateStateAndNotifyWaitersLocked(WorkerPodState state)
    {
        _state = state;
        foreach (TaskCompletionSource<WorkerPodState> waiter in _waiters)
        {
            waiter.TrySetResult(state);
        }

        _waiters.Clear();
    }

    private static partial class Log
    {
        [LoggerMessage(0, LogLevel.Warning, "Never-linked deadline expired after {timeout} (elapsed {elapsed}); publishing pod removal.", EventName = "NeverLinkedDeadlineExpired")]
        public static partial void NeverLinkedDeadlineExpired(ILogger logger, TimeSpan timeout, TimeSpan elapsed);
    }
}
