// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

// Local stand-in for the platform in the compute harness. It sends the assign and link requests to the WorkerProxy and
// Host, provisions ephemeral in-memory mTLS credentials for both sides, and receives the Host's capacity snapshots
// through a prototype AppServer endpoint.

using System.Text.Json;
using Azure.Functions.ComputeSeparation;
using Microsoft.Extensions.Primitives;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
FakePlatformOptions options = builder.Configuration.GetSection("FakePlatform").Get<FakePlatformOptions>()
    ?? throw new InvalidOperationException("The FakePlatform configuration section is required.");
builder.Services.AddHealthChecks();
builder.Services.AddSingleton(_ => new LocalMtlsAuthority(StampName, SiteId, AppName));
builder.Services.AddHttpClient(HostClient, client =>
{
    client.BaseAddress = options.HostUri;
    client.Timeout = Timeout.InfiniteTimeSpan;
});
foreach (WorkerProxyOptions workerProxy in options.WorkerProxies)
{
    builder.Services.AddHttpClient(workerProxy.Name, client => client.BaseAddress = workerProxy.ManagementUri);
}

WebApplication app = builder.Build();
ILogger logger = app.Logger;
Lock hostStateLock = new();
HostState? acceptedHostState = null;

// Called by the AppHost health check.
app.MapHealthChecks("/health");

// This local prototype records arrival order; timestamps do not establish causal order across Host restarts.
app.MapPut("/admin/infra/host/state", (HttpRequest request, HostState state) =>
{
    if (!request.Headers.TryGetValue("fx-current-instance", out StringValues instanceHeader)
        || instanceHeader.Count != 1
        || string.IsNullOrWhiteSpace(instanceHeader[0])
        || !string.Equals(instanceHeader[0], options.HostContainerName, StringComparison.Ordinal))
    {
        return Results.Text(
            "Host instance identity is missing or does not match.",
            statusCode: StatusCodes.Status401Unauthorized);
    }

    lock (hostStateLock)
    {
        acceptedHostState = state;
    }

    Log.HostStateReceived(logger, state.CreatedTime, state.HttpCapacity, state.LinkedWorkerCount);
    return Results.Ok();
});

// Simulation routes: harness-only, never called by the Host or WorkerProxy.
RouteGroupBuilder simulate = app.MapGroup("/simulate");

simulate.MapGet("/host/state", () =>
{
    lock (hostStateLock)
    {
        return acceptedHostState is null ? Results.NoContent() : Results.Ok(acceptedHostState);
    }
});

// Called by AppHost or a developer to assign the worker pod on the WorkerProxy (PUT /admin/worker/assignment).
simulate.MapPost("/worker/{workerProxyName}/assign", async (
    string workerProxyName,
    LocalMtlsAuthority mtlsAuthority,
    IHttpClientFactory clients,
    CancellationToken cancellationToken) =>
{
    WorkerProxyOptions? workerProxy = Array.Find(options.WorkerProxies,
        proxy => string.Equals(proxy.Name, workerProxyName, StringComparison.Ordinal));
    if (workerProxy is null)
    {
        Log.UnknownWorkerProxy(logger, workerProxyName);
        return Results.NotFound($"Unknown worker proxy '{workerProxyName}'.");
    }

    Dictionary<string, string> environment = [];
    if (workerProxy.IdentityHeader is not null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerProxy.IdentityHeader);
        environment["IDENTITY_HEADER"] = workerProxy.IdentityHeader;
    }

    WorkerAssignment assignment = new("Preconfigured", AppName, "http", false, environment, string.Empty,
        mtlsAuthority.GetOrCreateWorkerMtls(workerProxy.Name),
        MaxHttpConcurrency: 16,
        HttpProxyEndpoint: $"{workerProxy.HttpProxyEndpoint.Host}:{workerProxy.HttpProxyEndpoint.Port}");
    using HttpRequestMessage request = CreateWorkerProxyRequest(workerProxy, HttpMethod.Put, "/admin/worker/assignment");
    request.Content = JsonContent.Create(assignment);
    using HttpResponseMessage response = await clients.CreateClient(workerProxy.Name).SendAsync(request, cancellationToken);

    return await ToResultAsync("worker assign", response, cancellationToken);
});

