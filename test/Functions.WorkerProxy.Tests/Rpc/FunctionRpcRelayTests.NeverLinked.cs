// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Azure.Functions.WorkerProxy.Http;
using Azure.Functions.WorkerProxy.Logging;
using Azure.Functions.WorkerProxy.Management;
using Azure.Functions.WorkerProxy.Rpc;
using Azure.Functions.WorkerProxy.State;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;
using Yarp.ReverseProxy.Forwarder;
using GrpcRpcException = Grpc.Core.RpcException;

namespace Azure.Functions.WorkerProxy.Tests;

public partial class FunctionRpcRelayTests
{
    [Theory]
    [InlineData(299, true)]
    [InlineData(300, false)]
    public void NeverLinkedDeadline_StartsAtManagerConstruction(int elapsedSeconds, bool accepted)
    {
        ControlledTimeProvider clock = new();
        clock.Advance(TimeSpan.FromMinutes(10));
        DateTimeOffset startupTime = clock.GetUtcNow();
        WorkerPodStateManager manager = new(
            Options.Create(new WorkerProxyOptions
            {
                PodName = "test-pod",
                NeverLinkedTimeout = TimeSpan.FromMinutes(5)
            }),
            clock);

        clock.Advance(TimeSpan.FromSeconds(elapsedSeconds));

        Assert.Equal(accepted, manager.OnRuntimeAttached(1, null));
        Assert.Equal(!accepted, manager.State.RemovalRequested);
        Assert.Equal(startupTime, manager.State.StartupTime);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(nameof(WorkerStartupMode.Preconfigured), null)]
    [InlineData(nameof(WorkerStartupMode.Preconfigured), 10)]
    [InlineData(nameof(WorkerStartupMode.SpecializationRequired), null)]
    [InlineData(nameof(WorkerStartupMode.SpecializationRequired), 10)]
    public async Task NeverLinkedDeadline_PublishesStickyRemovalAndClosesPodAdmission(
        string? startupMode, int? maxHttpConcurrency)
    {
        ControlledTimeProvider clock = new();
        CapturingEventGenerator eventGenerator = new();
        int forwardedRequests = 0;
        await using WebApplication workerApp = await WorkerHttpForwardingTests.StartWorkerAsync(context =>
        {
            Interlocked.Increment(ref forwardedRequests);
            context.Response.StatusCode = StatusCodes.Status202Accepted;
            return Task.CompletedTask;
        });
        await using WorkerProxyWebApplicationFactory factory =
            CreateTimeoutFactory(clock, WorkerHttpForwardingTests.GetAddress(workerApp), eventGenerator);
        WorkerPodStateManager manager = factory.Services.GetRequiredService<WorkerPodStateManager>();
        using CancellationTokenSource timeout = new(TestTimeout);
        using HttpClient management = factory.CreateWorkerProxyClient();
        using HttpClient forwarding = factory.CreateHttpForwardingClient();
        await clock.WaitForTimerAsync(timeout.Token);

        WorkerAssignRequest assignment = new()
        {
            StartupMode = startupMode ?? nameof(WorkerStartupMode.Preconfigured),
            FunctionAppName = "test-app",
            FunctionGroupName = "http",
            HttpProxyEndpoint = forwarding.BaseAddress!.Authority,
            IsAlwaysReady = false,
            Environment = [],
            FunctionAppDirectory = "/home/site/wwwroot",
            Mtls = WorkerProxyMtlsTestHelper.DefaultWorkerMtlsRequest
        };
        if (maxHttpConcurrency is { } concurrency)
        {
            assignment.MaxHttpConcurrency = concurrency;
        }

        if (startupMode is not null)
        {
            using HttpResponseMessage response = await management.PutAsJsonAsync(
                "/admin/worker/assignment", assignment, WorkerProxyJsonContext.Default.WorkerAssignRequest, timeout.Token);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            Assert.Equal(maxHttpConcurrency ?? 16, manager.State.MaxHttpConcurrency);
        }

        WorkerOriginState removed;
        await using (RelayClient worker = CreateClient(factory, FunctionRpcRelaySide.Worker, timeout.Token))
        {
            await worker.WriteAsync(CreateStartStream(), timeout.Token);
            await WaitForWorkerReadyAsync(manager, timeout.Token);
            WorkerPodState initialState = manager.State;
            WorkerOriginState initial = await ReadManagementStateAsync(management, timeout.Token);
            if (startupMode is not null)
            {
                Assert.Equal(
                    forwarding.BaseAddress.AbsoluteUri,
                    manager.GetWorkerCapabilitySnapshot(initialState.SessionId!.Value).HttpProxyEndpoint);
                using HttpResponseMessage response = await forwarding.GetAsync("/before-removal", timeout.Token);
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            }
            else
            {
                // Unassigned WorkerProxy rejects TLS handshakes on :28080.
                await Assert.ThrowsAsync<HttpRequestException>(() => forwarding.GetAsync("/before-removal", timeout.Token));
            }

            clock.Advance(TimeSpan.FromMinutes(5));
            await clock.FireTimerAsync(timeout.Token);
            await WaitForRemovalAsync(manager, timeout.Token);
            removed = await ReadManagementStateAsync(management, timeout.Token);

            Assert.Equal(WorkerStatus.RemovalRequested, removed.Status);
            Assert.False(removed.IsUnhealthy);
            Assert.Equal(initial.RevisionId + 1, removed.RevisionId);
            Assert.Equal(0, manager.State.MaxHttpConcurrency);
            Assert.Null(manager.GetWorkerCapabilitySnapshot(initialState.SessionId!.Value).HttpProxyEndpoint);
            Assert.Equal(initialState with
            {
                Revision = initialState.Revision + 1,
                RemovalRequested = true,
                MaxHttpConcurrency = 0
            }, manager.State);
            Assert.False(manager.State.IsWorkerReady);
            if (startupMode is not null)
            {
                // Reused keep-alive TLS connection is rejected by HTTP middleware with 503.
                using HttpResponseMessage response = await forwarding.GetAsync("/after-removal", timeout.Token);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            }

            // A brand-new TLS connection on :28080 is rejected at the TLS handshake once RemovalRequested is set.
            using (HttpClient freshForwarding = factory.CreateHttpForwardingClient())
            {
                await Assert.ThrowsAsync<HttpRequestException>(() => freshForwarding.GetAsync("/after-removal", timeout.Token));
            }

            Assert.Equal(startupMode is not null ? 1 : 0, forwardedRequests);

            using HttpResponseMessage repeatedResponse =
                await PollManagementStateAsync(management, removed, timeout.Token);
            Assert.Equal(removed, await ReadManagementStateAsync(repeatedResponse, timeout.Token));

            using HttpResponseMessage assignmentResponse = await management.PutAsJsonAsync(
                "/admin/worker/assignment", assignment, WorkerProxyJsonContext.Default.WorkerAssignRequest, timeout.Token);
            if (startupMode is null)
            {
                await AssertManagementErrorAsync(
                    assignmentResponse,
                    HttpStatusCode.ServiceUnavailable,
                    "WorkerNotReady",
                    timeout.Token);
            }
            else
            {
                Assert.Equal(HttpStatusCode.NoContent, assignmentResponse.StatusCode);
            }

            Assert.Equal(0, manager.State.MaxHttpConcurrency);
            Assert.Equal(initialState.StartupTime, manager.State.StartupTime);
            Assert.True(manager.State.RemovalRequested);

            await worker.CompleteRequestAsync(timeout.Token);
            Assert.Equal(StatusCode.Unavailable, await worker.WaitForTerminationAsync(timeout.Token));
        }

        // Runtime-facing :50053 rejects new TLS handshakes immediately once RemovalRequested is set.
        await using RelayClient lateRuntime = CreateClient(factory, FunctionRpcRelaySide.Runtime, timeout.Token);
        GrpcRpcException runtimeRejection = await lateRuntime.WriteAndReadRejectionAsync(
            CreateMessage("late-runtime"),
            timeout.Token);
        Assert.Equal(StatusCode.Unavailable, runtimeRejection.StatusCode);
        Assert.IsType<HttpRequestException>(runtimeRejection.Status.DebugException);

        await using RelayClient lateWorker = CreateClient(factory, FunctionRpcRelaySide.Worker, timeout.Token);
        GrpcRpcException workerRejection = await lateWorker.WriteAndReadRejectionAsync(
            CreateStartStream("late-worker"),
            timeout.Token);
        Assert.Equal(StatusCode.Unavailable, workerRejection.StatusCode);

        await WaitForLogAsync(() => eventGenerator.ProxyRecords.Count(record =>
            string.Equals(record.EventName, "AttachmentRejected", StringComparison.Ordinal)) == 1, timeout.Token);
        await WaitForLogAsync(() => eventGenerator.ProxyRecords.Count(record =>
            string.Equals(record.EventName, "NeverLinkedDeadlineExpired", StringComparison.Ordinal)) == 1, timeout.Token);
        Assert.All(eventGenerator.ProxyRecords.Where(record =>
            string.Equals(record.EventName, "AttachmentRejected", StringComparison.Ordinal)), record =>
        {
            Assert.Equal(LogLevel.Warning, record.Level);
            Assert.Contains(nameof(FunctionRpcRelayAttachmentFailure.PodStateRejected), record.Message, StringComparison.Ordinal);
        });
        CapturedProxyLog timeoutRecord = Assert.Single(eventGenerator.ProxyRecords, record =>
            string.Equals(record.EventName, "NeverLinkedDeadlineExpired", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, timeoutRecord.Level);
        Assert.Equal(WorkerProxyLogExporter.PodStateManagerCategory, timeoutRecord.Source);
        Assert.Equal(
            WorkerStatus.RemovalRequested,
            (await ReadManagementStateAsync(management, timeout.Token)).Status);
        Assert.Equal(0, manager.State.MaxHttpConcurrency);
    }

    [Fact]
    public async Task NeverLinkedDeadline_AfterWorkerStreamLoss_PreservesFailedAssignment()
    {
        ControlledTimeProvider clock = new();
        using CancellationTokenSource timeout = new(TestTimeout);
        IOptions<WorkerProxyOptions> options = Options.Create(new WorkerProxyOptions { PodName = "test-pod" });
        WorkerPodStateManager manager = new(options, clock);
        Task neverLinked = manager.WatchNeverLinkedAsync(timeout.Token);
        await clock.WaitForTimerAsync(timeout.Token);

        WorkerAssignment assignment = CreateWorkerAssignment(functionGroupName: "http", maxHttpConcurrency: 10);
        Assert.Equal(WorkerAssignmentResult.Created, manager.Assign(assignment));
        Assert.True(manager.OnWorkerAttached(1));
        Assert.True(manager.OnWorkerStartStream(1, "worker"));
        Assert.True(manager.OnSessionTerminated(1, workerStreamFailed: true));
        WorkerPodState terminated = manager.State;
        Assert.True(terminated.RemovalRequested);
        Assert.Equal(WorkerAssignmentState.Failed, terminated.AssignmentState);
        Assert.True(WorkerOriginState.FromState(terminated).IsUnhealthy);
        Assert.Equal(10, terminated.MaxHttpConcurrency);

        clock.Advance(options.Value.NeverLinkedTimeout);
        await clock.FireTimerAsync(timeout.Token);
        await neverLinked.WaitAsync(timeout.Token);

        Assert.Same(terminated, manager.State);
        Assert.Equal(WorkerAssignmentResult.WorkerTerminated, manager.Assign(assignment));
    }

    [Fact]
    public async Task NeverLinkedDeadline_ExpiresDuringHttpReadiness_ReturnsServiceUnavailableWithoutForwarding()
    {
        ControlledTimeProvider clock = new();
        using CancellationTokenSource timeout = new(TestTimeout);
        using Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            ExclusiveAddressUse = true
        };
        // Reserve the destination without accepting connections until removal is published.
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        IPEndPoint endpoint = Assert.IsType<IPEndPoint>(listener.LocalEndPoint);
        Uri destination = new($"http://{endpoint}");
        IOptions<WorkerProxyOptions> options = Options.Create(new WorkerProxyOptions
        {
            PodName = "test-pod",
            WorkerHttpEndpoint = destination.AbsoluteUri,
            NeverLinkedTimeout = TimeSpan.FromMinutes(5)
        });
        WorkerPodStateManager manager = new(options, clock);
        await using FunctionRpcRelay relay = CreateInProcessRelay(manager);
        WorkerEndpointReadinessProbe readinessProbe = new(
            Options.Create(new WorkerEndpointReadinessProbeOptions { TotalTimeout = TestTimeout }),
            NullLogger<WorkerEndpointReadinessProbe>.Instance);
        Mock<IHttpForwarder> httpForwarder = new();
        httpForwarder.Setup(forwarder => forwarder.SendAsync(
            It.IsAny<HttpContext>(),
            It.IsAny<string>(),
            It.IsAny<HttpMessageInvoker>(),
            It.IsAny<ForwarderRequestConfig>(),
            It.IsAny<HttpTransformer>())).ReturnsAsync(ForwarderError.None);
        using HttpClientHandler handler = new();
        using WorkerHttpForwarder forwarder = new(
            httpForwarder.Object,
            Mock.Of<IHttpMessageHandlerFactory>(factory =>
                factory.CreateHandler(nameof(WorkerHttpForwarder)) == handler));
        WorkerHttpForwardingMiddleware middleware = new(options, readinessProbe, forwarder, relay, manager);
        DefaultHttpContext context = new() { RequestAborted = timeout.Token };

        try
        {
            Assert.False(manager.State.RemovalRequested);
            Task request = middleware.InvokeAsync(context);
            Assert.False(request.IsCompleted);
            Assert.False(readinessProbe.IsKnownReady(destination));

            Task neverLinked = manager.WatchNeverLinkedAsync(timeout.Token);
            await clock.WaitForTimerAsync(timeout.Token);
            clock.Advance(options.Value.NeverLinkedTimeout);
            await clock.FireTimerAsync(timeout.Token);
            await neverLinked.WaitAsync(timeout.Token);

            Assert.True(manager.State.RemovalRequested);
            Assert.False(request.IsCompleted);
            Assert.False(readinessProbe.IsKnownReady(destination));
            listener.Listen(1);
            await request.WaitAsync(timeout.Token);

            Assert.True(readinessProbe.IsKnownReady(destination));
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
            httpForwarder.Verify(forwarder => forwarder.SendAsync(
                It.IsAny<HttpContext>(),
                It.IsAny<string>(),
                It.IsAny<HttpMessageInvoker>(),
                It.IsAny<ForwarderRequestConfig>(),
                It.IsAny<HttpTransformer>()), Times.Never);
        }
        finally
        {
            await timeout.CancelAsync();
        }
    }

