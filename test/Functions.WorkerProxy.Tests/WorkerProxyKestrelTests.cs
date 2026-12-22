// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Azure.Functions.WorkerProxy.Rpc;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Azure.Functions.WorkerProxy.Tests;

public class WorkerProxyKestrelTests
{
    [Fact]
    public async Task HttpListener_RejectsHttp2OnlyRequests()
    {
        await using WorkerProxyWebApplicationFactory factory = new(assignDefaultMtls: true);
        using HttpClient client = factory.CreateHttpForwardingClient();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        using HttpRequestMessage request = new(HttpMethod.Get, "/invoke")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };

        await Assert.ThrowsAsync<HttpRequestException>(() => client.SendAsync(request, timeout.Token));
    }

    [Fact]
    public async Task WorkerProxyPorts_ConfigureRootKestrelListeners()
    {
        int port = GetAvailablePort();
        Dictionary<string, string?> configurationValues = new()
        {
            [$"{WorkerProxyOptions.SectionName}:{nameof(WorkerProxyOptions.ManagementPort)}"] = port.ToString(CultureInfo.InvariantCulture)
        };
        await using WorkerProxyWebApplicationFactory factory = new(configurationValues, assignDefaultMtls: true);
        using HttpClient client = factory.CreateWorkerProxyClient();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));

        Assert.Equal(port, client.BaseAddress!.Port);
        using HttpResponseMessage response =
            await client.GetAsync("/admin/instance/ready", timeout.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        WorkerProxyEndpointConfiguration endpoints = factory.Services.GetRequiredService<WorkerProxyEndpointConfiguration>();
        Uri workerAddress = endpoints.GetRelayAddress(FunctionRpcRelaySide.Worker);
        Assert.Equal("http", endpoints.GetManagementAddress().Scheme);
        Assert.Equal("http", workerAddress.Scheme);
        Assert.Equal("https", endpoints.GetRelayAddress(FunctionRpcRelaySide.Runtime).Scheme);
        Assert.Equal(WorkerProxyEndpointConfiguration.RuntimeFacingScheme, endpoints.GetHttpAddress().Scheme);
        Assert.Equal("https", endpoints.GetHttpAddress().Scheme);
        Assert.True(IPAddress.IsLoopback(IPAddress.Parse(workerAddress.Host)));
        Assert.False(endpoints.TryGetRelaySide(endpoints.GetManagementAddress().Port, out _));
        Assert.True(endpoints.IsHttpPort(endpoints.GetHttpAddress().Port));
        Assert.False(endpoints.IsHttpPort(endpoints.GetManagementAddress().Port));

        foreach (FunctionRpcRelaySide side in Enum.GetValues<FunctionRpcRelaySide>())
        {
            using HttpClient grpcClient = side == FunctionRpcRelaySide.Runtime
                ? new HttpClient(factory.CreateRuntimeMtlsHandler(), disposeHandler: true) { BaseAddress = factory.GetFunctionRpcAddress(side) }
                : new HttpClient { BaseAddress = factory.GetFunctionRpcAddress(side) };
            using HttpRequestMessage readyRequest = new(HttpMethod.Get, "/admin/instance/ready")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact
            };
            using HttpResponseMessage readyResponse = await grpcClient.SendAsync(readyRequest, timeout.Token);
            Assert.Equal(HttpStatusCode.NotFound, readyResponse.StatusCode);
        }

        using HttpClient runtimeClient = new(factory.CreateRuntimeMtlsHandler(), disposeHandler: true)
        {
            BaseAddress = factory.GetFunctionRpcAddress(FunctionRpcRelaySide.Runtime)
        };
        using HttpRequestMessage runtimeFallbackRequest = new(HttpMethod.Get, "/not-a-function-rpc-route")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        using HttpResponseMessage runtimeFallbackResponse =
            await runtimeClient.SendAsync(runtimeFallbackRequest, timeout.Token);
        Assert.Equal(HttpStatusCode.NotFound, runtimeFallbackResponse.StatusCode);
    }

    private static int GetAvailablePort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();

        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
