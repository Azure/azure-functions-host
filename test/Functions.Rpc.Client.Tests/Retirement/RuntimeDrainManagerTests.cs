// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace Azure.Functions.Rpc.Client.Tests;

public sealed class RuntimeDrainManagerTests
{
    [Fact]
    public async Task BeginDrain_WhenShutdownHasStarted_RejectsBeforeClosingAdmission()
    {
        FakeTimeProvider time = new();
        using CancellationTokenSource stopping = new();
        stopping.Cancel();
        Mock<IHostApplicationLifetime> lifetime = new();
        lifetime.SetupGet(value => value.ApplicationStopping).Returns(stopping.Token);
        Mock<IRuntimeDrainWorkerManager> workers = new(MockBehavior.Strict);
        workers.Setup(value => value.CloseAdmission()).Returns(new RuntimeDrainStart([], ["http-worker"]));
        workers.Setup(value => value.BeginDrainingWorkers(It.IsAny<IReadOnlyList<string>>()));
        await using RuntimeDrainManager manager = new(
            workers.Object, lifetime.Object, time, NullLogger<RuntimeDrainManager>.Instance);

        WorkerLinkException exception = Assert.Throws<WorkerLinkException>(() => manager.BeginDrain(RuntimeDrainMode.Phased));

        Assert.Equal(WorkerLinkFailureReason.RuntimeStopping, exception.Reason);
        workers.Verify(value => value.CloseAdmission(), Times.Never);
        workers.Verify(value => value.BeginDrainingWorkers(It.IsAny<IReadOnlyList<string>>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PhasedDrain_UsesFixedScheduleOrEscalatesAllWorkers(
        bool escalate)
    {
        RecordingWorkerManager workerManager = new(
            ["non-http-1", "non-http-2", "non-http-3", "non-http-4", "non-http-5", "non-http-6"],
            ["http-1"]);
        TimeProvider timeProvider = escalate
            ? TimeProvider.System
            : new AcceleratedTimeProvider();
        await using RuntimeDrainManager manager = new(
            workerManager,
            Mock.Of<IHostApplicationLifetime>(),
            timeProvider,
            NullLogger<RuntimeDrainManager>.Instance);

        RuntimeDrainReceipt phased = manager.BeginDrain(RuntimeDrainMode.Phased);
        RuntimeDrainReceipt replay = manager.BeginDrain(RuntimeDrainMode.Phased);
        RuntimeDrainReceipt active = escalate
            ? manager.BeginDrain(RuntimeDrainMode.Immediate)
            : phased;
        await workerManager.SelectionCompleted.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(phased, replay);
        Assert.Equal(phased.AcceptedAtUtc, active.AcceptedAtUtc);
        if (escalate)
        {
            Assert.Equal(RuntimeDrainMode.Immediate, active.DrainMode);
            Assert.Equal(
            [
                ["non-http-1", "non-http-2"],
                ["non-http-1", "non-http-2", "non-http-3", "non-http-4", "non-http-5", "non-http-6", "http-1"],
            ],
            workerManager.Selections);
            Assert.Throws<RuntimeDrainConflictException>(
                () => manager.BeginDrain(RuntimeDrainMode.Phased));
        }
        else
        {
            Assert.Equal(RuntimeDrainMode.Phased, active.DrainMode);
            Assert.Equal(
            [
                ["non-http-1", "non-http-2"],
                ["non-http-3"],
                ["non-http-4"],
                ["non-http-5"],
                ["http-1"],
                ["non-http-6"],
            ],
            workerManager.Selections);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PhasedDrain_HostShutdownOrDisposalCancelsRemainingSelections(bool dispose)
    {
        FakeTimeProvider time = new();
        using CancellationTokenSource stopping = new();
        Mock<IHostApplicationLifetime> lifetime = new();
        lifetime.SetupGet(value => value.ApplicationStopping).Returns(stopping.Token);
        Mock<IRuntimeDrainWorkerManager> workers = new(MockBehavior.Strict);
        workers.Setup(value => value.CloseAdmission()).Returns(new RuntimeDrainStart(
            ["non-http-1", "non-http-2"], ["http-1"]));
        workers.Setup(value => value.BeginDrainingWorkers(It.IsAny<IReadOnlyList<string>>()));
        Mock<ILogger<RuntimeDrainManager>> logger = new();
        logger.Setup(value => value.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        await using RuntimeDrainManager manager = new(workers.Object, lifetime.Object, time, logger.Object);
        RuntimeDrainReceipt accepted = manager.BeginDrain(RuntimeDrainMode.Phased);

        time.Advance(TimeSpan.FromSeconds(9));
        if (dispose)
        {
            await manager.DisposeAsync();
            await manager.DisposeAsync();
            Assert.Throws<ObjectDisposedException>(() => manager.BeginDrain(RuntimeDrainMode.Immediate));
        }
        else
        {
            stopping.Cancel();
        }

        await manager.ScheduleCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        if (!dispose)
        {
            Assert.Equal(accepted, manager.BeginDrain(RuntimeDrainMode.Phased));
        }

        time.Advance(TimeSpan.FromHours(1));

        workers.Verify(value => value.CloseAdmission(), Times.Once);
        workers.Verify(value => value.BeginDrainingWorkers(It.IsAny<IReadOnlyList<string>>()), Times.Once);
        logger.Verify(value => value.Log(
            LogLevel.Error, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(),
            It.IsAny<Exception>(), It.IsAny<Func<It.IsAnyType, Exception, string>>()), Times.Never);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PhasedDrain_SelectionFailureOnlySuppressesExpectedShutdownDisposal(bool shutdown, bool registryDisposed)
    {
        FakeTimeProvider time = new();
        using CancellationTokenSource stopping = new();
        Mock<IHostApplicationLifetime> lifetime = new();
        lifetime.SetupGet(value => value.ApplicationStopping).Returns(stopping.Token);
        Mock<IRuntimeDrainWorkerManager> workers = new(MockBehavior.Strict);
        workers.Setup(value => value.CloseAdmission()).Returns(new RuntimeDrainStart(
            ["non-http-1", "non-http-2"], ["http-1"]));
        Exception failure = registryDisposed
            ? new ObjectDisposedException(nameof(WorkerChannelRegistry))
            : new InvalidOperationException("Selection failed.");
        int selectionCount = 0;
        workers.Setup(value => value.BeginDrainingWorkers(It.IsAny<IReadOnlyList<string>>()))
            .Callback(() =>
            {
                if (Interlocked.Increment(ref selectionCount) == 2)
                {
                    if (shutdown)
                    {
                        stopping.Cancel();
                    }

                    throw failure;
                }
            });
        Mock<ILogger<RuntimeDrainManager>> logger = new();
        logger.Setup(value => value.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        await using RuntimeDrainManager manager = new(workers.Object, lifetime.Object, time, logger.Object);
        manager.BeginDrain(RuntimeDrainMode.Phased);

        time.Advance(TimeSpan.FromSeconds(10));
        await manager.ScheduleCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        time.Advance(TimeSpan.FromHours(1));

        workers.Verify(value => value.BeginDrainingWorkers(It.IsAny<IReadOnlyList<string>>()), Times.Exactly(2));
        logger.Verify(value => value.Log(
            LogLevel.Error, It.Is<EventId>(eventId => eventId.Id == 2), It.IsAny<It.IsAnyType>(),
            failure, It.IsAny<Func<It.IsAnyType, Exception, string>>()),
            shutdown && registryDisposed ? Times.Never() : Times.Once());
    }

    [Theory]
    [InlineData(RuntimeDrainMode.Phased, 1, false)]
    [InlineData(RuntimeDrainMode.Immediate, 1, false)]
    [InlineData(RuntimeDrainMode.Phased, 2, false)]
    [InlineData(RuntimeDrainMode.Phased, 2, true)]
    public async Task SelectionFailure_ReplayRethrowsWithoutReselectingWorkers(
        RuntimeDrainMode initialMode,
        int failOnSelection,
        bool escalate)
    {
        FakeTimeProvider time = new();
        InvalidOperationException failure = new("Selection failed after partially draining a batch.");
        int selectionCount = 0;
        HashSet<string> selected = new(StringComparer.Ordinal);
        Mock<IRuntimeDrainWorkerManager> workers = new(MockBehavior.Strict);
        workers.Setup(value => value.CloseAdmission()).Returns(new RuntimeDrainStart(
            ["non-http-1", "non-http-2", "non-http-3", "non-http-4", "non-http-5"], ["http-1"]));
        workers.Setup(value => value.BeginDrainingWorkers(It.IsAny<IReadOnlyList<string>>()))
            .Callback<IReadOnlyList<string>>(workerIds =>
            {
                if (++selectionCount == failOnSelection)
                {
                    selected.Add(workerIds[0]);
                    throw failure;
                }

                selected.UnionWith(workerIds);
            });
        await using RuntimeDrainManager manager = new(
            workers.Object, Mock.Of<IHostApplicationLifetime>(), time, NullLogger<RuntimeDrainManager>.Instance);

        if (failOnSelection == 1)
        {
            Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => manager.BeginDrain(initialMode)));
        }
        else
        {
            manager.BeginDrain(initialMode);
            if (escalate)
            {
                Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => manager.BeginDrain(RuntimeDrainMode.Immediate)));
            }
            else
            {
                time.Advance(TimeSpan.FromSeconds(10));
            }
        }

        await manager.ScheduleCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.WhenAll(Enumerable.Range(0, 16).Select(index => Task.Run(() =>
        {
            RuntimeDrainMode mode = index % 2 == 0 ? RuntimeDrainMode.Phased : RuntimeDrainMode.Immediate;
            Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => manager.BeginDrain(mode)));
        }))).WaitAsync(TimeSpan.FromSeconds(5));
        time.Advance(TimeSpan.FromHours(2));

        InvalidOperationException finalFailure = Assert.Throws<InvalidOperationException>(
            () => manager.BeginDrain(initialMode));
        Assert.Same(failure, finalFailure);
        Assert.InRange(selected.Count, 1, 5);
        workers.Verify(value => value.CloseAdmission(), Times.Once);
        workers.Verify(value => value.BeginDrainingWorkers(It.IsAny<IReadOnlyList<string>>()), Times.Exactly(failOnSelection));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentReplayDuringInitialSelection_WaitsForSelectionResult(bool failSelection)
    {
        FakeTimeProvider time = new();
        InvalidOperationException failure = new("Initial selection failed.");
        TaskCompletionSource selectionEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource replayStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim finishSelection = new();
        Mock<IRuntimeDrainWorkerManager> workers = new(MockBehavior.Strict);
        workers.Setup(value => value.CloseAdmission()).Returns(new RuntimeDrainStart(["non-http-1"], ["http-1"]));
        workers.Setup(value => value.BeginDrainingWorkers(It.IsAny<IReadOnlyList<string>>()))
            .Callback(() =>
            {
                selectionEntered.TrySetResult();
                Assert.True(finishSelection.Wait(TimeSpan.FromSeconds(5)));
                if (failSelection)
                {
                    throw failure;
                }
            });
        await using RuntimeDrainManager manager = new(
            workers.Object, Mock.Of<IHostApplicationLifetime>(), time, NullLogger<RuntimeDrainManager>.Instance);

        Task<RuntimeDrainReceipt> initial = Task.Run(() => manager.BeginDrain(RuntimeDrainMode.Phased));
        await selectionEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task<RuntimeDrainReceipt> replay = Task.Run(() =>
        {
            replayStarted.TrySetResult();
            return manager.BeginDrain(RuntimeDrainMode.Phased);
        });
        await replayStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        finishSelection.Set();

        if (failSelection)
        {
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => initial));
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => replay));
        }
        else
        {
            RuntimeDrainReceipt initialReceipt = await initial.WaitAsync(TimeSpan.FromSeconds(5));
            RuntimeDrainReceipt replayReceipt = await replay.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(initialReceipt, replayReceipt);
        }

