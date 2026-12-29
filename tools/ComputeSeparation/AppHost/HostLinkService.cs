// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System.Net;
using System.Net.Http.Json;
using Azure.Functions.Mtls;
using Azure.Functions.Mtls.Tests;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Azure.Functions.ComputeSeparation.AppHost;

/// <summary>
/// Performs the platform's calls after the Host, Proxy, and selected worker have started.
/// </summary>
/// <remarks>
/// Assigns the pod on the WorkerProxy and specializes the Host, which delivers their mTLS credentials, before linking the
/// worker to the Host. With a fake platform, the calls go through it. Otherwise, they go directly to the WorkerProxy and Host.
/// </remarks>
internal sealed partial class HostLinkService(
    EndpointReference hostEndpoint,
    EndpointReference proxyManagementEndpoint,
    ReferenceExpression proxyEndpoint,
    ReferenceExpression proxyHttpEndpoint,
    EndpointReference? platformEndpoint,
    string workerId,
    string workerPodName,
    string workerProxyKey,
    string runtimePodName,
    string hostEncryptionKey,
    string[] dependencies,
    ResourceNotificationService notifications,
    ILogger<HostLinkService> logger) : BackgroundService
{
    private const string FunctionGroupName = "http";
    private static readonly TimeSpan AssignRetryDelay = TimeSpan.FromSeconds(1);
    private readonly TaskCompletionSource _linked = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Linked => _linked.Task;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using CancellationTokenSource startup = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        startup.CancelAfter(TimeSpan.FromMinutes(20));
        try
        {
            await Task.WhenAll(dependencies.Select(name => notifications.WaitForResourceHealthyAsync(name, startup.Token)));

            string hostAddress = await hostEndpoint.GetValueAsync(startup.Token)
                ?? throw new InvalidOperationException("The Host HTTP endpoint was not allocated.");
            if (platformEndpoint is null)
            {
                await LinkDirectlyAsync(hostAddress, startup.Token);
            }
            else
            {
                await AssignAndLinkThroughPlatformAsync(startup.Token);
            }

            Log.WorkerLinked(logger, workerId, new Uri(new Uri(hostAddress), "/api/hello"));
            _linked.TrySetResult();
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _linked.TrySetCanceled(stoppingToken);
        }
        catch (OperationCanceledException exception)
        {
            Log.WorkerLinkTimedOut(logger, workerId, exception);
            _linked.TrySetException(exception);
        }
        catch (HttpRequestException exception)
        {
            Log.WorkerLinkFailed(logger, workerId, exception);
            _linked.TrySetException(exception);
        }
    }

    private async Task LinkDirectlyAsync(string hostAddress, CancellationToken cancellationToken)
    {
        using TestRegionalCa regionalCa = new("Functions ComputeSeparation Local CA");
        TestMtlsPair mtls = regionalCa.CreatePair("aspire-local", 1, "aspire-sample-app");

        // Assignment must precede WorkerInit so the proxy can advertise its group and HTTP concurrency.
        await AssignDirectlyAsync(mtls.Worker, cancellationToken);

        string grpcEndpoint = await proxyEndpoint.GetValueAsync(cancellationToken)
            ?? throw new InvalidOperationException("The WorkerProxy runtime gRPC endpoint was not allocated.");
        using HttpClient client = new() { BaseAddress = new Uri(hostAddress), Timeout = Timeout.InfiniteTimeSpan };
        using HttpRequestMessage hostAssignment =
            HostAssignment.CreateRequest(hostEncryptionKey, runtimePodName, 1, "aspire-sample-app", mtls.Runtime);
        using HttpResponseMessage hostAssigned = await client.SendAsync(hostAssignment, cancellationToken);
        await EnsureSuccessAsync("The Host rejected specialization for", hostAssigned, cancellationToken);
        using HttpResponseMessage response = await client.PutAsJsonAsync($"/admin/workers/{Uri.EscapeDataString(workerId)}", new
        {
            workerGrpcEndpoint = grpcEndpoint,
            runtimeIdentity = new
            {
                resourceNamespace = "aspire",
                podName = runtimePodName,
                app = new { functionAppName = "aspire-sample-app", functionAppSiteId = 1, antaresStampName = "aspire-local" },
            },
        }, cancellationToken);

        await EnsureSuccessAsync("The Host rejected", response, cancellationToken);
    }

    private async Task AssignAndLinkThroughPlatformAsync(CancellationToken cancellationToken)
    {
        string platformAddress = await platformEndpoint!.GetValueAsync(cancellationToken)
            ?? throw new InvalidOperationException("The fake platform HTTP endpoint was not allocated.");
        using HttpClient client = new() { BaseAddress = new Uri(platformAddress), Timeout = Timeout.InfiniteTimeSpan };

        await AssignThroughPlatformAsync(client, cancellationToken);
        using HttpResponseMessage hostAssigned = await client.PostAsync("/simulate/host/assign", null, cancellationToken);
        await EnsureSuccessAsync("The Host rejected specialization for", hostAssigned, cancellationToken);
        await LinkThroughPlatformAsync(client, cancellationToken);
    }

    private async Task AssignThroughPlatformAsync(HttpClient client, CancellationToken cancellationToken)
    {
        // The WorkerProxy answers 503 until the sample worker has connected, which can trail the worker's start.
        HttpResponseMessage assign = await client.PostAsync("/simulate/worker/worker-proxy-1/assign", null, cancellationToken);
        while (assign.StatusCode == HttpStatusCode.ServiceUnavailable)
        {
            assign.Dispose();
            await Task.Delay(AssignRetryDelay, cancellationToken);
            assign = await client.PostAsync("/simulate/worker/worker-proxy-1/assign", null, cancellationToken);
        }

        using (assign)
        {
            await EnsureSuccessAsync("The WorkerProxy rejected the assignment of", assign, cancellationToken);
        }

        Log.WorkerAssigned(logger, workerId, FunctionGroupName);
    }

    private async Task LinkThroughPlatformAsync(HttpClient client, CancellationToken cancellationToken)
    {
        using HttpResponseMessage link = await client.PostAsync("/simulate/worker/worker-proxy-1/link", null, cancellationToken);
        await EnsureSuccessAsync("The Host rejected", link, cancellationToken);
    }

    private async Task AssignDirectlyAsync(MtlsCredentialData mtls, CancellationToken cancellationToken)
    {
        string proxyAddress = await proxyManagementEndpoint.GetValueAsync(cancellationToken)
            ?? throw new InvalidOperationException("The WorkerProxy management endpoint was not allocated.");
        string proxyHttpAddress = await proxyHttpEndpoint.GetValueAsync(cancellationToken)
            ?? throw new InvalidOperationException("The WorkerProxy HTTP endpoint was not allocated.");
        Uri proxyHttpUri = new(proxyHttpAddress);
        using HttpClient client = new() { BaseAddress = new Uri(proxyAddress), Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.Add(ManagementToken.HeaderName,
            ManagementToken.Create(Convert.FromHexString(workerProxyKey), ManagementToken.LegionIssuer, workerPodName));
        var assignment = new
        {
            startupMode = "Preconfigured",
            functionAppName = "aspire-sample-app",
            functionGroupName = FunctionGroupName,
            isAlwaysReady = false,
            environment = new Dictionary<string, string>(),
            functionAppDirectory = string.Empty,
            mtls,
            maxHttpConcurrency = 16,
            httpProxyEndpoint = $"{proxyHttpUri.Host}:{proxyHttpUri.Port}",
        };

        HttpResponseMessage assign = await client.PutAsJsonAsync("/admin/worker/assignment", assignment, cancellationToken);
        while (assign.StatusCode == HttpStatusCode.ServiceUnavailable)
        {
            assign.Dispose();
            await Task.Delay(AssignRetryDelay, cancellationToken);
            assign = await client.PutAsJsonAsync("/admin/worker/assignment", assignment, cancellationToken);
        }

        using (assign)
        {
            await EnsureSuccessAsync("The WorkerProxy rejected the assignment of", assign, cancellationToken);
        }

        Log.WorkerAssigned(logger, workerId, FunctionGroupName);
    }

    private async Task EnsureSuccessAsync(string failure, HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new HttpRequestException($"{failure} worker {workerId}: {(int)response.StatusCode} {body}");
        }
    }

    private static partial class Log
    {
        [LoggerMessage(0, LogLevel.Information, "Host linked worker {WorkerId}. The function will be available at {FunctionEndpoint} after indexing.")]
        public static partial void WorkerLinked(ILogger logger, string workerId, Uri functionEndpoint);

        [LoggerMessage(1, LogLevel.Error, "Timed out waiting for resources or linking worker {WorkerId}. Resources remain running for diagnosis.")]
        public static partial void WorkerLinkTimedOut(ILogger logger, string workerId, Exception exception);

        [LoggerMessage(2, LogLevel.Error, "Failed to link worker {WorkerId}. Resources remain running for diagnosis.")]
        public static partial void WorkerLinkFailed(ILogger logger, string workerId, Exception exception);

        [LoggerMessage(3, LogLevel.Information, "WorkerProxy assigned worker {WorkerId} to function group {FunctionGroupName}.")]
        public static partial void WorkerAssigned(ILogger logger, string workerId, string functionGroupName);
    }
}