    [Fact]
    public async Task RuntimeConnectionBeforeDeadline_PreventsNeverLinkedRemoval()
    {
        ControlledTimeProvider clock = new();
        await using WorkerProxyWebApplicationFactory factory = CreateTimeoutFactory(clock, assignDefaultMtls: true);
        FunctionRpcRelay relay = factory.Services.GetRequiredService<FunctionRpcRelay>();
        using CancellationTokenSource timeout = new(TestTimeout);
        using HttpClient management = factory.CreateWorkerProxyClient();
        ControlledTimeProvider.ManualTimer timer = await clock.WaitForTimerAsync(timeout.Token);
        Assert.Equal(TimeSpan.FromMinutes(5), timer.DueTime);
        Assert.Equal(Timeout.InfiniteTimeSpan, timer.Period);
        WorkerOriginState initial = await ReadManagementStateAsync(management, timeout.Token);
        await using RelayClient runtime = CreateClient(factory, FunctionRpcRelaySide.Runtime, timeout.Token);

        await runtime.WriteAsync(CreateMessage("runtime-link"), timeout.Token);
        await WaitForAttachmentAsync(relay, FunctionRpcRelaySide.Runtime, timeout.Token);
        await clock.WaitForTimerDisposedAsync(timeout.Token);
        clock.Advance(TimeSpan.FromMinutes(30));
        await clock.FireTimerAsync(timeout.Token);

        Assert.Equal(initial, await ReadManagementStateAsync(management, timeout.Token));
        Assert.False(factory.Services.GetRequiredService<WorkerPodStateManager>().State.RemovalRequested);
    }

