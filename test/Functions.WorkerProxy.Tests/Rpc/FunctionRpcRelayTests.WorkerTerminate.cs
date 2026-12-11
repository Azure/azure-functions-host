// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Azure.Functions.WorkerProxy.Rpc;
using Azure.Functions.WorkerProxy.State;
using Grpc.Core;
using Microsoft.Azure.WebJobs.Script.Grpc.Messages;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Azure.Functions.WorkerProxy.Tests;

public partial class FunctionRpcRelayTests
{
    [Theory]
    [InlineData(true, true, false, StatusCode.OK)]
    [InlineData(true, true, true, StatusCode.OK)]
    [InlineData(true, false, true, StatusCode.Cancelled)]
    [InlineData(false, true, false, StatusCode.Unavailable)]
    public async Task WorkerTerminate_DrainedWorkerCloseFinishesRuntimeStreamCleanly(
        bool drain, bool terminate, bool cancelWorker, StatusCode expectedStatus)
    {
        await using WorkerProxyWebApplicationFactory factory = CreateFactory();
        using CancellationTokenSource timeout = new(TestTimeout);
        using CancellationTokenSource workerCancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        await using RelayClient runtime = CreateClient(factory, FunctionRpcRelaySide.Runtime, timeout.Token);
        await using RelayClient worker = CreateClient(factory, FunctionRpcRelaySide.Worker, workerCancellation.Token);
        await ExchangeAsync(runtime, worker, "terminate", timeout.Token);
        WorkerPodStateManager manager = factory.Services.GetRequiredService<WorkerPodStateManager>();
        Assert.Equal(WorkerAssignmentResult.Created, manager.Assign(CreateWorkerAssignment()));

        if (drain)
        {
            Task<WorkerStatePollResult> change = manager.WaitForChangeAsync(manager.State.Revision, timeout.Token);
            await runtime.WriteAsync(new() { WorkerDraining = new() }, timeout.Token);
            Assert.True(Assert.IsType<WorkerPodState>((await change).State).IsDraining);
        }

        if (terminate)
        {
            StreamingMessage message = new() { WorkerTerminate = new() };
            await runtime.WriteAsync(message, timeout.Token);
            Assert.Equal(message, await worker.ReadAsync(timeout.Token));
        }

        Task<StatusCode> runtimeStatus = runtime.WaitForTerminationAsync(timeout.Token);
        Assert.False(runtimeStatus.IsCompleted);

        if (cancelWorker)
        {
            await workerCancellation.CancelAsync();
        }
        else
        {
            await worker.CompleteRequestAsync(timeout.Token);
            Assert.Equal(StatusCode.Unavailable, await worker.WaitForTerminationAsync(timeout.Token));
        }

        Assert.Equal(expectedStatus, await runtimeStatus.WaitAsync(timeout.Token));
        FunctionRpcRelay relay = factory.Services.GetRequiredService<FunctionRpcRelay>();
        await WaitForReleaseAsync(relay, timeout.Token);
        FunctionRpcRelayTerminalState closed = Assert.IsType<FunctionRpcRelayTerminalState>(relay.LastTerminalState);
        Assert.Equal(FunctionRpcRelaySide.Worker, closed.Side);
        Assert.Equal(expectedStatus == StatusCode.OK, closed.IsExpectedWorkerClose);
        Assert.False(manager.State.IsWorkerReady);
        Assert.Equal(drain ? WorkerAssignmentState.Terminated : WorkerAssignmentState.Failed, manager.State.AssignmentState);
        Assert.Equal(!drain, WorkerOriginState.FromState(manager.State).IsUnhealthy);
    }

