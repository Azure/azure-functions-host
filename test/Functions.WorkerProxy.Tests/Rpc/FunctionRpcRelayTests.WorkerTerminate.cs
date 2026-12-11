// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Azure.Functions.WorkerProxy.Management;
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
        using HttpClient management = factory.CreateWorkerProxyClient();
        using CancellationTokenSource timeout = new(TestTimeout);
        using CancellationTokenSource workerCancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        await using RelayClient runtime = CreateClient(factory.GetFunctionRpcAddress(FunctionRpcRelaySide.Runtime),
            timeout.Token, CreateRuntimeIdentityHeaders("valid"));
        await using RelayClient worker = CreateClient(factory, FunctionRpcRelaySide.Worker, workerCancellation.Token);
        WorkerAssignRequest assignment = new()
        {
            StartupMode = "Preconfigured",
            FunctionAppName = "test-app",
            FunctionGroupName = "http",
            HttpProxyEndpoint = "worker-pod.example:48801",
            IsAlwaysReady = false,
            Environment = [],
            FunctionAppDirectory = "/home/site/wwwroot",
            ConfigLastModifiedTime = 123456,
            ContentLastModifiedTime = 234567
        };
        await InitializeAndAssignWorkerAsync(worker, runtime, management, assignment, "http://localhost:1234/", timeout.Token);

        if (drain)
        {
            await runtime.WriteAsync(new() { WorkerDraining = new() }, timeout.Token);
            WorkerOriginState state = await ReadManagementStateAsync(management, timeout.Token);
            while (state.Status != WorkerStatus.Draining)
            {
                using HttpResponseMessage changed = await PollManagementStateAsync(management, state, timeout.Token);
                state = await ReadManagementStateAsync(changed, timeout.Token);
            }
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
        WorkerOriginState removed = await WaitForRemovalStateAsync(management, timeout.Token);
        Assert.Equal(WorkerLinkState.Unlinked, removed.Link.State);
        Assert.Equal(!drain, removed.IsUnhealthy);
    }

    [Theory]
    [InlineData("forwarded")]
    [InlineData("write-failed")]
    [InlineData("runtime-closed")]
    [InlineData("runtime-canceling")]
    [InlineData("proxy-stopping")]
    [InlineData("worker-fault")]
    [InlineData("queued")]
    public async Task WorkerTerminate_OnlyAForwardedCommandAndExpectedWorkerCloseQualify(string outcome)
    {
        WorkerPodStateManager manager = CreatePodStateManager();
        await using FunctionRpcRelay relay = CreateInProcessRelay(manager);
        using CancellationTokenSource timeout = new(TestTimeout);
        using CancellationTokenSource runtimeCancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        Channel<StreamingMessage> runtimeInput = Channel.CreateBounded<StreamingMessage>(1);
        Channel<StreamingMessage> runtimeOutput = Channel.CreateUnbounded<StreamingMessage>();
        Channel<StreamingMessage> workerInput = Channel.CreateUnbounded<StreamingMessage>();
        Channel<StreamingMessage> workerOutput = Channel.CreateUnbounded<StreamingMessage>();
        TaskCompletionSource writeFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<CancellationToken> runtimeWriteToken = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Mock<IServerStreamWriter<StreamingMessage>> runtimeWriter = new(MockBehavior.Strict);
        runtimeWriter.Setup(writer => writer.WriteAsync(It.IsAny<StreamingMessage>(), It.IsAny<CancellationToken>()))
            .Returns((StreamingMessage message, CancellationToken token) =>
            {
                runtimeWriteToken.TrySetResult(token);
                return runtimeOutput.Writer.WriteAsync(message, token).AsTask();
            });
        Mock<IServerStreamWriter<StreamingMessage>> workerWriter = new(MockBehavior.Strict);
        workerWriter.Setup(writer => writer.WriteAsync(It.IsAny<StreamingMessage>(), It.IsAny<CancellationToken>()))
            .Returns(async (StreamingMessage message, CancellationToken token) =>
            {
                await workerOutput.Writer.WriteAsync(message, token);
                await writeFinished.Task.WaitAsync(token);
            });
        Task<FunctionRpcRelayTerminalState> runtime = relay.AttachAsync(FunctionRpcRelaySide.Runtime,
            CreateMessageReader(runtimeInput.Reader), runtimeWriter.Object, runtimeCancellation.Token);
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
            Assert.Equal(message, await workerOutput.Reader.ReadAsync(timeout.Token));
            if (queued)
            {
                await runtimeInput.Writer.WriteAsync(new() { WorkerTerminate = new() }, timeout.Token);
                // Reading the first barrier proves the relay queued WorkerTerminate behind the blocked write.
                await runtimeInput.Writer.WriteAsync(CreateMessage("terminate-queue-barrier"), timeout.Token);
                await runtimeInput.Writer.WriteAsync(CreateMessage("after-terminate-queue-barrier"), timeout.Token);
            }

            IOException? fault = null;
            if (string.Equals(outcome, "worker-fault", StringComparison.Ordinal))
            {
                writeFinished.TrySetResult();
                // The next frame cannot reach the same writer until the relay has recorded the terminate write.
                StreamingMessage afterTerminate = CreateMessage("after-terminate");
                await runtimeInput.Writer.WriteAsync(afterTerminate, timeout.Token);
                Assert.Equal(afterTerminate, await workerOutput.Reader.ReadAsync(timeout.Token));
                fault = new("The Worker stream failed.");
            }

            Task<WorkerStatePollResult>? workerRemoval = !queued && fault is null
                ? manager.WaitForChangeAsync(manager.State.Revision, timeout.Token)
                : null;
            workerInput.Writer.Complete(fault);
            if (workerRemoval is not null)
            {
                WorkerPodState removed = Assert.IsType<WorkerPodState>((await workerRemoval).State);
                Assert.False(removed.IsWorkerReady);
                Assert.True(removed.RemovalRequested);
                Assert.False(runtime.IsCompleted);

                switch (outcome)
                {
                    case "forwarded":
                        writeFinished.TrySetResult();
                        break;
                    case "write-failed":
                        writeFinished.TrySetException(new IOException("Terminate was not forwarded."));
                        break;
                    case "runtime-closed":
                        runtimeCancellation.Cancel();
                        break;
                    case "runtime-canceling":
                        await CancelRuntimeBeforeStatusAsync(runtimeCancellation, await runtimeWriteToken.Task.WaitAsync(timeout.Token),
                            writeFinished, runtime, timeout.Token);
                        break;
                    case "proxy-stopping":
                        await relay.StopAsync(timeout.Token);
                        break;
                }
            }

            FunctionRpcRelayTerminalState terminal = await runtime.WaitAsync(timeout.Token);
            FunctionRpcRelayTerminationReason originalReason = fault is null
                ? FunctionRpcRelayTerminationReason.PeerClosed
                : FunctionRpcRelayTerminationReason.Faulted;
            FunctionRpcRelayTerminationReason runtimeReason = string.Equals(outcome, "forwarded", StringComparison.Ordinal)
                ? FunctionRpcRelayTerminationReason.ExpectedWorkerClose
                : originalReason;
            Assert.Equal(FunctionRpcRelaySide.Worker, terminal.Side);
            Assert.Equal(runtimeReason, terminal.Reason);
            Assert.Same(fault, terminal.Exception);
            FunctionRpcRelayTerminalState workerResult = await worker.WaitAsync(timeout.Token);
            Assert.Equal(originalReason, workerResult.Reason);
            Assert.False(workerOutput.Reader.TryRead(out _));
        }
        finally
        {
            writeFinished.TrySetResult();
        }
    }

    private static async Task CancelRuntimeBeforeStatusAsync(
        CancellationTokenSource runtimeCancellation, CancellationToken runtimeStreamToken,
        TaskCompletionSource writeFinished, Task runtime, CancellationToken cancellationToken)
    {
        TaskCompletionSource runtimeClosing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration closing = runtimeStreamToken.Register(() => runtimeClosing.TrySetResult());
        await runtimeClosing.Task.WaitAsync(cancellationToken);

        // The Host token is canceled, but defer propagation to the already-registered relay wait.
        TaskCompletionSource releaseCancellation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration delay = runtimeCancellation.Token.Register(() => releaseCancellation.Task.GetAwaiter().GetResult());
        Task cancellation = runtimeCancellation.CancelAsync();
        try
        {
            writeFinished.TrySetResult();
            await runtime.WaitAsync(cancellationToken);
        }
        finally
        {
            releaseCancellation.TrySetResult();
            await cancellation;
        }
    }
}
