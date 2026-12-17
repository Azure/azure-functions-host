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
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure.Functions.Host.Controllers;
using Azure.Functions.Host.Identity;
using Azure.Functions.Host.Models;
using Azure.Functions.Host.WorkerLink;
using Azure.Functions.Mtls.Tests;
using Azure.Functions.Rpc.Client;
using Azure.Functions.WorkerProxy.Tests;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.WebJobs.Script;
using Microsoft.Azure.WebJobs.Script.AppCapabilities;
using Microsoft.Azure.WebJobs.Script.Config;
using Microsoft.Azure.WebJobs.Script.Description;
using Microsoft.Azure.WebJobs.Script.Diagnostics;
using Microsoft.Azure.WebJobs.Script.Eventing;
using Microsoft.Azure.WebJobs.Script.Grpc.Messages;
using Microsoft.Azure.WebJobs.Script.Grpc.TokenServiceProxy;
using Microsoft.Azure.WebJobs.Script.Http;
using Microsoft.Azure.WebJobs.Script.WebHost;
using Microsoft.Azure.WebJobs.Script.WebHost.Controllers;
using Microsoft.Azure.WebJobs.Script.WebHost.Management;
using Microsoft.Azure.WebJobs.Script.WebHost.Models;
using Microsoft.Azure.WebJobs.Script.WebHost.Security;
using Microsoft.Azure.WebJobs.Script.WebHost.Security.Authentication;
using Microsoft.Azure.WebJobs.Script.Workers;
using Microsoft.Azure.WebJobs.Script.Workers.Rpc;
using Microsoft.Azure.WebJobs.Script.Workers.SharedMemoryDataTransfer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Newtonsoft.Json;
using Xunit;
using ProxyApplication = WorkerProxy::Azure.Functions.WorkerProxy.WorkerProxyApplication;
using ProxyEndpoints = WorkerProxy::Azure.Functions.WorkerProxy.WorkerProxyEndpointConfiguration;
using ProxySide = WorkerProxy::Azure.Functions.WorkerProxy.Rpc.FunctionRpcRelaySide;

namespace Azure.Functions.Host.Tests;

public sealed class SplitComputeMtlsEndToEndTests
{
    private const string LocalTokenSecret = "worker-local-msi-secret";
    private const string HostTokenSecret = "host-upstream-msi-secret";
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task PositiveE2E_GrpcEarlyTokenServiceProxyAndHttpForwarding_SucceedOverTls13Mtls()
    {
        using CancellationTokenSource timeout = new(TestTimeout);
        using TestRegionalCa ca = new();
        string runtimeSpiffe = TestRegionalCa.BuildSpiffeId(stamp: "waws-prod-ncus-001", siteId: 4242, appName: "mtls-e2e-app", gen: 0, role: "runtime");
        string workerSpiffe = TestRegionalCa.BuildSpiffeId(stamp: "waws-prod-ncus-001", siteId: 4242, appName: "mtls-e2e-app", gen: 0, role: "worker");
        TestLeafKeyPair runtimeLeaf = ca.CreateRuntimeLeaf(runtimeSpiffe);
        TestLeafKeyPair workerLeaf = ca.CreateWorkerLeaf(workerSpiffe);

        await AssertPositiveEndToEndAsync(
            [ca.CaCertificatePem],
            runtimeLeaf,
            workerSpiffe,
            [ca.CaCertificatePem],
            workerLeaf,
            runtimeSpiffe,
            verifyEarlyTokenProxy: true,
            timeout.Token);
    }

    [Fact]
    public async Task PositiveE2E_CaRotationOverlap_RuntimeOnV1AndWorkerOnV2_SucceedOnGrpcAndHttp()
    {
        using CancellationTokenSource timeout = new(TestTimeout);
        using TestRegionalCa caV1 = new("Regional CA v1");
        using TestRegionalCa caV2 = new("Regional CA v2");
        string runtimeSpiffe = TestRegionalCa.BuildSpiffeId(stamp: "waws-prod-ncus-001", siteId: 7777, appName: "rotation-app", gen: 0, role: "runtime");
        string workerSpiffe = TestRegionalCa.BuildSpiffeId(stamp: "waws-prod-ncus-001", siteId: 7777, appName: "rotation-app", gen: 0, role: "worker");

        // Runtime leaf signed by CA_v1, WorkerProxy leaf signed by CA_v2, both trust [CA_v1, CA_v2].
        TestLeafKeyPair runtimeLeafV1 = caV1.CreateRuntimeLeaf(runtimeSpiffe);
        TestLeafKeyPair workerLeafV2 = caV2.CreateWorkerLeaf(workerSpiffe);
        string[] overlapBundle = [caV1.CaCertificatePem, caV2.CaCertificatePem];

        await AssertPositiveEndToEndAsync(
            overlapBundle,
            runtimeLeafV1,
            workerSpiffe,
            overlapBundle,
            workerLeafV2,
            runtimeSpiffe,
            verifyEarlyTokenProxy: false,
            timeout.Token);
    }

