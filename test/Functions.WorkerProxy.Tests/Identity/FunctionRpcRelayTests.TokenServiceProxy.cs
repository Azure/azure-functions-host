// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Azure.Functions.WorkerProxy.Identity;
using Azure.Functions.WorkerProxy.Rpc;
using Azure.Functions.WorkerProxy.State;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Azure.WebJobs.Script.Grpc.Messages;
using Microsoft.Azure.WebJobs.Script.Grpc.TokenServiceProxy;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Azure.Functions.WorkerProxy.Tests;

public partial class FunctionRpcRelayTests
{
    [Fact]
    public async Task Relay_ProxyBootstrapPrecedesCustomerAndRuntimeLossRequestsRemoval()
    {
        const string localSecret = "synthetic-pod-identity-secret";
        await using WorkerProxyWebApplicationFactory factory = new(new Dictionary<string, string?>
        {
            ["WorkerProxy:TokenServiceProxy:Enabled"] = "true",
            ["WorkerProxy:TokenServiceProxy:Port"] = "0"
        });
        using CancellationTokenSource timeout = new(TestTimeout);
        WorkerPodStateManager manager = factory.Services.GetRequiredService<WorkerPodStateManager>();
        Assert.Equal(WorkerAssignmentResult.Created, manager.Assign(new(
            WorkerStartupMode.Preconfigured, "app", "group", false,
            new Dictionary<string, string> { ["IDENTITY_HEADER"] = localSecret }, string.Empty,
            WorkerProxyMtlsTestHelper.DefaultWorkerMtlsData)));
        TokenServiceProxyOptions limits = new();
        await using RelayClient runtime = CreateClient(factory, FunctionRpcRelaySide.Runtime, timeout.Token);
        string session = Guid.NewGuid().ToString("N");
        await runtime.WriteAsync(new()
        {
            HttpProxy = new() { SessionId = session, Hello = new() { Version = TokenServiceProxyProtocol.Version, Limits = limits.ToLimits() } }
        }, timeout.Token);
        StreamingMessage initialReady = await runtime.ReadAsync(timeout.Token);
        Assert.NotNull(initialReady.HttpProxy.Ready);
        Assert.False(manager.State.IsWorkerAttached);

        await using RelayClient worker = CreateClient(factory, FunctionRpcRelaySide.Worker, timeout.Token);
        StreamingMessage start = CreateStartStream();
        await worker.WriteAsync(start, timeout.Token);
        Assert.Equal(start, await runtime.ReadAsync(timeout.Token));
        WorkerPodState assigned = manager.State;
        using HttpClient identity = new()
        {
            BaseAddress = factory.Services.GetRequiredService<WorkerProxyEndpointConfiguration>().GetTokenServiceProxyAddress()
        };
        identity.DefaultRequestHeaders.Add(TokenServiceProxyProtocol.IdentityHeader, localSecret);
        Task<HttpResponseMessage> tokenRequest = identity.GetAsync("/msi/token?resource=new", timeout.Token);
        StreamingMessage forwarded = await runtime.ReadAsync(timeout.Token);
        Assert.Equal(session, forwarded.HttpProxy.SessionId);
        Assert.Equal("/msi/token?resource=new", forwarded.HttpProxy.Request.Target);
        await runtime.WriteAsync(new()
        {
            HttpProxy = new()
            {
                SessionId = session,
                RequestId = forwarded.HttpProxy.RequestId,
                Response = new() { StatusCode = 200, Body = ByteString.CopyFromUtf8("opaque-synthetic-token") }
            }
        }, timeout.Token);
        using HttpResponseMessage response = await tokenRequest.WaitAsync(timeout.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("opaque-synthetic-token", await response.Content.ReadAsStringAsync(timeout.Token));
        Assert.Same(assigned, manager.State);

        await runtime.WriteAsync(new() { WorkerInitRequest = new() }, timeout.Token);
        Assert.NotNull((await worker.ReadAsync(timeout.Token)).WorkerInitRequest);
        await worker.WriteAsync(CreateInitResponse("init-after-bootstrap", httpUri: null), timeout.Token);
        Assert.NotNull((await runtime.ReadAsync(timeout.Token)).WorkerInitResponse);

        Task<HttpResponseMessage> abandonedRequest = identity.GetAsync("/msi/token?resource=old", timeout.Token);
        Assert.NotNull((await runtime.ReadAsync(timeout.Token)).HttpProxy.Request);
        await runtime.CompleteRequestAsync(timeout.Token);
        Assert.Equal(StatusCode.Unavailable, await runtime.WaitForTerminationAsync(timeout.Token));
        using HttpResponseMessage abandoned = await abandonedRequest.WaitAsync(timeout.Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, abandoned.StatusCode);
        Assert.Equal(StatusCode.Unavailable, await worker.WaitForTerminationAsync(timeout.Token));
        WorkerPodState removed = manager.State;
        Assert.True(removed.RemovalRequested);
        Assert.False(removed.IsWorkerReady);
        Assert.Equal(assigned.StartupTime, removed.StartupTime);

        await using RelayClient replacement = CreateClient(factory, FunctionRpcRelaySide.Runtime, timeout.Token);
        string replacementSession = Guid.NewGuid().ToString("N");
        Grpc.Core.RpcException rejected = await replacement.WriteAndReadRejectionAsync(new()
        {
            HttpProxy = new() { SessionId = replacementSession, Hello = new() { Version = TokenServiceProxyProtocol.Version, Limits = limits.ToLimits() } }
        }, timeout.Token);
        Assert.Equal(StatusCode.Unavailable, rejected.StatusCode);
        Assert.Contains("requested removal", rejected.Status.Detail, StringComparison.Ordinal);
        using HttpClient http = factory.CreateHttpForwardingClient();
        using HttpResponseMessage invocation = await http.GetAsync("/after-removal", timeout.Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, invocation.StatusCode);
        using HttpResponseMessage freshRequest = await identity.GetAsync("/msi/token?resource=new", timeout.Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, freshRequest.StatusCode);
        using HttpClient management = factory.CreateWorkerProxyClient();
        WorkerOriginState checkpoint = await ReadManagementStateAsync(management, timeout.Token);
        Assert.Equal(WorkerStatus.RemovalRequested, checkpoint.Status);
        Assert.Equal(WorkerLinkState.Unlinked, checkpoint.Link.State);
        Assert.Same(removed, manager.State);
    }
}