    [Fact]
    public async Task NeverLinkedDeadline_ExpiredBeforeFirstAssignment_ReturnsWorkerNotReady()
    {
        ControlledTimeProvider clock = new();
        await using WorkerProxyWebApplicationFactory factory = CreateTimeoutFactory(clock);
        WorkerPodStateManager manager = factory.Services.GetRequiredService<WorkerPodStateManager>();
        using CancellationTokenSource timeout = new(TestTimeout);
        using HttpClient management = factory.CreateWorkerProxyClient();
        await clock.WaitForTimerAsync(timeout.Token);
        clock.Advance(TimeSpan.FromMinutes(5));

        WorkerAssignRequest assignment = new()
        {
            StartupMode = nameof(WorkerStartupMode.Preconfigured),
            FunctionAppName = "test-app",
            FunctionGroupName = "http",
            HttpProxyEndpoint = "127.0.0.1:8080",
            IsAlwaysReady = false,
            Environment = [],
            FunctionAppDirectory = "/home/site/wwwroot",
            Mtls = WorkerProxyMtlsTestHelper.DefaultWorkerMtlsRequest
        };

        using HttpResponseMessage assignmentResponse = await management.PutAsJsonAsync(
            "/admin/worker/assignment",
            assignment,
            WorkerProxyJsonContext.Default.WorkerAssignRequest,
            timeout.Token);
        await AssertManagementErrorAsync(assignmentResponse, HttpStatusCode.ServiceUnavailable, "WorkerNotReady", timeout.Token);
        Assert.True(manager.State.RemovalRequested);
    }