    [Theory]
    [InlineData("untrustedCa_runtime")]
    [InlineData("untrustedCa_worker")]
    [InlineData("selfSigned_runtime")]
    [InlineData("selfSigned_worker")]
    [InlineData("expired_runtime")]
    [InlineData("expired_worker")]
    [InlineData("notYetValid_runtime")]
    [InlineData("notYetValid_worker")]
    [InlineData("crossSiteId")]
    [InlineData("sameSiteId_differentAppName")]
    [InlineData("crossStamp")]
    [InlineData("revokedGeneration")]
    [InlineData("multipleUriSans_runtime")]
    [InlineData("multipleUriSans_worker")]
    [InlineData("roleConfusion_serverAuthAsClient")]
    [InlineData("roleConfusion_clientAuthAsServer")]
    [InlineData("noEku_runtime")]
    [InlineData("noEku_worker")]
    [InlineData("caAsLeaf_runtime")]
    [InlineData("caAsLeaf_worker")]
    public async Task NegativeFailClosed_InvalidPeerCertificatesRejectedOnBothGrpc50053AndHttp28080(string scenario)
    {
        using CancellationTokenSource timeout = new(TestTimeout);
        using TestRegionalCa trustedCa = new("Trusted Regional CA");
        using TestRegionalCa rogueCa = new("Rogue Untrusted CA");

        string runtimeSpiffe = TestRegionalCa.BuildSpiffeId(stamp: "stamp-a", siteId: 100, appName: "my-app", gen: 0, role: "runtime");
        string workerSpiffe = TestRegionalCa.BuildSpiffeId(stamp: "stamp-a", siteId: 100, appName: "my-app", gen: 0, role: "worker");

        TestLeafKeyPair runtimeLeaf = trustedCa.CreateRuntimeLeaf(runtimeSpiffe);
        TestLeafKeyPair workerLeaf = trustedCa.CreateWorkerLeaf(workerSpiffe);
        string expectedWorkerSpiffe = workerSpiffe;
        string expectedRuntimeSpiffe = runtimeSpiffe;
        DateTimeOffset now = DateTimeOffset.UtcNow;

        switch (scenario)
        {
            case "untrustedCa_runtime":
                runtimeLeaf = rogueCa.CreateRuntimeLeaf(runtimeSpiffe);
                break;
            case "untrustedCa_worker":
                workerLeaf = rogueCa.CreateWorkerLeaf(workerSpiffe);
                break;
            case "selfSigned_runtime":
                runtimeLeaf = trustedCa.CreateLeaf(spiffeIds: [runtimeSpiffe], ekus: [TestRegionalCa.ClientAuthOid], selfSigned: true);
                break;
            case "selfSigned_worker":
                workerLeaf = trustedCa.CreateLeaf(spiffeIds: [workerSpiffe], ekus: [TestRegionalCa.ServerAuthOid], selfSigned: true);
                break;
            case "expired_runtime":
                runtimeLeaf = trustedCa.CreateRuntimeLeaf(runtimeSpiffe, notBefore: now.AddDays(-2), notAfter: now.AddMinutes(-1));
                break;
            case "expired_worker":
                workerLeaf = trustedCa.CreateWorkerLeaf(workerSpiffe, notBefore: now.AddDays(-2), notAfter: now.AddMinutes(-1));
                break;
            case "notYetValid_runtime":
                runtimeLeaf = trustedCa.CreateRuntimeLeaf(runtimeSpiffe, notBefore: now.AddHours(1), notAfter: now.AddDays(2));
                break;
            case "notYetValid_worker":
                workerLeaf = trustedCa.CreateWorkerLeaf(workerSpiffe, notBefore: now.AddHours(1), notAfter: now.AddDays(2));
                break;
            case "crossSiteId":
                runtimeLeaf = trustedCa.CreateRuntimeLeaf(
                    TestRegionalCa.BuildSpiffeId(stamp: "stamp-a", siteId: 200, appName: "my-app", gen: 0, role: "runtime"));
                break;
            case "sameSiteId_differentAppName":
                runtimeLeaf = trustedCa.CreateRuntimeLeaf(
                    TestRegionalCa.BuildSpiffeId(stamp: "stamp-a", siteId: 100, appName: "my-app__staging", gen: 0, role: "runtime"));
                break;
            case "crossStamp":
                runtimeLeaf = trustedCa.CreateRuntimeLeaf(
                    TestRegionalCa.BuildSpiffeId(stamp: "stamp-b", siteId: 100, appName: "my-app", gen: 0, role: "runtime"));
                break;
            case "revokedGeneration":
                runtimeLeaf = trustedCa.CreateRuntimeLeaf(
                    TestRegionalCa.BuildSpiffeId(stamp: "stamp-a", siteId: 100, appName: "my-app", gen: 0, role: "runtime"));
                expectedRuntimeSpiffe = TestRegionalCa.BuildSpiffeId(stamp: "stamp-a", siteId: 100, appName: "my-app", gen: 1, role: "runtime");
                break;
            case "multipleUriSans_runtime":
                runtimeLeaf = trustedCa.CreateLeaf(
                    spiffeIds: [runtimeSpiffe, TestRegionalCa.BuildSpiffeId(stamp: "stamp-a", siteId: 999, appName: "other", gen: 0, role: "runtime")],
                    ekus: [TestRegionalCa.ClientAuthOid]);
                break;
            case "multipleUriSans_worker":
                workerLeaf = trustedCa.CreateLeaf(
                    spiffeIds: [workerSpiffe, TestRegionalCa.BuildSpiffeId(stamp: "stamp-a", siteId: 999, appName: "other", gen: 0, role: "worker")],
                    ekus: [TestRegionalCa.ServerAuthOid]);
                break;
            case "roleConfusion_serverAuthAsClient":
                runtimeLeaf = trustedCa.CreateLeaf(spiffeIds: [runtimeSpiffe], ekus: [TestRegionalCa.ServerAuthOid]);
                break;
            case "roleConfusion_clientAuthAsServer":
                workerLeaf = trustedCa.CreateLeaf(spiffeIds: [workerSpiffe], ekus: [TestRegionalCa.ClientAuthOid]);
                break;
            case "noEku_runtime":
                runtimeLeaf = trustedCa.CreateLeaf(spiffeIds: [runtimeSpiffe], ekus: []);
                break;
            case "noEku_worker":
                workerLeaf = trustedCa.CreateLeaf(spiffeIds: [workerSpiffe], ekus: []);
                break;
            case "caAsLeaf_runtime":
                runtimeLeaf = trustedCa.CreateLeaf(spiffeIds: [runtimeSpiffe], ekus: [TestRegionalCa.ClientAuthOid], isCa: true);
                break;
            case "caAsLeaf_worker":
                workerLeaf = trustedCa.CreateLeaf(spiffeIds: [workerSpiffe], ekus: [TestRegionalCa.ServerAuthOid], isCa: true);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario));
        }

        int forwardedHttpCount = 0;
        await using WebApplication customerHttpWorker = await StartLoopbackHttpWorkerAsync(context =>
        {
            Interlocked.Increment(ref forwardedHttpCount);
            context.Response.StatusCode = StatusCodes.Status200OK;
            return Task.CompletedTask;
        }, timeout.Token);

        await using WebApplication proxy = ProxyApplication.Build(
        [
            "--WEBSITE_POD_NAME", "worker-negative-test",
            "--CONTAINER_ENCRYPTION_KEY", ManagementTokenTestData.Key,
            "--WorkerProxy:ManagementPort", "0",
            "--WorkerProxy:RuntimeGrpcPort", "0",
            "--WorkerProxy:WorkerGrpcPort", "0",
            "--WorkerProxy:HttpPort", "0",
            "--WorkerProxy:WorkerHttpEndpoint", GetLoopbackAddress(customerHttpWorker).AbsoluteUri,
            "--Logging:LogLevel:Default", "Warning",
        ]);
        await proxy.StartAsync(timeout.Token);
        ProxyEndpoints endpoints = proxy.Services.GetRequiredService<ProxyEndpoints>();

        using HttpClient management = new() { BaseAddress = Loopback(endpoints.GetManagementAddress()) };
        management.DefaultRequestHeaders.Add(ManagementTokenTestData.HeaderName, ManagementTokenTestData.Create("worker-negative-test"));
        using HttpResponseMessage assignResponse = await HttpClientJsonExtensions.PutAsJsonAsync(management, "/admin/worker/assignment", new
        {
            startupMode = "Preconfigured",
            functionAppName = "my-app",
            functionGroupName = "http",
            isAlwaysReady = false,
            environment = new Dictionary<string, string>(),
            functionAppDirectory = string.Empty,
            httpProxyEndpoint = Loopback(endpoints.GetHttpAddress()).Authority,
            mtls = new
            {
                leafCertificatePem = workerLeaf.CertificatePem,
                leafPrivateKeyPem = workerLeaf.PrivateKeyPem,
                caTrustBundlePem = new[] { trustedCa.CaCertificatePem },
                expectedPeerSpiffeId = expectedRuntimeSpiffe,
            },
        }, timeout.Token);
        Assert.Equal(HttpStatusCode.Created, assignResponse.StatusCode);

        await using ServiceProvider runtimeServices = CreateRuntimeServices();
        ClientInstanceManager.LoadMtlsCredentials(runtimeServices, new WorkerMtlsContext
        {
            LeafCertificatePem = runtimeLeaf.CertificatePem,
            LeafPrivateKeyPem = runtimeLeaf.PrivateKeyPem,
            CaTrustBundlePem = [trustedCa.CaCertificatePem],
            ExpectedPeerSpiffeId = expectedWorkerSpiffe,
        });

        // 1. :50053 gRPC must fail closed.
        IWorkerChannelRegistry registry = runtimeServices.GetRequiredService<IWorkerChannelRegistry>();
        Uri grpcEndpoint = Loopback(endpoints.GetRelayAddress(ProxySide.Runtime));
        await Assert.ThrowsAnyAsync<Exception>(() => registry.LinkAsync("worker-negative", grpcEndpoint, null, timeout.Token));
        Assert.Empty(registry.GetInitializedChannels());

        // 2. :28080 HTTP forwarding must fail closed without reaching the customer HTTP worker.
        IHttpProxyService httpProxy = runtimeServices.GetRequiredService<IHttpProxyService>();
        Uri httpEndpoint = Loopback(endpoints.GetHttpAddress());
        ScriptInvocationContext invocation = CreateHttpInvocationContext("/api/negative");
        httpProxy.StartForwarding(invocation, httpEndpoint);
        await Assert.ThrowsAnyAsync<Exception>(() => httpProxy.EnsureSuccessfulForwardingAsync(invocation));
        Assert.Equal(0, Volatile.Read(ref forwardedHttpCount));
    }

    [Fact]
    public async Task NegativeFailClosed_PlaintextAndMissingClientCertRejectedOnBoth50053And28080()
    {
        using CancellationTokenSource timeout = new(TestTimeout);
        TestMtlsPair pair = TestRegionalCa.DefaultPair;
        int forwardedHttpCount = 0;
        await using WebApplication customerHttpWorker = await StartLoopbackHttpWorkerAsync(context =>
        {
            Interlocked.Increment(ref forwardedHttpCount);
            context.Response.StatusCode = StatusCodes.Status200OK;
            return Task.CompletedTask;
        }, timeout.Token);

        await using WebApplication proxy = ProxyApplication.Build(
        [
            "--WEBSITE_POD_NAME", "worker-plain-nocert-test",
            "--CONTAINER_ENCRYPTION_KEY", ManagementTokenTestData.Key,
            "--WorkerProxy:ManagementPort", "0",
            "--WorkerProxy:RuntimeGrpcPort", "0",
            "--WorkerProxy:WorkerGrpcPort", "0",
            "--WorkerProxy:HttpPort", "0",
            "--WorkerProxy:WorkerHttpEndpoint", GetLoopbackAddress(customerHttpWorker).AbsoluteUri,
            "--Logging:LogLevel:Default", "Warning",
        ]);
        await proxy.StartAsync(timeout.Token);
        ProxyEndpoints endpoints = proxy.Services.GetRequiredService<ProxyEndpoints>();
        Uri httpsGrpcEndpoint = Loopback(endpoints.GetRelayAddress(ProxySide.Runtime));
        Uri httpsHttpEndpoint = Loopback(endpoints.GetHttpAddress());

        // 1. Unassigned WorkerProxy rejects TLS on both :50053 and :28080.
        await using ServiceProvider runtimeServices = CreateRuntimeServices();
        LoadDefaultRuntimeMtls(runtimeServices);

        IWorkerChannelRegistry registry = runtimeServices.GetRequiredService<IWorkerChannelRegistry>();
        IHttpProxyService httpProxy = runtimeServices.GetRequiredService<IHttpProxyService>();

        await Assert.ThrowsAnyAsync<Exception>(() => registry.LinkAsync("w-unassigned", httpsGrpcEndpoint, null, timeout.Token));
        ScriptInvocationContext unassignedInvocation = CreateHttpInvocationContext("/api/unassigned");
        httpProxy.StartForwarding(unassignedInvocation, httpsHttpEndpoint);
        await Assert.ThrowsAnyAsync<Exception>(() => httpProxy.EnsureSuccessfulForwardingAsync(unassignedInvocation));

        // Now assign WorkerProxy.
        using HttpClient management = new() { BaseAddress = Loopback(endpoints.GetManagementAddress()) };
        management.DefaultRequestHeaders.Add(ManagementTokenTestData.HeaderName, ManagementTokenTestData.Create("worker-plain-nocert-test"));
        using HttpResponseMessage assigned = await HttpClientJsonExtensions.PutAsJsonAsync(management, "/admin/worker/assignment", new
        {
            startupMode = "Preconfigured",
            functionAppName = "test-app",
            functionGroupName = "http",
            isAlwaysReady = false,
            environment = new Dictionary<string, string>(),
            functionAppDirectory = string.Empty,
            httpProxyEndpoint = httpsHttpEndpoint.Authority,
            mtls = new
            {
                leafCertificatePem = pair.WorkerLeaf.CertificatePem,
                leafPrivateKeyPem = pair.WorkerLeaf.PrivateKeyPem,
                caTrustBundlePem = new[] { pair.CaCertificatePem },
                expectedPeerSpiffeId = pair.RuntimeSpiffeId,
            },
        }, timeout.Token);
        Assert.Equal(HttpStatusCode.Created, assigned.StatusCode);

        // 2. Plaintext http:// is rejected by both Runtime and WorkerProxy on :50053 and :28080.
        Uri plaintextGrpc = new UriBuilder(httpsGrpcEndpoint) { Scheme = Uri.UriSchemeHttp }.Uri;
        Uri plaintextHttp = new UriBuilder(httpsHttpEndpoint) { Scheme = Uri.UriSchemeHttp }.Uri;
        await Assert.ThrowsAsync<ArgumentException>(() => registry.LinkAsync("w-plain", plaintextGrpc, null, timeout.Token));

        ScriptInvocationContext plaintextInvocation = CreateHttpInvocationContext("/api/plaintext");
        httpProxy.StartForwarding(plaintextInvocation, plaintextHttp);
        await Assert.ThrowsAnyAsync<Exception>(() => httpProxy.EnsureSuccessfulForwardingAsync(plaintextInvocation));

        using HttpClient rawPlainClient = new();
        await Assert.ThrowsAsync<HttpRequestException>(() => rawPlainClient.GetAsync(new Uri(plaintextHttp, "/api/plain"), timeout.Token));
        using HttpRequestMessage rawPlainGrpc = new(HttpMethod.Post, new Uri(plaintextGrpc, "/AzureFunctionsRpcMessages.FunctionRpc/EventStream"))
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        await Assert.ThrowsAsync<HttpRequestException>(() => rawPlainClient.SendAsync(rawPlainGrpc, timeout.Token));

        // 3. Missing client certificate (TLS client trusting server cert without presenting client cert) fails on :50053 and :28080.
        using SocketsHttpHandler noClientCertHttpHandler = new()
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls13,
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
            },
        };
        using HttpClient noClientCertHttp = new(noClientCertHttpHandler, disposeHandler: false);
        await Assert.ThrowsAsync<HttpRequestException>(() => noClientCertHttp.GetAsync(new Uri(httpsHttpEndpoint, "/api/nocert"), timeout.Token));

        using SocketsHttpHandler noClientCertGrpcHandler = new()
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls13,
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
            },
        };
        using GrpcChannel noClientCertChannel = GrpcChannel.ForAddress(
            httpsGrpcEndpoint,
            new GrpcChannelOptions { HttpHandler = noClientCertGrpcHandler, DisposeHttpClient = false });
        using var noCertStream = new FunctionRpc.FunctionRpcClient(noClientCertChannel).EventStream(cancellationToken: timeout.Token);
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await noCertStream.RequestStream.WriteAsync(new StreamingMessage { RequestId = "no-cert" }, timeout.Token);
            await noCertStream.ResponseStream.MoveNext(timeout.Token);
        });

        Assert.Equal(0, Volatile.Read(ref forwardedHttpCount));
    }

    [Fact]
    public async Task Specialization_SplitModeValidatesAndLoadsWorkerMtlsWithoutLeakingToEnvironmentOrLogs_WhileNonSplitPreservesLegacy()
    {
        using CancellationTokenSource timeout = new(TestTimeout);
        TestMtlsPair pair = TestRegionalCa.DefaultPair;
        string privateKeyFragment = pair.RuntimeLeaf.PrivateKeyPem.Split('\n', StringSplitOptions.RemoveEmptyEntries)[1];

        // Split-compute mode via ClientInstanceManager + InstanceController.
        RecordingLoggerProvider loggerProvider = new();
        using LoggerFactory loggerFactory = new([loggerProvider]);
        InMemoryEnvironment splitEnv = new();
        splitEnv.SetEnvironmentVariable(EnvironmentSettingNames.AzureWebsitePlaceholderMode, "1");
        splitEnv.SetEnvironmentVariable(EnvironmentSettingNames.ContainerEncryptionKey, Convert.ToBase64String(new byte[32]));
        ScriptWebHostEnvironment webHostEnv = new(splitEnv);
        ServiceCollection runtimeServices = new();
        runtimeServices.AddLogging();
        runtimeServices.AddRpcClientServices();
        await using ServiceProvider provider = runtimeServices.BuildServiceProvider();
        ClientInstanceManager splitInstanceManager = ActivatorUtilities.CreateInstance<ClientInstanceManager>(
            provider,
            CreateHttpClientFactory(),
            webHostEnv,
            splitEnv,
            loggerFactory.CreateLogger<ClientInstanceManager>(),
            Mock.Of<IMetricsLogger>(),
            Mock.Of<IMeshServiceClient>());
        StartupContextProvider startupContextProvider = new(splitEnv, loggerFactory.CreateLogger<StartupContextProvider>());
        InstanceController controller = CreatePlatformAuthorizedInstanceController(
            splitEnv, splitInstanceManager, loggerFactory, startupContextProvider);

        // 1. Missing workerMtls in split mode returns 400 and stays in standby.
        IActionResult missingResult = await controller.Assign(new HostAssignmentRequest
        {
            AssignmentContext = new HostAssignmentContext
            {
                SiteId = 1,
                SiteName = "split-app",
                Environment = new Dictionary<string, string> { ["CUSTOM_SETTING"] = "1" },
            },
        });
        ObjectResult missingBadRequest = Assert.IsType<ObjectResult>(missingResult);
        Assert.Equal(StatusCodes.Status400BadRequest, missingBadRequest.StatusCode);
        Assert.True(webHostEnv.InStandbyMode);

        // 2. Malformed workerMtls (blank, unparseable PEM, mismatched key, invalid CA) returns 400 without echoing key material.
        string workerPrivateKeyFragment = pair.WorkerLeaf.PrivateKeyPem.Split('\n', StringSplitOptions.RemoveEmptyEntries)[1];
        WorkerMtlsContext[] malformedContexts =
        [
            new()
            {
                LeafCertificatePem = "   ",
                LeafPrivateKeyPem = pair.RuntimeLeaf.PrivateKeyPem,
                CaTrustBundlePem = [pair.CaCertificatePem],
                ExpectedPeerSpiffeId = pair.WorkerSpiffeId,
            },
            new()
            {
                LeafCertificatePem = "invalid-pem",
                LeafPrivateKeyPem = pair.RuntimeLeaf.PrivateKeyPem,
                CaTrustBundlePem = [pair.CaCertificatePem],
                ExpectedPeerSpiffeId = pair.WorkerSpiffeId,
            },
            new()
            {
                LeafCertificatePem = pair.RuntimeLeaf.CertificatePem,
                LeafPrivateKeyPem = pair.WorkerLeaf.PrivateKeyPem,
                CaTrustBundlePem = [pair.CaCertificatePem],
                ExpectedPeerSpiffeId = pair.WorkerSpiffeId,
            },
            new()
            {
                LeafCertificatePem = pair.RuntimeLeaf.CertificatePem,
                LeafPrivateKeyPem = pair.RuntimeLeaf.PrivateKeyPem,
                CaTrustBundlePem = ["not-a-ca"],
                ExpectedPeerSpiffeId = pair.WorkerSpiffeId,
            },
        ];
        foreach (WorkerMtlsContext malformedMtls in malformedContexts)
        {
            IActionResult malformedResult = await controller.Assign(new HostAssignmentRequest
            {
                AssignmentContext = new HostAssignmentContext
                {
                    SiteId = 1,
                    SiteName = "split-app",
                    Environment = new Dictionary<string, string>(),
                    WorkerMtls = malformedMtls,
                },
            });
            ObjectResult malformedBadRequest = Assert.IsType<ObjectResult>(malformedResult);
            Assert.Equal(StatusCodes.Status400BadRequest, malformedBadRequest.StatusCode);
            string errorBody = malformedBadRequest.Value?.ToString() ?? string.Empty;
            Assert.DoesNotContain(privateKeyFragment, errorBody, StringComparison.Ordinal);
            Assert.DoesNotContain(workerPrivateKeyFragment, errorBody, StringComparison.Ordinal);
            Assert.DoesNotContain("PRIVATE KEY", errorBody, StringComparison.Ordinal);
            Assert.True(webHostEnv.InStandbyMode);
        }

        // 3. Warmup request skips workerMtls validation and stays in standby.
        IActionResult warmupResult = await controller.Assign(new HostAssignmentRequest
        {
            AssignmentContext = new HostAssignmentContext
            {
                SiteId = 0,
                SiteName = string.Empty,
                Environment = new Dictionary<string, string>(),
                IsWarmupRequest = true,
            },
        });
        Assert.IsType<AcceptedResult>(warmupResult);
        Assert.True(webHostEnv.InStandbyMode);

        // 4. Valid encrypted workerMtls succeeds (202), loads credentials asynchronously, and never leaks into Environment or logs.
        HostAssignmentContext validContext = new()
        {
            SiteId = 42,
            SiteName = "split-app",
            Environment = new Dictionary<string, string> { ["APP_SETTING"] = "hello" },
            WorkerMtls = new WorkerMtlsContext
            {
                LeafCertificatePem = pair.RuntimeLeaf.CertificatePem,
                LeafPrivateKeyPem = pair.RuntimeLeaf.PrivateKeyPem,
                CaTrustBundlePem = [pair.CaCertificatePem],
                ExpectedPeerSpiffeId = pair.WorkerSpiffeId,
            },
        };
        byte[] encryptionKey = Convert.FromBase64String(splitEnv.GetEnvironmentVariable(EnvironmentSettingNames.ContainerEncryptionKey)!);
        string encrypted = EncryptAssignmentContext(JsonConvert.SerializeObject(validContext), encryptionKey);
        IActionResult validResult = await controller.Assign(new HostAssignmentRequest { EncryptedContext = encrypted });
        Assert.IsType<AcceptedResult>(validResult);

        while (webHostEnv.InStandbyMode)
        {
            await Task.Delay(10, timeout.Token);
        }

        Assert.Equal("hello", splitEnv.GetEnvironmentVariable("APP_SETTING"));
        Assert.DoesNotContain(splitEnv.AllVariables, pair =>
            pair.Key.Contains("mtls", StringComparison.OrdinalIgnoreCase)
            || (pair.Value?.Contains("PRIVATE KEY", StringComparison.Ordinal) ?? false)
            || (pair.Value?.Contains(privateKeyFragment, StringComparison.Ordinal) ?? false));
        Assert.DoesNotContain(loggerProvider.Messages, message =>
            message.Contains("PRIVATE KEY", StringComparison.Ordinal)
            || message.Contains(privateKeyFragment, StringComparison.Ordinal));
        Assert.DoesNotContain("PRIVATE KEY", validContext.WorkerMtls.ToString(), StringComparison.Ordinal);

        // 5. Non-split standard LegionInstanceManager accepts specialization without workerMtls (cv2 behavior preserved).
        InMemoryEnvironment nonSplitEnv = new();
        nonSplitEnv.SetEnvironmentVariable(EnvironmentSettingNames.AzureWebsitePlaceholderMode, "1");
        ScriptWebHostEnvironment nonSplitWebHostEnv = new(nonSplitEnv);
        LegionInstanceManager standardManager = new(
            CreateHttpClientFactory(),
            nonSplitWebHostEnv,
            nonSplitEnv,
            loggerFactory.CreateLogger<LegionInstanceManager>(),
            Mock.Of<IMetricsLogger>(),
            Mock.Of<IMeshServiceClient>());
        InstanceController nonSplitController = CreatePlatformAuthorizedInstanceController(
            nonSplitEnv,
            standardManager,
            loggerFactory,
            new StartupContextProvider(nonSplitEnv, loggerFactory.CreateLogger<StartupContextProvider>()));

        IActionResult nonSplitResult = await nonSplitController.Assign(new HostAssignmentRequest
        {
            AssignmentContext = new HostAssignmentContext
            {
                SiteId = 99,
                SiteName = "cv2-app",
                Environment = new Dictionary<string, string> { ["CV2_SETTING"] = "1" },
            },
        });
        Assert.IsType<AcceptedResult>(nonSplitResult);
        while (nonSplitWebHostEnv.InStandbyMode)
        {
            await Task.Delay(10, timeout.Token);
        }

        Assert.Equal("1", nonSplitEnv.GetEnvironmentVariable("CV2_SETTING"));
    }

    [Fact]
    public async Task Specialization_StartContextWithInvalidWorkerMtls_FaultsReadinessSoLinkFailsFastWith503()
    {
        using CancellationTokenSource timeout = new(TestTimeout);
        RecordingLoggerProvider loggerProvider = new();
        using LoggerFactory loggerFactory = new([loggerProvider]);
        InMemoryEnvironment splitEnv = new();
        splitEnv.SetEnvironmentVariable(EnvironmentSettingNames.AzureWebsitePlaceholderMode, "1");
        ScriptWebHostEnvironment webHostEnv = new(splitEnv);
        await using ServiceProvider provider = CreateRuntimeServices();
        ClientInstanceManager splitInstanceManager = ActivatorUtilities.CreateInstance<ClientInstanceManager>(
            provider,
            CreateHttpClientFactory(),
            webHostEnv,
            splitEnv,
            loggerFactory.CreateLogger<ClientInstanceManager>(),
            Mock.Of<IMetricsLogger>(),
            Mock.Of<IMeshServiceClient>());

        // Start-context path calls AssignInstanceAsync directly (skipping ValidateContext).
        bool started = splitInstanceManager.StartAssignment(new HostAssignmentContext
        {
            SiteId = 7,
            SiteName = "split-fault-app",
            Environment = new Dictionary<string, string>(),
            WorkerMtls = null,
        });
        Assert.True(started);

        // LinkWorker must fail fast with 503 WorkerUnavailable instead of waiting for LinkTimeout (30s).
        IWorkerChannelRegistry registry = provider.GetRequiredService<IWorkerChannelRegistry>();
        WorkerLinkController linkController = new(NullLogger<WorkerLinkController>.Instance, registry);
        IActionResult linkResult = await linkController.LinkWorker(
            "worker-fault-fast",
            new WorkerLinkRequest
            {
                WorkerGrpcEndpoint = "100.86.1.2:50053",
                RuntimeIdentity = new("ns", "runtime-pod", new("split-fault-app", 7, "stamp-a")),
            },
            timeout.Token).WaitAsync(TimeSpan.FromSeconds(5));

        ObjectResult unavailable = Assert.IsType<ObjectResult>(linkResult);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, unavailable.StatusCode);
        WorkerLinkErrorResponse envelope = Assert.IsType<WorkerLinkErrorResponse>(unavailable.Value);
        Assert.Equal("WorkerUnavailable", envelope.Error.Code);
    }

    internal static void LoadDefaultRuntimeMtls(IServiceProvider services)
    {
        TestMtlsPair pair = TestRegionalCa.DefaultPair;
        ClientInstanceManager.LoadMtlsCredentials(services, new WorkerMtlsContext
        {
            LeafCertificatePem = pair.RuntimeLeaf.CertificatePem,
            LeafPrivateKeyPem = pair.RuntimeLeaf.PrivateKeyPem,
            CaTrustBundlePem = [pair.CaCertificatePem],
            ExpectedPeerSpiffeId = pair.WorkerSpiffeId,
        });
    }

    [Fact]
    public void BinaryAndContractHygiene_NoLegacyTokensOrLinkSecretFields()
    {
        // WorkerLinkRequest carries only routing and attribution metadata.
        string[] linkProperties = [.. typeof(WorkerLinkRequest).GetProperties().Select(property => property.Name).Order(StringComparer.Ordinal)];
        Assert.Equal([nameof(WorkerLinkRequest.RuntimeIdentity), nameof(WorkerLinkRequest.WorkerGrpcEndpoint)], linkProperties);

        // Built compute assemblies must not contain legacy symmetric auth literals.
        string[] assemblyPaths =
        [
            typeof(ClientWorkerComposition).Assembly.Location,
            typeof(IWorkerChannelRegistry).Assembly.Location,
            typeof(ProxyApplication).Assembly.Location,
        ];

        string[] forbiddenLiterals = ["x-ms-functions-worker-token", "WorkerProxyAppToken"];
        foreach (string path in assemblyPaths)
        {
            byte[] bytes = File.ReadAllBytes(path);
            foreach (string literal in forbiddenLiterals)
            {
                Assert.Equal(-1, bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(literal)));
                Assert.Equal(-1, bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(literal)));
            }
        }
    }

    private static async Task AssertPositiveEndToEndAsync(
        string[] runtimeTrustBundle,
        TestLeafKeyPair runtimeLeaf,
        string expectedWorkerSpiffe,
        string[] workerTrustBundle,
        TestLeafKeyPair workerLeaf,
        string expectedRuntimeSpiffe,
        bool verifyEarlyTokenProxy,
        CancellationToken cancellationToken)
    {
        Dictionary<string, string>? receivedHeaders = null;
        await using WebApplication customerHttpWorker = await StartLoopbackHttpWorkerAsync(async context =>
        {
            receivedHeaders = context.Request.Headers.ToDictionary(
                pair => pair.Key,
                pair => pair.Value.ToString(),
                StringComparer.OrdinalIgnoreCase);
            string body = await new StreamReader(context.Request.Body).ReadToEndAsync(context.RequestAborted);
            context.Response.StatusCode = StatusCodes.Status200OK;
            await context.Response.WriteAsync($"echo:{body}", context.RequestAborted);
        }, cancellationToken);

        List<string> proxyArgs =
        [
            "--WEBSITE_POD_NAME", "worker-mtls-e2e",
            "--CONTAINER_ENCRYPTION_KEY", ManagementTokenTestData.Key,
            "--WorkerProxy:ManagementPort", "0",
            "--WorkerProxy:RuntimeGrpcPort", "0",
            "--WorkerProxy:WorkerGrpcPort", "0",
            "--WorkerProxy:HttpPort", "0",
            "--Logging:LogLevel:Default", "Warning",
        ];
        if (verifyEarlyTokenProxy)
        {
            proxyArgs.AddRange(
            [
                "--WorkerProxy:TokenServiceProxy:Enabled", "true",
                "--WorkerProxy:TokenServiceProxy:Port", "0",
            ]);
        }

        await using WebApplication proxy = ProxyApplication.Build([.. proxyArgs]);
        await proxy.StartAsync(cancellationToken);
        ProxyEndpoints endpoints = proxy.Services.GetRequiredService<ProxyEndpoints>();
        Uri httpsGrpcEndpoint = Loopback(endpoints.GetRelayAddress(ProxySide.Runtime));
        Uri httpsHttpEndpoint = Loopback(endpoints.GetHttpAddress());

        using HttpClient management = new() { BaseAddress = Loopback(endpoints.GetManagementAddress()) };
        management.DefaultRequestHeaders.Add(ManagementTokenTestData.HeaderName, ManagementTokenTestData.Create("worker-mtls-e2e"));
        Dictionary<string, string> workerEnv = verifyEarlyTokenProxy
            ? new Dictionary<string, string> { ["IDENTITY_HEADER"] = LocalTokenSecret }
            : [];
        using HttpResponseMessage assigned = await HttpClientJsonExtensions.PutAsJsonAsync(management, "/admin/worker/assignment", new
        {
            startupMode = "Preconfigured",
            functionAppName = "mtls-e2e-app",
            functionGroupName = "http",
            isAlwaysReady = false,
            environment = workerEnv,
            functionAppDirectory = string.Empty,
            maxHttpConcurrency = 16,
            httpProxyEndpoint = httpsHttpEndpoint.Authority,
            mtls = new
            {
                leafCertificatePem = workerLeaf.CertificatePem,
                leafPrivateKeyPem = workerLeaf.PrivateKeyPem,
                caTrustBundlePem = workerTrustBundle,
                expectedPeerSpiffeId = expectedRuntimeSpiffe,
            },
        }, cancellationToken);
        Assert.Equal(HttpStatusCode.Created, assigned.StatusCode);

        await using ServiceProvider runtimeServices = CreateRuntimeServices(enableTokenServiceProxy: verifyEarlyTokenProxy);
        ClientInstanceManager.LoadMtlsCredentials(runtimeServices, new WorkerMtlsContext
        {
            LeafCertificatePem = runtimeLeaf.CertificatePem,
            LeafPrivateKeyPem = runtimeLeaf.PrivateKeyPem,
            CaTrustBundlePem = [.. runtimeTrustBundle],
            ExpectedPeerSpiffeId = expectedWorkerSpiffe,
        });

        IWorkerChannelRegistry registry = runtimeServices.GetRequiredService<IWorkerChannelRegistry>();
        Task<WorkerLinkResult> linkTask = registry.LinkAsync("worker-mtls-e2e", httpsGrpcEndpoint, null, cancellationToken);

        // Verify early TokenServiceProxy request over mTLS :50053 BEFORE customer worker StartStream.
        if (verifyEarlyTokenProxy)
        {
            using HttpClient localMsi = new() { BaseAddress = endpoints.GetTokenServiceProxyAddress() };
            using HttpRequestMessage msiRequest = new(HttpMethod.Get, "/msi/token?api-version=2019-08-01&resource=https://vault.azure.net");
            msiRequest.Headers.Add(TokenServiceProxyProtocol.IdentityHeader, LocalTokenSecret);
            using HttpResponseMessage msiResponse = await localMsi.SendAsync(msiRequest, cancellationToken);
            Assert.Equal(HttpStatusCode.OK, msiResponse.StatusCode);
            Assert.Equal("early-mtls-token", await msiResponse.Content.ReadAsStringAsync(cancellationToken));
        }

        // Attach loopback customer worker on 127.0.0.1:50054 and complete WorkerInit with HttpUri.
        using GrpcChannel workerGrpcChannel = GrpcChannel.ForAddress(Loopback(endpoints.GetRelayAddress(ProxySide.Worker)));
        using var workerStream = new FunctionRpc.FunctionRpcClient(workerGrpcChannel).EventStream(cancellationToken: cancellationToken);
        await workerStream.RequestStream.WriteAsync(new StreamingMessage { StartStream = new() { WorkerId = "worker-mtls-e2e" } }, cancellationToken);
        Assert.True(await workerStream.ResponseStream.MoveNext(cancellationToken));
        Assert.NotNull(workerStream.ResponseStream.Current.WorkerInitRequest);
        WorkerInitResponse initResponse = new() { Result = new() { Status = StatusResult.Types.Status.Success } };
        initResponse.Capabilities.Add(RpcWorkerConstants.HttpUri, GetLoopbackAddress(customerHttpWorker).AbsoluteUri);
        await workerStream.RequestStream.WriteAsync(new StreamingMessage
        {
            RequestId = workerStream.ResponseStream.Current.RequestId,
            WorkerInitResponse = initResponse,
        }, cancellationToken);

        WorkerLinkResult linked = await linkTask.WaitAsync(cancellationToken);
        Assert.True(linked.IsNewLink);
        await registry.WaitForFirstInitializedAsync(cancellationToken);
        Assert.Single(registry.GetInitializedChannels());

        // Forward HTTP invocation over mTLS :28080 through Runtime's real IHttpProxyService (DefaultHttpProxyService + MtlsHttpProxyHandler).
        IHttpProxyService httpProxy = runtimeServices.GetRequiredService<IHttpProxyService>();
        using MemoryStream responseStream = new();
        ScriptInvocationContext invocation = CreateHttpInvocationContext("/api/hello", "hello-mtls", responseStream, siteToken: "must-be-stripped");
        httpProxy.StartForwarding(invocation, httpsHttpEndpoint);
        await httpProxy.EnsureSuccessfulForwardingAsync(invocation);

        Assert.Equal("echo:hello-mtls", Encoding.UTF8.GetString(responseStream.ToArray()));
        Assert.NotNull(receivedHeaders);
        Assert.False(receivedHeaders!.ContainsKey("x-ms-site-token"));
    }

    private static string EncryptAssignmentContext(string plaintext, byte[] key)
    {
        using System.Security.Cryptography.Aes aes = System.Security.Cryptography.Aes.Create();
        aes.Key = key;
        byte[] cipherText = aes.EncryptCbc(Encoding.UTF8.GetBytes(plaintext), aes.IV);

        return $"{Convert.ToBase64String(aes.IV)}.{Convert.ToBase64String(cipherText)}";
    }

    private static ServiceProvider CreateRuntimeServices(bool enableTokenServiceProxy = false)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MSI_ENDPOINT"] = "http://token.test/MSI/token",
                ["MSI_SECRET"] = HostTokenSecret,
            })
            .Build();
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton(configuration);
        services.AddRpcClientServices();

        Mock<IOptionsMonitor<ScriptApplicationHostOptions>> applicationOptions = new();
        applicationOptions.SetupGet(options => options.CurrentValue)
            .Returns(new ScriptApplicationHostOptions { ScriptPath = AppContext.BaseDirectory });
        services.AddSingleton(applicationOptions.Object);

        Mock<IScriptWebHostEnvironment> webHostEnv = new();
        webHostEnv.SetupGet(value => value.DelayCompletionTask).Returns(Task.CompletedTask);
        services.AddSingleton(webHostEnv.Object);

        if (enableTokenServiceProxy)
        {
            services.Configure<TokenServiceProxyOptions>(static options => options.Enabled = true);
            Mock<IHttpClientFactory> tokenClients = new();
            tokenClients.Setup(factory => factory.CreateClient(HostTokenServiceForwarder.ClientName))
                .Returns(new HttpClient(new InlineHttpHandler((request, _) =>
                {
                    Assert.Equal(HostTokenSecret, Assert.Single(request.Headers.GetValues(TokenServiceProxyProtocol.IdentityHeader)));
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("early-mtls-token", Encoding.UTF8, "text/plain"),
                    });
                })));
            services.AddSingleton<ITokenServiceProxyRequestHandler>(new HostTokenServiceForwarder(
                configuration,
                tokenClients.Object,
                applicationOptions.Object,
                webHostEnv.Object,
                NullLogger<HostTokenServiceForwarder>.Instance));
        }

        Mock<IScriptHostManager> hostManager = new();
        hostManager.As<IServiceProvider>().Setup(provider => provider.GetService(typeof(IOptions<ScriptJobHostOptions>)))
            .Returns(Options.Create(new ScriptJobHostOptions { RootScriptPath = AppContext.BaseDirectory }));
        services.AddSingleton(hostManager.Object);
        services.AddSingleton<IScriptEventManager>(new ScriptEventManager());
        services.AddSingleton(Mock.Of<IEnvironment>());
        services.AddSingleton(Mock.Of<ISharedMemoryManager>());
        services.AddSingleton(Options.Create(new WorkerConcurrencyOptions()));
        services.AddSingleton(Options.Create(new FunctionsHostingConfigOptions()));
        services.AddSingleton(Mock.Of<IMetricsLogger>());
        Mock<IAppCapabilitiesStore> capabilities = new();
        capabilities.Setup(store => store.TrySetAll(It.IsAny<IEnumerable<KeyValuePair<string, string>>>())).Returns(true);
        services.AddSingleton(capabilities.Object);

        return services.BuildServiceProvider();
    }

    private static ScriptInvocationContext CreateHttpInvocationContext(
        string path,
        string body = "",
        MemoryStream? responseStream = null,
        string? siteToken = null)
    {
        DefaultHttpContext httpContext = new();
        httpContext.Request.Method = string.IsNullOrEmpty(body) ? HttpMethods.Get : HttpMethods.Post;
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("runtime.test");
        httpContext.Request.Path = path;
        byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
        httpContext.Request.Body = new MemoryStream(bodyBytes);
        if (bodyBytes.Length > 0)
        {
            httpContext.Request.ContentLength = bodyBytes.Length;
            httpContext.Request.ContentType = "text/plain";
        }
        if (siteToken is not null)
        {
            httpContext.Request.Headers[ScriptConstants.SiteTokenHeaderName] = siteToken;
        }

        httpContext.Response.Body = responseStream ?? new MemoryStream();
        httpContext.Items[ScriptConstants.AzureFunctionsHttpTriggerContext] = new object();

        return new ScriptInvocationContext
        {
            ExecutionContext = new Microsoft.Azure.WebJobs.ExecutionContext { InvocationId = Guid.NewGuid() },
            FunctionMetadata = new FunctionMetadata { Name = "HttpFunc" },
            Inputs = [("req", DataType.String, httpContext.Request)],
            ResultSource = new TaskCompletionSource<ScriptInvocationResult>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
    }

    private static async Task<WebApplication> StartLoopbackHttpWorkerAsync(RequestDelegate handler, CancellationToken cancellationToken)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        WebApplication app = builder.Build();
        app.Run(handler);
        await app.StartAsync(cancellationToken);

        return app;
    }

    private static Uri GetLoopbackAddress(WebApplication app)
    {
        string address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single();

        return Loopback(new Uri(address));
    }

    private static Uri Loopback(Uri address)
    {
        return new UriBuilder(address) { Host = IPAddress.Loopback.ToString() }.Uri;
    }

    private static InstanceController CreatePlatformAuthorizedInstanceController(
        IEnvironment environment,
        IInstanceManager instanceManager,
        ILoggerFactory loggerFactory,
        StartupContextProvider startupContextProvider)
    {
        InstanceController controller = new(
            environment,
            instanceManager,
            loggerFactory,
            startupContextProvider,
            Mock.Of<IMetricsLogger>());
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(SecurityConstants.FuncPlatformClaimType, "true"),
                ])),
            },
        };

        return controller;
    }

    private static IHttpClientFactory CreateHttpClientFactory()
    {
        Mock<IHttpClientFactory> factory = new();
        factory.Setup(value => value.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient());
        return factory.Object;
    }

    private sealed class InlineHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(request, cancellationToken);
    }

    private sealed class InMemoryEnvironment : IEnvironment
    {
        private readonly ConcurrentDictionary<string, string?> _values = new(StringComparer.OrdinalIgnoreCase);

        public IEnumerable<KeyValuePair<string, string?>> AllVariables => _values;

        public bool Is64BitProcess => Environment.Is64BitProcess;

        public System.Runtime.InteropServices.OSPlatform Platform => System.Runtime.InteropServices.OSPlatform.Linux;

        public string? GetEnvironmentVariable(string name) => _values.TryGetValue(name, out string? value) ? value : null;

        public void SetEnvironmentVariable(string name, string value) => _values[name] = value;
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new RecordingLogger(Messages);

        public void Dispose()
        {
        }

        private sealed class RecordingLogger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                messages.Enqueue(formatter(state, exception));
                if (exception is not null)
                {
                    messages.Enqueue(exception.ToString());
                }
            }
        }
    }
}
