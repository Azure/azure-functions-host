// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Azure.Functions.WorkerProxy.Http;
using Azure.Functions.WorkerProxy.Rpc;
using Azure.Functions.WorkerProxy.State;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Azure.WebJobs.Script.Grpc.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Azure.Functions.WorkerProxy.Tests;

public partial class FunctionRpcRelayTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Relay_NormalInitialization_RewritesOnlyWorkerCapabilities(bool runtimeConnectsFirst)
    {
        const string proxyEndpoint = "https://worker-pod.example:48801/";
        await using WorkerProxyWebApplicationFactory factory = new();
        FunctionRpcRelay relay = factory.Services.GetRequiredService<FunctionRpcRelay>();
        WorkerPodStateManager manager = factory.Services.GetRequiredService<WorkerPodStateManager>();
        Assert.Equal(WorkerAssignmentResult.Created,
            manager.Assign(CreateWorkerAssignment("http", httpProxyEndpoint: "worker-pod.example:48801")));
        using CancellationTokenSource timeout = new(TestTimeout);
        await using RelayClient runtime = CreateClient(factory, FunctionRpcRelaySide.Runtime, timeout.Token);
        await using RelayClient worker = CreateClient(factory, FunctionRpcRelaySide.Worker, timeout.Token);
        StreamingMessage start = new() { StartStream = new() { WorkerId = "worker-id" } };
        StreamingMessage init = new()
        {
            RequestId = "runtime-init",
            WorkerInitRequest = new() { HostVersion = "test-host", FunctionAppDirectory = "app" }
        };

        if (runtimeConnectsFirst)
        {
            await runtime.WriteAsync(init, timeout.Token);
            await WaitForAttachmentAsync(relay, FunctionRpcRelaySide.Runtime, timeout.Token);
            await worker.WriteAsync(start, timeout.Token);
        }
        else
        {
            await worker.WriteAsync(start, timeout.Token);
            await WaitForAttachmentAsync(relay, FunctionRpcRelaySide.Worker, timeout.Token);
            await runtime.WriteAsync(init, timeout.Token);
        }

        Assert.Equal(start, await runtime.ReadAsync(timeout.Token));
        Assert.Equal(init, await worker.ReadAsync(timeout.Token));
        StreamingMessage response = CreateInitResponse("runtime-init", "http://localhost:1234/worker/");
        StreamingMessage expected = response.Clone();
        expected.WorkerInitResponse.Capabilities["HttpUri"] = proxyEndpoint;
        expected.WorkerInitResponse.Capabilities["FunctionGroupName"] = "http";
        expected.WorkerInitResponse.Capabilities["IsAlwaysReady"] = bool.FalseString;
        expected.WorkerInitResponse.Capabilities["MaxHttpConcurrency"] = "16";

        await worker.WriteAsync(response, timeout.Token);

        Assert.Equal(expected, await runtime.ReadAsync(timeout.Token));
        Assert.Equal(new Uri("http://localhost:1234/worker/"), relay.WorkerHttpDestination);
    }

    [Theory]
    [InlineData(StatusResult.Types.Status.Failure)]
    [InlineData(StatusResult.Types.Status.Cancelled)]
    public async Task Relay_UnsuccessfulInitialization_DoesNotCaptureOrRewriteCapabilities(StatusResult.Types.Status status)
    {
        await using WorkerProxyWebApplicationFactory factory = CreateFactory(assignDefaultMtls: true);
        FunctionRpcRelay relay = factory.Services.GetRequiredService<FunctionRpcRelay>();
        using CancellationTokenSource timeout = new(TestTimeout);
        await using RelayClient runtime = CreateClient(factory, FunctionRpcRelaySide.Runtime, timeout.Token);
        await using RelayClient worker = CreateClient(factory, FunctionRpcRelaySide.Worker, timeout.Token);
        await runtime.WriteAsync(CreateMessage("attach"), timeout.Token);
        StreamingMessage start = CreateStartStream();
        await worker.WriteAsync(start, timeout.Token);
        Assert.Equal(start, await runtime.ReadAsync(timeout.Token));
        StreamingMessage response = CreateInitResponse("failed-init", "http://localhost:1234");
        response.WorkerInitResponse.Result = new() { Status = status };

        await worker.WriteAsync(response, timeout.Token);

        Assert.Equal(response, await runtime.ReadAsync(timeout.Token));
        Assert.Null(relay.WorkerHttpDestination);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData((StatusResult.Types.Status)100, true)]
    public async Task Relay_MalformedWorkerInitializationIsRejectedAndUnhealthy(StatusResult.Types.Status? status, bool draining)
    {
        await using WorkerProxyWebApplicationFactory factory = CreateFactory();
        using HttpClient management = factory.CreateWorkerProxyClient();
        WorkerPodStateManager manager = factory.Services.GetRequiredService<WorkerPodStateManager>();
        FunctionRpcRelay relay = factory.Services.GetRequiredService<FunctionRpcRelay>();
        Assert.Equal(WorkerAssignmentResult.Created, manager.Assign(CreateWorkerAssignment()));
        using CancellationTokenSource timeout = new(TestTimeout);
        await using RelayClient runtime = CreateClient(factory, FunctionRpcRelaySide.Runtime, timeout.Token);
        await using RelayClient worker = CreateClient(factory, FunctionRpcRelaySide.Worker, timeout.Token);
        StreamingMessage init = new() { RequestId = "init", WorkerInitRequest = new() };
        StreamingMessage start = CreateStartStream();
        await runtime.WriteAsync(init, timeout.Token);
        await worker.WriteAsync(start, timeout.Token);
        Assert.Equal(start, await runtime.ReadAsync(timeout.Token));
        Assert.Equal(init, await worker.ReadAsync(timeout.Token));

        if (draining)
        {
            Task<WorkerStatePollResult> drainPoll = manager.WaitForChangeAsync(manager.State.Revision, timeout.Token);
            await runtime.WriteAsync(new() { WorkerDraining = new() }, timeout.Token);
            Assert.True((await drainPoll).State?.IsDraining);
        }

        StreamingMessage response = CreateInitResponse("init", "http://localhost:1234");
        response.WorkerInitResponse.Result = status is { } result ? new() { Status = result } : null;
        await worker.WriteAsync(response, timeout.Token);

        Grpc.Core.RpcException rejection = await Assert.ThrowsAsync<Grpc.Core.RpcException>(() => runtime.ReadAsync(timeout.Token));
        Assert.Equal(StatusCode.Unavailable, rejection.StatusCode);
        await WaitForReleaseAsync(relay, timeout.Token);
        Assert.Equal(FunctionRpcRelaySide.Worker, relay.LastTerminalState?.Side);
        Assert.IsType<InvalidDataException>(relay.LastTerminalState?.Exception);
        WorkerOriginState removed = await ReadManagementStateAsync(management, timeout.Token);
        Assert.Equal(WorkerStatus.RemovalRequested, removed.Status);
        Assert.True(removed.IsUnhealthy);
        Assert.Equal(WorkerAssignmentState.Failed, manager.State.AssignmentState);
        Assert.Null(relay.WorkerHttpDestination);
    }

    [Fact]
    public async Task Relay_RuntimeMessages_AreNotCapabilityFinalized()
    {
        await using WorkerProxyWebApplicationFactory factory = CreateFactory(assignDefaultMtls: true);
        FunctionRpcRelay relay = factory.Services.GetRequiredService<FunctionRpcRelay>();
        using CancellationTokenSource timeout = new(TestTimeout);
        await using RelayClient runtime = CreateClient(factory, FunctionRpcRelaySide.Runtime, timeout.Token);
        await using RelayClient worker = CreateClient(factory, FunctionRpcRelaySide.Worker, timeout.Token);
        await worker.WriteAsync(CreateStartStream(), timeout.Token);
        StreamingMessage message = CreateInitResponse("runtime-message", "http://localhost:1234");

        await runtime.WriteAsync(message, timeout.Token);

        Assert.Equal(message, await worker.ReadAsync(timeout.Token));
        Assert.Null(relay.WorkerHttpDestination);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("http://localhost:1234/worker/")]
    public async Task Relay_FinalizesCapabilitiesOnceOnAnOwnedCopy(string? firstHttpUri)
    {
        WorkerProxyOptions options = new() { PodName = "test-worker-pod" };
        WorkerPodStateManager manager = new(Options.Create(options), TimeProvider.System);
        await using FunctionRpcRelay relay = new(
            NullLogger<FunctionRpcRelay>.Instance,
            CreateCapabilityProvider(options),
            manager,
            Mock.Of<IHostApplicationLifetime>());
        using CancellationTokenSource timeout = new(TestTimeout);
        Channel<StreamingMessage> inbound = Channel.CreateUnbounded<StreamingMessage>();
        Channel<StreamingMessage> outbound = Channel.CreateUnbounded<StreamingMessage>();
        Task<FunctionRpcRelayTerminalState> runtimeTask = relay.AttachAsync(
            FunctionRpcRelaySide.Runtime, new BlockingStreamReader(), CreateMessageWriter(outbound.Writer, message =>
            {
                if (message.WorkerInitResponse is not null)
                {
                    Assert.Equal(firstHttpUri is null ? null : new Uri(firstHttpUri), relay.WorkerHttpDestination);
                }
            }), timeout.Token);
        Task<FunctionRpcRelayTerminalState> workerTask = relay.AttachAsync(
            FunctionRpcRelaySide.Worker, CreateMessageReader(inbound.Reader), new TestServerStreamWriter(), timeout.Token);
        StreamingMessage start = CreateStartStream();
        await inbound.Writer.WriteAsync(start, timeout.Token);
        Assert.Equal(start, await outbound.Reader.ReadAsync(timeout.Token));
        Assert.Equal(WorkerAssignmentResult.Created,
            manager.Assign(CreateWorkerAssignment("background", httpProxyEndpoint: "worker-pod.example:48801")));
        StreamingMessage first = CreateInitResponse("first-init", firstHttpUri);
        StreamingMessage expected = first.Clone();
        if (firstHttpUri is not null)
        {
            expected.WorkerInitResponse.Capabilities["HttpUri"] = "https://worker-pod.example:48801/";
        }

        expected.WorkerInitResponse.Capabilities["FunctionGroupName"] = "background";
        expected.WorkerInitResponse.Capabilities["IsAlwaysReady"] = bool.FalseString;

        await inbound.Writer.WriteAsync(first, timeout.Token);
        StreamingMessage finalized = await outbound.Reader.ReadAsync(timeout.Token);

        Assert.NotSame(first, finalized);
        Assert.Equal(expected, finalized);
        Assert.Equal(firstHttpUri is null ? null : new Uri(firstHttpUri), relay.WorkerHttpDestination);
        Assert.Equal(firstHttpUri, first.WorkerInitResponse.Capabilities.GetValueOrDefault("HttpUri"));

        // Repeated responses reuse the first finalized capability snapshot.
        first.WorkerInitResponse.Capabilities.Clear();
        finalized.WorkerInitResponse.Capabilities.Clear();
        StreamingMessage repeated = CreateInitResponse("second-init", "http://localhost:5678");
        repeated.WorkerInitResponse.Capabilities["WorkerIndexing"] = "changed";
        StreamingMessage repeatedExpected = repeated.Clone();
        repeatedExpected.WorkerInitResponse.Capabilities.Clear();
        repeatedExpected.WorkerInitResponse.Capabilities.Add(expected.WorkerInitResponse.Capabilities);
        await inbound.Writer.WriteAsync(repeated, timeout.Token);

        Assert.Equal(repeatedExpected, await outbound.Reader.ReadAsync(timeout.Token));
        Assert.Equal(firstHttpUri is null ? null : new Uri(firstHttpUri), relay.WorkerHttpDestination);
        await relay.StopAsync(timeout.Token);
        await Task.WhenAll(runtimeTask, workerTask).WaitAsync(timeout.Token);
    }

    [Theory]
    [InlineData(true, "http://localhost:1234/", "http")]
    [InlineData(false, "http://localhost:1234/", "http")]
    [InlineData(true, null, "durable")]
    [InlineData(false, null, "durable")]
    [InlineData(true, "", "function:TimerProcessor")]
    [InlineData(false, "", "function:TimerProcessor")]
    [InlineData(true, " ", "deployment:validation")]
    [InlineData(false, " ", "deployment:validation")]
    public async Task Relay_InitializationBeforeAssignment_WaitsForAssignedCapabilities(bool identifiedRuntime, string? httpUri, string group)
    {
        WorkerProxyOptions options = new() { PodName = "test-worker-pod" };
        WorkerPodStateManager manager = new(Options.Create(options), TimeProvider.System);
        await using FunctionRpcRelay relay = new(
            NullLogger<FunctionRpcRelay>.Instance,
            CreateCapabilityProvider(options),
            manager,
            Mock.Of<IHostApplicationLifetime>());
        using CancellationTokenSource timeout = new(TestTimeout);
        PodIdentity? runtimeIdentity = identifiedRuntime
            ? new PodIdentity("runtime-ns", "runtime-pod", new("test-app", 42, "test-stamp"))
            : null;
        Channel<StreamingMessage> runtimeInbound = Channel.CreateUnbounded<StreamingMessage>();
        Channel<StreamingMessage> runtimeOutbound = Channel.CreateUnbounded<StreamingMessage>();
        Channel<StreamingMessage> workerInbound = Channel.CreateUnbounded<StreamingMessage>();
        Channel<StreamingMessage> workerOutbound = Channel.CreateUnbounded<StreamingMessage>();
        Task<FunctionRpcRelayTerminalState> runtimeTask = relay.AttachAsync(
            FunctionRpcRelaySide.Runtime,
            CreateMessageReader(runtimeInbound.Reader),
            CreateMessageWriter(runtimeOutbound.Writer),
            timeout.Token,
            runtimeIdentity);
        Task<FunctionRpcRelayTerminalState> workerTask = relay.AttachAsync(
            FunctionRpcRelaySide.Worker,
            CreateMessageReader(workerInbound.Reader),
            CreateMessageWriter(workerOutbound.Writer),
            timeout.Token);
        StreamingMessage start = CreateStartStream("attach");
        await workerInbound.Writer.WriteAsync(start, timeout.Token);
        Assert.Equal(start, await runtimeOutbound.Reader.ReadAsync(timeout.Token));
        StreamingMessage init = new() { RequestId = "init", WorkerInitRequest = new() };
        await runtimeInbound.Writer.WriteAsync(init, timeout.Token);
        Assert.Equal(init, await workerOutbound.Reader.ReadAsync(timeout.Token));
        StreamingMessage initial = CreateInitResponse("init", httpUri);
        initial.WorkerInitResponse.Capabilities["FunctionGroupName"] = "untrusted-worker-group";
        await workerInbound.Writer.WriteAsync(initial, timeout.Token);
        while (manager.PendingWaiterCount == 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);
        }

        Task<StreamingMessage> forwarded = runtimeOutbound.Reader.ReadAsync(timeout.Token).AsTask();
        Assert.False(forwarded.IsCompleted);
        Assert.Null(relay.WorkerHttpDestination);
        StreamingMessage runtimeMessage = CreateMessage("runtime-still-active");
        await runtimeInbound.Writer.WriteAsync(runtimeMessage, timeout.Token);
        Assert.Equal(runtimeMessage, await workerOutbound.Reader.ReadAsync(timeout.Token));
        StreamingMessage queued = CreateMessage("worker-queued-behind-init");
        StreamingMessage nextQueued = CreateMessage("worker-next-queued");
        await workerInbound.Writer.WriteAsync(queued, timeout.Token);
        await workerInbound.Writer.WriteAsync(nextQueued, timeout.Token);
        Assert.Equal(WorkerAssignmentResult.Created,
            manager.Assign(CreateWorkerAssignment(group, 10, "assigned.example:443")));

        StreamingMessage response = await forwarded;
        Assert.Equal(group, response.WorkerInitResponse.Capabilities["FunctionGroupName"]);
        if (string.Equals(group, "http", StringComparison.OrdinalIgnoreCase))
        {
            Assert.Equal("https://assigned.example/", response.WorkerInitResponse.Capabilities["HttpUri"]);
            Assert.Equal("10", response.WorkerInitResponse.Capabilities["MaxHttpConcurrency"]);
        }
        else
        {
            Assert.False(response.WorkerInitResponse.Capabilities.ContainsKey("MaxHttpConcurrency"));
        }
        Assert.Equal(queued, await runtimeOutbound.Reader.ReadAsync(timeout.Token));
        Assert.Equal(nextQueued, await runtimeOutbound.Reader.ReadAsync(timeout.Token));
        Assert.Equal(string.IsNullOrWhiteSpace(httpUri) ? null : new Uri(httpUri), relay.WorkerHttpDestination);
        Assert.Equal(0, manager.PendingWaiterCount);
        while (identifiedRuntime && !manager.State.IsRuntimeInitialized)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);
        }

        Assert.Equal(identifiedRuntime, manager.State.IsRuntimeInitialized);
        Assert.Equal(10, manager.State.MaxHttpConcurrency);
        await relay.StopAsync(timeout.Token);
        await Task.WhenAll(runtimeTask, workerTask).WaitAsync(timeout.Token);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Relay_WorkerCompletionWhileWaitingForAssignment_TerminatesSession(bool queuedMessage, bool advertiseHttp)
    {
        WorkerPodStateManager manager = CreatePodStateManager();
        await using FunctionRpcRelay relay = CreateInProcessRelay(manager);
        using CancellationTokenSource timeout = new(TestTimeout);
        Channel<StreamingMessage> runtimeInbound = Channel.CreateUnbounded<StreamingMessage>();
        Channel<StreamingMessage> runtimeOutbound = Channel.CreateUnbounded<StreamingMessage>();
        Channel<StreamingMessage> workerInbound = Channel.CreateUnbounded<StreamingMessage>();
        Channel<StreamingMessage> workerOutbound = Channel.CreateUnbounded<StreamingMessage>();
        Task<FunctionRpcRelayTerminalState> runtimeTask = relay.AttachAsync(
            FunctionRpcRelaySide.Runtime,
            CreateMessageReader(runtimeInbound.Reader),
            CreateMessageWriter(runtimeOutbound.Writer),
            timeout.Token);
        Task<FunctionRpcRelayTerminalState> workerTask = relay.AttachAsync(
            FunctionRpcRelaySide.Worker,
            CreateMessageReader(workerInbound.Reader),
            CreateMessageWriter(workerOutbound.Writer),
            timeout.Token);
        await workerInbound.Writer.WriteAsync(CreateStartStream("attach"), timeout.Token);
        await runtimeOutbound.Reader.ReadAsync(timeout.Token);
        WorkerPodState attached = manager.State;
        await workerInbound.Writer.WriteAsync(CreateInitResponse("init", advertiseHttp ? "http://localhost:1234/" : null), timeout.Token);
        while (manager.PendingWaiterCount == 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);
        }

        if (queuedMessage)
        {
            await workerInbound.Writer.WriteAsync(CreateMessage("queued-behind-init"), timeout.Token);
        }

        workerInbound.Writer.Complete();

        await Task.WhenAll(runtimeTask, workerTask).WaitAsync(TimeSpan.FromSeconds(5));
        while (manager.PendingWaiterCount != 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);
        }

        Assert.False(timeout.IsCancellationRequested);
        Assert.Equal(FunctionRpcRelayTerminationReason.PeerClosed, relay.LastTerminalState?.Reason);
        Assert.Equal(FunctionRpcRelaySide.Worker, relay.LastTerminalState?.Side);
        Assert.False(manager.State.IsWorkerReady);
        Assert.Equal(WorkerAssignmentState.Failed, manager.State.AssignmentState);
        Assert.True(WorkerOriginState.FromState(manager.State).IsUnhealthy);
        Assert.True(manager.State.RemovalRequested);
        Assert.Equal(attached.StartupTime, manager.State.StartupTime);
        Assert.Null(relay.WorkerHttpDestination);
        Assert.Null(manager.GetWorkerCapabilitySnapshot(attached.SessionId!.Value).HttpProxyEndpoint);
        WorkerPodState removed = manager.State;
        Assert.Equal(WorkerAssignmentResult.WorkerNotReady, manager.Assign(CreateWorkerAssignment()));

        foreach (FunctionRpcRelaySide side in new[] { FunctionRpcRelaySide.Runtime, FunctionRpcRelaySide.Worker })
        {
            FunctionRpcRelayAttachmentException rejected = await Assert.ThrowsAsync<FunctionRpcRelayAttachmentException>(() =>
                relay.AttachAsync(side, new BlockingStreamReader(), new TestServerStreamWriter(), timeout.Token));
            Assert.Equal(FunctionRpcRelayAttachmentFailure.PodStateRejected, rejected.Failure);
        }

        Assert.Same(removed, manager.State);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    public async Task Relay_TerminationWhileWaitingForAssignment_ReleasesWaiter(bool shutdown, bool cancelRuntime, bool advertiseHttp)
    {
        WorkerPodStateManager manager = CreatePodStateManager();
        await using FunctionRpcRelay relay = CreateInProcessRelay(manager);
        using CancellationTokenSource timeout = new(TestTimeout);
        using CancellationTokenSource runtimeCancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        PodIdentity runtimeIdentity = new("runtime-ns", "runtime-pod", new("test-app", 42, "test-stamp"));
        Channel<StreamingMessage> runtimeInbound = Channel.CreateUnbounded<StreamingMessage>();
        Channel<StreamingMessage> runtimeOutbound = Channel.CreateUnbounded<StreamingMessage>();
        Channel<StreamingMessage> workerInbound = Channel.CreateUnbounded<StreamingMessage>();
        Channel<StreamingMessage> workerOutbound = Channel.CreateUnbounded<StreamingMessage>();
        Task<FunctionRpcRelayTerminalState> runtimeTask = relay.AttachAsync(
            FunctionRpcRelaySide.Runtime,
            CreateMessageReader(runtimeInbound.Reader),
            CreateMessageWriter(runtimeOutbound.Writer),
            runtimeCancellation.Token,
            runtimeIdentity);
        Task<FunctionRpcRelayTerminalState> workerTask = relay.AttachAsync(
            FunctionRpcRelaySide.Worker,
            CreateMessageReader(workerInbound.Reader),
            CreateMessageWriter(workerOutbound.Writer),
            timeout.Token);
        await workerInbound.Writer.WriteAsync(CreateStartStream("attach"), timeout.Token);
        await runtimeOutbound.Reader.ReadAsync(timeout.Token);
        WorkerPodState attached = manager.State;
        await workerInbound.Writer.WriteAsync(CreateInitResponse("init", advertiseHttp ? "http://localhost:1234/" : null), timeout.Token);
        while (manager.PendingWaiterCount == 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);
        }

        await workerInbound.Writer.WriteAsync(CreateMessage("queued-behind-init"), timeout.Token);
        if (shutdown)
        {
            await relay.StopAsync(timeout.Token);
        }
        else if (cancelRuntime)
        {
            runtimeCancellation.Cancel();
        }
        else
        {
            runtimeInbound.Writer.Complete();
        }

        await Task.WhenAll(runtimeTask, workerTask).WaitAsync(timeout.Token);
        while (manager.PendingWaiterCount != 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);
        }

        Assert.Null(relay.WorkerHttpDestination);
        Assert.False(manager.State.IsWorkerReady);
        Assert.Null(manager.State.RuntimeIdentity);
        Assert.False(manager.State.RuntimeInitialized);
        Assert.Equal(attached.StartupTime, manager.State.StartupTime);
        Assert.Equal(!shutdown, manager.State.RemovalRequested);
        Assert.Equal(
            shutdown ? WorkerAssignmentResult.Created : WorkerAssignmentResult.WorkerNotReady,
            manager.Assign(CreateWorkerAssignment()));
        Assert.Equal(
            shutdown ? WorkerAssignmentState.Assigned : WorkerAssignmentState.Unassigned,
            manager.State.AssignmentState);
        if (!shutdown)
        {
            FunctionRpcRelayAttachmentException rejected = await Assert.ThrowsAsync<FunctionRpcRelayAttachmentException>(() =>
                relay.AttachAsync(FunctionRpcRelaySide.Runtime, new BlockingStreamReader(), new TestServerStreamWriter(), timeout.Token));
            Assert.Equal(FunctionRpcRelayAttachmentFailure.PodStateRejected, rejected.Failure);
        }
    }

    [Fact]
    public async Task Relay_MissingAdvertisedProxyOrigin_TerminatesWithoutPublishingDestination()
    {
        await using WorkerProxyWebApplicationFactory factory = CreateFactory();
        FunctionRpcRelay relay = factory.Services.GetRequiredService<FunctionRpcRelay>();
        WorkerPodStateManager manager = factory.Services.GetRequiredService<WorkerPodStateManager>();
        Assert.Equal(WorkerAssignmentResult.Created, manager.Assign(CreateWorkerAssignment()));
        using CancellationTokenSource timeout = new(TestTimeout);
        await using RelayClient runtime = CreateClient(factory, FunctionRpcRelaySide.Runtime, timeout.Token);
        await using RelayClient worker = CreateClient(factory, FunctionRpcRelaySide.Worker, timeout.Token);
        await ExchangeAsync(runtime, worker, "attach", timeout.Token);

        await worker.WriteAsync(CreateInitResponse("init", "http://localhost:1234"), timeout.Token);

        Assert.Equal(StatusCode.Unavailable, await runtime.WaitForTerminationAsync(timeout.Token));
        Assert.Equal(StatusCode.Unavailable, await worker.WaitForTerminationAsync(timeout.Token));
        await WaitForReleaseAsync(relay, timeout.Token);
        Assert.Null(relay.WorkerHttpDestination);
        Assert.Equal(FunctionRpcRelayTerminationReason.Faulted, relay.LastTerminalState?.Reason);
        InvalidOperationException exception = Assert.IsType<InvalidOperationException>(relay.LastTerminalState?.Exception);
        Assert.Contains("httpProxyEndpoint", exception.Message);
    }

    [Theory]
    [InlineData("relative", null)]
    [InlineData("http://localhost:1234", "ftp://override:5678")]
    public async Task Relay_InvalidHttpConfiguration_FaultsInsteadOfAdvertisingGrpcFallback(string advertisedEndpoint, string? overrideEndpoint)
    {
        Dictionary<string, string?> configuration = new()
        {
            [$"{WorkerProxyOptions.SectionName}:{nameof(WorkerProxyOptions.WorkerHttpEndpoint)}"] = overrideEndpoint
        };
        await using WorkerProxyWebApplicationFactory factory = new(configuration);
        FunctionRpcRelay relay = factory.Services.GetRequiredService<FunctionRpcRelay>();
        WorkerPodStateManager manager = factory.Services.GetRequiredService<WorkerPodStateManager>();
        Assert.Equal(WorkerAssignmentResult.Created, manager.Assign(CreateWorkerAssignment()));
        using CancellationTokenSource timeout = new(TestTimeout);
        await using RelayClient runtime = CreateClient(factory, FunctionRpcRelaySide.Runtime, timeout.Token);
        await using RelayClient worker = CreateClient(factory, FunctionRpcRelaySide.Worker, timeout.Token);
        await ExchangeAsync(runtime, worker, "attach", timeout.Token);

        await worker.WriteAsync(CreateInitResponse("init", advertisedEndpoint), timeout.Token);

        Assert.Equal(StatusCode.Unavailable, await runtime.WaitForTerminationAsync(timeout.Token));
        Assert.Equal(StatusCode.Unavailable, await worker.WaitForTerminationAsync(timeout.Token));
        await WaitForReleaseAsync(relay, timeout.Token);
        Assert.Null(relay.WorkerHttpDestination);
        Assert.Equal(FunctionRpcRelayTerminationReason.Faulted, relay.LastTerminalState?.Reason);
        Assert.IsType<InvalidOperationException>(relay.LastTerminalState?.Exception);
    }

    [Fact]
    public async Task Relay_BlockedCapabilityLogging_DoesNotBlockShutdown()
    {
        using BlockingLogger<WorkerHttpCapabilityProvider> logger = new();
        IOptions<WorkerProxyOptions> options = Options.Create(new WorkerProxyOptions());
        WorkerHttpCapabilityProvider provider = new(options, logger);
        WorkerPodStateManager manager = CreatePodStateManager();
        await using FunctionRpcRelay relay = new(NullLogger<FunctionRpcRelay>.Instance, provider, manager, Mock.Of<IHostApplicationLifetime>());
        using CancellationTokenSource timeout = new(TestTimeout);
        Channel<StreamingMessage> inbound = Channel.CreateUnbounded<StreamingMessage>();
        Channel<StreamingMessage> outbound = Channel.CreateUnbounded<StreamingMessage>();
        Task<FunctionRpcRelayTerminalState> runtimeTask = relay.AttachAsync(
            FunctionRpcRelaySide.Runtime, new BlockingStreamReader(), CreateMessageWriter(outbound.Writer), timeout.Token);
        Task<FunctionRpcRelayTerminalState> workerTask = relay.AttachAsync(
            FunctionRpcRelaySide.Worker, CreateMessageReader(inbound.Reader), new TestServerStreamWriter(), timeout.Token);
        await inbound.Writer.WriteAsync(CreateStartStream(), timeout.Token);
        await outbound.Reader.ReadAsync(timeout.Token);
        Assert.Equal(WorkerAssignmentResult.Created, manager.Assign(CreateWorkerAssignment()));
        await inbound.Writer.WriteAsync(CreateInitResponse("init", "invalid"), timeout.Token);

        try
        {
            await logger.LogEntered.WaitAsync(timeout.Token);
            await Task.Run(() => relay.StopAsync(timeout.Token), timeout.Token).WaitAsync(timeout.Token);
            FunctionRpcRelayTerminalState[] terminalStates = await Task.WhenAll(runtimeTask, workerTask).WaitAsync(timeout.Token);
            Assert.All(terminalStates, static state => Assert.Equal(FunctionRpcRelayTerminationReason.Shutdown, state.Reason));
            Assert.Null(relay.WorkerHttpDestination);
        }
        finally
        {
            logger.Release();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Relay_TerminatedAssignment_RejectsReplacementWithoutReusingPreviousDestination(bool runtimeFirst)
    {
        await using WorkerProxyWebApplicationFactory factory = new();
        FunctionRpcRelay relay = factory.Services.GetRequiredService<FunctionRpcRelay>();
        WorkerPodStateManager manager = factory.Services.GetRequiredService<WorkerPodStateManager>();
        Assert.Equal(WorkerAssignmentResult.Created,
            manager.Assign(CreateWorkerAssignment("http", httpProxyEndpoint: "worker-pod:28080")));
        using CancellationTokenSource timeout = new(TestTimeout);

        await using (RelayClient runtime = CreateClient(factory, FunctionRpcRelaySide.Runtime, timeout.Token))
        await using (RelayClient worker = CreateClient(factory, FunctionRpcRelaySide.Worker, timeout.Token))
        {
            await ExchangeAsync(runtime, worker, "first", timeout.Token);
            StreamingMessage first = CreateInitResponse("first-init", "http://localhost:1234");
            first.WorkerInitResponse.Capabilities["original-only"] = "true";
            await worker.WriteAsync(first, timeout.Token);
            await runtime.ReadAsync(timeout.Token);
            Assert.Equal(new Uri("http://localhost:1234"), relay.WorkerHttpDestination);
            await worker.CompleteRequestAsync(timeout.Token);
            await Task.WhenAll(runtime.WaitForTerminationAsync(timeout.Token), worker.WaitForTerminationAsync(timeout.Token));
        }

        await WaitForReleaseAsync(relay, timeout.Token);
        Assert.Null(relay.WorkerHttpDestination);
        WorkerPodState terminated = manager.State;
        Assert.Equal(WorkerAssignmentState.Failed, terminated.AssignmentState);
        Assert.True(terminated.RemovalRequested);
        Assert.True(WorkerOriginState.FromState(terminated).IsUnhealthy);
        await using RelayClient replacementRuntime = CreateClient(factory, FunctionRpcRelaySide.Runtime, timeout.Token);
        await using RelayClient replacementWorker = CreateClient(factory, FunctionRpcRelaySide.Worker, timeout.Token);
        RelayClient firstPeer = runtimeFirst ? replacementRuntime : replacementWorker;
        RelayClient secondPeer = runtimeFirst ? replacementWorker : replacementRuntime;
        StreamingMessage runtimeMessage = new() { WorkerInitRequest = new() };
        StreamingMessage workerMessage = CreateStartStream("replacement");
        Grpc.Core.RpcException firstFailure = await firstPeer.WriteAndReadRejectionAsync(
            runtimeFirst ? runtimeMessage : workerMessage, timeout.Token);
        Grpc.Core.RpcException secondFailure = await secondPeer.WriteAndReadRejectionAsync(
            runtimeFirst ? workerMessage : runtimeMessage, timeout.Token);

        Assert.Equal(StatusCode.Unavailable, firstFailure.StatusCode);
        Assert.Equal(StatusCode.Unavailable, secondFailure.StatusCode);
        Assert.Null(relay.WorkerHttpDestination);
        Assert.Null(manager.GetWorkerCapabilitySnapshot(terminated.SessionId!.Value).HttpProxyEndpoint);
        Assert.Same(terminated, manager.State);
    }

    [Fact]
    public async Task Relay_TerminalSession_MakesHttpUnavailableBeforeAttachmentsRelease()
    {
        using BlockingLogger<FunctionRpcRelay> logger = new(eventIdToBlock: SessionTerminatedEventId);
        await using WorkerProxyWebApplicationFactory factory = new(
            configureServices: services => services.AddSingleton<Microsoft.Extensions.Logging.ILogger<FunctionRpcRelay>>(logger));
        FunctionRpcRelay relay = factory.Services.GetRequiredService<FunctionRpcRelay>();
        WorkerPodStateManager manager = factory.Services.GetRequiredService<WorkerPodStateManager>();
        Assert.Equal(WorkerAssignmentResult.Created,
            manager.Assign(CreateWorkerAssignment("http", httpProxyEndpoint: "worker-pod:28080")));
        using CancellationTokenSource timeout = new(TestTimeout);
        await using RelayClient runtime = CreateClient(factory, FunctionRpcRelaySide.Runtime, timeout.Token);
        await using RelayClient worker = CreateClient(factory, FunctionRpcRelaySide.Worker, timeout.Token);
        await ExchangeAsync(runtime, worker, "attach", timeout.Token);
        await worker.WriteAsync(CreateInitResponse("init", "http://localhost:1234"), timeout.Token);
        await runtime.ReadAsync(timeout.Token);

        await runtime.CompleteRequestAsync(timeout.Token);
        try
        {
            await logger.LogEntered.WaitAsync(timeout.Token);
            Assert.Null(relay.WorkerHttpDestination);
            using HttpClient client = factory.CreateHttpForwardingClient();
            using HttpResponseMessage response = await client.GetAsync("/invoke", timeout.Token);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        }
        finally
        {
            logger.Release();
        }
    }

    [Fact]
    public async Task Relay_AdvertisedHttpUri_ForwardsThroughProxyWithoutDestinationOverride()
    {
        const string correlationId = "http-rpc-invocation";
        await using WebApplication workerApp = await WorkerHttpForwardingTests.StartWorkerAsync(async context =>
        {
            Assert.Equal("/worker/invoke", context.Request.Path);
            Assert.Equal("?name=test", context.Request.QueryString.Value);
            Assert.Equal(correlationId, context.Request.Headers["x-ms-invocation-id"]);
            string body = await new StreamReader(context.Request.Body).ReadToEndAsync(context.RequestAborted);
            context.Response.Headers["x-worker"] = "true";
            await context.Response.WriteAsync($"received:{body}", context.RequestAborted);
        });
        Uri destination = new(WorkerHttpForwardingTests.GetAddress(workerApp), "/worker/");
        await using WorkerProxyWebApplicationFactory factory = CreateFactory();
        WorkerPodStateManager manager = factory.Services.GetRequiredService<WorkerPodStateManager>();
        using HttpClient proxyClient = factory.CreateHttpForwardingClient();
        string proxyEndpoint = proxyClient.BaseAddress!.AbsoluteUri;
        Assert.Equal(WorkerAssignmentResult.Created,
            manager.Assign(CreateWorkerAssignment("http", 16, proxyClient.BaseAddress.Authority)));
        using CancellationTokenSource timeout = new(TestTimeout);
        await using RelayClient runtime = CreateClient(factory, FunctionRpcRelaySide.Runtime, timeout.Token);
        await using RelayClient worker = CreateClient(factory, FunctionRpcRelaySide.Worker, timeout.Token);
        await ExchangeAsync(runtime, worker, "attach", timeout.Token);

        await worker.WriteAsync(CreateInitResponse("init", destination.AbsoluteUri), timeout.Token);
        StreamingMessage initialized = await runtime.ReadAsync(timeout.Token);
        Assert.Equal(proxyEndpoint, initialized.WorkerInitResponse.Capabilities["HttpUri"]);
        Assert.Equal("http", initialized.WorkerInitResponse.Capabilities["FunctionGroupName"]);
        Assert.Equal("16", initialized.WorkerInitResponse.Capabilities["MaxHttpConcurrency"]);
        Assert.Equal(destination, factory.Services.GetRequiredService<FunctionRpcRelay>().WorkerHttpDestination);

        using HttpClient client = new(factory.CreateRuntimeMtlsHandler(), disposeHandler: true)
        {
            BaseAddress = new(initialized.WorkerInitResponse.Capabilities["HttpUri"])
        };
        using HttpRequestMessage request = new(HttpMethod.Post, "/invoke?name=test")
        {
            Content = new StringContent("payload", Encoding.UTF8, "text/plain")
        };
        request.Headers.Add("x-ms-invocation-id", correlationId);
        Task<HttpResponseMessage> httpTask = client.SendAsync(request, timeout.Token);
        StreamingMessage invocation = new()
        {
            RequestId = "invocation-request",
            InvocationRequest = new() { InvocationId = correlationId }
        };
        await runtime.WriteAsync(invocation, timeout.Token);
        Assert.Equal(invocation, await worker.ReadAsync(timeout.Token));
        StreamingMessage invocationResult = new()
        {
            RequestId = invocation.RequestId,
            InvocationResponse = new() { InvocationId = correlationId, Result = new() { Status = StatusResult.Types.Status.Success } }
        };
        await worker.WriteAsync(invocationResult, timeout.Token);

        Assert.Equal(invocationResult, await runtime.ReadAsync(timeout.Token));
        using HttpResponseMessage response = await httpTask;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(HttpVersion.Version11, response.Version);
        Assert.True(response.Headers.Contains("x-worker"));
        Assert.Equal("received:payload", await response.Content.ReadAsStringAsync(timeout.Token));
    }

    private static StreamingMessage CreateInitResponse(string requestId, string? httpUri)
    {
        StreamingMessage message = new()
        {
            RequestId = requestId,
            WorkerInitResponse = new()
            {
                Capabilities = { ["WorkerIndexing"] = "true" },
                AppCapabilities = { ["application-capability"] = "application-value" },
                Result = new() { Status = StatusResult.Types.Status.Success, Result = "initialized" },
                WorkerMetadata = new() { RuntimeName = "dotnet-isolated", WorkerVersion = "test-version" }
            }
        };
        if (httpUri is not null)
        {
            message.WorkerInitResponse.Capabilities["HttpUri"] = httpUri;
        }

        return message;
    }

    private static IAsyncStreamReader<StreamingMessage> CreateMessageReader(ChannelReader<StreamingMessage> messages)
    {
        StreamingMessage current = new();
        Mock<IAsyncStreamReader<StreamingMessage>> reader = new(MockBehavior.Strict);
        reader.SetupGet(value => value.Current).Returns(() => current);
        reader.Setup(value => value.MoveNext(It.IsAny<CancellationToken>())).Returns(async (CancellationToken cancellationToken) =>
        {
            if (!await messages.WaitToReadAsync(cancellationToken))
            {
                return false;
            }

            current = await messages.ReadAsync(cancellationToken);
            return true;
        });
        return reader.Object;
    }

    private static IServerStreamWriter<StreamingMessage> CreateMessageWriter(
        ChannelWriter<StreamingMessage> messages, Action<StreamingMessage>? onWrite = null)
    {
        Mock<IServerStreamWriter<StreamingMessage>> writer = new(MockBehavior.Strict);
        writer.Setup(value => value.WriteAsync(It.IsAny<StreamingMessage>(), It.IsAny<CancellationToken>()))
            .Returns((StreamingMessage message, CancellationToken cancellationToken) =>
            {
                onWrite?.Invoke(message);
                return messages.WriteAsync(message, cancellationToken).AsTask();
            });
        return writer.Object;
    }
}