    [Theory]
    [InlineData("forwarded")]
    [InlineData("write-failed")]
    [InlineData("runtime-closed")]
    [InlineData("worker-fault")]
    [InlineData("queued")]
    public async Task WorkerTerminate_OnlyAForwardedCommandAndExpectedWorkerCloseQualify(string outcome)
    {
        WorkerPodStateManager manager = CreatePodStateManager();
        await using FunctionRpcRelay relay = CreateInProcessRelay(manager);
        using CancellationTokenSource timeout = new(TestTimeout);
        Channel<StreamingMessage> runtimeInput = Channel.CreateUnbounded<StreamingMessage>();
        Channel<StreamingMessage> runtimeOutput = Channel.CreateUnbounded<StreamingMessage>();
        Channel<StreamingMessage> workerInput = Channel.CreateUnbounded<StreamingMessage>();
        TaskCompletionSource<StreamingMessage> writeEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource writeFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Mock<IServerStreamWriter<StreamingMessage>> workerWriter = new(MockBehavior.Strict);
        workerWriter.Setup(writer => writer.WriteAsync(It.IsAny<StreamingMessage>(), It.IsAny<CancellationToken>()))
            .Returns((StreamingMessage message, CancellationToken token) =>
            {
                writeEntered.TrySetResult(message);
                return writeFinished.Task.WaitAsync(token);
            });
        Task<FunctionRpcRelayTerminalState> runtime = relay.AttachAsync(FunctionRpcRelaySide.Runtime,
            CreateMessageReader(runtimeInput.Reader), CreateMessageWriter(runtimeOutput.Writer), timeout.Token);
        Task<FunctionRpcRelayTerminalState> worker = relay.AttachAsync(FunctionRpcRelaySide.Worker,
            CreateMessageReader(workerInput.Reader), workerWriter.Object, timeout.Token);

        try
        {
            StreamingMessage start = CreateStartStream();
            await workerInput.Writer.WriteAsync(start, timeout.Token);
            Assert.Equal(start, await runtimeOutput.Reader.ReadAsync(timeout.Token));
            Assert.Equal(WorkerAssignmentResult.Created, manager.Assign(CreateWorkerAssignment()));

            Task<WorkerStatePollResult> change = manager.WaitForChangeAsync(manager.State.Revision, timeout.Token);
            await runtimeInput.Writer.WriteAsync(new() { WorkerDraining = new() }, timeout.Token);
            Assert.True(Assert.IsType<WorkerPodState>((await change).State).IsDraining);

            bool queued = string.Equals(outcome, "queued", StringComparison.Ordinal);
            StreamingMessage message = queued ? CreateMessage("block-writer") : new() { WorkerTerminate = new() };
            await runtimeInput.Writer.WriteAsync(message, timeout.Token);
            Assert.Equal(message, await writeEntered.Task.WaitAsync(timeout.Token));
            if (queued)
            {
                await runtimeInput.Writer.WriteAsync(new() { WorkerTerminate = new() }, timeout.Token);
                StreamingMessage barrier = CreateMessage("after-queued-terminate");
                await workerInput.Writer.WriteAsync(barrier, timeout.Token);
                Assert.Equal(barrier, await runtimeOutput.Reader.ReadAsync(timeout.Token));
            }

            IOException? fault = null;
            FunctionRpcRelaySide expectedSide = FunctionRpcRelaySide.Worker;
            FunctionRpcRelayTerminationReason expectedReason = FunctionRpcRelayTerminationReason.PeerClosed;
            switch (outcome)
            {
                case "forwarded":
                    workerInput.Writer.Complete();
                    Assert.False(runtime.IsCompleted);
                    writeFinished.TrySetResult();
                    break;
                case "write-failed":
                    workerInput.Writer.Complete();
                    writeFinished.TrySetException(new IOException("Terminate was not forwarded."));
                    break;
                case "runtime-closed":
                    workerInput.Writer.Complete();
                    runtimeInput.Writer.Complete();
                    expectedSide = FunctionRpcRelaySide.Runtime;
                    break;
                case "worker-fault":
                    writeFinished.TrySetResult();
                    fault = new("The Worker stream failed.");
                    workerInput.Writer.Complete(fault);
                    expectedReason = FunctionRpcRelayTerminationReason.Faulted;
                    break;
                default:
                    workerInput.Writer.Complete();
                    break;
            }

            FunctionRpcRelayTerminalState terminal = await runtime.WaitAsync(timeout.Token);
            Assert.Equal(expectedSide, terminal.Side);
            if (!string.Equals(outcome, "write-failed", StringComparison.Ordinal))
            {
                Assert.Equal(expectedReason, terminal.Reason);
            }

            if (fault is not null)
            {
                Assert.Same(fault, terminal.Exception);
            }

            Assert.Equal(string.Equals(outcome, "forwarded", StringComparison.Ordinal), terminal.IsExpectedWorkerClose);
            Assert.Same(terminal, await worker.WaitAsync(timeout.Token));
            workerWriter.Verify(writer => writer.WriteAsync(It.IsAny<StreamingMessage>(), It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            writeFinished.TrySetResult();
        }
    }
}