    [Fact]
    public async Task NeverLinkedDeadline_WatcherUsesRemainingTimeFromStartup()
    {
        ControlledTimeProvider clock = new();
        using CancellationTokenSource timeout = new(TestTimeout);
        WorkerPodStateManager manager = new(
            Options.Create(new WorkerProxyOptions
            {
                PodName = "test-pod",
                NeverLinkedTimeout = TimeSpan.FromMinutes(5)
            }),
            clock);

        clock.Advance(TimeSpan.FromMinutes(2));
        Task watch = manager.WatchNeverLinkedAsync(timeout.Token);
        ControlledTimeProvider.ManualTimer timer = await clock.WaitForTimerAsync(timeout.Token);
        Assert.Equal(TimeSpan.FromMinutes(3), timer.DueTime);
        Assert.Equal(Timeout.InfiniteTimeSpan, timer.Period);
        await timeout.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch.WaitAsync(TestTimeout));
    }

    [Fact]
    public async Task NeverLinkedDeadline_Disabled_AllowsStandaloneForwardingAndLateRuntimeLink()
    {
        ControlledTimeProvider clock = new();
        using CancellationTokenSource timeout = new(TestTimeout);
        await using WebApplication workerApp = await WorkerHttpForwardingTests.StartWorkerAsync(context =>
        {
            context.Response.StatusCode = StatusCodes.Status202Accepted;
            return Task.CompletedTask;
        });
        await using WorkerProxyWebApplicationFactory factory =
            CreateTimeoutFactory(clock, WorkerHttpForwardingTests.GetAddress(workerApp), neverLinkedTimeout: "00:00:00", assignDefaultMtls: true);
        FunctionRpcRelay relay = factory.Services.GetRequiredService<FunctionRpcRelay>();
        WorkerPodStateManager manager = factory.Services.GetRequiredService<WorkerPodStateManager>();
        using HttpClient forwarding = factory.CreateHttpForwardingClient();

        await using RelayClient worker = CreateClient(factory, FunctionRpcRelaySide.Worker, timeout.Token);
        await worker.WriteAsync(CreateStartStream(), timeout.Token);
        await WaitForWorkerReadyAsync(manager, timeout.Token);

        clock.Advance(TimeSpan.FromHours(1));
        using HttpResponseMessage response = await forwarding.GetAsync("/after-old-deadline", timeout.Token);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.False(manager.State.RemovalRequested);

        await using RelayClient runtime = CreateClient(factory, FunctionRpcRelaySide.Runtime, timeout.Token);
        await runtime.WriteAsync(CreateMessage("late-runtime"), timeout.Token);
        await WaitForAttachmentAsync(relay, FunctionRpcRelaySide.Runtime, timeout.Token);
        Assert.False(manager.State.RemovalRequested);
    }

    [Fact]
    public async Task NeverLinkedDeadline_ExistingRemovalDoesNotEmitDeadlineEvent()
    {
        ControlledTimeProvider clock = new();
        CapturingEventGenerator eventGenerator = new();
        await using WorkerProxyWebApplicationFactory factory = CreateTimeoutFactory(clock, eventGenerator: eventGenerator);
        WorkerPodStateManager manager = factory.Services.GetRequiredService<WorkerPodStateManager>();
        using CancellationTokenSource timeout = new(TestTimeout);

        WorkerAssignment assignment = CreateWorkerAssignment(functionGroupName: "http", maxHttpConcurrency: 10);
        Assert.Equal(WorkerAssignmentResult.Created, manager.Assign(assignment));
        Assert.True(manager.OnWorkerAttached(1));
        Assert.True(manager.OnWorkerStartStream(1, "worker"));
        await clock.WaitForTimerAsync(timeout.Token);
        Assert.True(manager.OnSessionTerminated(1, workerStreamFailed: true));
        await clock.WaitForTimerDisposedAsync(timeout.Token);

        Assert.DoesNotContain(eventGenerator.ProxyRecords, record =>
            string.Equals(record.EventName, "NeverLinkedDeadlineExpired", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NeverLinkedDeadline_WorkerAttachedButLateStartStreamIsRejected()
    {
        ControlledTimeProvider clock = new();
        await using WorkerProxyWebApplicationFactory factory = CreateTimeoutFactory(clock);
        FunctionRpcRelay relay = factory.Services.GetRequiredService<FunctionRpcRelay>();
        WorkerPodStateManager manager = factory.Services.GetRequiredService<WorkerPodStateManager>();
        using CancellationTokenSource timeout = new(TestTimeout);
        await clock.WaitForTimerAsync(timeout.Token);

        await using RelayClient worker = CreateClient(factory, FunctionRpcRelaySide.Worker, timeout.Token);
        await WaitForAttachmentAsync(relay, FunctionRpcRelaySide.Worker, timeout.Token);

        clock.Advance(TimeSpan.FromMinutes(5));
        await clock.FireTimerAsync(timeout.Token);
        await WaitForRemovalAsync(manager, timeout.Token);

        GrpcRpcException rejection = await worker.WriteAndReadRejectionAsync(
            CreateStartStream("late-start-stream"),
            timeout.Token);
        Assert.Equal(StatusCode.Unavailable, rejection.StatusCode);
    }

    private static WorkerProxyWebApplicationFactory CreateTimeoutFactory(
        ControlledTimeProvider clock,
        Uri? workerHttpEndpoint = null,
        CapturingEventGenerator? eventGenerator = null,
        string neverLinkedTimeout = "00:05:00",
        bool assignDefaultMtls = false)
    {
        Dictionary<string, string?> configuration = new()
        {
            [$"{WorkerProxyOptions.SectionName}:{nameof(WorkerProxyOptions.NeverLinkedTimeout)}"] = neverLinkedTimeout
        };
        if (workerHttpEndpoint is not null)
        {
            configuration[$"{WorkerProxyOptions.SectionName}:{nameof(WorkerProxyOptions.WorkerHttpEndpoint)}"] =
                workerHttpEndpoint.AbsoluteUri;
        }

        return new(configuration, services =>
        {
            services.Replace(ServiceDescriptor.Singleton<WorkerPodStateManager>(provider =>
                new(
                    provider.GetRequiredService<IOptions<WorkerProxyOptions>>(),
                    clock,
                    provider.GetRequiredService<ILogger<WorkerPodStateManager>>())));
            if (eventGenerator is not null)
            {
                services.Replace(ServiceDescriptor.Singleton<IWorkerSystemEventGenerator>(eventGenerator));
            }
        }, assignDefaultMtls: assignDefaultMtls);
    }

    private static async Task WaitForRemovalAsync(
        WorkerPodStateManager manager,
        CancellationToken cancellationToken)
    {
        while (!manager.State.RemovalRequested)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), cancellationToken);
        }
    }

    private sealed class ControlledTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _origin = new(2026, 10, 28, 0, 0, 0, TimeSpan.Zero);
        private readonly TaskCompletionSource<ManualTimer> _timerCreated =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private long _elapsedTicks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() =>
            _origin + TimeSpan.FromTicks(Interlocked.Read(ref _elapsedTicks));

        public override long GetTimestamp() => Interlocked.Read(ref _elapsedTicks);

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            ArgumentNullException.ThrowIfNull(callback);
            ManualTimer timer = new(callback, state, dueTime, period);
            _timerCreated.TrySetResult(timer);
            return timer;
        }

        public void Advance(TimeSpan amount) => Interlocked.Add(ref _elapsedTicks, amount.Ticks);

        public Task<ManualTimer> WaitForTimerAsync(CancellationToken cancellationToken) =>
            _timerCreated.Task.WaitAsync(cancellationToken);

        public async Task FireTimerAsync(CancellationToken cancellationToken)
        {
            ManualTimer timer = await _timerCreated.Task.WaitAsync(cancellationToken);
            timer.Fire();
        }

        public async Task WaitForTimerDisposedAsync(CancellationToken cancellationToken)
        {
            ManualTimer timer = await _timerCreated.Task.WaitAsync(cancellationToken);
            await timer.Disposed.Task.WaitAsync(cancellationToken);
        }

        public sealed class ManualTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) : ITimer
        {
            private long _disposed;

            public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TimeSpan DueTime { get; private set; } = dueTime;

            public TimeSpan Period { get; private set; } = period;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (Interlocked.Read(ref _disposed) != 0)
                {
                    return false;
                }

                DueTime = dueTime;
                Period = period;
                return true;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Disposed.TrySetResult();
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }

            public void Fire()
            {
                if (Interlocked.Read(ref _disposed) == 0)
                {
                    callback(state);
                }
            }
        }
    }
}