// Called by a developer to read the worker pod state on the WorkerProxy (GET /admin/worker/state).
simulate.MapGet("/worker/{workerProxyName}/state", async (string workerProxyName, IHttpClientFactory clients, CancellationToken cancellationToken) =>
{
    WorkerProxyOptions? workerProxy = Array.Find(options.WorkerProxies,
        proxy => string.Equals(proxy.Name, workerProxyName, StringComparison.Ordinal));
    if (workerProxy is null)
    {
        Log.UnknownWorkerProxy(logger, workerProxyName);
        return Results.NotFound($"Unknown worker proxy '{workerProxyName}'.");
    }

    using HttpRequestMessage request = CreateWorkerProxyRequest(workerProxy, HttpMethod.Get, "/admin/worker/state");
    using HttpResponseMessage response = await clients.CreateClient(workerProxy.Name).SendAsync(request, cancellationToken);

    return await ToResultAsync("worker state", response, cancellationToken);
});

// Called by AppHost or a developer, before the link, to assign the placeholder Host to the sample app
// (POST /admin/instance/assign) with its Runtime mTLS credentials.
simulate.MapPost("/host/assign", async (
    LocalMtlsAuthority mtlsAuthority,
    IHttpClientFactory clients,
    CancellationToken cancellationToken) =>
{
    if (options.EncryptionKey is null)
    {
        return Results.Conflict("Host assignment requires FakePlatform:EncryptionKey.");
    }

    byte[] key = Convert.FromHexString(options.EncryptionKey);
    string context = JsonSerializer.Serialize(
        new HostAssignmentContext(SiteId, AppName, [], mtlsAuthority.RuntimeMtls),
        JsonSerializerOptions.Web);
    using HttpRequestMessage request = new(HttpMethod.Post, "/admin/instance/assign")
    {
        Content = JsonContent.Create(new HostAssignmentRequest(LocalMtlsAuthority.EncryptAssignmentContext(key, context))),
    };
    request.Headers.Authorization = new("Bearer", ManagementToken.Create(key, ManagementToken.AppServiceIssuer, options.HostContainerName));

    using HttpResponseMessage response = await clients.CreateClient(HostClient).SendAsync(request, cancellationToken);
    return await ToResultAsync("host assign", response, cancellationToken);
});

// Called by AppHost or a developer, after assignment, to link the worker to the Host (PUT /admin/workers/{workerId}).
simulate.MapPost("/worker/{workerProxyName}/link", async (string workerProxyName, IHttpClientFactory clients, CancellationToken cancellationToken) =>
{
    WorkerProxyOptions? workerProxy = Array.Find(options.WorkerProxies,
        proxy => string.Equals(proxy.Name, workerProxyName, StringComparison.Ordinal));
    if (workerProxy is null)
    {
        Log.UnknownWorkerProxy(logger, workerProxyName);
        return Results.NotFound($"Unknown worker proxy '{workerProxyName}'.");
    }

    WorkerLink link = new(workerProxy.WorkerGrpcEndpoint.ToString(),
        new(RuntimeNamespace, options.HostContainerName, new(AppName, SiteId, StampName)));
    using HttpResponseMessage response = await clients.CreateClient(HostClient)
        .PutAsJsonAsync($"/admin/workers/{Uri.EscapeDataString(workerProxy.WorkerId)}", link, cancellationToken);

    return await ToResultAsync("worker link", response, cancellationToken);
});

app.Run();

