// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

#nullable enable

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Azure.Functions.Mtls.Tests;
using Microsoft.Azure.WebJobs.Script;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;
using WorkerRpcException = Microsoft.Azure.WebJobs.Script.Workers.Rpc.RpcException;

namespace Azure.Functions.Rpc.Client.Tests;

public sealed partial class WorkerChannelRegistryTests
{
    private const string GrpcWorkerId = "worker-pod-abc123";
    private static readonly TimeSpan GrpcTestTimeout = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(8)]
    public async Task LinkAsync_GrpcHandshake_RegistersOnlyAfterInitializationAndSharesRetries(int retryCount)
    {
        using var timeout = new CancellationTokenSource(GrpcTestTimeout);
        await using FakeWorkerProxyGrpcServer server = await FakeWorkerProxyGrpcServer.StartAsync(timeout.Token);
        var worker = server.AddPendingWorker(GrpcWorkerId);
        await using RpcClientFactory clientFactory = CreateGrpcClientFactory();
        await using WorkerChannelRegistry registry = CreateGrpcRegistry(clientFactory);

        Task<WorkerLinkResult> original = registry.LinkAsync(GrpcWorkerId, server.Endpoint, null, timeout.Token);
        await worker.InitializationStarted.WaitAsync(timeout.Token);
        Task<WorkerLinkResult>[] retries = [.. Enumerable.Range(0, retryCount)
            .Select(_ => registry.LinkAsync(GrpcWorkerId, server.Endpoint, null, timeout.Token))];

        Assert.False(original.IsCompleted);
        Assert.All(retries, retry => Assert.False(retry.IsCompleted));
        Assert.Empty(registry.GetInitializedChannels());
        Assert.Equal(1, server.StreamCount);

        worker.CompleteInitialization();
        WorkerLinkResult linked = await original.WaitAsync(timeout.Token);
        Assert.True(linked.IsNewLink);
        Assert.Same(linked.Channel, Assert.Single(registry.GetInitializedChannels()));
        foreach (WorkerLinkResult replay in await Task.WhenAll(retries).WaitAsync(timeout.Token))
        {
            Assert.False(replay.IsNewLink);
            Assert.Same(linked.Channel, replay.Channel);
        }

        WorkerLinkResult completedReplay = await registry.LinkAsync(GrpcWorkerId, server.Endpoint, null, timeout.Token);
        Assert.False(completedReplay.IsNewLink);
        Assert.Same(linked.Channel, completedReplay.Channel);
        Assert.Equal(1, server.StreamCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinkAsync_GrpcDifferentWorkers_InitializeIndependently(bool shareEndpoint)
    {
        const string secondWorkerId = "worker-pod-def456";
        using var timeout = new CancellationTokenSource(GrpcTestTimeout);
        await using FakeWorkerProxyGrpcServer firstServer = await FakeWorkerProxyGrpcServer.StartAsync(timeout.Token);
        await using FakeWorkerProxyGrpcServer otherEndpoint = await FakeWorkerProxyGrpcServer.StartAsync(timeout.Token);
        FakeWorkerProxyGrpcServer secondServer = shareEndpoint ? firstServer : otherEndpoint;
        var firstWorker = firstServer.AddPendingWorker(GrpcWorkerId);
        var secondWorker = secondServer.AddPendingWorker(secondWorkerId);
        await using RpcClientFactory clientFactory = CreateGrpcClientFactory();
        await using WorkerChannelRegistry registry = CreateGrpcRegistry(clientFactory);

        Task<WorkerLinkResult> first = registry.LinkAsync(GrpcWorkerId, firstServer.Endpoint, null, timeout.Token);
        await firstWorker.InitializationStarted.WaitAsync(timeout.Token);
        Task<WorkerLinkResult> second = registry.LinkAsync(secondWorkerId, secondServer.Endpoint, null, timeout.Token);
        await secondWorker.InitializationStarted.WaitAsync(timeout.Token);
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        Assert.Empty(registry.GetInitializedChannels());

        secondWorker.CompleteInitialization();
        WorkerLinkResult secondLinked = await second.WaitAsync(timeout.Token);
        Assert.True(secondLinked.IsNewLink);
        Assert.Same(secondLinked.Channel, Assert.Single(registry.GetInitializedChannels()));
        Assert.False(first.IsCompleted);

        firstWorker.CompleteInitialization();
        WorkerLinkResult firstLinked = await first.WaitAsync(timeout.Token);
        Assert.True(firstLinked.IsNewLink);
        Assert.Equal(2, registry.GetInitializedChannels().Count);
        WorkerLinkResult firstReplay = await registry.LinkAsync(GrpcWorkerId, firstServer.Endpoint, null, timeout.Token);
        WorkerLinkResult secondReplay = await registry.LinkAsync(secondWorkerId, secondServer.Endpoint, null, timeout.Token);
        Assert.False(firstReplay.IsNewLink);
        Assert.False(secondReplay.IsNewLink);
        Assert.Same(firstLinked.Channel, firstReplay.Channel);
        Assert.Same(secondLinked.Channel, secondReplay.Channel);
        Assert.Equal(shareEndpoint ? 2 : 1, firstServer.StreamCount);
        Assert.Equal(shareEndpoint ? 0 : 1, otherEndpoint.StreamCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinkAsync_GrpcRejectedInitialization_FailsWaitersAndAllowsRetry(bool concurrentRetry)
    {
        using var timeout = new CancellationTokenSource(GrpcTestTimeout);
        await using FakeWorkerProxyGrpcServer server = await FakeWorkerProxyGrpcServer.StartAsync(timeout.Token);
        var worker = server.AddPendingWorker(GrpcWorkerId);
        await using RpcClientFactory clientFactory = CreateGrpcClientFactory();
        await using WorkerChannelRegistry registry = CreateGrpcRegistry(clientFactory);

        Task<WorkerLinkResult> original = registry.LinkAsync(GrpcWorkerId, server.Endpoint, null, timeout.Token);
        await worker.InitializationStarted.WaitAsync(timeout.Token);
        Task<WorkerLinkResult>? retry = concurrentRetry
            ? registry.LinkAsync(GrpcWorkerId, server.Endpoint, null, timeout.Token)
            : null;
        worker.FailInitialization("Worker initialization failed.");

        await Assert.ThrowsAsync<WorkerRpcException>(() => original.WaitAsync(timeout.Token));
        if (retry is not null)
        {
            await Assert.ThrowsAsync<WorkerRpcException>(() => retry.WaitAsync(timeout.Token));
        }

        Assert.Empty(registry.GetInitializedChannels());
        await worker.Disconnected.WaitAsync(timeout.Token);
        Assert.Equal(1, server.StreamCount);

        server.AddWorker(GrpcWorkerId);
        WorkerLinkResult linked = await registry.LinkAsync(GrpcWorkerId, server.Endpoint, null, timeout.Token);
        Assert.True(linked.IsNewLink);
        Assert.Same(linked.Channel, Assert.Single(registry.GetInitializedChannels()));
        Assert.Equal(2, server.StreamCount);
    }

    [Theory]
    [InlineData("not-an-absolute-uri")]
    [InlineData("http://worker-proxy:28080")]
    public async Task LinkAsync_GrpcInvalidHttpUri_FailsInitializationAndAllowsRetry(string invalidHttpUri)
    {
        using var timeout = new CancellationTokenSource(GrpcTestTimeout);
        await using FakeWorkerProxyGrpcServer server = await FakeWorkerProxyGrpcServer.StartAsync(timeout.Token);
        var worker = server.AddWorker(GrpcWorkerId, httpUri: invalidHttpUri);
        await using RpcClientFactory clientFactory = CreateGrpcClientFactory();
        await using WorkerChannelRegistry registry = CreateGrpcRegistry(clientFactory);

        WorkerLinkException failure = await Assert.ThrowsAsync<WorkerLinkException>(
            () => registry.LinkAsync(GrpcWorkerId, server.Endpoint, null, timeout.Token));
        Assert.Equal(WorkerLinkFailureReason.Unavailable, failure.Reason);

        Assert.Empty(registry.GetInitializedChannels());
        await worker.Disconnected.WaitAsync(timeout.Token);
        server.AddWorker(GrpcWorkerId, httpUri: "https://worker-proxy:28080");
        WorkerLinkResult linked = await registry.LinkAsync(GrpcWorkerId, server.Endpoint, null, timeout.Token);
        Assert.True(linked.IsNewLink);
        Assert.Same(linked.Channel, Assert.Single(registry.GetInitializedChannels()));
        Assert.Equal(2, server.StreamCount);
    }

    [Fact]
    public async Task LinkAsync_GrpcConflictingEndpoint_IsRejectedWithoutDialing()
    {
        using var timeout = new CancellationTokenSource(GrpcTestTimeout);
        await using FakeWorkerProxyGrpcServer server = await FakeWorkerProxyGrpcServer.StartAsync(timeout.Token);
        await using FakeWorkerProxyGrpcServer otherEndpoint = await FakeWorkerProxyGrpcServer.StartAsync(timeout.Token);
        var worker = server.AddPendingWorker(GrpcWorkerId);
        await using RpcClientFactory clientFactory = CreateGrpcClientFactory();
        await using WorkerChannelRegistry registry = CreateGrpcRegistry(clientFactory);

        Task<WorkerLinkResult> original = registry.LinkAsync(GrpcWorkerId, server.Endpoint, null, timeout.Token);
        await worker.InitializationStarted.WaitAsync(timeout.Token);

        WorkerLinkException pendingConflict = await Assert.ThrowsAsync<WorkerLinkException>(
            () => registry.LinkAsync(GrpcWorkerId, otherEndpoint.Endpoint, null, timeout.Token));
        Assert.Equal(WorkerLinkFailureReason.Conflict, pendingConflict.Reason);
        Assert.False(original.IsCompleted);
        Assert.Equal(1, server.StreamCount);
        Assert.Equal(0, otherEndpoint.StreamCount);
        Assert.Equal(1, clientFactory.CachedChannelCount);

        worker.CompleteInitialization();
        WorkerLinkResult linked = await original.WaitAsync(timeout.Token);
        WorkerLinkException readyConflict = await Assert.ThrowsAsync<WorkerLinkException>(
            () => registry.LinkAsync(GrpcWorkerId, otherEndpoint.Endpoint, null, timeout.Token));
        Assert.Equal(WorkerLinkFailureReason.Conflict, readyConflict.Reason);
        Assert.Same(linked.Channel, Assert.Single(registry.GetInitializedChannels()));
        Assert.Equal(1, server.StreamCount);
        Assert.Equal(0, otherEndpoint.StreamCount);
        Assert.Equal(1, clientFactory.CachedChannelCount);
    }

    [Fact]
    public async Task LinkAsync_GrpcCanceledInitialization_CleansAttemptAndAllowsRetry()
    {
        using var timeout = new CancellationTokenSource(GrpcTestTimeout);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        await using FakeWorkerProxyGrpcServer server = await FakeWorkerProxyGrpcServer.StartAsync(timeout.Token);
        var worker = server.AddPendingWorker(GrpcWorkerId);
        await using RpcClientFactory clientFactory = CreateGrpcClientFactory();
        await using WorkerChannelRegistry registry = CreateGrpcRegistry(clientFactory);

        Task<WorkerLinkResult> original = registry.LinkAsync(GrpcWorkerId, server.Endpoint, null, cancellation.Token);
        await worker.InitializationStarted.WaitAsync(timeout.Token);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => original.WaitAsync(timeout.Token));
        Assert.Empty(registry.GetInitializedChannels());
        await worker.Disconnected.WaitAsync(timeout.Token);

        server.AddWorker(GrpcWorkerId);
        WorkerLinkResult linked = await registry.LinkAsync(GrpcWorkerId, server.Endpoint, null, timeout.Token);
        Assert.True(linked.IsNewLink);
        Assert.Same(linked.Channel, Assert.Single(registry.GetInitializedChannels()));
        Assert.Equal(2, server.StreamCount);
    }

    [Fact]
    public async Task LinkAsync_GrpcCanceledRetry_DoesNotCancelOriginalInitialization()
    {
        using var timeout = new CancellationTokenSource(GrpcTestTimeout);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        await using FakeWorkerProxyGrpcServer server = await FakeWorkerProxyGrpcServer.StartAsync(timeout.Token);
        var worker = server.AddPendingWorker(GrpcWorkerId);
        await using RpcClientFactory clientFactory = CreateGrpcClientFactory();
        await using WorkerChannelRegistry registry = CreateGrpcRegistry(clientFactory);

        Task<WorkerLinkResult> original = registry.LinkAsync(GrpcWorkerId, server.Endpoint, null, timeout.Token);
        await worker.InitializationStarted.WaitAsync(timeout.Token);
        Task<WorkerLinkResult> retry = registry.LinkAsync(GrpcWorkerId, server.Endpoint, null, cancellation.Token);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retry.WaitAsync(timeout.Token));
        Assert.False(original.IsCompleted);
        Assert.False(worker.Disconnected.IsCompleted);

        worker.CompleteInitialization();
        WorkerLinkResult linked = await original.WaitAsync(timeout.Token);
        Assert.True(linked.IsNewLink);
        Assert.Same(linked.Channel, Assert.Single(registry.GetInitializedChannels()));
        Assert.Equal(1, server.StreamCount);
    }

    [Fact]
    public async Task LinkAsync_GrpcInitializationDeadline_FailsWaitersAndAllowsRetryAfterCleanup()
    {
        using var timeout = new CancellationTokenSource(GrpcTestTimeout);
        await using FakeWorkerProxyGrpcServer server = await FakeWorkerProxyGrpcServer.StartAsync(timeout.Token);
        var worker = server.AddPendingWorker(GrpcWorkerId);
        await using RpcClientFactory clientFactory = CreateGrpcClientFactory();
        await using WorkerChannelRegistry registry = CreateGrpcRegistry(clientFactory, TimeSpan.FromSeconds(2));

        Task<WorkerLinkResult> original = registry.LinkAsync(GrpcWorkerId, server.Endpoint, null, timeout.Token);
        await worker.InitializationStarted.WaitAsync(timeout.Token);
        Task<WorkerLinkResult> retry = registry.LinkAsync(GrpcWorkerId, server.Endpoint, null, timeout.Token);
        Assert.False(original.IsCompleted);
        Assert.False(retry.IsCompleted);

        await Assert.ThrowsAsync<TimeoutException>(() => original.WaitAsync(timeout.Token));
        await Assert.ThrowsAsync<TimeoutException>(() => retry.WaitAsync(timeout.Token));
        Assert.False(timeout.IsCancellationRequested);
        Assert.Empty(registry.GetInitializedChannels());
        await worker.Disconnected.WaitAsync(timeout.Token);
        Assert.Equal(1, server.StreamCount);

        server.AddWorker(GrpcWorkerId);
        WorkerLinkResult linked = await registry.LinkAsync(GrpcWorkerId, server.Endpoint, null, timeout.Token);
        Assert.True(linked.IsNewLink);
        Assert.Same(linked.Channel, Assert.Single(registry.GetInitializedChannels()));
        WorkerLinkResult replay = await registry.LinkAsync(GrpcWorkerId, server.Endpoint, null, timeout.Token);
        Assert.False(replay.IsNewLink);
        Assert.Same(linked.Channel, replay.Channel);
        Assert.Equal(2, server.StreamCount);
    }

    [Fact]
    public async Task LinkAsync_GrpcWaitsForRuntimeMtlsCredentialsWithinLinkTimeout()
    {
        using CancellationTokenSource timeout = new(GrpcTestTimeout);
        await using FakeWorkerProxyGrpcServer server = await FakeWorkerProxyGrpcServer.StartAsync(timeout.Token);
        server.AddWorker(GrpcWorkerId);
        using RuntimeMtlsCredentialProvider credentials = new();
        await using RpcClientFactory clientFactory = new(NullLogger<RpcClientFactory>.Instance, credentials);
        await using WorkerChannelRegistry shortTimeoutRegistry = CreateGrpcRegistry(clientFactory, TimeSpan.FromMilliseconds(150));
        await using WorkerChannelRegistry registry = CreateGrpcRegistry(clientFactory);

        await Assert.ThrowsAsync<TimeoutException>(() => shortTimeoutRegistry.LinkAsync("worker-timeout", server.Endpoint, null, timeout.Token));
        Task<WorkerLinkResult> pendingLink = registry.LinkAsync(GrpcWorkerId, server.Endpoint, null, timeout.Token);
        await Task.Delay(50, timeout.Token);
        Assert.False(pendingLink.IsCompleted);
        Assert.Equal(0, server.StreamCount);

        credentials.Load(TestRegionalCa.DefaultPair.Runtime);

        Assert.True((await pendingLink.WaitAsync(timeout.Token)).IsNewLink);
        Assert.Equal(1, server.StreamCount);
    }

    [Fact]
    public async Task LinkAsync_GrpcInvalidRuntimeMtlsCredentials_FailWaitingAndFutureLinksImmediately()
    {
        using CancellationTokenSource timeout = new(GrpcTestTimeout);
        await using FakeWorkerProxyGrpcServer server = await FakeWorkerProxyGrpcServer.StartAsync(timeout.Token);
        using RuntimeMtlsCredentialProvider credentials = new();
        await using RpcClientFactory clientFactory = new(NullLogger<RpcClientFactory>.Instance, credentials);
        await using WorkerChannelRegistry registry = CreateGrpcRegistry(clientFactory);
        Task<WorkerLinkResult> pendingLink = registry.LinkAsync(GrpcWorkerId, server.Endpoint, null, timeout.Token);
        await Task.Delay(50, timeout.Token);
        Assert.False(pendingLink.IsCompleted);

        WorkerLinkException loadFailure = Assert.Throws<WorkerLinkException>(() =>
            credentials.Load(TestRegionalCa.DefaultPair.Runtime with { LeafCertificatePem = "not-a-cert" }));
        Assert.Equal(WorkerLinkFailureReason.Unavailable, loadFailure.Reason);

        // Both links must fail fast instead of waiting for the link timeout.
        Task<WorkerLinkResult> futureLink = registry.LinkAsync("worker-pod-future", server.Endpoint, null, timeout.Token);
        foreach (Task<WorkerLinkResult> link in new[] { pendingLink, futureLink })
        {
            WorkerLinkException failure = await Assert.ThrowsAsync<WorkerLinkException>(() => link.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal(WorkerLinkFailureReason.Unavailable, failure.Reason);
        }

        Assert.Equal(0, server.StreamCount);
    }

    private static RpcClientFactory CreateGrpcClientFactory()
        => new(NullLogger<RpcClientFactory>.Instance, MtlsValidationTests.CreateDefaultRuntimeProvider());

    private static WorkerChannelRegistry CreateGrpcRegistry(RpcClientFactory clientFactory, TimeSpan? linkTimeout = null)
    {
        FunctionRpcDuplexChannelFactory duplexFactory = new(clientFactory, NullLogger<FunctionRpcDuplexChannelFactory>.Instance);
        RpcClientWorkerChannelFactory channelFactory = CreateRealChannelFactory();
        WorkerHostConfigurationParser workerHostConfigurationParser = new(
            new ConfigurationBuilder().Build(), NullLogger<WorkerHostConfigurationParser>.Instance);

        return linkTimeout.HasValue
            ? new(duplexFactory, channelFactory, NullLogger<WorkerChannelRegistry>.Instance, linkTimeout.Value, workerHostConfigurationParser)
            : new(duplexFactory, channelFactory, NullLogger<WorkerChannelRegistry>.Instance, workerHostConfigurationParser);
    }
}
