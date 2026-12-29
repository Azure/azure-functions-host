// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

extern alias WorkerProxy;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Azure.Functions.Host.Controllers;
using Azure.Functions.Host.WorkerLink;
using Azure.Functions.Mtls;
using Azure.Functions.Mtls.Tests;
using Azure.Functions.Rpc.Client;
using Azure.Functions.WorkerProxy.Tests;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.WebJobs.Script;
using Microsoft.Azure.WebJobs.Script.Description;
using Microsoft.Azure.WebJobs.Script.Diagnostics;
using Microsoft.Azure.WebJobs.Script.Grpc.Messages;
using Microsoft.Azure.WebJobs.Script.Http;
using Microsoft.Azure.WebJobs.Script.WebHost;
using Microsoft.Azure.WebJobs.Script.WebHost.Controllers;
using Microsoft.Azure.WebJobs.Script.WebHost.Management;
using Microsoft.Azure.WebJobs.Script.WebHost.Models;
using Microsoft.Azure.WebJobs.Script.WebHost.Security.Authentication;
using Microsoft.Azure.WebJobs.Script.Workers.Rpc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using Moq;
using Xunit;
using ProxyApplication = WorkerProxy::Azure.Functions.WorkerProxy.WorkerProxyApplication;
using ProxyEndpoints = WorkerProxy::Azure.Functions.WorkerProxy.WorkerProxyEndpointConfiguration;
using ProxySide = WorkerProxy::Azure.Functions.WorkerProxy.Rpc.FunctionRpcRelaySide;

namespace Azure.Functions.Host.Tests;

public sealed class SplitComputeMtlsEndToEndTests
{
    private const string PodName = "worker-mtls-e2e";
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PositiveE2E_GrpcAndHttpForwarding_SucceedOverTls13Mtls(bool caRotationOverlap)
    {
        using CancellationTokenSource timeout = new(TestTimeout);
        using TestRegionalCa ca = new("Regional CA v1");
        using TestRegionalCa nextCa = new("Regional CA v2");
        TestMtlsPair pair = ca.CreatePair();
        if (caRotationOverlap)
        {
            // The Runtime leaf is signed by v1 and the WorkerProxy leaf by v2; both sides trust [v1, v2].
            string[] bundle = [ca.CertificatePem, nextCa.CertificatePem];
            pair = new(
                pair.Runtime with { CaTrustBundlePem = bundle },
                nextCa.CreatePair().Worker with { CaTrustBundlePem = bundle });
        }

        await using WebApplication customerWorker = await StartCustomerWorkerAsync(async context =>
        {
            string body = await new StreamReader(context.Request.Body).ReadToEndAsync(context.RequestAborted);
            await context.Response.WriteAsync($"echo:{body}", context.RequestAborted);
        }, timeout.Token);
        await using WebApplication proxy = await StartWorkerProxyAsync(customerWorker, timeout.Token);
        ProxyEndpoints endpoints = proxy.Services.GetRequiredService<ProxyEndpoints>();
        await AssignWorkerProxyAsync(endpoints, pair.Worker, timeout.Token);
        await using ServiceProvider runtime = WorkerLinkTransportIntegrationTests.CreateRuntimeServices();
        SpecializeRuntime(runtime, pair.Runtime);

        IWorkerChannelRegistry registry = runtime.GetRequiredService<IWorkerChannelRegistry>();
        Task<WorkerLinkResult> link = registry.LinkAsync(
            PodName, Loopback(endpoints.GetRelayAddress(ProxySide.Runtime)), null, timeout.Token);
        using GrpcChannel workerChannel = GrpcChannel.ForAddress(Loopback(endpoints.GetRelayAddress(ProxySide.Worker)));
        using var worker = new FunctionRpc.FunctionRpcClient(workerChannel).EventStream(cancellationToken: timeout.Token);
        await worker.RequestStream.WriteAsync(new() { StartStream = new() { WorkerId = PodName } }, timeout.Token);
        Assert.True(await worker.ResponseStream.MoveNext(timeout.Token));
        WorkerInitResponse initialized = new() { Result = new() { Status = StatusResult.Types.Status.Success } };
        initialized.Capabilities.Add(RpcWorkerConstants.HttpUri, customerWorker.Urls.Single());
        await worker.RequestStream.WriteAsync(
            new() { RequestId = worker.ResponseStream.Current.RequestId, WorkerInitResponse = initialized }, timeout.Token);
        Assert.True((await link.WaitAsync(timeout.Token)).IsNewLink);

        IHttpProxyService httpProxy = runtime.GetRequiredService<IHttpProxyService>();
        ScriptInvocationContext invocation = CreateInvocation("hello-mtls", out MemoryStream response);
        httpProxy.StartForwarding(invocation, Loopback(endpoints.GetHttpAddress()));
        await httpProxy.EnsureSuccessfulForwardingAsync(invocation);
        Assert.Equal("echo:hello-mtls", Encoding.UTF8.GetString(response.ToArray()));
    }

