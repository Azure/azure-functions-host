// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Azure.Functions.Mtls;
using Azure.Functions.Mtls.Tests;
using Azure.Functions.WorkerProxy.Management;
using Azure.Functions.WorkerProxy.Rpc;
using Azure.Functions.WorkerProxy.State;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Azure.WebJobs.Script.Grpc.Messages;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Azure.Functions.WorkerProxy.Tests;

public sealed class WorkerProxyMtlsTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(20);

    private static readonly Marshaller<StreamingMessage> StreamingMessageMarshaller =
        Marshallers.Create(static message => message.ToByteArray(), static payload => StreamingMessage.Parser.ParseFrom(payload));

    private static readonly Method<StreamingMessage, StreamingMessage> EventStreamMethod =
        new(MethodType.DuplexStreaming, "AzureFunctionsRpcMessages.FunctionRpc", "EventStream", StreamingMessageMarshaller, StreamingMessageMarshaller);

    [Fact]
    public async Task UnassignedWorkerProxy_RejectsTlsHandshakesOnGrpcAndHttpListeners()
    {
        await using WorkerProxyWebApplicationFactory factory = new();
        using CancellationTokenSource timeout = new(TestTimeout);

        // :28080 HTTP forwarding rejects TLS before assignment.
        using HttpClient forwarding = factory.CreateHttpForwardingClient();
        await Assert.ThrowsAsync<HttpRequestException>(() => forwarding.GetAsync("/invoke", timeout.Token));

        // :50053 gRPC rejects TLS before assignment.
        using SocketsHttpHandler grpcHandler = factory.CreateRuntimeMtlsHandler();
        using GrpcChannel channel = GrpcChannel.ForAddress(
            factory.GetFunctionRpcAddress(FunctionRpcRelaySide.Runtime),
            new GrpcChannelOptions { HttpHandler = grpcHandler, DisposeHttpClient = false });
        using AsyncDuplexStreamingCall<StreamingMessage, StreamingMessage> stream =
            channel.CreateCallInvoker().AsyncDuplexStreamingCall(EventStreamMethod, host: null, new CallOptions(cancellationToken: timeout.Token));
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await stream.RequestStream.WriteAsync(new StreamingMessage { RequestId = "unassigned" }, timeout.Token);
            await stream.ResponseStream.MoveNext(timeout.Token);
        });
    }

    [Fact]
    public async Task HttpForwarder_StripsSiteTokenHeaderCaseInsensitivelyBeforeForwarding()
    {
        Dictionary<string, string>? observedHeaders = null;
        await using WebApplication worker = await WorkerHttpForwardingTests.StartWorkerAsync(context =>
        {
            observedHeaders = context.Request.Headers.ToDictionary(
                pair => pair.Key,
                pair => pair.Value.ToString(),
                StringComparer.OrdinalIgnoreCase);
            context.Response.StatusCode = StatusCodes.Status200OK;
            return context.Response.WriteAsync("ok");
        });
        Dictionary<string, string?> configuration = new()
        {
            [$"{WorkerProxyOptions.SectionName}:{nameof(WorkerProxyOptions.WorkerHttpEndpoint)}"] =
                WorkerHttpForwardingTests.GetAddress(worker).AbsoluteUri,
        };
        await using WorkerProxyWebApplicationFactory factory = new(configuration, assignDefaultMtls: true);
        using HttpClient client = factory.CreateHttpForwardingClient();
        using CancellationTokenSource timeout = new(TestTimeout);
        using HttpRequestMessage request = new(HttpMethod.Get, "/api/hello");
        request.Headers.TryAddWithoutValidation("X-MS-SITE-TOKEN", "sensitive-platform-token");
        request.Headers.TryAddWithoutValidation("x-ms-site-token", "second-token");
        request.Headers.TryAddWithoutValidation("x-custom-header", "preserved-value");

        using HttpResponseMessage response = await client.SendAsync(request, timeout.Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(observedHeaders);
        Assert.False(observedHeaders!.ContainsKey("x-ms-site-token"));
        Assert.Equal("preserved-value", observedHeaders["x-custom-header"]);
    }

    [Fact]
    public async Task AssignmentMtls_SupportsIdempotent204ReplayAndRejectsChangedMtlsWith409()
    {
        using TestRegionalCa ca1 = new("CA-1");
        using TestRegionalCa ca2 = new("CA-2");
        string runtimeSpiffe = TestRegionalCa.BuildSpiffeId(role: "runtime");
        string otherSpiffe = TestRegionalCa.BuildSpiffeId(gen: 1, role: "runtime");
        TestLeafKeyPair leaf1 = ca1.CreateWorkerLeaf();
        TestLeafKeyPair leaf2 = ca1.CreateWorkerLeaf();

        await using WorkerProxyWebApplicationFactory factory = new();
        using HttpClient management = factory.CreateWorkerProxyClient();
        using CancellationTokenSource timeout = new(TestTimeout);

        WorkerAssignRequest original = new()
        {
            StartupMode = nameof(WorkerStartupMode.Preconfigured),
            FunctionAppName = "test-app",
            FunctionGroupName = "http",
            IsAlwaysReady = false,
            Environment = [],
            FunctionAppDirectory = string.Empty,
            Mtls = new WorkerMtlsRequest
            {
                LeafCertificatePem = leaf1.CertificatePem,
                LeafPrivateKeyPem = leaf1.PrivateKeyPem,
                CaTrustBundlePem = [ca1.CaCertificatePem],
                ExpectedPeerSpiffeId = runtimeSpiffe,
            },
        };

        using (HttpResponseMessage created = await management.PutAsJsonAsync(
            "/admin/worker/assignment", original, WorkerProxyJsonContext.Default.WorkerAssignRequest, timeout.Token))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        // Exact replay returns 204 NoContent.
        using (HttpResponseMessage replay = await management.PutAsJsonAsync(
            "/admin/worker/assignment", original, WorkerProxyJsonContext.Default.WorkerAssignRequest, timeout.Token))
        {
            Assert.Equal(HttpStatusCode.NoContent, replay.StatusCode);
        }

        // Changed leaf, CA bundle, or SPIFFE ID returns 409 AssignmentConflict.
        WorkerMtlsRequest[] conflictingMtls =
        [
            new()
            {
                LeafCertificatePem = leaf2.CertificatePem,
                LeafPrivateKeyPem = leaf2.PrivateKeyPem,
                CaTrustBundlePem = [ca1.CaCertificatePem],
                ExpectedPeerSpiffeId = runtimeSpiffe,
            },
            new()
            {
                LeafCertificatePem = leaf1.CertificatePem,
                LeafPrivateKeyPem = leaf1.PrivateKeyPem,
                CaTrustBundlePem = [ca1.CaCertificatePem, ca2.CaCertificatePem],
                ExpectedPeerSpiffeId = runtimeSpiffe,
            },
            new()
            {
                LeafCertificatePem = leaf1.CertificatePem,
                LeafPrivateKeyPem = leaf1.PrivateKeyPem,
                CaTrustBundlePem = [ca1.CaCertificatePem],
                ExpectedPeerSpiffeId = otherSpiffe,
            },
        ];

        foreach (WorkerMtlsRequest mtls in conflictingMtls)
        {
            WorkerAssignRequest changed = new()
            {
                StartupMode = original.StartupMode,
                FunctionAppName = original.FunctionAppName,
                FunctionGroupName = original.FunctionGroupName,
                IsAlwaysReady = original.IsAlwaysReady,
                Environment = original.Environment,
                FunctionAppDirectory = original.FunctionAppDirectory,
                Mtls = mtls,
            };

            using HttpResponseMessage conflict = await management.PutAsJsonAsync(
                "/admin/worker/assignment", changed, WorkerProxyJsonContext.Default.WorkerAssignRequest, timeout.Token);
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            string body = await conflict.Content.ReadAsStringAsync(timeout.Token);
            Assert.Contains("AssignmentConflict", body, StringComparison.Ordinal);
            Assert.DoesNotContain("PRIVATE KEY", body, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("missingLeafCert", "mtls.leafCertificatePem", "Required")]
    [InlineData("missingLeafKey", "mtls.leafPrivateKeyPem", "Required")]
    [InlineData("missingCaBundle", "mtls.caTrustBundlePem", "Required")]
    [InlineData("emptyCaBundle", "mtls.caTrustBundlePem", "InvalidValue")]
    [InlineData("blankCaEntry", "mtls.caTrustBundlePem", "InvalidValue")]
    [InlineData("missingSpiffe", "mtls.expectedPeerSpiffeId", "Required")]
    [InlineData("invalidSpiffe", "mtls.expectedPeerSpiffeId", "InvalidValue")]
    [InlineData("invalidLeafCert", "mtls.leafCertificatePem", "InvalidValue")]
    [InlineData("mismatchedKey", "mtls.leafPrivateKeyPem", "InvalidValue")]
    [InlineData("invalidCaPem", "mtls.caTrustBundlePem", "InvalidValue")]
    public async Task AssignmentMtls_InvalidFieldsReturn400WithoutEchoingSecrets(
        string scenario, string expectedTarget, string expectedCode)
    {
        using TestRegionalCa ca = new();
        TestLeafKeyPair leaf = ca.CreateWorkerLeaf();
        TestLeafKeyPair otherLeaf = ca.CreateWorkerLeaf();
        string spiffe = TestRegionalCa.BuildSpiffeId(role: "runtime");

        WorkerMtlsRequest mtls = scenario switch
        {
            "missingLeafCert" => new() { LeafCertificatePem = " ", LeafPrivateKeyPem = leaf.PrivateKeyPem, CaTrustBundlePem = [ca.CaCertificatePem], ExpectedPeerSpiffeId = spiffe },
            "missingLeafKey" => new() { LeafCertificatePem = leaf.CertificatePem, LeafPrivateKeyPem = string.Empty, CaTrustBundlePem = [ca.CaCertificatePem], ExpectedPeerSpiffeId = spiffe },
            "missingCaBundle" => new() { LeafCertificatePem = leaf.CertificatePem, LeafPrivateKeyPem = leaf.PrivateKeyPem, CaTrustBundlePem = null, ExpectedPeerSpiffeId = spiffe },
            "emptyCaBundle" => new() { LeafCertificatePem = leaf.CertificatePem, LeafPrivateKeyPem = leaf.PrivateKeyPem, CaTrustBundlePem = [], ExpectedPeerSpiffeId = spiffe },
            "blankCaEntry" => new() { LeafCertificatePem = leaf.CertificatePem, LeafPrivateKeyPem = leaf.PrivateKeyPem, CaTrustBundlePem = [" "], ExpectedPeerSpiffeId = spiffe },
            "missingSpiffe" => new() { LeafCertificatePem = leaf.CertificatePem, LeafPrivateKeyPem = leaf.PrivateKeyPem, CaTrustBundlePem = [ca.CaCertificatePem], ExpectedPeerSpiffeId = null },
            "invalidSpiffe" => new() { LeafCertificatePem = leaf.CertificatePem, LeafPrivateKeyPem = leaf.PrivateKeyPem, CaTrustBundlePem = [ca.CaCertificatePem], ExpectedPeerSpiffeId = "https://not-spiffe/role/runtime" },
            "invalidLeafCert" => new() { LeafCertificatePem = "-----BEGIN CERTIFICATE-----\nINVALID\n-----END CERTIFICATE-----", LeafPrivateKeyPem = leaf.PrivateKeyPem, CaTrustBundlePem = [ca.CaCertificatePem], ExpectedPeerSpiffeId = spiffe },
            "mismatchedKey" => new() { LeafCertificatePem = leaf.CertificatePem, LeafPrivateKeyPem = otherLeaf.PrivateKeyPem, CaTrustBundlePem = [ca.CaCertificatePem], ExpectedPeerSpiffeId = spiffe },
            "invalidCaPem" => new() { LeafCertificatePem = leaf.CertificatePem, LeafPrivateKeyPem = leaf.PrivateKeyPem, CaTrustBundlePem = ["not-a-cert"], ExpectedPeerSpiffeId = spiffe },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };

        await using WorkerProxyWebApplicationFactory factory = new();
        using HttpClient management = factory.CreateWorkerProxyClient();
        using CancellationTokenSource timeout = new(TestTimeout);
        WorkerAssignRequest request = new()
        {
            StartupMode = nameof(WorkerStartupMode.Preconfigured),
            FunctionAppName = "test-app",
            FunctionGroupName = "http",
            IsAlwaysReady = false,
            Environment = [],
            FunctionAppDirectory = string.Empty,
            Mtls = mtls,
        };

        using HttpResponseMessage response = await management.PutAsJsonAsync(
            "/admin/worker/assignment", request, WorkerProxyJsonContext.Default.WorkerAssignRequest, timeout.Token);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        string body = await response.Content.ReadAsStringAsync(timeout.Token);
        Assert.DoesNotContain("PRIVATE KEY", body, StringComparison.Ordinal);
        using JsonDocument doc = JsonDocument.Parse(body);
        JsonElement error = Assert.Single(doc.RootElement.GetProperty("errors").EnumerateArray());
        Assert.Equal(expectedCode, error.GetProperty("code").GetString());
        Assert.Equal(expectedTarget, error.GetProperty("target").GetString());
        Assert.False(factory.Services.GetRequiredService<WorkerPodStateManager>().TryGetMtlsCredentials(out _));
    }

    [Fact]
    public void WorkerPodStateManager_RetainsAssignedMtlsCredentialsAcrossSessionTerminationUntilDisposed()
    {
        using WorkerPodStateManager manager = new(
            Microsoft.Extensions.Options.Options.Create(new WorkerProxyOptions { PodName = "test-pod" }),
            TimeProvider.System);

        Assert.False(manager.TryGetMtlsCredentials(out _));
        Assert.Equal(WorkerAssignmentResult.Created, manager.Assign(WorkerProxyMtlsTestHelper.CreateDefaultWorkerAssignment()));
        Assert.True(manager.TryGetMtlsCredentials(out MtlsCredentials? initial));

        // Disconnecting a session without removal must keep mTLS credentials available for future Runtime relinking.
        Assert.True(manager.OnWorkerAttached(1));
        Assert.True(manager.OnWorkerStartStream(1, "worker-1"));
        Assert.True(manager.OnSessionTerminated(1, workerStreamFailed: false));
        Assert.True(manager.TryGetMtlsCredentials(out MtlsCredentials? retained));
        Assert.Same(initial, retained);

        // Once RemovalRequested is set, TryGetMtlsCredentials immediately returns false so new TLS handshakes are rejected.
        Assert.True(manager.RequestRemoval());
        Assert.True(manager.State.RemovalRequested);
        Assert.False(manager.TryGetMtlsCredentials(out _));

        manager.Dispose();
        Assert.False(manager.TryGetMtlsCredentials(out _));
    }

    [Fact]
    public async Task RemovalRequested_ImmediatelyRejectsNewTlsHandshakesOnGrpcAndHttpListeners()
    {
        await using WebApplication worker = await WorkerHttpForwardingTests.StartWorkerAsync(context =>
        {
            context.Response.StatusCode = StatusCodes.Status200OK;
            return context.Response.WriteAsync("ok");
        });
        Dictionary<string, string?> configuration = new()
        {
            [$"{WorkerProxyOptions.SectionName}:{nameof(WorkerProxyOptions.WorkerHttpEndpoint)}"] =
                WorkerHttpForwardingTests.GetAddress(worker).AbsoluteUri,
        };
        await using WorkerProxyWebApplicationFactory factory = new(configuration, assignDefaultMtls: true);
        WorkerPodStateManager manager = factory.Services.GetRequiredService<WorkerPodStateManager>();
        using CancellationTokenSource timeout = new(TestTimeout);

        // Before removal, mTLS works on :28080.
        using (HttpClient beforeRemoval = factory.CreateHttpForwardingClient())
        {
            using HttpResponseMessage ok = await beforeRemoval.GetAsync("/before", timeout.Token);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        // Request removal: TryGetMtlsCredentials immediately returns false and new TLS handshakes fail on both :28080 and :50053.
        Assert.True(manager.RequestRemoval());
        Assert.False(manager.TryGetMtlsCredentials(out _));

        using (HttpClient afterRemovalHttp = factory.CreateHttpForwardingClient())
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => afterRemovalHttp.GetAsync("/after", timeout.Token));
        }

        using SocketsHttpHandler grpcHandler = factory.CreateRuntimeMtlsHandler();
        using GrpcChannel channel = GrpcChannel.ForAddress(
            factory.GetFunctionRpcAddress(FunctionRpcRelaySide.Runtime),
            new GrpcChannelOptions { HttpHandler = grpcHandler, DisposeHttpClient = false });
        using AsyncDuplexStreamingCall<StreamingMessage, StreamingMessage> stream =
            channel.CreateCallInvoker().AsyncDuplexStreamingCall(EventStreamMethod, host: null, new CallOptions(cancellationToken: timeout.Token));
        Grpc.Core.RpcException grpcRejection = await Assert.ThrowsAsync<Grpc.Core.RpcException>(async () =>
        {
            await stream.RequestStream.WriteAsync(new StreamingMessage { RequestId = "after-removal" }, timeout.Token);
            await stream.ResponseStream.MoveNext(timeout.Token);
        });
        Assert.Equal(StatusCode.Unavailable, grpcRejection.StatusCode);
        Assert.IsType<HttpRequestException>(grpcRejection.Status.DebugException);
    }
}