        workers.Verify(value => value.CloseAdmission(), Times.Once);
        workers.Verify(value => value.BeginDrainingWorkers(It.IsAny<IReadOnlyList<string>>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentImmediateReplayDuringEscalation_WaitsForSelectionResult(bool failSelection)
    {
        FakeTimeProvider time = new();
        InvalidOperationException failure = new("Immediate selection failed.");
        TaskCompletionSource escalationEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource replayStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim finishEscalation = new();
        int selectionCount = 0;
        Mock<IRuntimeDrainWorkerManager> workers = new(MockBehavior.Strict);
        workers.Setup(value => value.CloseAdmission()).Returns(new RuntimeDrainStart(
            ["non-http-1", "non-http-2", "non-http-3", "non-http-4", "non-http-5"], ["http-1"]));
        workers.Setup(value => value.BeginDrainingWorkers(It.IsAny<IReadOnlyList<string>>()))
            .Callback(() =>
            {
                if (Interlocked.Increment(ref selectionCount) == 2)
                {
                    escalationEntered.TrySetResult();
                    Assert.True(finishEscalation.Wait(TimeSpan.FromSeconds(5)));
                    if (failSelection)
                    {
                        throw failure;
                    }
                }
            });
        await using RuntimeDrainManager manager = new(
            workers.Object, Mock.Of<IHostApplicationLifetime>(), time, NullLogger<RuntimeDrainManager>.Instance);
        RuntimeDrainReceipt phased = manager.BeginDrain(RuntimeDrainMode.Phased);

        Task<RuntimeDrainReceipt> escalation = Task.Run(() => manager.BeginDrain(RuntimeDrainMode.Immediate));
        await escalationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task<RuntimeDrainReceipt> replay = Task.Run(() =>
        {
            replayStarted.TrySetResult();
            return manager.BeginDrain(RuntimeDrainMode.Immediate);
        });
        await replayStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        finishEscalation.Set();

        if (failSelection)
        {
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => escalation));
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => replay));
        }
        else
        {
            RuntimeDrainReceipt escalationReceipt = await escalation.WaitAsync(TimeSpan.FromSeconds(5));
            RuntimeDrainReceipt replayReceipt = await replay.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(RuntimeDrainMode.Immediate, escalationReceipt.DrainMode);
            Assert.Equal(phased.AcceptedAtUtc, escalationReceipt.AcceptedAtUtc);
            Assert.Equal(escalationReceipt, replayReceipt);
        }

        workers.Verify(value => value.CloseAdmission(), Times.Once);
        workers.Verify(value => value.BeginDrainingWorkers(It.IsAny<IReadOnlyList<string>>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task PhasedDrain_SchedulingFailureIsPreservedOnReplay(int failOnTimer)
    {
        FakeTimeProvider time = new();
        InvalidOperationException failure = new("Scheduling failed.");
        int timerCount = 0;
        TaskCompletionSource firstTimerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Mock<TimeProvider> timeProvider = new();
        timeProvider.Setup(value => value.GetUtcNow()).Returns(time.GetUtcNow);
        timeProvider.Setup(value => value.GetTimestamp()).Returns(time.GetTimestamp);
        timeProvider.SetupGet(value => value.TimestampFrequency).Returns(time.TimestampFrequency);
        timeProvider.Setup(value => value.CreateTimer(
                It.IsAny<TimerCallback>(), It.IsAny<object>(), It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>()))
            .Returns<TimerCallback, object, TimeSpan, TimeSpan>((callback, state, dueTime, period) =>
            {
                int currentTimer = ++timerCount;
                firstTimerStarted.TrySetResult();
                if (currentTimer == failOnTimer)
                {
                    throw failure;
                }

                return time.CreateTimer(callback, state, dueTime, period);
            });
        Mock<IRuntimeDrainWorkerManager> workers = new(MockBehavior.Strict);
        workers.Setup(value => value.CloseAdmission()).Returns(new RuntimeDrainStart(
            ["non-http-1", "non-http-2", "non-http-3"], ["http-1"]));
        workers.Setup(value => value.BeginDrainingWorkers(It.IsAny<IReadOnlyList<string>>()));
        await using RuntimeDrainManager manager = new(
            workers.Object, Mock.Of<IHostApplicationLifetime>(), timeProvider.Object, NullLogger<RuntimeDrainManager>.Instance);

        if (failOnTimer == 1)
        {
            Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => manager.BeginDrain(RuntimeDrainMode.Phased)));
        }
        else
        {
            manager.BeginDrain(RuntimeDrainMode.Phased);
            await firstTimerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            time.Advance(TimeSpan.FromSeconds(10));
        }

        await manager.ScheduleCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => manager.BeginDrain(RuntimeDrainMode.Phased)));
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => manager.BeginDrain(RuntimeDrainMode.Immediate)));
        time.Advance(TimeSpan.FromHours(2));

        workers.Verify(value => value.CloseAdmission(), Times.Once);
        workers.Verify(value => value.BeginDrainingWorkers(It.IsAny<IReadOnlyList<string>>()), Times.Exactly(failOnTimer));
        Assert.Equal(failOnTimer, timerCount);
    }

    [Fact]
    public async Task PhasedDrain_SelectionFailureIsVisibleBeforeScheduleFinishes()
    {
        FakeTimeProvider time = new();
        InvalidOperationException failure = new("Selection failed.");
        Mock<IRuntimeDrainWorkerManager> workers = new(MockBehavior.Strict);
        workers.Setup(value => value.CloseAdmission()).Returns(new RuntimeDrainStart(
            ["non-http-1", "non-http-2"], ["http-1"]));
        workers.SetupSequence(value => value.BeginDrainingWorkers(It.IsAny<IReadOnlyList<string>>()))
            .Pass()
            .Throws(failure);
        Mock<ILogger<RuntimeDrainManager>> logger = new();
        logger.Setup(value => value.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        TaskCompletionSource logging = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim finishLogging = new();
        logger.Setup(value => value.Log(
                LogLevel.Error, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(),
                failure, It.IsAny<Func<It.IsAnyType, Exception, string>>()))
            .Callback(() =>
            {
                logging.TrySetResult();
                Assert.True(finishLogging.Wait(TimeSpan.FromSeconds(5)));
            });
        await using RuntimeDrainManager manager = new(
            workers.Object, Mock.Of<IHostApplicationLifetime>(), time, logger.Object);
        // The blocking logger must not occupy xUnit's synchronization context.
        await Task.Run(() => manager.BeginDrain(RuntimeDrainMode.Phased));

        Task advance = Task.Run(() => time.Advance(TimeSpan.FromSeconds(10)));
        try
        {
            await logging.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(manager.ScheduleCompletion.IsCompleted);
            Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => manager.BeginDrain(RuntimeDrainMode.Phased)));
            Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => manager.BeginDrain(RuntimeDrainMode.Immediate)));
        }
        finally
        {
            finishLogging.Set();
        }

        await advance.WaitAsync(TimeSpan.FromSeconds(5));
        await manager.ScheduleCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        workers.Verify(value => value.BeginDrainingWorkers(It.IsAny<IReadOnlyList<string>>()), Times.Exactly(2));
    }

    [Fact]
    public async Task DisposeAsync_DoesNotHoldOperationLockWhileCancellationCallbacksRun()
    {
        TaskCompletionSource callbackEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim finishCallback = new();
        Mock<ITimer> timer = new();
        TaskCompletionSource timerCreated = new(TaskCreationOptions.RunContinuationsAsynchronously);
        timer.Setup(value => value.Dispose()).Callback(() =>
        {
            callbackEntered.TrySetResult();
            Assert.True(finishCallback.Wait(TimeSpan.FromSeconds(5)));
        });
        Mock<TimeProvider> time = new() { CallBase = true };
        time.Setup(value => value.CreateTimer(
                It.IsAny<TimerCallback>(), It.IsAny<object>(), It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>()))
            .Callback<TimerCallback, object, TimeSpan, TimeSpan>((_, _, _, _) => timerCreated.TrySetResult())
            .Returns(timer.Object);
        Mock<IRuntimeDrainWorkerManager> workers = new(MockBehavior.Strict);
        workers.Setup(value => value.CloseAdmission()).Returns(new RuntimeDrainStart(
            ["non-http-1", "non-http-2"], ["http-1"]));
        workers.Setup(value => value.BeginDrainingWorkers(It.IsAny<IReadOnlyList<string>>()));
        await using RuntimeDrainManager manager = new(
            workers.Object, Mock.Of<IHostApplicationLifetime>(), time.Object, NullLogger<RuntimeDrainManager>.Instance);
        manager.BeginDrain(RuntimeDrainMode.Phased);
        await timerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Task disposal = manager.DisposeAsync().AsTask();
        try
        {
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Run(() => Assert.Throws<ObjectDisposedException>(() => manager.BeginDrain(RuntimeDrainMode.Immediate)))
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(disposal.IsCompleted);
        }
        finally
        {
            finishCallback.Set();
        }

        await disposal.WaitAsync(TimeSpan.FromSeconds(5));
        workers.Verify(value => value.BeginDrainingWorkers(It.IsAny<IReadOnlyList<string>>()), Times.Once);
    }

    private sealed class RecordingWorkerManager : IRuntimeDrainWorkerManager
    {
        private readonly string[] _allWorkerIds;
        private readonly HashSet<string> _selectedWorkerIds = new(StringComparer.Ordinal);
        private readonly Lock _selectionLock = new();
        private readonly List<string[]> _selections = [];
        private readonly TaskCompletionSource _selectionCompleted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly RuntimeDrainStart _start;

        public RecordingWorkerManager(
            IReadOnlyList<string> nonHttpWorkerIds,
            IReadOnlyList<string> httpWorkerIds)
        {
            _start = new(nonHttpWorkerIds, httpWorkerIds);
            _allWorkerIds = [.. nonHttpWorkerIds, .. httpWorkerIds];
        }

        public Task SelectionCompleted => _selectionCompleted.Task;

        public IReadOnlyList<string[]> Selections
        {
            get
            {
                lock (_selectionLock)
                {
                    return [.. _selections];
                }
            }
        }

        public RuntimeDrainStart CloseAdmission() => _start;

        public void BeginDrainingWorkers(IReadOnlyList<string> workerIds)
        {
            lock (_selectionLock)
            {
                string[] selection = [.. workerIds];
                _selections.Add(selection);
                _selectedWorkerIds.UnionWith(selection);
                if (_selectedWorkerIds.Count == _allWorkerIds.Length)
                {
                    _selectionCompleted.TrySetResult();
                }
            }
        }
    }

    private sealed class AcceleratedTimeProvider : TimeProvider
    {
        private const long Scale = 1000;
        private readonly long _originTimestamp = Stopwatch.GetTimestamp();

        public override long TimestampFrequency => Stopwatch.Frequency;

        public override long GetTimestamp()
            => _originTimestamp +
                ((Stopwatch.GetTimestamp() - _originTimestamp) * Scale);

        public override ITimer CreateTimer(
            TimerCallback callback,
            object state,
            TimeSpan dueTime,
            TimeSpan period)
            => TimeProvider.System.CreateTimer(
                callback,
                state,
                Accelerate(dueTime),
                Accelerate(period));

        private static TimeSpan Accelerate(TimeSpan value)
            => value == Timeout.InfiniteTimeSpan
                ? value
                : TimeSpan.FromTicks(Math.Max(1, value.Ticks / Scale));
    }
}
