// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

#nullable enable

using System;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Azure.Functions.Mtls;
using Azure.Functions.Mtls.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Azure.Functions.Rpc.Client.Tests;

public sealed class MtlsValidationTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    internal static RuntimeMtlsCredentialProvider CreateDefaultRuntimeProvider()
    {
        RuntimeMtlsCredentialProvider provider = new();
        LoadDefaultRuntimeCredentials(provider);

        return provider;
    }

    internal static void LoadDefaultRuntimeCredentials(IServiceProvider services)
    {
        LoadDefaultRuntimeCredentials(services.GetRequiredService<RuntimeMtlsCredentialProvider>());
    }

    internal static void LoadDefaultRuntimeCredentials(RuntimeMtlsCredentialProvider provider)
    {
        TestMtlsPair pair = TestRegionalCa.DefaultPair;
        provider.Load(
            pair.RuntimeLeaf.CertificatePem,
            pair.RuntimeLeaf.PrivateKeyPem,
            [pair.CaCertificatePem],
            pair.WorkerSpiffeId);
    }

    internal static MtlsCredentials LoadDefaultWorkerCredentials(MtlsCredentialData? serverMtls = null)
    {
        TestMtlsPair pair = TestRegionalCa.DefaultPair;
        MtlsCredentialData data = serverMtls ?? new MtlsCredentialData(
            pair.WorkerLeaf.CertificatePem,
            pair.WorkerLeaf.PrivateKeyPem,
            [pair.CaCertificatePem],
            pair.RuntimeSpiffeId);
        if (!MtlsCredentials.TryLoad(
            data.LeafCertificatePem,
            data.LeafPrivateKeyPem,
            data.CaTrustBundlePem,
            data.ExpectedPeerSpiffeId,
            out MtlsCredentials? credentials,
            out string? invalidField))
        {
            throw new InvalidOperationException($"Failed to load test server mTLS credentials ({invalidField}).");
        }

        return credentials;
    }

    [Fact]
    public void TryLoad_ValidCredentials_LoadsInMemoryAndRedactsToString()
    {
        TestMtlsPair pair = TestRegionalCa.DefaultPair;
        MtlsCredentialData data = new(
            pair.RuntimeLeaf.CertificatePem,
            pair.RuntimeLeaf.PrivateKeyPem,
            [pair.CaCertificatePem],
            pair.WorkerSpiffeId);

        Assert.True(MtlsCredentials.TryLoad(
            data.LeafCertificatePem,
            data.LeafPrivateKeyPem,
            data.CaTrustBundlePem,
            data.ExpectedPeerSpiffeId,
            out MtlsCredentials? credentials,
            out string? invalidField));
        Assert.Null(invalidField);
        using (credentials)
        {
            Assert.NotNull(credentials);
            Assert.True(credentials!.LeafCertificate.HasPrivateKey);
            Assert.Single(credentials.TrustBundle);
            Assert.Equal(pair.WorkerSpiffeId, credentials.ExpectedPeerSpiffeId);
            Assert.DoesNotContain("PRIVATE KEY", data.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("BEGIN CERTIFICATE", data.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("PRIVATE KEY", credentials.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("BEGIN CERTIFICATE", credentials.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TryLoad_RejectsMismatchedKeyInvalidPemsAndMultiCertCaEntry()
    {
        using TestRegionalCa ca = new();
        using TestRegionalCa otherCa = new("Other CA");
        TestLeafKeyPair first = ca.CreateRuntimeLeaf();
        TestLeafKeyPair second = ca.CreateRuntimeLeaf();
        string spiffe = TestRegionalCa.BuildSpiffeId(role: "worker");

        Assert.False(MtlsCredentials.TryLoad(
            first.CertificatePem, second.PrivateKeyPem, [ca.CaCertificatePem], spiffe,
            out _, out string? mismatchField));
        Assert.Equal("leafCertificatePem", mismatchField);

        Assert.False(MtlsCredentials.TryLoad(
            "not-a-cert", first.PrivateKeyPem, [ca.CaCertificatePem], spiffe,
            out _, out string? badCertField));
        Assert.Equal("leafCertificatePem", badCertField);

        Assert.False(MtlsCredentials.TryLoad(
            first.CertificatePem, "not-a-key", [ca.CaCertificatePem], spiffe,
            out _, out string? badKeyField));
        Assert.Equal("leafCertificatePem", badKeyField);

        Assert.False(MtlsCredentials.TryLoad(
            first.CertificatePem, first.PrivateKeyPem, ["not-a-ca"], spiffe,
            out _, out string? badCaField));
        Assert.Equal("caTrustBundlePem", badCaField);

        string multiCertCa = ca.CaCertificatePem + "\n" + otherCa.CaCertificatePem;
        Assert.False(MtlsCredentials.TryLoad(
            first.CertificatePem, first.PrivateKeyPem, [multiCertCa], spiffe,
            out _, out string? multiCaField));
        Assert.Equal("caTrustBundlePem", multiCaField);
    }

    [Fact]
    public void ValidatePeerCertificate_EnforcesPolicyErrorsNonCaEkuAndExactSingleUriSan()
    {
        using TestRegionalCa ca = new();
        string expectedSpiffe = TestRegionalCa.BuildSpiffeId(role: "worker");
        TestLeafKeyPair validLeaf = ca.CreateWorkerLeaf(expectedSpiffe);
        using X509Certificate2 validCert = X509Certificate2.CreateFromPem(validLeaf.CertificatePem);

        Assert.True(MtlsCertificateValidator.ValidatePeerCertificate(
            validCert, SslPolicyErrors.None, expectedSpiffe, MtlsCertificateValidator.ServerAuthOid));
        Assert.True(MtlsCertificateValidator.ValidatePeerCertificate(
            validCert, SslPolicyErrors.RemoteCertificateNameMismatch, expectedSpiffe, MtlsCertificateValidator.ServerAuthOid));

        Assert.False(MtlsCertificateValidator.ValidatePeerCertificate(
            null, SslPolicyErrors.None, expectedSpiffe, MtlsCertificateValidator.ServerAuthOid));
        Assert.False(MtlsCertificateValidator.ValidatePeerCertificate(
            validCert, SslPolicyErrors.RemoteCertificateNotAvailable, expectedSpiffe, MtlsCertificateValidator.ServerAuthOid));
        Assert.False(MtlsCertificateValidator.ValidatePeerCertificate(
            validCert, SslPolicyErrors.RemoteCertificateChainErrors, expectedSpiffe, MtlsCertificateValidator.ServerAuthOid));
        Assert.False(MtlsCertificateValidator.ValidatePeerCertificate(
            validCert, SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors,
            expectedSpiffe, MtlsCertificateValidator.ServerAuthOid));

        // Ordinal SPIFFE comparison must reject casing differences.
        Assert.False(MtlsCertificateValidator.ValidatePeerCertificate(
            validCert, SslPolicyErrors.None, expectedSpiffe.ToUpperInvariant(), MtlsCertificateValidator.ServerAuthOid));

        // Wrong EKU (role confusion) must be rejected.
        Assert.False(MtlsCertificateValidator.ValidatePeerCertificate(
            validCert, SslPolicyErrors.None, expectedSpiffe, MtlsCertificateValidator.ClientAuthOid));

        // Missing EKU must be rejected.
        TestLeafKeyPair noEku = ca.CreateLeaf(spiffeIds: [expectedSpiffe], ekus: []);
        using X509Certificate2 noEkuCert = X509Certificate2.CreateFromPem(noEku.CertificatePem);
        Assert.False(MtlsCertificateValidator.ValidatePeerCertificate(
            noEkuCert, SslPolicyErrors.None, expectedSpiffe, MtlsCertificateValidator.ServerAuthOid));

        // CA=true leaf must be rejected even if EKU and SPIFFE match.
        TestLeafKeyPair caLeaf = ca.CreateLeaf(spiffeIds: [expectedSpiffe], ekus: [TestRegionalCa.ServerAuthOid], isCa: true);
        using X509Certificate2 caLeafCert = X509Certificate2.CreateFromPem(caLeaf.CertificatePem);
        Assert.False(MtlsCertificateValidator.ValidatePeerCertificate(
            caLeafCert, SslPolicyErrors.None, expectedSpiffe, MtlsCertificateValidator.ServerAuthOid));

        // Multiple URI SANs must be rejected even when one matches.
        TestLeafKeyPair multiSan = ca.CreateLeaf(
            spiffeIds: [expectedSpiffe, TestRegionalCa.BuildSpiffeId(siteId: 999999, role: "worker")],
            ekus: [TestRegionalCa.ServerAuthOid]);
        using X509Certificate2 multiSanCert = X509Certificate2.CreateFromPem(multiSan.CertificatePem);
        Assert.False(MtlsCertificateValidator.ValidatePeerCertificate(
            multiSanCert, SslPolicyErrors.None, expectedSpiffe, MtlsCertificateValidator.ServerAuthOid));

        // Zero URI SANs must be rejected.
        TestLeafKeyPair noSan = ca.CreateLeaf(spiffeIds: [], ekus: [TestRegionalCa.ServerAuthOid]);
        using X509Certificate2 noSanCert = X509Certificate2.CreateFromPem(noSan.CertificatePem);
        Assert.False(MtlsCertificateValidator.ValidatePeerCertificate(
            noSanCert, SslPolicyErrors.None, expectedSpiffe, MtlsCertificateValidator.ServerAuthOid));
    }

    [Fact]
    public async Task LinkWorker_AwaitsRuntimeMtlsCredentialReadiness_AndBoundsByLinkTimeout()
    {
        using CancellationTokenSource timeout = new(TestTimeout);
        await using FakeWorkerProxyGrpcServer server = await FakeWorkerProxyGrpcServer.StartAsync(timeout.Token);
        server.AddWorker("worker-delayed-mtls");

        using RuntimeMtlsCredentialProvider provider = new();
        await using RpcClientFactory clientFactory = new(NullLogger<RpcClientFactory>.Instance, provider);
        FunctionRpcDuplexChannelFactory duplexFactory = new(clientFactory, NullLogger<FunctionRpcDuplexChannelFactory>.Instance);
        WorkerHostConfigurationParser parser = new(new ConfigurationBuilder().Build(), NullLogger<WorkerHostConfigurationParser>.Instance);
        await using WorkerChannelRegistry shortTimeoutRegistry = new(
            duplexFactory,
            CreateChannelFactory(),
            NullLogger<WorkerChannelRegistry>.Instance,
            TimeSpan.FromMilliseconds(150),
            parser);

        // Without credentials loaded, LinkAsync must time out bounded by LinkTimeout without dialing the server.
        await Assert.ThrowsAsync<TimeoutException>(() =>
            shortTimeoutRegistry.LinkAsync("worker-timeout", server.Endpoint, null, timeout.Token));
        Assert.Equal(0, server.StreamCount);

        // When specialization loads credentials while LinkAsync is waiting, LinkAsync proceeds and connects over mTLS.
        await using WorkerChannelRegistry registry = new(
            duplexFactory,
            CreateChannelFactory(),
            NullLogger<WorkerChannelRegistry>.Instance,
            TimeSpan.FromSeconds(10),
            parser);

        Task<WorkerLinkResult> pendingLink = registry.LinkAsync("worker-delayed-mtls", server.Endpoint, null, timeout.Token);
        await Task.Delay(50, timeout.Token);
        Assert.False(pendingLink.IsCompleted);
        Assert.Equal(0, server.StreamCount);

        LoadDefaultRuntimeCredentials(provider);

        WorkerLinkResult linked = await pendingLink.WaitAsync(timeout.Token);
        Assert.True(linked.IsNewLink);
        Assert.Equal(1, server.StreamCount);
    }

    [Fact]
    public async Task Load_InvalidCredentials_FaultsReadinessImmediatelyForWaitingAndFutureLinks()
    {
        using CancellationTokenSource timeout = new(TestTimeout);
        await using FakeWorkerProxyGrpcServer server = await FakeWorkerProxyGrpcServer.StartAsync(timeout.Token);
        server.AddWorker("worker-faulted-mtls");

        using RuntimeMtlsCredentialProvider provider = new();
        await using RpcClientFactory clientFactory = new(NullLogger<RpcClientFactory>.Instance, provider);
        FunctionRpcDuplexChannelFactory duplexFactory = new(clientFactory, NullLogger<FunctionRpcDuplexChannelFactory>.Instance);
        WorkerHostConfigurationParser parser = new(new ConfigurationBuilder().Build(), NullLogger<WorkerHostConfigurationParser>.Instance);
        await using WorkerChannelRegistry registry = new(
            duplexFactory,
            CreateChannelFactory(),
            NullLogger<WorkerChannelRegistry>.Instance,
            TimeSpan.FromSeconds(30),
            parser);

        Task<WorkerLinkResult> pendingLink = registry.LinkAsync("worker-faulted-mtls", server.Endpoint, null, timeout.Token);
        await Task.Delay(50, timeout.Token);
        Assert.False(pendingLink.IsCompleted);

        WorkerLinkException loadFailure = Assert.Throws<WorkerLinkException>(() =>
            provider.Load("not-a-cert", "not-a-key", ["not-a-ca"], "spiffe://functions.azure.internal/role/worker"));
        Assert.Equal(WorkerLinkFailureReason.Unavailable, loadFailure.Reason);

        // Both the waiting link and any subsequent link must fail fast instead of waiting 30s for LinkTimeout.
        WorkerLinkException waitingFailure = await Assert.ThrowsAsync<WorkerLinkException>(() => pendingLink.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(WorkerLinkFailureReason.Unavailable, waitingFailure.Reason);

        WorkerLinkException subsequentFailure = await Assert.ThrowsAsync<WorkerLinkException>(() =>
            registry.LinkAsync("worker-faulted-mtls-2", server.Endpoint, null, timeout.Token).WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(WorkerLinkFailureReason.Unavailable, subsequentFailure.Reason);
        Assert.Equal(0, server.StreamCount);
    }

    [Fact]
    public async Task MtlsHttpProxyHandler_RejectsPlaintextHttpImmediately()
    {
        using RuntimeMtlsCredentialProvider provider = CreateDefaultRuntimeProvider();
        using MtlsHttpProxyHandler handler = new(provider);
        using HttpMessageInvoker invoker = new(handler);
        using HttpRequestMessage plaintext = new(HttpMethod.Get, "http://127.0.0.1:28080/api/hello");

        await Assert.ThrowsAsync<InvalidOperationException>(() => invoker.SendAsync(plaintext, CancellationToken.None));
    }

    private static RpcClientWorkerChannelFactory CreateChannelFactory()
    {
        return WorkerChannelRegistryTests.CreateRealChannelFactory();
    }
}