// Relays the downstream response so the caller sees exactly what the WorkerProxy or Host returned.
async Task<IResult> ToResultAsync(string operation, HttpResponseMessage response, CancellationToken cancellationToken)
{
    string body = await response.Content.ReadAsStringAsync(cancellationToken);
    logger.LogInformation("{Operation} request to {Uri} -> {Status}", operation, response.RequestMessage?.RequestUri,
        (int)response.StatusCode);

    return Results.Content(body, response.Content.Headers.ContentType?.ToString(), statusCode: (int)response.StatusCode);
}

// WorkerProxy authenticates management requests with a site token signed by that pod's own container key.
static HttpRequestMessage CreateWorkerProxyRequest(WorkerProxyOptions workerProxy, HttpMethod method, string path)
{
    HttpRequestMessage request = new(method, path);
    request.Headers.Add(ManagementToken.HeaderName, ManagementToken.Create(
        Convert.FromHexString(workerProxy.ContainerEncryptionKey), ManagementToken.LegionIssuer, workerProxy.PodName));

    return request;
}

internal partial class Program
{
    // The app name used for assignments and the Host's site name (WEBSITE_SITE_NAME).
    private const string AppName = "aspire-sample-app";
    private const string HostClient = "host";

    // Local Runtime identity values sent with each link; the Host container name is the Runtime pod name.
    private const string RuntimeNamespace = "aspire";
    private const int SiteId = 1;
    private const string StampName = "aspire-local";

    private sealed class FakePlatformOptions
    {
        public required Uri HostUri { get; init; }

        public required string HostContainerName { get; init; }

        public required WorkerProxyOptions[] WorkerProxies { get; init; }

        // Hex key shared with the Host (CONTAINER_ENCRYPTION_KEY).
        public string? EncryptionKey { get; init; }
    }

    private sealed class WorkerProxyOptions
    {
        public required string Name { get; init; }

        public required Uri ManagementUri { get; init; }

        public required Uri HttpProxyEndpoint { get; init; }

        public required Uri WorkerGrpcEndpoint { get; init; }

        public required string WorkerId { get; init; }

        // The proxy's pod name (WEBSITE_POD_NAME) and hex CONTAINER_ENCRYPTION_KEY, which authenticate management requests.
        public required string PodName { get; init; }

        public required string ContainerEncryptionKey { get; init; }

        public string? IdentityHeader { get; init; }
    }

    private sealed record HostAssignmentContext(int SiteId, string SiteName, Dictionary<string, string> Environment,
        MtlsCredentialPayload WorkerMtls);

    private sealed record HostAssignmentRequest(string EncryptedContext);

    private sealed record WorkerAssignment(string StartupMode, string FunctionAppName, string FunctionGroupName,
        bool IsAlwaysReady, Dictionary<string, string> Environment, string FunctionAppDirectory, MtlsCredentialPayload Mtls,
        int MaxHttpConcurrency, string? HttpProxyEndpoint);

    private sealed record WorkerLink(string WorkerGrpcEndpoint, RuntimeIdentity RuntimeIdentity);

    private sealed record RuntimeIdentity(string ResourceNamespace, string PodName, FunctionAppIdentity App);

    private sealed record FunctionAppIdentity(string FunctionAppName, int FunctionAppSiteId, string AntaresStampName);

    private sealed record HostState(DateTimeOffset CreatedTime, long HttpCapacity, int LinkedWorkerCount);

    private static partial class Log
    {
        [LoggerMessage(0, LogLevel.Warning, "No worker proxy named {WorkerProxyName} is configured.")]
        public static partial void UnknownWorkerProxy(ILogger logger, string workerProxyName);

        [LoggerMessage(1, LogLevel.Information,
            "Host state created at {CreatedTime}: HTTP capacity {HttpCapacity}, linked worker count {LinkedWorkerCount}.")]
        public static partial void HostStateReceived(ILogger logger, DateTimeOffset createdTime, long httpCapacity, int linkedWorkerCount);
    }
}