    [Theory]
    [InlineData("runtime", "untrustedCa")]
    [InlineData("worker", "untrustedCa")]
    [InlineData("runtime", "selfSigned")]
    [InlineData("worker", "selfSigned")]
    [InlineData("runtime", "expired")]
    [InlineData("worker", "expired")]
    [InlineData("runtime", "notYetValid")]
    [InlineData("worker", "notYetValid")]
    [InlineData("runtime", "otherSiteId")]
    [InlineData("runtime", "otherAppName")]
    [InlineData("runtime", "otherStamp")]
    [InlineData("runtime", "otherGeneration")]
    [InlineData("runtime", "multipleUriSans")]
    [InlineData("worker", "multipleUriSans")]
    [InlineData("runtime", "otherRoleEku")]
    [InlineData("worker", "otherRoleEku")]
    [InlineData("runtime", "noEku")]
    [InlineData("worker", "noEku")]
    [InlineData("runtime", "caAsLeaf")]
    [InlineData("worker", "caAsLeaf")]
    public async Task NegativeFailClosed_InvalidPeerCertificatesRejectedOnBothGrpc50053AndHttp28080(string role, string defect)
    {
        using CancellationTokenSource timeout = new(TestTimeout);
        using TestRegionalCa ca = new("Trusted Regional CA");
        using TestRegionalCa rogueCa = new("Rogue Untrusted CA");
        TestMtlsPair pair = ca.CreatePair();
        bool isRuntime = string.Equals(role, "runtime", StringComparison.Ordinal);
        string spiffe = TestRegionalCa.BuildSpiffeId(role);
        (Oid eku, Oid otherEku) = isRuntime
            ? (TestRegionalCa.ClientAuthOid, TestRegionalCa.ServerAuthOid)
            : (TestRegionalCa.ServerAuthOid, TestRegionalCa.ClientAuthOid);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        MtlsCredentialData leaf = defect switch
        {
            "untrustedCa" => rogueCa.CreateLeaf([spiffe], [eku]),
            "selfSigned" => ca.CreateLeaf([spiffe], [eku], selfSigned: true),
            "expired" => ca.CreateLeaf([spiffe], [eku], notBefore: now.AddDays(-2), notAfter: now.AddMinutes(-1)),
            "notYetValid" => ca.CreateLeaf([spiffe], [eku], notBefore: now.AddHours(1), notAfter: now.AddDays(2)),
            "otherSiteId" => ca.CreateLeaf([TestRegionalCa.BuildSpiffeId(role, siteId: 200)], [eku]),
            "otherAppName" => ca.CreateLeaf([TestRegionalCa.BuildSpiffeId(role, appName: "test-app__staging")], [eku]),
            "otherStamp" => ca.CreateLeaf([TestRegionalCa.BuildSpiffeId(role, stamp: "stamp-b")], [eku]),
            "otherGeneration" => ca.CreateLeaf([TestRegionalCa.BuildSpiffeId(role, gen: 1)], [eku]),
            "multipleUriSans" => ca.CreateLeaf([spiffe, TestRegionalCa.BuildSpiffeId(role, siteId: 999)], [eku]),
            "otherRoleEku" => ca.CreateLeaf([spiffe], [otherEku]),
            "noEku" => ca.CreateLeaf([spiffe], []),
            "caAsLeaf" => ca.CreateLeaf([spiffe], [eku], isCa: true),
            _ => throw new ArgumentOutOfRangeException(nameof(defect)),
        };

        // Only the presented leaf is wrong. Both sides keep the valid trust bundle and expected peer.
        pair = isRuntime ? pair with { Runtime = WithLeaf(pair.Runtime) } : pair with { Worker = WithLeaf(pair.Worker) };
        int forwardedRequests = 0;
        await using WebApplication customerWorker = await StartCustomerWorkerAsync(_ =>
        {
            Interlocked.Increment(ref forwardedRequests);
            return Task.CompletedTask;
        }, timeout.Token);
        await using WebApplication proxy = await StartWorkerProxyAsync(customerWorker, timeout.Token);
        ProxyEndpoints endpoints = proxy.Services.GetRequiredService<ProxyEndpoints>();
        await AssignWorkerProxyAsync(endpoints, pair.Worker, timeout.Token);
        await using ServiceProvider runtime = WorkerLinkTransportIntegrationTests.CreateRuntimeServices();
        SpecializeRuntime(runtime, pair.Runtime);

        await AssertLinkAndForwardingFailAsync(runtime, endpoints, timeout.Token);
        Assert.Equal(0, Volatile.Read(ref forwardedRequests));

        MtlsCredentialData WithLeaf(MtlsCredentialData valid)
            => valid with { LeafCertificatePem = leaf.LeafCertificatePem, LeafPrivateKeyPem = leaf.LeafPrivateKeyPem };
    }

