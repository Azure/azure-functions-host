// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.WebJobs.Script;
using Microsoft.Azure.WebJobs.Script.Description;
using Microsoft.Azure.WebJobs.Script.Grpc;
using Microsoft.Azure.WebJobs.Script.Grpc.Messages;
using Microsoft.Azure.WebJobs.Script.Metrics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Azure.Functions.Rpc.Client.Tests;

public sealed partial class RpcClientFunctionInvocationDispatcherTests
{
    [Fact]
    public async Task InvokeAsync_HttpAdmissionIsFifoIncludingNewArrivals()
    {
        await using ClientWorkerChannelTestHarness worker = await CreateLimitedWorkerAsync("worker", 1);
        FunctionMetadata function = CreateHttpGroupFunction();
        await PrepareReadyChannelAsync(worker, function);
        PublishReady(worker.Channel);
        using RpcClientFunctionInvocationDispatcher dispatcher = CreateDispatcher();
        await dispatcher.InitializeAsync([function]);
        ScriptInvocationContext active = CreateInvocation(function);
        await dispatcher.InvokeAsync(active);
        await ReadInvocationAsync(worker);
        ScriptInvocationContext[] queued = [.. Enumerable.Range(0, 5).Select(_ => CreateInvocation(function))];
        Task[] dispatches = [.. queued.Select(dispatcher.InvokeAsync)];
        Assert.All(dispatches, task => Assert.False(task.IsCompleted));

        await CompleteInvocationAsync(worker, active);
        ScriptInvocationContext newcomer = CreateInvocation(function);
        Task newcomerDispatch = dispatcher.InvokeAsync(newcomer);

        for (int i = 0; i < queued.Length; i++)
        {
            await dispatches[i].WaitAsync(TestTimeout);
            Assert.Equal(queued[i].ExecutionContext.InvocationId.ToString(), (await ReadInvocationAsync(worker)).InvocationId);
            Assert.False(newcomerDispatch.IsCompleted);
            await CompleteInvocationAsync(worker, queued[i]);
        }

        await newcomerDispatch.WaitAsync(TestTimeout);
        Assert.Equal(newcomer.ExecutionContext.InvocationId.ToString(), (await ReadInvocationAsync(worker)).InvocationId);
        await CompleteInvocationAsync(worker, newcomer);
        Assert.False(worker.Transport.Requests.TryPeek(out _));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task InvokeAsync_PreCanceledHttpInvocationHonorsWorkerCancellationPolicy(bool handlesCancellation, bool sendCanceled)
    {
        await using ClientWorkerChannelTestHarness worker = await ClientWorkerChannelTestHarness.CreateAsync(
            "worker", functionGroupName: "http", maxHttpConcurrency: "1", handlesInvocationCancel: handlesCancellation);
        FunctionMetadata function = CreateHttpGroupFunction();
        await PrepareReadyChannelAsync(worker, function);
        PublishReady(worker.Channel);
        worker.Channel.JobHostOptions.Value.SendCanceledInvocationsToWorker = sendCanceled;
        using RpcClientFunctionInvocationDispatcher dispatcher = CreateDispatcher();
        await dispatcher.InitializeAsync([function]);
        ScriptInvocationContext invocation = CreateInvocation(function, new CancellationToken(canceled: true));

        await dispatcher.InvokeAsync(invocation).WaitAsync(TestTimeout);

        if (handlesCancellation && sendCanceled)
        {
            string invocationId = invocation.ExecutionContext.InvocationId.ToString();
            Assert.Equal(invocationId, (await ReadInvocationAsync(worker)).InvocationId);
            StreamingMessage cancel = await worker.ReadRequestAsync(StreamingMessage.ContentOneofCase.InvocationCancel);
            Assert.Equal(invocationId, cancel.InvocationCancel.InvocationId);
            await CompleteInvocationAsync(worker, invocation);
            await invocation.ResultSource.Task.WaitAsync(TestTimeout);
        }
        else
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => invocation.ResultSource.Task.WaitAsync(TestTimeout));
            Assert.False(worker.Transport.Requests.TryPeek(out _));
        }
    }

    [Fact]
    public async Task InvokeAsync_PreCanceledHttpInvocationDoesNotWaitForCapacity()
    {
        await using ClientWorkerChannelTestHarness worker = await ClientWorkerChannelTestHarness.CreateAsync(
            "worker", functionGroupName: "http", maxHttpConcurrency: "1", handlesInvocationCancel: true);
        FunctionMetadata function = CreateHttpGroupFunction();
        await PrepareReadyChannelAsync(worker, function);
        PublishReady(worker.Channel);
        worker.Channel.JobHostOptions.Value.SendCanceledInvocationsToWorker = true;
        using RpcClientFunctionInvocationDispatcher dispatcher = CreateDispatcher();
        await dispatcher.InitializeAsync([function]);
        ScriptInvocationContext active = CreateInvocation(function);
        await dispatcher.InvokeAsync(active);
        await ReadInvocationAsync(worker);
        ScriptInvocationContext next = CreateInvocation(function);
        ScriptInvocationContext canceled = CreateInvocation(function, new CancellationToken(canceled: true));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatcher.InvokeAsync(canceled).WaitAsync(TestTimeout));
        Assert.False(worker.Transport.Requests.TryPeek(out _));

        await CompleteInvocationAsync(worker, active);
        await dispatcher.InvokeAsync(next).WaitAsync(TestTimeout);
        Assert.Equal(next.ExecutionContext.InvocationId.ToString(), (await ReadInvocationAsync(worker)).InvocationId);
        await CompleteInvocationAsync(worker, next);
    }

    [Fact]
    public async Task InvokeAsync_PreCanceledHttpInvocationDoesNotBypassHeldFifoTurn()
    {
        await using ClientWorkerChannelTestHarness worker = await ClientWorkerChannelTestHarness.CreateAsync(
            "worker", functionGroupName: "http", maxHttpConcurrency: "1", handlesInvocationCancel: true);
        FunctionMetadata function = CreateHttpGroupFunction();
        await PrepareReadyChannelAsync(worker, function);
        PublishReady(worker.Channel);
        worker.Channel.JobHostOptions.Value.SendCanceledInvocationsToWorker = true;
        using RpcClientFunctionInvocationDispatcher dispatcher = CreateDispatcher();
        await dispatcher.InitializeAsync([function]);
        TaskCompletionSource sampling = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int samples = 0;
        _registry.Setup(registry => registry.GetReadyChannelsAsync()).Returns(() =>
        {
            if (Interlocked.Increment(ref samples) == 1)
            {
                sampling.SetResult();
                resume.Task.WaitAsync(TestTimeout).GetAwaiter().GetResult();
            }

            return new ValueTask<IReadOnlyList<WorkerChannel>>([worker.Channel]);
        });
        ScriptInvocationContext earlier = CreateInvocation(function);
        Task earlierDispatch = Task.Run(() => dispatcher.InvokeAsync(earlier));

        try
        {
            await sampling.Task.WaitAsync(TestTimeout);
            Assert.True(worker.Channel.GetCapacityAvailableAsync().IsCompletedSuccessfully);
            ScriptInvocationContext canceled = CreateInvocation(function, new CancellationToken(canceled: true));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatcher.InvokeAsync(canceled).WaitAsync(TestTimeout));
            Assert.False(worker.Transport.Requests.TryPeek(out _));
        }
        finally
        {
            resume.SetResult();
        }

        await earlierDispatch.WaitAsync(TestTimeout);
        Assert.Equal(earlier.ExecutionContext.InvocationId.ToString(), (await ReadInvocationAsync(worker)).InvocationId);
        await CompleteInvocationAsync(worker, earlier);
    }

    [Fact]
    public async Task ShutdownAsync_PreCanceledHttpInvocationCannotPostAfterDrainSnapshot()
    {
        await using ClientWorkerChannelTestHarness worker = await ClientWorkerChannelTestHarness.CreateAsync(
            "worker", functionGroupName: "http", maxHttpConcurrency: "1", handlesInvocationCancel: true);
        FunctionMetadata function = CreateHttpGroupFunction();
        await PrepareReadyChannelAsync(worker, function);
        PublishReady(worker.Channel);
        worker.Channel.JobHostOptions.Value.SendCanceledInvocationsToWorker = true;
        TaskCompletionSource beforePost = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Mock<IWorkerInvocationTracker> tracker = new();
        tracker.Setup(value => value.TryDispatchInvocation(It.IsAny<string>(), "worker", It.IsAny<Func<bool>>()))
            .Returns((string invocationId, string workerId, Func<bool> dispatch) =>
            {
                beforePost.SetResult();
                resume.Task.WaitAsync(TestTimeout).GetAwaiter().GetResult();
                return dispatch();
            });
        using RpcClientFunctionInvocationDispatcher dispatcher = CreateDispatcher(invocationTracker: tracker.Object);
        await dispatcher.InitializeAsync([function]);
        ScriptInvocationContext invocation = CreateInvocation(function, new CancellationToken(canceled: true));
        Task pending = Task.Run(() => dispatcher.InvokeAsync(invocation));

        try
        {
            await beforePost.Task.WaitAsync(TestTimeout);
            await dispatcher.ShutdownAsync().WaitAsync(TestTimeout);
        }
        finally
        {
            resume.SetResult();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TestTimeout));
        Assert.False(worker.Transport.Requests.TryPeek(out _));
    }

    [Fact]
    public async Task WaitForCapacityChangeAsync_CancellationDetachesFromPendingSignals()
    {
        Task registryChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        using CancellationTokenSource cancellation = new();
        (Task wait, WeakReference<Task> capacityAvailable) = StartCapacityWait(registryChanged, cancellation.Token);
        Assert.False(wait.IsCompleted);

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(TestTimeout));

        // An abandoned WhenAny would still be rooted through the registry task and keep the capacity task alive.
        // WhenAny can publish its winner before it removes the losing continuations.
        Assert.True(SpinWait.SpinUntil(() =>
        {
            GC.Collect();
            return !capacityAvailable.TryGetTarget(out _);
        }, TestTimeout), "The pending registry signal still roots the capacity signal after cancellation.");
        Assert.False(registryChanged.IsCompleted);
        GC.KeepAlive(registryChanged);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (Task Wait, WeakReference<Task> CapacityAvailable) StartCapacityWait(Task registryChanged, CancellationToken cancellationToken)
    {
        Task capacityAvailable = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        return (RpcClientInvocationScheduler.WaitForCapacityChangeAsync([registryChanged, capacityAvailable], cancellationToken), new(capacityAvailable));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvokeAsync_CanceledHttpWaiterDoesNotBlockNextTurn(bool cancelHead)
    {
        await using ClientWorkerChannelTestHarness worker = await CreateLimitedWorkerAsync("worker", 1);
        FunctionMetadata function = CreateHttpGroupFunction();
        await PrepareReadyChannelAsync(worker, function);
        PublishReady(worker.Channel);
        using RpcClientFunctionInvocationDispatcher dispatcher = CreateDispatcher();
        await dispatcher.InitializeAsync([function]);
        ScriptInvocationContext active = CreateInvocation(function);
        await dispatcher.InvokeAsync(active);
        await ReadInvocationAsync(worker);
        using CancellationTokenSource cancellation = new();
        ScriptInvocationContext first = CreateInvocation(function, cancelHead ? cancellation.Token : default);
        ScriptInvocationContext second = CreateInvocation(function, cancelHead ? default : cancellation.Token);
        Task firstDispatch = dispatcher.InvokeAsync(first);
        Task secondDispatch = dispatcher.InvokeAsync(second);
        ScriptInvocationContext last = CreateInvocation(function);
        Task lastDispatch = dispatcher.InvokeAsync(last);
        Task capacityAvailable = worker.Channel.GetCapacityAvailableAsync();
        Task registryChanged = _registry.Object.GetChangeTask();

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => (cancelHead ? firstDispatch : secondDispatch).WaitAsync(TestTimeout));
        Assert.Same(capacityAvailable, worker.Channel.GetCapacityAvailableAsync());
        Assert.False(capacityAvailable.IsCompleted);
        Assert.False(registryChanged.IsCompleted);
        Assert.False(worker.Transport.Requests.TryPeek(out _));
        await CompleteInvocationAsync(worker, active);
        await (cancelHead ? secondDispatch : firstDispatch).WaitAsync(TestTimeout);
        ScriptInvocationContext next = cancelHead ? second : first;
        Assert.Equal(next.ExecutionContext.InvocationId.ToString(), (await ReadInvocationAsync(worker)).InvocationId);
        Assert.False(lastDispatch.IsCompleted);
        await CompleteInvocationAsync(worker, next);
        await lastDispatch.WaitAsync(TestTimeout);
        Assert.Equal(last.ExecutionContext.InvocationId.ToString(), (await ReadInvocationAsync(worker)).InvocationId);
        await CompleteInvocationAsync(worker, last);
        Assert.False(worker.Transport.Requests.TryPeek(out _));
    }

    [Fact]
    public async Task InvokeAsync_CancellationRacingTurnGrantDoesNotLeakAdmission()
    {
        await using ClientWorkerChannelTestHarness worker = await CreateLimitedWorkerAsync("worker", 1);
        FunctionMetadata function = CreateHttpGroupFunction();
        await PrepareReadyChannelAsync(worker, function);
        PublishReady(worker.Channel);
        using RpcClientFunctionInvocationDispatcher dispatcher = CreateDispatcher();
        await dispatcher.InitializeAsync([function]);

        for (int i = 0; i < 10; i++)
        {
            ScriptInvocationContext active = CreateInvocation(function);
            await dispatcher.InvokeAsync(active);
            await ReadInvocationAsync(worker);
            ScriptInvocationContext head = CreateInvocation(function);
            Task headDispatch = dispatcher.InvokeAsync(head);
            using CancellationTokenSource cancellation = new();
            Task canceled = dispatcher.InvokeAsync(CreateInvocation(function, cancellation.Token));
            ScriptInvocationContext last = CreateInvocation(function);
            Task lastDispatch = dispatcher.InvokeAsync(last);

            await Task.WhenAll(
                Task.Run(() => CompleteInvocationAsync(worker, active)),
                Task.Run(cancellation.Cancel)).WaitAsync(TestTimeout);

            await headDispatch.WaitAsync(TestTimeout);
            Assert.Equal(head.ExecutionContext.InvocationId.ToString(), (await ReadInvocationAsync(worker)).InvocationId);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.WaitAsync(TestTimeout));
            Assert.False(lastDispatch.IsCompleted);
            await CompleteInvocationAsync(worker, head);
            await lastDispatch.WaitAsync(TestTimeout);
            Assert.Equal(last.ExecutionContext.InvocationId.ToString(), (await ReadInvocationAsync(worker)).InvocationId);
            await CompleteInvocationAsync(worker, last);
            Assert.False(worker.Transport.Requests.TryPeek(out _));
        }
    }

    [Fact]
    public async Task InvokeAsync_CancellationAfterTurnGrantDisposesUntransferredLease()
    {
        await using ClientWorkerChannelTestHarness worker = await CreateLimitedWorkerAsync("worker", 1);
        FunctionMetadata function = CreateHttpGroupFunction();
        await PrepareReadyChannelAsync(worker, function);
        PublishReady(worker.Channel);
        using RpcClientFunctionInvocationDispatcher dispatcher = CreateDispatcher();
        await dispatcher.InitializeAsync([function]);
        using CancellationTokenSource cancellation = new();
        AsyncLocal<bool> canceledCaller = new();
        int samples = 0;
        _registry.Setup(registry => registry.GetReadyChannelsAsync()).Returns(() =>
        {
            // This caller samples once while queued, then again after its turn has been granted.
            if (canceledCaller.Value && Interlocked.Increment(ref samples) == 2)
            {
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            }

            return new ValueTask<IReadOnlyList<WorkerChannel>>(_readyChannels.ToArray());
        });
        ScriptInvocationContext active = CreateInvocation(function);
        await dispatcher.InvokeAsync(active);
        await ReadInvocationAsync(worker);
        ScriptInvocationContext head = CreateInvocation(function);
        Task headDispatch = dispatcher.InvokeAsync(head);
        canceledCaller.Value = true;
        Task canceled = dispatcher.InvokeAsync(CreateInvocation(function, cancellation.Token));
        canceledCaller.Value = false;
        ScriptInvocationContext last = CreateInvocation(function);
        Task lastDispatch = dispatcher.InvokeAsync(last);

        await CompleteInvocationAsync(worker, active);
        await headDispatch.WaitAsync(TestTimeout);
        Assert.Equal(head.ExecutionContext.InvocationId.ToString(), (await ReadInvocationAsync(worker)).InvocationId);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.WaitAsync(TestTimeout));
        Assert.Equal(2, samples);
        Assert.False(lastDispatch.IsCompleted);

        await CompleteInvocationAsync(worker, head);
        await lastDispatch.WaitAsync(TestTimeout);
        Assert.Equal(last.ExecutionContext.InvocationId.ToString(), (await ReadInvocationAsync(worker)).InvocationId);
        await CompleteInvocationAsync(worker, last);
        Assert.False(worker.Transport.Requests.TryPeek(out _));
    }

    [Fact]
    public async Task InvokeAsync_HttpFifoDoesNotSerializeExecution()
    {
        await using ClientWorkerChannelTestHarness worker = await CreateLimitedWorkerAsync("worker", 2);
        FunctionMetadata function = CreateHttpGroupFunction();
        await PrepareReadyChannelAsync(worker, function);
        PublishReady(worker.Channel);
        using RpcClientFunctionInvocationDispatcher dispatcher = CreateDispatcher();
        await dispatcher.InitializeAsync([function]);
        ScriptInvocationContext first = CreateInvocation(function);
        ScriptInvocationContext second = CreateInvocation(function);
        ScriptInvocationContext third = CreateInvocation(function);

        await dispatcher.InvokeAsync(first).WaitAsync(TestTimeout);
        await dispatcher.InvokeAsync(second).WaitAsync(TestTimeout);
        await ReadInvocationAsync(worker);
        await ReadInvocationAsync(worker);
        Task waiting = dispatcher.InvokeAsync(third);
        Assert.False(waiting.IsCompleted);
        Assert.False(first.ResultSource.Task.IsCompleted);
        Assert.False(second.ResultSource.Task.IsCompleted);

        await CompleteInvocationAsync(worker, first);
        await waiting.WaitAsync(TestTimeout);
        await ReadInvocationAsync(worker);
        Assert.False(second.ResultSource.Task.IsCompleted);
        await CompleteInvocationAsync(worker, second);
        await CompleteInvocationAsync(worker, third);
    }

    [Fact]
    public async Task InvokeAsync_BusyHttpQueueDoesNotUseReadinessTimeout()
    {
        await using ClientWorkerChannelTestHarness worker = await CreateLimitedWorkerAsync("worker", 1);
        FunctionMetadata function = CreateHttpGroupFunction();
        await PrepareReadyChannelAsync(worker, function);
        PublishReady(worker.Channel);
        using RpcClientFunctionInvocationDispatcher dispatcher = CreateDispatcher(TimeSpan.FromMilliseconds(30));
        await dispatcher.InitializeAsync([function]);
        ScriptInvocationContext active = CreateInvocation(function);
        await dispatcher.InvokeAsync(active);
        await ReadInvocationAsync(worker);
        ScriptInvocationContext first = CreateInvocation(function);
        ScriptInvocationContext second = CreateInvocation(function);
        Task firstDispatch = dispatcher.InvokeAsync(first);
        Task secondDispatch = dispatcher.InvokeAsync(second);

        await Assert.ThrowsAsync<TimeoutException>(() => firstDispatch.WaitAsync(TimeSpan.FromMilliseconds(100)));
        await Assert.ThrowsAsync<TimeoutException>(() => secondDispatch.WaitAsync(TimeSpan.FromMilliseconds(100)));
        await CompleteInvocationAsync(worker, active);
        await firstDispatch.WaitAsync(TestTimeout);
        await ReadInvocationAsync(worker);
        await CompleteInvocationAsync(worker, first);
        await secondDispatch.WaitAsync(TestTimeout);
        await ReadInvocationAsync(worker);
        await CompleteInvocationAsync(worker, second);
    }

    [Fact]
    public async Task InvokeAsync_FullHttpQueueDoesNotBlockAnotherFunctionGroup()
    {
        await using ClientWorkerChannelTestHarness http = await CreateLimitedWorkerAsync("http-worker", 1);
        FunctionMetadata httpFunction = CreateHttpGroupFunction();
        FunctionMetadata background = new() { Name = "QueueFunction", Language = "external" };
        background.Bindings.Add(new() { Name = "item", Type = "queueTrigger", Direction = BindingDirection.In });
        await using ClientWorkerChannelTestHarness queue = await ClientWorkerChannelTestHarness.CreateAsync(
            "queue-worker", functionGroupName: background.GetFunctionGroup());
        await PrepareReadyChannelAsync(http, httpFunction);
        await PrepareReadyChannelAsync(queue, background);
        PublishReady(http.Channel, queue.Channel);
        using RpcClientFunctionInvocationDispatcher dispatcher = CreateDispatcher();
        await dispatcher.InitializeAsync([httpFunction, background]);
        ScriptInvocationContext active = CreateInvocation(httpFunction);
        await dispatcher.InvokeAsync(active);
        await ReadInvocationAsync(http);
        ScriptInvocationContext waitingHttp = CreateInvocation(httpFunction);
        Task waiting = dispatcher.InvokeAsync(waitingHttp);
        Assert.False(waiting.IsCompleted);

        ScriptInvocationContext otherGroup = CreateInvocation(background);
        await dispatcher.InvokeAsync(otherGroup).WaitAsync(TestTimeout);
        Assert.Equal(otherGroup.ExecutionContext.InvocationId.ToString(), (await ReadInvocationAsync(queue)).InvocationId);
        Assert.False(waiting.IsCompleted);
        await CompleteInvocationAsync(queue, otherGroup);
        await CompleteInvocationAsync(http, active);
        await waiting.WaitAsync(TestTimeout);
        await ReadInvocationAsync(http);
        await CompleteInvocationAsync(http, waitingHttp);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvokeAsync_QueuedHttpRequestKeepsItsOwnMissingWorkerDeadline(bool wrongGroupReady)
    {
        await using ClientWorkerChannelTestHarness other = await ClientWorkerChannelTestHarness.CreateAsync(
            "queue-worker", functionGroupName: FunctionGroups.ForFunction("QueueFunction"));
        FunctionMetadata background = new() { Name = "QueueFunction", Language = "external" };
        background.Bindings.Add(new() { Name = "item", Type = "queueTrigger", Direction = BindingDirection.In });
        await PrepareReadyChannelAsync(other, background);
        if (wrongGroupReady)
        {
            PublishReady(other.Channel);
        }

        using RpcClientFunctionInvocationDispatcher dispatcher = CreateDispatcher(TimeSpan.FromSeconds(2));
        FunctionMetadata function = CreateHttpGroupFunction();
        await dispatcher.InitializeAsync([function]);
        Task first = dispatcher.InvokeAsync(CreateInvocation(function));
        Task second = dispatcher.InvokeAsync(CreateInvocation(function));

        WorkerChannelUnavailableException exception = await Assert.ThrowsAsync<WorkerChannelUnavailableException>(
            () => second.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Contains("http", exception.Message, StringComparison.OrdinalIgnoreCase);
        WorkerChannelUnavailableException firstException = await Assert.ThrowsAsync<WorkerChannelUnavailableException>(
            () => first.WaitAsync(TestTimeout));
        Assert.Contains("http", firstException.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvokeAsync_StoppingDispatcherCancelsAllHttpWaitersWithoutReleasingActiveWork(bool dispose)
    {
        await using ClientWorkerChannelTestHarness worker = await CreateLimitedWorkerAsync("worker", 1);
        FunctionMetadata function = CreateHttpGroupFunction();
        await PrepareReadyChannelAsync(worker, function);
        PublishReady(worker.Channel);
        using RpcClientFunctionInvocationDispatcher original = CreateDispatcher();
        using RpcClientFunctionInvocationDispatcher replacement = CreateDispatcher();
        await original.InitializeAsync([function]);
        await replacement.InitializeAsync([function]);
        ScriptInvocationContext active = CreateInvocation(function);
        await original.InvokeAsync(active);
        await ReadInvocationAsync(worker);
        Task first = original.InvokeAsync(CreateInvocation(function));
        Task second = original.InvokeAsync(CreateInvocation(function));

        if (dispose)
        {
            original.Dispose();
        }
        else
        {
            original.PreShutdown();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TestTimeout));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(TestTimeout));
        Task waiting = replacement.InvokeAsync(CreateInvocation(function));
        Assert.False(waiting.IsCompleted);
        await CompleteInvocationAsync(worker, active);
        await waiting.WaitAsync(TestTimeout);
        await ReadInvocationAsync(worker);
        Assert.False(worker.Transport.Requests.TryPeek(out _));
    }
}
