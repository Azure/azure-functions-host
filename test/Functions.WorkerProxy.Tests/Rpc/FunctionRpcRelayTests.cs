// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Azure.Functions.Mtls;
using Azure.Functions.WorkerProxy.Http;
using Azure.Functions.WorkerProxy.Rpc;
using Azure.Functions.WorkerProxy.State;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Azure.WebJobs.Script.Grpc.Messages;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;
using GrpcRpcException = Grpc.Core.RpcException;

namespace Azure.Functions.WorkerProxy.Tests;

public partial class FunctionRpcRelayTests
{
    private const string FunctionRpcServiceName = "AzureFunctionsRpcMessages.FunctionRpc";
    private const string EventStreamMethodName = "EventStream";
    private const int SessionTerminatedEventId = 1;
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    private static readonly Marshaller<StreamingMessage> StreamingMessageMarshaller =
        Marshallers.Create(static message => message.ToByteArray(), static payload => StreamingMessage.Parser.ParseFrom(payload));

    private static readonly Method<StreamingMessage, StreamingMessage> EventStreamMethod =
        new(MethodType.DuplexStreaming, FunctionRpcServiceName, EventStreamMethodName, StreamingMessageMarshaller, StreamingMessageMarshaller);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FunctionRpc_IsAvailableOnBothRpcListeners(bool runtimeListener)
    {
        FunctionRpcRelaySide side = runtimeListener ? FunctionRpcRelaySide.Runtime : FunctionRpcRelaySide.Worker;
        await using WorkerProxyWebApplicationFactory factory = CreateFactory(assignDefaultMtls: true);
        FunctionRpcRelay relay = factory.Services.GetRequiredService<FunctionRpcRelay>();
        using CancellationTokenSource timeout = new(TestTimeout);
        await using RelayClient client = CreateClient(factory, side, timeout.Token);

        await client.WriteAsync(side == FunctionRpcRelaySide.Worker ? CreateStartStream("attach") : CreateMessage("attach"), timeout.Token);

        await WaitForAttachmentAsync(relay, side, timeout.Token);
        Assert.True(relay.IsAttached(side));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Relay_ConnectsEitherSideFirstAndForwardsBothDirections(bool runtimeConnectsFirst, bool includeHostConfiguration)
    {
        FunctionRpcRelaySide firstSide = runtimeConnectsFirst ? FunctionRpcRelaySide.Runtime : FunctionRpcRelaySide.Worker;
        await using WorkerProxyWebApplicationFactory factory = CreateFactory(assignDefaultMtls: true);
        FunctionRpcRelay relay = factory.Services.GetRequiredService<FunctionRpcRelay>();
        using CancellationTokenSource timeout = new(TestTimeout);
        StreamingMessage runtimeMessage = new()
        {
            RequestId = "runtime-first",
            WorkerInitRequest = new()
            {
                HostVersion = "test-host",
                Capabilities = { ["MultiStream"] = "10" },
            }
        };
        if (includeHostConfiguration)
        {
            runtimeMessage.WorkerInitRequest.Capabilities["HostConfiguration"] = "1";
        }

        StreamingMessage workerMessage = new()
        {
            RequestId = "worker-first",
            StartStream = new StartStream { WorkerId = "test-worker" }
        };

        if (firstSide == FunctionRpcRelaySide.Runtime)
        {
            await using RelayClient runtime = CreateClient(factory, FunctionRpcRelaySide.Runtime, timeout.Token);
            await runtime.WriteAsync(runtimeMessage, timeout.Token);
            await WaitForAttachmentAsync(relay, FunctionRpcRelaySide.Runtime, timeout.Token);
            Assert.False(relay.IsAttached(FunctionRpcRelaySide.Worker));

            await using RelayClient worker = CreateClient(factory, FunctionRpcRelaySide.Worker, timeout.Token);
            await worker.WriteAsync(workerMessage, timeout.Token);
            Assert.Equal(runtimeMessage, await worker.ReadAsync(timeout.Token));
            Assert.Equal(workerMessage, await runtime.ReadAsync(timeout.Token));
        }
        else
        {
            await using RelayClient worker = CreateClient(factory, FunctionRpcRelaySide.Worker, timeout.Token);
            await worker.WriteAsync(workerMessage, timeout.Token);
            await WaitForAttachmentAsync(relay, FunctionRpcRelaySide.Worker, timeout.Token);
            Assert.False(relay.IsAttached(FunctionRpcRelaySide.Runtime));

            await using RelayClient runtime = CreateClient(factory, FunctionRpcRelaySide.Runtime, timeout.Token);
            await runtime.WriteAsync(runtimeMessage, timeout.Token);
            Assert.Equal(runtimeMessage, await worker.ReadAsync(timeout.Token));
            Assert.Equal(workerMessage, await runtime.ReadAsync(timeout.Token));
        }
    }

    [Fact]
    public async Task Relay_ConcurrentBidirectionalProducersPreservePerSideOrdering()
    {
        await using WorkerProxyWebApplicationFactory factory = CreateFactory(assignDefaultMtls: true);
        using CancellationTokenSource timeout = new(TestTimeout);
        await using RelayClient runtime = CreateClient(factory, FunctionRpcRelaySide.Runtime, timeout.Token);
        await using RelayClient worker = CreateClient(factory, FunctionRpcRelaySide.Worker, timeout.Token);
        IReadOnlyList<StreamingMessage> runtimeMessages = CreateMessages("runtime", count: 64);
        IReadOnlyList<StreamingMessage> workerMessages = [CreateStartStream("worker-start"), .. CreateMessages("worker", count: 64)];

        Task runtimeWrites = runtime.WriteAllAsync(runtimeMessages, timeout.Token);
        Task workerWrites = worker.WriteAllAsync(workerMessages, timeout.Token);
        Task<IReadOnlyList<StreamingMessage>> workerReads = worker.ReadAsync(runtimeMessages.Count, timeout.Token);
        Task<IReadOnlyList<StreamingMessage>> runtimeReads = runtime.ReadAsync(workerMessages.Count, timeout.Token);
        await Task.WhenAll(runtimeWrites, workerWrites, workerReads, runtimeReads);

        Assert.Equal(runtimeMessages.Select(static message => message.RequestId), workerReads.Result.Select(static message => message.RequestId));
        Assert.Equal(workerMessages.Select(static message => message.RequestId), runtimeReads.Result.Select(static message => message.RequestId));
    }

    [Fact]
    public async Task Relay_MessagesQueuedBeforePeerConnectsAreDeliveredInOrder()
    {
        await using WorkerProxyWebApplicationFactory factory = CreateFactory(assignDefaultMtls: true);
        FunctionRpcRelay relay = factory.Services.GetRequiredService<FunctionRpcRelay>();
        using CancellationTokenSource timeout = new(TestTimeout);
        await using RelayClient runtime = CreateClient(factory, FunctionRpcRelaySide.Runtime, timeout.Token);
        string payload = new('x', 64 * 1024);
        IReadOnlyList<StreamingMessage> sentMessages = Enumerable.Range(0, 64)
            .Select(index => CreateMessage($"queued-{index}", payload))
            .ToArray();
        await runtime.WriteAllAsync(sentMessages, timeout.Token);
        await WaitForAttachmentAsync(relay, FunctionRpcRelaySide.Runtime, timeout.Token);
        Assert.False(relay.IsAttached(FunctionRpcRelaySide.Worker));

        await using RelayClient worker = CreateClient(factory, FunctionRpcRelaySide.Worker, timeout.Token);
        await worker.WriteAsync(CreateStartStream("worker-attach"), timeout.Token);
        await WaitForAttachmentAsync(relay, FunctionRpcRelaySide.Worker, timeout.Token);

        IReadOnlyList<StreamingMessage> receivedMessages = await worker.ReadAsync(sentMessages.Count, timeout.Token);
        Assert.Equal(sentMessages.Select(static message => message.RequestId), receivedMessages.Select(static message => message.RequestId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Relay_RejectsDuplicateSideAttachment(bool duplicateRuntime)
    {
        FunctionRpcRelaySide side = duplicateRuntime ? FunctionRpcRelaySide.Runtime : FunctionRpcRelaySide.Worker;
        await using WorkerProxyWebApplicationFactory factory = CreateFactory(assignDefaultMtls: true);
        FunctionRpcRelay relay = factory.Services.GetRequiredService<FunctionRpcRelay>();
        WorkerPodStateManager manager = factory.Services.GetRequiredService<WorkerPodStateManager>();
        using CancellationTokenSource timeout = new(TestTimeout);
        await using RelayClient first = CreateClient(factory, side, timeout.Token);
        await first.WriteAsync(side == FunctionRpcRelaySide.Worker ? CreateStartStream("first") : CreateMessage("first"), timeout.Token);
        await WaitForAttachmentAsync(relay, side, timeout.Token);

        await using RelayClient duplicate = CreateClient(factory, side, timeout.Token);
        GrpcRpcException exception = await duplicate.WriteAndReadRejectionAsync(CreateMessage("duplicate"), timeout.Token);

        Assert.Equal(StatusCode.AlreadyExists, exception.StatusCode);
        Assert.True(relay.IsAttached(side));
        Assert.Null(relay.LastTerminalState);
        Assert.False(manager.State.RemovalRequested);
    }

    [Fact]
    public async Task Relay_ReconnectDuringSessionTeardownReturnsUnavailable()
    {
        using BlockingLogger<FunctionRpcRelay> logger = new(eventIdToBlock: SessionTerminatedEventId);
        await using WorkerProxyWebApplicationFactory factory = new(
            configureServices: services => services.AddSingleton<Microsoft.Extensions.Logging.ILogger<FunctionRpcRelay>>(logger));
        FunctionRpcRelay relay = factory.Services.GetRequiredService<FunctionRpcRelay>();
        WorkerPodStateManager manager = factory.Services.GetRequiredService<WorkerPodStateManager>();
        Assert.Equal(WorkerAssignmentResult.Created, manager.Assign(CreateWorkerAssignment()));
        using CancellationTokenSource timeout = new(TestTimeout);
        await using RelayClient runtime = CreateClient(factory, FunctionRpcRelaySide.Runtime, timeout.Token);
        await using RelayClient worker = CreateClient(factory, FunctionRpcRelaySide.Worker, timeout.Token);
        await ExchangeAsync(runtime, worker, "teardown", timeout.Token);
        Task<WorkerStatePollResult> poll = manager.WaitForChangeAsync(manager.State.Revision, timeout.Token);

        await runtime.CompleteRequestAsync(timeout.Token);
        try
        {
            await logger.LogEntered.WaitAsync(timeout.Token);
            WorkerPodState removed = Assert.IsType<WorkerPodState>((await poll).State);
            Assert.False(removed.IsWorkerReady);
            Assert.True(removed.RemovalRequested);
            Assert.Equal(WorkerAssignmentState.Unassigned, removed.AssignmentState);
            await using RelayClient reconnect = CreateClient(factory, FunctionRpcRelaySide.Runtime, timeout.Token);

            GrpcRpcException exception = await reconnect.WriteAndReadRejectionAsync(CreateMessage("reconnect"), timeout.Token);

            Assert.Equal(StatusCode.Unavailable, exception.StatusCode);
            Assert.IsType<HttpRequestException>(exception.Status.DebugException);
        }
        finally
        {
            logger.Release();
        }

        Assert.Equal(StatusCode.Unavailable, await runtime.WaitForTerminationAsync(timeout.Token));
        Assert.Equal(StatusCode.Unavailable, await worker.WaitForTerminationAsync(timeout.Token));
    }

    [Fact]
    public async Task Relay_CallCancellationPropagatesToSibling()
    {
        await using WorkerProxyWebApplicationFactory factory = CreateFactory(assignDefaultMtls: true);
        FunctionRpcRelay relay = factory.Services.GetRequiredService<FunctionRpcRelay>();
        using CancellationTokenSource timeout = new(TestTimeout);
        using CancellationTokenSource runtimeCancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        await using RelayClient runtime = CreateClient(factory, FunctionRpcRelaySide.Runtime, runtimeCancellation.Token);
        await using RelayClient worker = CreateClient(factory, FunctionRpcRelaySide.Worker, timeout.Token);
        await ExchangeAsync(runtime, worker, "cancel", timeout.Token);

        runtimeCancellation.Cancel();

        StatusCode workerStatus = await worker.WaitForTerminationAsync(timeout.Token);
        await WaitForReleaseAsync(relay, timeout.Token);
        Assert.Contains(workerStatus, new[] { StatusCode.Cancelled, StatusCode.Unavailable });
        Assert.Equal(FunctionRpcRelayTerminationReason.Canceled, relay.LastTerminalState?.Reason);
        Assert.Equal(FunctionRpcRelaySide.Runtime, relay.LastTerminalState?.Side);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Relay_RuntimeStreamFailureRequestsRemovalAndPreservesFault(bool writeFailure)
    {
        WorkerPodStateManager manager = CreatePodStateManager();
        await using FunctionRpcRelay relay = CreateInProcessRelay(manager);
        using CancellationTokenSource timeout = new(TestTimeout);
        TaskCompletionSource<bool> releaseFault = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IOException expectedException = new(writeFailure ? "Injected write failure." : "Injected read failure.");
        GatedFaultingServerStreamWriter? faultingWriter = writeFailure
            ? new(releaseFault.Task, expectedException)
            : null;
        IServerStreamWriter<StreamingMessage> runtimeWriter = faultingWriter is not null
            ? faultingWriter
            : new TestServerStreamWriter();
        IAsyncStreamReader<StreamingMessage> runtimeReader = writeFailure
            ? new BlockingStreamReader()
            : new GatedFaultingStreamReader(releaseFault.Task, expectedException);
        IAsyncStreamReader<StreamingMessage> workerReader = writeFailure
            ? new SingleMessageThenBlockStreamReader(CreateStartStream())
            : new BlockingStreamReader();
        TestServerStreamWriter workerResponseWriter = new();

        Task<FunctionRpcRelayTerminalState> runtimeTask =
            relay.AttachAsync(
                FunctionRpcRelaySide.Runtime,
                runtimeReader,
                runtimeWriter,
                timeout.Token);
        Task<FunctionRpcRelayTerminalState> workerTask =
            relay.AttachAsync(FunctionRpcRelaySide.Worker, workerReader, workerResponseWriter, timeout.Token);
        await WaitForAttachmentAsync(relay, FunctionRpcRelaySide.Runtime, timeout.Token);
        await WaitForAttachmentAsync(relay, FunctionRpcRelaySide.Worker, timeout.Token);
        if (faultingWriter is not null)
        {
            await faultingWriter.WriteEntered.WaitAsync(timeout.Token);
        }

        releaseFault.TrySetResult(true);

        FunctionRpcRelayTerminalState runtimeState = await runtimeTask.WaitAsync(timeout.Token);
        FunctionRpcRelayTerminalState workerState = await workerTask.WaitAsync(timeout.Token);
        Assert.Same(expectedException, runtimeState.Exception);
        Assert.Same(runtimeState, workerState);
        Assert.Equal(FunctionRpcRelayTerminationReason.Faulted, runtimeState.Reason);
        Assert.Equal(FunctionRpcRelaySide.Runtime, runtimeState.Side);
        Assert.True(manager.State.RemovalRequested);
        Assert.False(manager.State.IsWorkerReady);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Relay_RuntimeWriteFailureWithContinuingWorkerMessagesRequestsRemoval(bool assigned)
    {
        WorkerPodStateManager manager = CreatePodStateManager();
        await using FunctionRpcRelay relay = CreateInProcessRelay(manager);
        using CancellationTokenSource timeout = new(TestTimeout);
        // Delay the Runtime handler's continuation while allowing its writer to finish independently.
        PumpingSynchronizationContext runtimeContext = new(flowToCallbacks: false);
        Channel<StreamingMessage> workerMessages = Channel.CreateUnbounded<StreamingMessage>();
        StreamingMessage current = CreateStartStream();
        Mock<IAsyncStreamReader<StreamingMessage>> workerReader = new(MockBehavior.Strict);
        workerReader.SetupGet(reader => reader.Current).Returns(() => current);
        workerReader.Setup(reader => reader.MoveNext(It.IsAny<CancellationToken>()))
            .Returns(async (CancellationToken cancellationToken) =>
            {
                current = await workerMessages.Reader.ReadAsync(cancellationToken);
                return true;
            });
        IOException expectedException = new("Injected Runtime write failure.");
        TaskCompletionSource<bool> writeEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Mock<IServerStreamWriter<StreamingMessage>> runtimeWriter = new(MockBehavior.Strict);
        runtimeWriter.Setup(writer => writer.WriteAsync(It.IsAny<StreamingMessage>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                writeEntered.TrySetResult(true);
                return Task.FromException(expectedException);
            });

        Task<FunctionRpcRelayTerminalState> runtimeTask;
        SynchronizationContext? previousContext = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(runtimeContext);
            runtimeTask = relay.AttachAsync(FunctionRpcRelaySide.Runtime,
                new BlockingStreamReader(), runtimeWriter.Object, timeout.Token);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }

        Task<FunctionRpcRelayTerminalState> workerTask = relay.AttachAsync(FunctionRpcRelaySide.Worker,
            workerReader.Object, new TestServerStreamWriter(), timeout.Token);
        if (assigned)
        {
            Assert.Equal(WorkerAssignmentResult.Created, manager.Assign(CreateWorkerAssignment()));
        }

        try
        {
            await workerMessages.Writer.WriteAsync(CreateStartStream(), timeout.Token);
            await runtimeContext.RunUntilAsync(writeEntered.Task, timeout.Token);
            await workerMessages.Writer.WriteAsync(CreateMessage("after-write-failure"), timeout.Token);
            FunctionRpcRelayTerminalState workerState = await workerTask.WaitAsync(timeout.Token);
            await runtimeContext.RunUntilAsync(runtimeTask, timeout.Token);

            Assert.True(manager.State.RemovalRequested);
            Assert.False(WorkerOriginState.FromState(manager.State).IsUnhealthy);
            Assert.Equal(FunctionRpcRelaySide.Runtime, workerState.Side);
            Assert.Same(expectedException, workerState.Exception);
            Assert.Same(workerState, await runtimeTask);
        }
        finally
        {
            timeout.Cancel();
            using CancellationTokenSource cleanupTimeout = new(TestTimeout);
            await runtimeContext.RunUntilAsync(Task.WhenAll(runtimeTask, workerTask), cleanupTimeout.Token);
        }
    }

    [Theory]
    [InlineData(StatusResult.Types.Status.Failure, true, null, true, false)]
    [InlineData(StatusResult.Types.Status.Failure, true, nameof(FunctionRpcRelaySide.Runtime), true, false)]
    [InlineData(StatusResult.Types.Status.Failure, true, nameof(FunctionRpcRelaySide.Worker), true, false)]
    [InlineData(StatusResult.Types.Status.Failure, true, null, false, false)]
    [InlineData(StatusResult.Types.Status.Failure, true, nameof(FunctionRpcRelaySide.Runtime), false, false)]
    [InlineData(StatusResult.Types.Status.Failure, false, null, true, false)]
    [InlineData(StatusResult.Types.Status.Cancelled, true, null, true, false)]
    [InlineData(StatusResult.Types.Status.Failure, true, null, true, true)]
    [InlineData(StatusResult.Types.Status.Failure, true, nameof(FunctionRpcRelaySide.Worker), true, true)]
    public async Task Relay_AttributesOnlyDeliveredCorrelatedInitializationFailures(
        StatusResult.Types.Status status, bool correlated, string? closingSide, bool assigned, bool writeFails)
    {
        FunctionRpcRelaySide? sideClosingBeforeWrite = closingSide is null ? null : Enum.Parse<FunctionRpcRelaySide>(closingSide);
        WorkerPodStateManager manager = CreatePodStateManager();
        await using FunctionRpcRelay relay = CreateInProcessRelay(manager);
        using CancellationTokenSource timeout = new(TestTimeout);
        Channel<StreamingMessage> runtimeMessages = Channel.CreateUnbounded<StreamingMessage>();
        Channel<StreamingMessage> workerMessages = Channel.CreateUnbounded<StreamingMessage>();
        Channel<StreamingMessage> toWorker = Channel.CreateUnbounded<StreamingMessage>();
        Channel<StreamingMessage> toRuntime = Channel.CreateUnbounded<StreamingMessage>();
        TaskCompletionSource writeCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Mock<IServerStreamWriter<StreamingMessage>> runtimeWriter = new(MockBehavior.Strict);
        runtimeWriter.Setup(writer => writer.WriteAsync(It.IsAny<StreamingMessage>(), It.IsAny<CancellationToken>()))
            .Returns(async (StreamingMessage message, CancellationToken cancellationToken) =>
            {
                await toRuntime.Writer.WriteAsync(message, cancellationToken);
                if (message.WorkerInitResponse is not null)
                {
                    await writeCompletion.Task;
                }
            });
        Task<FunctionRpcRelayTerminalState> runtimeTask = relay.AttachAsync(FunctionRpcRelaySide.Runtime,
            CreateMessageReader(runtimeMessages.Reader), runtimeWriter.Object, timeout.Token);
        Task<FunctionRpcRelayTerminalState> workerTask = relay.AttachAsync(FunctionRpcRelaySide.Worker,
            CreateMessageReader(workerMessages.Reader), CreateMessageWriter(toWorker.Writer), timeout.Token);
        bool expectedUnhealthy = status == StatusResult.Types.Status.Failure && correlated && assigned && !writeFails;

        try
        {
            StreamingMessage init = new() { RequestId = "init", WorkerInitRequest = new() };
            StreamingMessage start = CreateStartStream();
            await workerMessages.Writer.WriteAsync(start, timeout.Token);
            Assert.Equal(start, await toRuntime.Reader.ReadAsync(timeout.Token));
            await runtimeMessages.Writer.WriteAsync(init, timeout.Token);
            Assert.Equal(init, await toWorker.Reader.ReadAsync(timeout.Token));
            if (assigned)
            {
                Assert.Equal(WorkerAssignmentResult.Created, manager.Assign(CreateWorkerAssignment()));
            }

            if (sideClosingBeforeWrite is FunctionRpcRelaySide.Worker)
            {
                Task<WorkerStatePollResult> drainPoll = manager.WaitForChangeAsync(manager.State.Revision, timeout.Token);
                await runtimeMessages.Writer.WriteAsync(new() { WorkerDraining = new() }, timeout.Token);
                Assert.True(Assert.IsType<WorkerPodState>((await drainPoll).State).IsDraining);
            }

            StreamingMessage response = new()
            {
                RequestId = correlated ? init.RequestId : "stale-init",
                WorkerInitResponse = new() { Result = new() { Status = status } }
            };
            await workerMessages.Writer.WriteAsync(response, timeout.Token);
            Assert.Equal(response, await toRuntime.Reader.ReadAsync(timeout.Token));
            Assert.False(WorkerOriginState.FromState(manager.State).IsUnhealthy);

            if (sideClosingBeforeWrite is { } side)
            {
                ChannelWriter<StreamingMessage> closingWriter = side is FunctionRpcRelaySide.Runtime ? runtimeMessages.Writer : workerMessages.Writer;
                closingWriter.Complete();
                FunctionRpcRelayTerminalState firstTermination = await workerTask.WaitAsync(timeout.Token);
                Assert.Equal(side, firstTermination.Side);
                Assert.Equal(FunctionRpcRelayTerminationReason.PeerClosed, firstTermination.Reason);
                Assert.True(manager.State.RemovalRequested);
                Assert.False(WorkerOriginState.FromState(manager.State).IsUnhealthy);
            }

            if (writeFails)
            {
                writeCompletion.SetException(new IOException("The Runtime write failed."));
            }
            else
            {
                writeCompletion.SetResult();
                if (sideClosingBeforeWrite is null)
                {
                    StreamingMessage next = CreateMessage("after-init");
                    await workerMessages.Writer.WriteAsync(next, timeout.Token);
                    Assert.Equal(next, await toRuntime.Reader.ReadAsync(timeout.Token));
                    Assert.Equal(expectedUnhealthy, WorkerOriginState.FromState(manager.State).IsUnhealthy);
                }

                runtimeMessages.Writer.TryComplete();
            }

            FunctionRpcRelayTerminalState runtimeState = await runtimeTask.WaitAsync(timeout.Token);
            FunctionRpcRelayTerminationReason expectedReason = writeFails && sideClosingBeforeWrite is null
                ? FunctionRpcRelayTerminationReason.Faulted : FunctionRpcRelayTerminationReason.PeerClosed;
            Assert.Equal(sideClosingBeforeWrite ?? FunctionRpcRelaySide.Runtime, runtimeState.Side);
            Assert.Equal(expectedReason, runtimeState.Reason);
            Assert.Same(runtimeState, await workerTask.WaitAsync(timeout.Token));
            Assert.True(manager.State.RemovalRequested);
            Assert.Equal(expectedUnhealthy, WorkerOriginState.FromState(manager.State).IsUnhealthy);
            if (sideClosingBeforeWrite is FunctionRpcRelaySide.Worker)
            {
                Assert.Equal(runtimeState.SessionId, manager.State.SessionId);
                Assert.Equal(WorkerAssignmentResult.WorkerTerminated, manager.Assign(CreateWorkerAssignment()));
            }
        }
        finally
        {
            writeCompletion.TrySetCanceled();
        }
    }

    [Fact]
    public async Task Relay_DrainedWorkerProtocolFaultRemainsUnhealthyWhenCallIsCanceled()
    {
        WorkerPodStateManager manager = CreatePodStateManager();
        await using FunctionRpcRelay relay = CreateInProcessRelay(manager);
        using CancellationTokenSource timeout = new(TestTimeout);
        using CancellationTokenSource workerCancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        Assert.Equal(WorkerAssignmentResult.Created, manager.Assign(CreateWorkerAssignment()));

        InvalidDataException protocolFault = new("Injected Worker protocol failure.");
        Mock<IAsyncStreamReader<StreamingMessage>> reader = new(MockBehavior.Strict);
        reader.SetupGet(stream => stream.Current).Returns(CreateStartStream());
        reader.SetupSequence(stream => stream.MoveNext(It.IsAny<CancellationToken>()))
            .ReturnsAsync(true)
            .Returns(() =>
            {
                Assert.True(manager.OnWorkerDraining(Assert.IsType<long>(manager.State.SessionId)));
                workerCancellation.Cancel();
                return Task.FromException<bool>(protocolFault);
            });

        FunctionRpcRelayTerminalState terminalState = await relay.AttachAsync(
            FunctionRpcRelaySide.Worker, reader.Object, new TestServerStreamWriter(), workerCancellation.Token).WaitAsync(timeout.Token);

        Assert.Equal(FunctionRpcRelaySide.Worker, terminalState.Side);
        Assert.Equal(FunctionRpcRelayTerminationReason.Canceled, terminalState.Reason);
        Assert.Same(protocolFault, terminalState.Exception);
        Assert.True(manager.State.RemovalRequested);
        Assert.True(WorkerOriginState.FromState(manager.State).IsUnhealthy);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Relay_RemovalRetainsAnIndependentWorkerProtocolFault(bool workerCancels, bool assigned)
    {
        WorkerPodStateManager manager = CreatePodStateManager();
        await using FunctionRpcRelay relay = CreateInProcessRelay(manager);
        using CancellationTokenSource timeout = new(TestTimeout);
        using CancellationTokenSource workerCancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        Channel<StreamingMessage> runtimeMessages = Channel.CreateUnbounded<StreamingMessage>();
        Channel<StreamingMessage> toRuntime = Channel.CreateUnbounded<StreamingMessage>();
        TaskCompletionSource malformedReadEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> malformedRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        StreamingMessage start = CreateStartStream();
        Mock<IAsyncStreamReader<StreamingMessage>> reader = new(MockBehavior.Strict);
        reader.SetupSequence(stream => stream.Current)
            .Returns(start)
            .Returns(new StreamingMessage { WorkerInitResponse = new() });
        reader.SetupSequence(stream => stream.MoveNext(It.IsAny<CancellationToken>()))
            .ReturnsAsync(true)
            .Returns(() =>
            {
                malformedReadEntered.SetResult();
                return malformedRead.Task;
            });
        Task<FunctionRpcRelayTerminalState> runtimeTask = relay.AttachAsync(FunctionRpcRelaySide.Runtime,
            CreateMessageReader(runtimeMessages.Reader), CreateMessageWriter(toRuntime.Writer), timeout.Token);
        Task<FunctionRpcRelayTerminalState> workerTask = relay.AttachAsync(FunctionRpcRelaySide.Worker,
            reader.Object, new TestServerStreamWriter(), workerCancellation.Token);

        try
        {
            Assert.Equal(start, await toRuntime.Reader.ReadAsync(timeout.Token));
            await malformedReadEntered.Task.WaitAsync(timeout.Token);
            if (assigned)
            {
                Assert.Equal(WorkerAssignmentResult.Created, manager.Assign(CreateWorkerAssignment()));
            }

            if (workerCancels)
            {
                Task<WorkerStatePollResult> drainPoll = manager.WaitForChangeAsync(manager.State.Revision, timeout.Token);
                await runtimeMessages.Writer.WriteAsync(new() { WorkerDraining = new() }, timeout.Token);
                Assert.True(Assert.IsType<WorkerPodState>((await drainPoll).State).IsDraining);
                await workerCancellation.CancelAsync();
            }
            else
            {
                runtimeMessages.Writer.Complete();
            }

            FunctionRpcRelayTerminalState terminalState = await runtimeTask.WaitAsync(timeout.Token);
            FunctionRpcRelayTerminationReason expectedReason = workerCancels
                ? FunctionRpcRelayTerminationReason.Canceled : FunctionRpcRelayTerminationReason.PeerClosed;
            Assert.Equal(workerCancels ? FunctionRpcRelaySide.Worker : FunctionRpcRelaySide.Runtime, terminalState.Side);
            Assert.Equal(expectedReason, terminalState.Reason);
            Assert.Same(terminalState, await workerTask.WaitAsync(timeout.Token));
            Assert.True(manager.State.RemovalRequested);
            Assert.False(WorkerOriginState.FromState(manager.State).IsUnhealthy);
            long? removedSessionId = manager.State.SessionId;
            Assert.Equal<long?>(workerCancels ? terminalState.SessionId : null, removedSessionId);

            Task<WorkerStatePollResult> failurePoll = manager.WaitForChangeAsync(manager.State.Revision, timeout.Token);
            malformedRead.SetResult(true);
            WorkerPodState failed = Assert.IsType<WorkerPodState>((await failurePoll).State);
            Assert.True(failed.RemovalRequested);
            Assert.Equal(removedSessionId, failed.SessionId);
            Assert.Equal(WorkerAssignmentState.Failed, failed.AssignmentState);
            Assert.True(WorkerOriginState.FromState(failed).IsUnhealthy);
        }
        finally
        {
            malformedRead.TrySetCanceled();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Relay_LateRuntimeWriteFailurePreservesFirstTermination(bool shutdown)
    {
        WorkerPodStateManager manager = CreatePodStateManager();
        await using FunctionRpcRelay relay = CreateInProcessRelay(manager);
        using CancellationTokenSource timeout = new(TestTimeout);
        Channel<StreamingMessage> workerMessages = Channel.CreateUnbounded<StreamingMessage>();
        TaskCompletionSource<bool> writeEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> writeCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Mock<IServerStreamWriter<StreamingMessage>> runtimeWriter = new(MockBehavior.Strict);
        runtimeWriter.Setup(writer => writer.WriteAsync(It.IsAny<StreamingMessage>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                writeEntered.TrySetResult(true);
                return writeCompletion.Task;
            });
        Task<FunctionRpcRelayTerminalState> runtimeTask = relay.AttachAsync(FunctionRpcRelaySide.Runtime,
            new BlockingStreamReader(), runtimeWriter.Object, timeout.Token);
        Task<FunctionRpcRelayTerminalState> workerTask = relay.AttachAsync(FunctionRpcRelaySide.Worker,
            CreateMessageReader(workerMessages.Reader), new TestServerStreamWriter(), timeout.Token);
        Task stopTask = Task.CompletedTask;
        try
        {
            await workerMessages.Writer.WriteAsync(CreateStartStream(), timeout.Token);
            await writeEntered.Task.WaitAsync(timeout.Token);
            Assert.Equal(WorkerAssignmentResult.Created, manager.Assign(CreateWorkerAssignment()));
            Task<WorkerStatePollResult> terminationPoll =
                manager.WaitForChangeAsync(manager.State.Revision, timeout.Token);

            if (shutdown)
            {
                stopTask = relay.StopAsync(timeout.Token);
            }
            else
            {
                workerMessages.Writer.Complete();
            }

            Assert.Equal(shutdown ? WorkerAssignmentState.Terminated : WorkerAssignmentState.Failed,
                (await terminationPoll).State?.AssignmentState);
        }
        finally
        {
            writeCompletion.TrySetException(new IOException("Late Runtime write failure."));
        }

        FunctionRpcRelayTerminalState[] terminalStates =
            await Task.WhenAll(runtimeTask, workerTask).WaitAsync(timeout.Token);
        Assert.All(terminalStates, state =>
        {
            Assert.Equal(shutdown ? FunctionRpcRelayTerminationReason.Shutdown : FunctionRpcRelayTerminationReason.PeerClosed, state.Reason);
            Assert.Equal(shutdown ? (FunctionRpcRelaySide?)null : FunctionRpcRelaySide.Worker, state.Side);
            Assert.Null(state.Exception);
        });
        Assert.Equal(!shutdown, manager.State.RemovalRequested);
        await stopTask.WaitAsync(timeout.Token);
    }

    [Fact]
    public async Task Relay_CanceledStopWaitDoesNotCancelSharedStop()
    {
        using BlockingLogger<FunctionRpcRelay> logger = new(eventIdToBlock: SessionTerminatedEventId);
        FunctionRpcRelay relay = new(logger, CreateCapabilityProvider(), CreatePodStateManager(), Mock.Of<IHostApplicationLifetime>());
        using CancellationTokenSource timeout = new(TestTimeout);
        using CancellationTokenSource stopCancellation = new();
        BlockingServerStreamWriter blockingWriter = new();

        Task<FunctionRpcRelayTerminalState> runtimeTask = relay.AttachAsync(FunctionRpcRelaySide.Runtime,
            new SingleMessageThenBlockStreamReader(CreateMessage("block-stop")), new TestServerStreamWriter(), timeout.Token);
        Task<FunctionRpcRelayTerminalState> workerTask =
            relay.AttachAsync(FunctionRpcRelaySide.Worker, new BlockingStreamReader(), blockingWriter, timeout.Token);
        await blockingWriter.WriteEntered.WaitAsync(timeout.Token);

        Task stopTask = Task.Run(() => relay.StopAsync(stopCancellation.Token), timeout.Token);
        try
        {
            await logger.LogEntered.WaitAsync(timeout.Token);
            stopCancellation.Cancel();
            logger.Release();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopTask.WaitAsync(timeout.Token));

            Task disposeTask = relay.DisposeAsync().AsTask();
            Assert.False(disposeTask.IsCompleted);
            blockingWriter.Release();

            FunctionRpcRelayTerminalState[] terminalStates =
                await Task.WhenAll(runtimeTask, workerTask).WaitAsync(timeout.Token);
            Assert.All(terminalStates, static state => Assert.Equal(FunctionRpcRelayTerminationReason.Shutdown, state.Reason));
            await disposeTask.WaitAsync(timeout.Token);
            Assert.Equal(FunctionRpcRelayTerminationReason.Shutdown, relay.LastTerminalState?.Reason);
        }
        finally
        {
            logger.Release();
            blockingWriter.Release();
        }
    }

    [Fact]
    public async Task Relay_ApplicationShutdownStopsBothStreams()
    {
        await using WorkerProxyWebApplicationFactory factory = CreateFactory(assignDefaultMtls: true);
        FunctionRpcRelay relay = factory.Services.GetRequiredService<FunctionRpcRelay>();
        using CancellationTokenSource timeout = new(TestTimeout);
        await using RelayClient runtime = CreateClient(factory, FunctionRpcRelaySide.Runtime, timeout.Token);
        await using RelayClient worker = CreateClient(factory, FunctionRpcRelaySide.Worker, timeout.Token);
        await ExchangeAsync(runtime, worker, "shutdown", timeout.Token);

        Task runtimeTermination = runtime.WaitForTerminationAsync(timeout.Token);
        Task workerTermination = worker.WaitForTerminationAsync(timeout.Token);
        await factory.DisposeAsync();
        await Task.WhenAll(runtimeTermination, workerTermination);

        Assert.Equal(FunctionRpcRelayTerminationReason.Shutdown, relay.LastTerminalState?.Reason);
        Assert.Null(relay.LastTerminalState?.Side);
    }

    [Fact]
    public async Task Relay_ConcurrentDisposalIsIdempotent()
    {
        await using WorkerProxyWebApplicationFactory factory = CreateFactory(assignDefaultMtls: true);
        FunctionRpcRelay relay = factory.Services.GetRequiredService<FunctionRpcRelay>();
        using CancellationTokenSource timeout = new(TestTimeout);
        await using RelayClient runtime = CreateClient(factory, FunctionRpcRelaySide.Runtime, timeout.Token);
        await using RelayClient worker = CreateClient(factory, FunctionRpcRelaySide.Worker, timeout.Token);
        await ExchangeAsync(runtime, worker, "dispose", timeout.Token);

        Task[] disposalTasks = Enumerable.Range(0, 16).Select(_ => relay.DisposeAsync().AsTask()).ToArray();
        await Task.WhenAll(disposalTasks).WaitAsync(timeout.Token);
        await Task.WhenAll(runtime.WaitForTerminationAsync(timeout.Token), worker.WaitForTerminationAsync(timeout.Token));

        Assert.All(disposalTasks, static task => Assert.True(task.IsCompletedSuccessfully));
        Assert.Equal(FunctionRpcRelayTerminationReason.Shutdown, relay.LastTerminalState?.Reason);
    }

    [Fact]
    public async Task Relay_ConcurrentStopsJoinSharedCompletion()
    {
        FunctionRpcRelay relay = CreateInProcessRelay();
        using CancellationTokenSource timeout = new(TestTimeout);
        BlockingServerStreamWriter blockingWriter = new();

        Task<FunctionRpcRelayTerminalState> runtimeTask = relay.AttachAsync(FunctionRpcRelaySide.Runtime,
            new SingleMessageThenBlockStreamReader(CreateMessage("shared-stop")), new TestServerStreamWriter(), timeout.Token);
        Task<FunctionRpcRelayTerminalState> workerTask = relay.AttachAsync(
            FunctionRpcRelaySide.Worker, new BlockingStreamReader(), blockingWriter, timeout.Token);
        await blockingWriter.WriteEntered.WaitAsync(timeout.Token);

        Task firstStop = relay.StopAsync(CancellationToken.None);
        Task secondStop = relay.StopAsync(CancellationToken.None);

        try
        {
            Assert.False(firstStop.IsCompleted);
            Assert.False(secondStop.IsCompleted);
        }
        finally
        {
            blockingWriter.Release();
        }

        await Task.WhenAll(firstStop, secondStop).WaitAsync(timeout.Token);
        FunctionRpcRelayTerminalState[] terminalStates =
            await Task.WhenAll(runtimeTask, workerTask).WaitAsync(timeout.Token);
        Assert.All(terminalStates, static state => Assert.Equal(FunctionRpcRelayTerminationReason.Shutdown, state.Reason));
        Assert.Equal(FunctionRpcRelayTerminationReason.Shutdown, relay.LastTerminalState?.Reason);
    }

    [Fact]
    public async Task Relay_ShutdownAllowsSessionClearBeforeCancellation()
    {
        using BlockingLogger<FunctionRpcRelay> logger = new(eventIdToBlock: SessionTerminatedEventId);
        FunctionRpcRelay relay = new(logger, CreateCapabilityProvider(), CreatePodStateManager(), Mock.Of<IHostApplicationLifetime>());
        using CancellationTokenSource timeout = new(TestTimeout);
        Task<FunctionRpcRelayTerminalState> runtimeTask =
            relay.AttachAsync(FunctionRpcRelaySide.Runtime, new BlockingStreamReader(), new TestServerStreamWriter(), timeout.Token);
        Task<FunctionRpcRelayTerminalState> workerTask =
            relay.AttachAsync(FunctionRpcRelaySide.Worker, new BlockingStreamReader(), new TestServerStreamWriter(), timeout.Token);
        await WaitForAttachmentAsync(relay, FunctionRpcRelaySide.Runtime, timeout.Token);
        await WaitForAttachmentAsync(relay, FunctionRpcRelaySide.Worker, timeout.Token);

        Task stopTask = Task.Run(() => relay.StopAsync(timeout.Token), timeout.Token);
        try
        {
            await logger.LogEntered.WaitAsync(timeout.Token);
            FunctionRpcRelayTerminalState[] terminalStates =
                await Task.WhenAll(runtimeTask, workerTask).WaitAsync(timeout.Token);
            Assert.All(terminalStates, static state => Assert.Equal(FunctionRpcRelayTerminationReason.Shutdown, state.Reason));
            Assert.False(relay.IsAttached(FunctionRpcRelaySide.Runtime));
            Assert.False(relay.IsAttached(FunctionRpcRelaySide.Worker));
            Assert.Equal(FunctionRpcRelayTerminationReason.Shutdown, relay.LastTerminalState?.Reason);
            Assert.False(stopTask.IsCompleted);
        }
        finally
        {
            logger.Release();
        }

        await stopTask.WaitAsync(timeout.Token);
        Assert.Equal(FunctionRpcRelayTerminationReason.Shutdown, relay.LastTerminalState?.Reason);
        await relay.DisposeAsync();
    }

    [Fact]
    public async Task BlockingLogger_SecondaryFailureDoesNotConsumeTerminationGate()
    {
        using BlockingLogger<FunctionRpcRelay> logger = new(eventIdToBlock: SessionTerminatedEventId);
        using CancellationTokenSource timeout = new(TestTimeout);
        Task logging = Task.Run(() =>
        {
            // Completing the channels can let a secondary log race ahead of the termination log.
            logger.Log(LogLevel.Debug, new EventId(2), "Secondary stream failure", null, static (state, _) => state);
            logger.Log(LogLevel.Debug, new EventId(SessionTerminatedEventId), "Session terminated", null, static (state, _) => state);
        }, timeout.Token);

        try
        {
            EventId blockedEvent = await logger.LogEntered.WaitAsync(timeout.Token);
            Assert.Equal(SessionTerminatedEventId, blockedEvent.Id);
            Assert.False(logging.IsCompleted);
        }
        finally
        {
            logger.Release();
            await logging.WaitAsync(TestTimeout);
        }
    }

    private static WorkerProxyWebApplicationFactory CreateFactory(bool assignDefaultMtls = false)
    {
        return new WorkerProxyWebApplicationFactory(assignDefaultMtls: assignDefaultMtls);
    }

    private static FunctionRpcRelay CreateInProcessRelay(WorkerPodStateManager? stateManager = null)
    {
        return new FunctionRpcRelay(NullLogger<FunctionRpcRelay>.Instance, CreateCapabilityProvider(),
            stateManager ?? CreatePodStateManager(), Mock.Of<IHostApplicationLifetime>());
    }

    private static WorkerPodStateManager CreatePodStateManager()
    {
        IOptions<WorkerProxyOptions> options = Options.Create(new WorkerProxyOptions { PodName = "test-worker-pod" });
        return new(options, TimeProvider.System);
    }

    private static StreamingMessage CreateStartStream(string requestId = "worker-start")
        => new() { RequestId = requestId, StartStream = new() { WorkerId = "test-worker" } };

    private static WorkerHttpCapabilityProvider CreateCapabilityProvider(
        WorkerProxyOptions? options = null)
    {
        IOptions<WorkerProxyOptions> configuredOptions = Options.Create(options ?? new());
        return new(configuredOptions, NullLogger<WorkerHttpCapabilityProvider>.Instance);
    }

    private static RelayClient CreateClient(WorkerProxyWebApplicationFactory factory, FunctionRpcRelaySide side, CancellationToken cancellationToken)
    {
        return CreateClient(factory.GetFunctionRpcAddress(side), cancellationToken);
    }

    private static RelayClient CreateClient(
        Uri address,
        CancellationToken cancellationToken,
        Metadata? headers = null,
        MtlsCredentialData? runtimeMtls = null)
    {
        UriBuilder normalizedAddress = new(address);
        if (IPAddress.TryParse(address.Host.Trim('[', ']'), out IPAddress? ipAddress)
            && (ipAddress.Equals(IPAddress.Any) || ipAddress.Equals(IPAddress.IPv6Any)))
        {
            normalizedAddress.Host = IPAddress.Loopback.ToString();
        }

        MtlsCredentials? credentials = null;
        GrpcChannelOptions channelOptions = new();
        if (string.Equals(normalizedAddress.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            (SocketsHttpHandler handler, credentials) =
                WorkerProxyMtlsTestHelper.CreateRuntimeMtlsHandler(runtimeMtls, allowAutoRedirect: false);
            channelOptions.HttpHandler = handler;
            channelOptions.DisposeHttpClient = true;
        }

        GrpcChannel channel = GrpcChannel.ForAddress(normalizedAddress.Uri, channelOptions);
        AsyncDuplexStreamingCall<StreamingMessage, StreamingMessage> call =
            channel.CreateCallInvoker().AsyncDuplexStreamingCall(EventStreamMethod, host: null,
                new CallOptions(headers: headers, cancellationToken: cancellationToken));

        return new RelayClient(channel, call, credentials);
    }

    private static StreamingMessage CreateMessage(string requestId, string? payload = null)
    {
        return new StreamingMessage
        {
            RequestId = requestId,
            RpcLog = new RpcLog
            {
                Level = RpcLog.Types.Level.Information,
                Message = payload ?? requestId
            }
        };
    }

    private static IReadOnlyList<StreamingMessage> CreateMessages(string prefix, int count)
    {
        return Enumerable.Range(0, count)
            .Select(index => CreateMessage($"{prefix}-{index}"))
            .ToArray();
    }

    private static async Task ExchangeAsync(RelayClient runtime, RelayClient worker, string requestIdPrefix, CancellationToken cancellationToken)
    {
        StreamingMessage runtimeMessage = CreateMessage($"{requestIdPrefix}-runtime");
        StreamingMessage workerMessage = CreateMessage($"{requestIdPrefix}-worker");
        StreamingMessage start = CreateStartStream($"{requestIdPrefix}-start");
        await Task.WhenAll(runtime.WriteAsync(runtimeMessage, cancellationToken), worker.WriteAsync(start, cancellationToken));

        Assert.Equal(runtimeMessage, await worker.ReadAsync(cancellationToken));
        Assert.Equal(start, await runtime.ReadAsync(cancellationToken));
        await worker.WriteAsync(workerMessage, cancellationToken);
        Assert.Equal(workerMessage, await runtime.ReadAsync(cancellationToken));
    }

    private static async Task WaitForAttachmentAsync(FunctionRpcRelay relay, FunctionRpcRelaySide side, CancellationToken cancellationToken)
    {
        while (!relay.IsAttached(side))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), cancellationToken);
        }
    }

    private static async Task WaitForReleaseAsync(FunctionRpcRelay relay, CancellationToken cancellationToken)
    {
        while (relay.IsAttached(FunctionRpcRelaySide.Runtime) || relay.IsAttached(FunctionRpcRelaySide.Worker) || relay.LastTerminalState is null)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), cancellationToken);
        }
    }
}