    [Fact]
    public async Task NegativeFailClosed_UnassignedPlaintextAndMissingClientCertRejectedOnBoth50053And28080()
    {
        using CancellationTokenSource timeout = new(TestTimeout);
        TestMtlsPair pair = TestRegionalCa.DefaultPair;
        int forwardedRequests = 0;
        await using WebApplication customerWorker = await StartCustomerWorkerAsync(_ =>
        {
            Interlocked.Increment(ref forwardedRequests);
            return Task.CompletedTask;
        }, timeout.Token);
        await using WebApplication proxy = await StartWorkerProxyAsync(customerWorker, timeout.Token);
        ProxyEndpoints endpoints = proxy.Services.GetRequiredService<ProxyEndpoints>();
        Uri grpcEndpoint = Loopback(endpoints.GetRelayAddress(ProxySide.Runtime));
        Uri httpEndpoint = Loopback(endpoints.GetHttpAddress());
        await using ServiceProvider runtime = WorkerLinkTransportIntegrationTests.CreateRuntimeServices();
        SpecializeRuntime(runtime, pair.Runtime);

        // 1. Unassigned WorkerProxy rejects TLS on both listeners.
        await AssertLinkAndForwardingFailAsync(runtime, endpoints, timeout.Token);
        await AssignWorkerProxyAsync(endpoints, pair.Worker, timeout.Token);

        // 2. Plaintext http:// is rejected by both Runtime and WorkerProxy.
        Uri plaintextGrpc = new UriBuilder(grpcEndpoint) { Scheme = Uri.UriSchemeHttp }.Uri;
        Uri plaintextHttp = new UriBuilder(httpEndpoint) { Scheme = Uri.UriSchemeHttp }.Uri;
        await Assert.ThrowsAsync<ArgumentException>(() =>
            runtime.GetRequiredService<IWorkerChannelRegistry>().LinkAsync("w-plain", plaintextGrpc, null, timeout.Token));
        await AssertForwardingFailsAsync(runtime, plaintextHttp);
        using HttpClient plaintextClient = new();
        await Assert.ThrowsAsync<HttpRequestException>(() => plaintextClient.GetAsync(plaintextHttp, timeout.Token));
        using HttpRequestMessage plaintextRpc = new(HttpMethod.Post, new Uri(plaintextGrpc, "/AzureFunctionsRpcMessages.FunctionRpc/EventStream"))
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        await Assert.ThrowsAsync<HttpRequestException>(() => plaintextClient.SendAsync(plaintextRpc, timeout.Token));

        // 3. A TLS client that trusts the server but presents no certificate is rejected.
        using SocketsHttpHandler noClientCertificate = new()
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls13,
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
            },
        };
        using HttpClient noCertificateClient = new(noClientCertificate);
        await Assert.ThrowsAsync<HttpRequestException>(() => noCertificateClient.GetAsync(httpEndpoint, timeout.Token));
        using GrpcChannel noCertificateChannel = GrpcChannel.ForAddress(grpcEndpoint, new GrpcChannelOptions { HttpClient = noCertificateClient });
        using var stream = new FunctionRpc.FunctionRpcClient(noCertificateChannel).EventStream(cancellationToken: timeout.Token);
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await stream.RequestStream.WriteAsync(new() { RequestId = "no-cert" }, timeout.Token);
            await stream.ResponseStream.MoveNext(timeout.Token);
        });
        Assert.Equal(0, Volatile.Read(ref forwardedRequests));
    }

    [Fact]
    public async Task Specialization_ValidatesAndLoadsWorkerMtlsWithoutLeakingToEnvironmentOrLogs()
    {
        using CancellationTokenSource timeout = new(TestTimeout);
        TestMtlsPair pair = TestRegionalCa.DefaultPair;
        byte[] encryptionKey = new byte[32];
        ConcurrentDictionary<string, string?> variables = new(StringComparer.OrdinalIgnoreCase)
        {
            [EnvironmentSettingNames.AzureWebsitePlaceholderMode] = "1",
            [EnvironmentSettingNames.ContainerEncryptionKey] = Convert.ToBase64String(encryptionKey),
        };
        Mock<IEnvironment> environment = new();
        environment.Setup(value => value.GetEnvironmentVariable(It.IsAny<string>())).Returns((string name) => variables.GetValueOrDefault(name)!);
        environment.Setup(value => value.SetEnvironmentVariable(It.IsAny<string>(), It.IsAny<string>()))
            .Callback((string name, string value) => variables[name] = value);
        ScriptWebHostEnvironment webHostEnvironment = new(environment.Object);
        FakeLoggerProvider logs = new();
        using LoggerFactory loggerFactory = new([logs]);
        await using ServiceProvider services = new ServiceCollection().AddLogging().AddRpcClientServices().BuildServiceProvider();
        InstanceController controller = new(
            environment.Object,
            CreateInstanceManager(services, webHostEnvironment, environment.Object, loggerFactory.CreateLogger<ClientInstanceManager>()),
            loggerFactory,
            new StartupContextProvider(environment.Object, loggerFactory.CreateLogger<StartupContextProvider>()),
            Mock.Of<IMetricsLogger>());
        controller.ControllerContext.HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(SecurityConstants.FuncPlatformClaimType, "true")])),
        };

        // 1. Missing or malformed workerMtls returns 400 without echoing key material and stays in standby.
        WorkerMtlsContext?[] rejected =
        [
            null,
            ToContext(pair.Runtime with { LeafCertificatePem = "   " }),
            ToContext(pair.Runtime with { LeafCertificatePem = "invalid-pem" }),
            ToContext(pair.Runtime with { LeafPrivateKeyPem = pair.Worker.LeafPrivateKeyPem }),
            ToContext(pair.Runtime with { CaTrustBundlePem = ["not-a-ca"] }),
        ];
        foreach (WorkerMtlsContext? mtls in rejected)
        {
            ObjectResult badRequest = Assert.IsType<ObjectResult>(await controller.Assign(new HostAssignmentRequest
            {
                AssignmentContext = new() { SiteId = 1, SiteName = "split-app", Environment = [], WorkerMtls = mtls },
            }));
            Assert.Equal(StatusCodes.Status400BadRequest, badRequest.StatusCode);
            AssertNoKeyMaterial(badRequest.Value?.ToString());
            Assert.True(webHostEnvironment.InStandbyMode);
        }

        // 2. A warmup request does not need workerMtls and stays in standby.
        Assert.IsType<AcceptedResult>(await controller.Assign(new HostAssignmentRequest
        {
            AssignmentContext = new() { SiteName = string.Empty, Environment = [], IsWarmupRequest = true },
        }));
        Assert.True(webHostEnvironment.InStandbyMode);

        // 3. Valid encrypted workerMtls, in the platform's JSON contract, is loaded and never reaches the environment or logs.
        string context = JsonSerializer.Serialize(new
        {
            siteId = 42,
            siteName = "split-app",
            environment = new Dictionary<string, string> { ["APP_SETTING"] = "hello" },
            workerMtls = pair.Runtime,
        }, JsonSerializerOptions.Web);
        Assert.IsType<AcceptedResult>(await controller.Assign(new HostAssignmentRequest { EncryptedContext = Encrypt(context, encryptionKey) }));
        while (webHostEnvironment.InStandbyMode)
        {
            await Task.Delay(10, timeout.Token);
        }

        Assert.Equal("hello", variables["APP_SETTING"]);
        Assert.DoesNotContain(variables.Keys, name => name.Contains("mtls", StringComparison.OrdinalIgnoreCase));
        Assert.All(variables.Values, AssertNoKeyMaterial);
        Assert.DoesNotContain(logs.Collector.GetSnapshot(), record => record.Level >= LogLevel.Error);
        Assert.All(logs.Collector.GetSnapshot(), record => AssertNoKeyMaterial($"{record.Message}{record.Exception}"));

        void AssertNoKeyMaterial(string? text)
        {
            foreach (string? key in new[] { pair.Runtime.LeafPrivateKeyPem, pair.Worker.LeafPrivateKeyPem })
            {
                Assert.DoesNotContain(key!.Split('\n')[1], text ?? string.Empty, StringComparison.Ordinal);
            }

            Assert.DoesNotContain("PRIVATE KEY", text ?? string.Empty, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Specialization_StartContextWithInvalidWorkerMtls_FaultsReadinessSoLinkFailsFastWith503()
    {
        using CancellationTokenSource timeout = new(TestTimeout);
        await using ServiceProvider runtime = WorkerLinkTransportIntegrationTests.CreateRuntimeServices();

        // The start-context path assigns directly, skipping ValidateContext.
        SpecializeRuntime(runtime, mtls: null);

        // LinkWorker must fail fast with 503 WorkerUnavailable instead of waiting for LinkTimeout (30s).
        WorkerLinkController controller = new(
            NullLogger<WorkerLinkController>.Instance, runtime.GetRequiredService<IWorkerChannelRegistry>());
        IActionResult result = await controller.LinkWorker(
            "worker-fault-fast",
            new WorkerLinkRequest
            {
                WorkerGrpcEndpoint = "100.86.1.2:50053",
                RuntimeIdentity = new("ns", "runtime-pod", new("split-fault-app", 7, "stamp-a")),
            },
            timeout.Token).WaitAsync(TimeSpan.FromSeconds(5));

        ObjectResult unavailable = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, unavailable.StatusCode);
        Assert.Equal("WorkerUnavailable", Assert.IsType<WorkerLinkErrorResponse>(unavailable.Value).Error.Code);
    }

    /// <summary>
    /// Delivers Runtime credentials to the registered Client services through specialization, as the platform does.
    /// </summary>
    internal static void SpecializeRuntime(IServiceProvider services, MtlsCredentialData? mtls)
    {
        Mock<IScriptWebHostEnvironment> webHostEnvironment = new();
        webHostEnvironment.SetupGet(value => value.InStandbyMode).Returns(true);
        ClientInstanceManager manager = CreateInstanceManager(
            services, webHostEnvironment.Object, Mock.Of<IEnvironment>(), NullLogger<ClientInstanceManager>.Instance);

        Assert.True(manager.StartAssignment(new() { SiteName = "test-app", Environment = [], WorkerMtls = mtls is null ? null : ToContext(mtls) }));
    }

    private static ClientInstanceManager CreateInstanceManager(
        IServiceProvider services, IScriptWebHostEnvironment webHostEnvironment, IEnvironment environment, ILogger<ClientInstanceManager> logger)
    {
        Mock<IHttpClientFactory> clients = new();
        clients.Setup(factory => factory.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient());

        return ActivatorUtilities.CreateInstance<ClientInstanceManager>(
            services, clients.Object, webHostEnvironment, environment, logger, Mock.Of<IMetricsLogger>(), Mock.Of<IMeshServiceClient>());
    }

    private static WorkerMtlsContext ToContext(MtlsCredentialData mtls) => new()
    {
        LeafCertificatePem = mtls.LeafCertificatePem,
        LeafPrivateKeyPem = mtls.LeafPrivateKeyPem,
        CaTrustBundlePem = [.. mtls.CaTrustBundlePem!],
        ExpectedPeerSpiffeId = mtls.ExpectedPeerSpiffeId,
    };

    private static async Task<WebApplication> StartWorkerProxyAsync(WebApplication customerWorker, CancellationToken cancellationToken)
    {
        WebApplication proxy = ProxyApplication.Build(
        [
            "--WEBSITE_POD_NAME", PodName,
            "--CONTAINER_ENCRYPTION_KEY", ManagementTokenTestData.Key,
            "--WorkerProxy:ManagementPort", "0",
            "--WorkerProxy:RuntimeGrpcPort", "0",
            "--WorkerProxy:WorkerGrpcPort", "0",
            "--WorkerProxy:HttpPort", "0",
            "--WorkerProxy:WorkerHttpEndpoint", customerWorker.Urls.Single(),
            "--Logging:LogLevel:Default", "Warning",
        ]);
        await proxy.StartAsync(cancellationToken);

        return proxy;
    }

    private static async Task AssignWorkerProxyAsync(ProxyEndpoints endpoints, MtlsCredentialData mtls, CancellationToken cancellationToken)
    {
        using HttpClient management = new() { BaseAddress = Loopback(endpoints.GetManagementAddress()) };
        management.DefaultRequestHeaders.Add(ManagementTokenTestData.HeaderName, ManagementTokenTestData.Create(PodName));
        using HttpResponseMessage assigned = await HttpClientJsonExtensions.PutAsJsonAsync(management, "/admin/worker/assignment", new
        {
            startupMode = "Preconfigured",
            functionAppName = "test-app",
            functionGroupName = "http",
            isAlwaysReady = false,
            environment = new Dictionary<string, string>(),
            functionAppDirectory = string.Empty,
            httpProxyEndpoint = Loopback(endpoints.GetHttpAddress()).Authority,
            mtls,
        }, cancellationToken);
        Assert.Equal(HttpStatusCode.Created, assigned.StatusCode);
    }

    private static async Task AssertLinkAndForwardingFailAsync(
        IServiceProvider runtime, ProxyEndpoints endpoints, CancellationToken cancellationToken)
    {
        // Forward first. An accepted link that later drops requests pod removal, which would also stop forwarding.
        await AssertForwardingFailsAsync(runtime, Loopback(endpoints.GetHttpAddress()));

        // An accepted handshake would not fail: it would wait for a worker until the link times out.
        IWorkerChannelRegistry registry = runtime.GetRequiredService<IWorkerChannelRegistry>();
        Exception failure = await Assert.ThrowsAnyAsync<Exception>(() => registry.LinkAsync(
            "worker-negative", Loopback(endpoints.GetRelayAddress(ProxySide.Runtime)), null, cancellationToken));
        Assert.False(failure is TimeoutException or OperationCanceledException, failure.ToString());
        Assert.Empty(registry.GetInitializedChannels());
    }

    private static async Task AssertForwardingFailsAsync(IServiceProvider runtime, Uri endpoint)
    {
        IHttpProxyService httpProxy = runtime.GetRequiredService<IHttpProxyService>();
        ScriptInvocationContext invocation = CreateInvocation("rejected", out _);
        httpProxy.StartForwarding(invocation, endpoint);
        await Assert.ThrowsAnyAsync<Exception>(() => httpProxy.EnsureSuccessfulForwardingAsync(invocation));
    }

    private static ScriptInvocationContext CreateInvocation(string body, out MemoryStream response)
    {
        response = new MemoryStream();
        DefaultHttpContext context = new();
        context.Request.Method = HttpMethods.Post;
        context.Request.Scheme = Uri.UriSchemeHttps;
        context.Request.Host = new HostString("runtime.test");
        context.Request.Path = "/api/hello";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        context.Request.ContentLength = body.Length;
        context.Response.Body = response;
        context.Items[ScriptConstants.AzureFunctionsHttpTriggerContext] = new object();

        return new ScriptInvocationContext
        {
            ExecutionContext = new Microsoft.Azure.WebJobs.ExecutionContext { InvocationId = Guid.NewGuid() },
            FunctionMetadata = new FunctionMetadata { Name = "HttpFunc" },
            Inputs = [("req", DataType.String, context.Request)],
            ResultSource = new TaskCompletionSource<ScriptInvocationResult>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
    }

    private static async Task<WebApplication> StartCustomerWorkerAsync(RequestDelegate handler, CancellationToken cancellationToken)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        WebApplication worker = builder.Build();
        worker.Urls.Add("http://127.0.0.1:0");
        worker.Run(handler);
        await worker.StartAsync(cancellationToken);

        return worker;
    }

    private static Uri Loopback(Uri address) => new UriBuilder(address) { Host = IPAddress.Loopback.ToString() }.Uri;

    private static string Encrypt(string value, byte[] key)
    {
        using Aes aes = Aes.Create();
        aes.Key = key;

        return $"{Convert.ToBase64String(aes.IV)}.{Convert.ToBase64String(aes.EncryptCbc(Encoding.UTF8.GetBytes(value), aes.IV))}";
    }
}
