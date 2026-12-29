// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Azure.Functions.Mtls;
using Azure.Functions.Mtls.Tests;
using Azure.Functions.WorkerProxy.Management;
using Azure.Functions.WorkerProxy.State;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Azure.Functions.WorkerProxy.Tests;

public sealed class WorkerProxyMtlsTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(20);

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
            return context.Response.WriteAsync("ok");
        });
        Dictionary<string, string?> configuration = new()
        {
            [$"{WorkerProxyOptions.SectionName}:{nameof(WorkerProxyOptions.WorkerHttpEndpoint)}"] =
                WorkerHttpForwardingTests.GetAddress(worker).AbsoluteUri,
        };
        await using WorkerProxyWebApplicationFactory factory = new(configuration);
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
        using TestRegionalCa ca = new();
        MtlsCredentialData original = ca.CreatePair().Worker;
        MtlsCredentialData otherLeaf = ca.CreatePair().Worker;
        await using WorkerProxyWebApplicationFactory factory = new();
        using HttpClient management = factory.CreateWorkerProxyClient();
        using CancellationTokenSource timeout = new(TestTimeout);

        using HttpResponseMessage created = await AssignAsync(management, original, timeout.Token);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using HttpResponseMessage replay = await AssignAsync(management, original with { }, timeout.Token);
        Assert.Equal(HttpStatusCode.NoContent, replay.StatusCode);

        // Changed leaf, CA bundle, or SPIFFE ID returns 409 AssignmentConflict.
        MtlsCredentialData[] conflicts =
        [
            otherLeaf,
            original with { CaTrustBundlePem = [ca.CertificatePem, .. WorkerProxyMtlsTestHelper.DefaultWorkerMtls.CaTrustBundlePem!] },
            original with { ExpectedPeerSpiffeId = TestRegionalCa.BuildSpiffeId("runtime", gen: 1) },
        ];
        foreach (MtlsCredentialData mtls in conflicts)
        {
            using HttpResponseMessage conflict = await AssignAsync(management, mtls, timeout.Token);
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
    [InlineData("invalidLeafCert", "mtls.leafCertificatePem", "InvalidValue")]
    [InlineData("mismatchedKey", "mtls.leafCertificatePem", "InvalidValue")]
    [InlineData("invalidCaPem", "mtls.caTrustBundlePem", "InvalidValue")]
    public async Task AssignmentMtls_InvalidFieldsReturn400WithoutEchoingSecrets(
        string scenario, string expectedTarget, string expectedCode)
    {
        MtlsCredentialData valid = WorkerProxyMtlsTestHelper.DefaultWorkerMtls;
        MtlsCredentialData mtls = scenario switch
        {
            "missingLeafCert" => valid with { LeafCertificatePem = " " },
            "missingLeafKey" => valid with { LeafPrivateKeyPem = string.Empty },
            "missingCaBundle" => valid with { CaTrustBundlePem = null },
            "emptyCaBundle" => valid with { CaTrustBundlePem = [] },
            "blankCaEntry" => valid with { CaTrustBundlePem = [" ", " "] },
            "missingSpiffe" => valid with { ExpectedPeerSpiffeId = null },
            "invalidLeafCert" => valid with { LeafCertificatePem = "-----BEGIN CERTIFICATE-----\nINVALID\n-----END CERTIFICATE-----" },
            "mismatchedKey" => valid with { LeafPrivateKeyPem = TestRegionalCa.DefaultPair.Runtime.LeafPrivateKeyPem },
            "invalidCaPem" => valid with { CaTrustBundlePem = ["not-a-cert"] },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };

        await using WorkerProxyWebApplicationFactory factory = new();
        using HttpClient management = factory.CreateWorkerProxyClient();
        using CancellationTokenSource timeout = new(TestTimeout);

        using HttpResponseMessage response = await AssignAsync(management, mtls, timeout.Token);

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
            Options.Create(new WorkerProxyOptions { PodName = "test-pod" }), TimeProvider.System);
        MtlsCredentials credentials = WorkerProxyMtlsTestHelper.DefaultWorkerMtls.Load();

        Assert.False(manager.TryGetMtlsCredentials(out _));
        Assert.Equal(WorkerAssignmentResult.Created, manager.Assign(
            new(WorkerStartupMode.Preconfigured, "test-app", "http", false, new Dictionary<string, string>(), string.Empty), credentials));

        // Disconnecting a session without removal must keep mTLS credentials available for future Runtime relinking.
        Assert.True(manager.OnWorkerAttached(1));
        Assert.True(manager.OnWorkerStartStream(1, "worker-1"));
        Assert.True(manager.OnSessionTerminated(1, workerStreamFailed: false));
        Assert.True(manager.TryGetMtlsCredentials(out MtlsCredentials? retained));
        Assert.Same(credentials, retained);

        // Once RemovalRequested is set, TryGetMtlsCredentials immediately returns false so new TLS handshakes are rejected.
        Assert.True(manager.RequestRemoval());
        Assert.False(manager.TryGetMtlsCredentials(out _));

        manager.Dispose();
        Assert.False(manager.TryGetMtlsCredentials(out _));
        Assert.Equal(IntPtr.Zero, credentials.LeafCertificate.Handle);
    }

    private static Task<HttpResponseMessage> AssignAsync(HttpClient management, MtlsCredentialData mtls, CancellationToken cancellationToken)
    {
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

        return management.PutAsJsonAsync(
            "/admin/worker/assignment", request, WorkerProxyJsonContext.Default.WorkerAssignRequest, cancellationToken);
    }
}
