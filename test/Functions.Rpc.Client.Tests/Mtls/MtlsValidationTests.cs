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
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Azure.Functions.Rpc.Client.Tests;

public sealed class MtlsValidationTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData("spiffe://functions.azure.internal/stamp/waws-prod-blu-001/site/123456/app/my-func-app/gen/0/role/worker", true)]
    [InlineData("spiffe://functions.azure.internal/stamp/waws-prod-blu-001/site/123456/app/my-func-app__staging/gen/1/role/runtime", true)]
    [InlineData("spiffe://functions.azure.internal/stamp/s/site/1/app/my%20app/gen/0/role/worker", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(" spiffe://functions.azure.internal/role/worker", false)]
    [InlineData("SPIFFE://functions.azure.internal/role/worker", false)]
    [InlineData("https://functions.azure.internal/role/worker", false)]
    [InlineData("spiffe://functions.azure.internal", false)]
    [InlineData("spiffe://functions.azure.internal/", false)]
    [InlineData("spiffe://functions.azure.internal:443/role/worker", false)]
    [InlineData("spiffe://user@functions.azure.internal/role/worker", false)]
    [InlineData("spiffe://functions.azure.internal/role/worker?query=1", false)]
    [InlineData("spiffe://functions.azure.internal/role/worker#frag", false)]
    public void IsValidSpiffeId_EnforcesStrictSpiffeFormat(string? value, bool expected)
    {
        Assert.Equal(expected, MtlsCertificateValidator.IsValidSpiffeId(value));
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

        Assert.True(MtlsCredentials.TryLoad(data, out MtlsCredentials? credentials, out MtlsValidationFailure failure));
        Assert.Equal(MtlsValidationFailure.None, failure);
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
    public void TryLoad_RejectsMismatchedKeyInvalidPemsAndMultiBlockSmuggling()
    {
        using TestRegionalCa ca = new();
        TestLeafKeyPair first = ca.CreateRuntimeLeaf();
        TestLeafKeyPair second = ca.CreateRuntimeLeaf();
        string spiffe = TestRegionalCa.BuildSpiffeId(role: "worker");

        Assert.False(MtlsCredentials.TryLoad(
            new MtlsCredentialData(first.CertificatePem, second.PrivateKeyPem, [ca.CaCertificatePem], spiffe),
            out _,
            out MtlsValidationFailure mismatch));
        Assert.Equal(MtlsValidationFailure.LeafKeyMismatch, mismatch);

        Assert.False(MtlsCredentials.TryLoad(
            new MtlsCredentialData("not-a-cert", first.PrivateKeyPem, [ca.CaCertificatePem], spiffe),
            out _,
            out MtlsValidationFailure badCert));
        Assert.Equal(MtlsValidationFailure.InvalidLeafCertificate, badCert);

        Assert.False(MtlsCredentials.TryLoad(
            new MtlsCredentialData(first.CertificatePem, "not-a-key", [ca.CaCertificatePem], spiffe),
            out _,
            out MtlsValidationFailure badKey));
        Assert.Equal(MtlsValidationFailure.InvalidLeafPrivateKey, badKey);

        Assert.False(MtlsCredentials.TryLoad(
            new MtlsCredentialData(first.CertificatePem, first.PrivateKeyPem, ["not-a-ca"], spiffe),
            out _,
            out MtlsValidationFailure badCa));
        Assert.Equal(MtlsValidationFailure.InvalidCaCertificate, badCa);

        string smuggled = first.CertificatePem + "\n" + second.CertificatePem;
        Assert.False(MtlsCredentials.TryLoad(
            new MtlsCredentialData(smuggled, first.PrivateKeyPem, [ca.CaCertificatePem], spiffe),
            out _,
            out MtlsValidationFailure multiBlock));
        Assert.Equal(MtlsValidationFailure.InvalidLeafCertificate, multiBlock);
    }

    [Fact]
    public void ValidatePeerCertificate_EnforcesPolicyErrorsNonCaEkuAndExactSingleUriSan()
    {
        using TestRegionalCa ca = new();
        string expectedSpiffe = TestRegionalCa.BuildSpiffeId(role: "worker");
        TestLeafKeyPair validLeaf = ca.CreateWorkerLeaf(expectedSpiffe);
        using X509Certificate2 validCert = X509Certificate2.CreateFromPem(validLeaf.CertificatePem);

        Assert.True(MtlsCertificateValidator.ValidatePeerCertificate(
            validCert, null, SslPolicyErrors.None, expectedSpiffe, MtlsCertificateValidator.ServerAuthOid));
        Assert.True(MtlsCertificateValidator.ValidatePeerCertificate(
            validCert, null, SslPolicyErrors.RemoteCertificateNameMismatch, expectedSpiffe, MtlsCertificateValidator.ServerAuthOid));

        Assert.False(MtlsCertificateValidator.ValidatePeerCertificate(
            null, null, SslPolicyErrors.None, expectedSpiffe, MtlsCertificateValidator.ServerAuthOid));
        Assert.False(MtlsCertificateValidator.ValidatePeerCertificate(
            validCert, null, SslPolicyErrors.RemoteCertificateNotAvailable, expectedSpiffe, MtlsCertificateValidator.ServerAuthOid));
        Assert.False(MtlsCertificateValidator.ValidatePeerCertificate(
            validCert, null, SslPolicyErrors.RemoteCertificateChainErrors, expectedSpiffe, MtlsCertificateValidator.ServerAuthOid));
        Assert.False(MtlsCertificateValidator.ValidatePeerCertificate(
            validCert, null, SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors,
            expectedSpiffe, MtlsCertificateValidator.ServerAuthOid));

        // Ordinal SPIFFE comparison must reject casing differences.
        Assert.False(MtlsCertificateValidator.ValidatePeerCertificate(
            validCert, null, SslPolicyErrors.None, expectedSpiffe.ToUpperInvariant(), MtlsCertificateValidator.ServerAuthOid));

        // Wrong EKU (role confusion) must be rejected.
        Assert.False(MtlsCertificateValidator.ValidatePeerCertificate(
            validCert, null, SslPolicyErrors.None, expectedSpiffe, MtlsCertificateValidator.ClientAuthOid));

        // Missing EKU must be rejected.
        TestLeafKeyPair noEku = ca.CreateLeaf(spiffeIds: [expectedSpiffe], ekus: []);
        using X509Certificate2 noEkuCert = X509Certificate2.CreateFromPem(noEku.CertificatePem);
        Assert.False(MtlsCertificateValidator.ValidatePeerCertificate(
            noEkuCert, null, SslPolicyErrors.None, expectedSpiffe, MtlsCertificateValidator.ServerAuthOid));

        // CA=true leaf must be rejected even if EKU and SPIFFE match.
        TestLeafKeyPair caLeaf = ca.CreateLeaf(spiffeIds: [expectedSpiffe], ekus: [TestRegionalCa.ServerAuthOid], isCa: true);
        using X509Certificate2 caLeafCert = X509Certificate2.CreateFromPem(caLeaf.CertificatePem);
        Assert.False(MtlsCertificateValidator.ValidatePeerCertificate(
            caLeafCert, null, SslPolicyErrors.None, expectedSpiffe, MtlsCertificateValidator.ServerAuthOid));

        // Multiple URI SANs must be rejected even when one matches.
        TestLeafKeyPair multiSan = ca.CreateLeaf(
            spiffeIds: [expectedSpiffe, TestRegionalCa.BuildSpiffeId(siteId: 999999, role: "worker")],
            ekus: [TestRegionalCa.ServerAuthOid]);
        using X509Certificate2 multiSanCert = X509Certificate2.CreateFromPem(multiSan.CertificatePem);
        Assert.False(MtlsCertificateValidator.ValidatePeerCertificate(
            multiSanCert, null, SslPolicyErrors.None, expectedSpiffe, MtlsCertificateValidator.ServerAuthOid));

        // Zero URI SANs must be rejected.
        TestLeafKeyPair noSan = ca.CreateLeaf(spiffeIds: [], ekus: [TestRegionalCa.ServerAuthOid]);
        using X509Certificate2 noSanCert = X509Certificate2.CreateFromPem(noSan.CertificatePem);
        Assert.False(MtlsCertificateValidator.ValidatePeerCertificate(
            noSanCert, null, SslPolicyErrors.None, expectedSpiffe, MtlsCertificateValidator.ServerAuthOid));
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

        // When specialization sets credentials while LinkAsync is waiting, LinkAsync proceeds and connects over mTLS.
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

        TestMtlsPair pair = TestRegionalCa.DefaultPair;
        provider.SetCredentials(
            pair.RuntimeLeaf.CertificatePem,
            pair.RuntimeLeaf.PrivateKeyPem,
            [pair.CaCertificatePem],
            pair.WorkerSpiffeId);

        WorkerLinkResult linked = await pendingLink.WaitAsync(timeout.Token);
        Assert.True(linked.IsNewLink);
        Assert.Equal(1, server.StreamCount);
    }

    [Fact]
    public async Task MtlsHttpProxyHandler_RejectsPlaintextHttpImmediately()
    {
        TestMtlsPair pair = TestRegionalCa.DefaultPair;
        using RuntimeMtlsCredentialProvider provider = new();
        provider.SetCredentials(
            pair.RuntimeLeaf.CertificatePem,
            pair.RuntimeLeaf.PrivateKeyPem,
            [pair.CaCertificatePem],
            pair.WorkerSpiffeId);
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
