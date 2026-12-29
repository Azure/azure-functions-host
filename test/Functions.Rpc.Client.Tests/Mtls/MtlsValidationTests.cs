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
using Xunit;

namespace Azure.Functions.Rpc.Client.Tests;

public sealed class MtlsValidationTests
{
    internal static RuntimeMtlsCredentialProvider CreateDefaultRuntimeProvider()
    {
        RuntimeMtlsCredentialProvider provider = new();
        provider.Load(TestRegionalCa.DefaultPair.Runtime);

        return provider;
    }

    [Fact]
    public void TryLoad_ValidCredentials_LoadsInMemoryAndRedactsToString()
    {
        MtlsCredentialData data = TestRegionalCa.DefaultPair.Runtime;

        Assert.True(MtlsCredentials.TryLoad(data, out MtlsCredentials? credentials, out var invalidFields));
        using (credentials)
        {
            Assert.Empty(invalidFields);
            Assert.True(credentials!.LeafCertificate.HasPrivateKey);
            Assert.Single(credentials.TrustBundle);
            Assert.Equal(data.ExpectedPeerSpiffeId, credentials.ExpectedPeerSpiffeId);
            Assert.Equal(nameof(MtlsCredentialData), data.ToString());
        }
    }

    [Fact]
    public void TryLoad_RejectsMismatchedKeyInvalidPemsAndMultiCertCaEntry()
    {
        TestMtlsPair pair = TestRegionalCa.DefaultPair;
        string ca = Assert.Single(pair.Runtime.CaTrustBundlePem!)!;

        AssertInvalid("leafCertificatePem", pair.Runtime with { LeafPrivateKeyPem = pair.Worker.LeafPrivateKeyPem });
        AssertInvalid("leafCertificatePem", pair.Runtime with { LeafCertificatePem = "not-a-cert" });
        AssertInvalid("leafCertificatePem", pair.Runtime with { LeafPrivateKeyPem = "not-a-key" });
        AssertInvalid("caTrustBundlePem", pair.Runtime with { CaTrustBundlePem = ["not-a-ca"] });
        AssertInvalid("caTrustBundlePem", pair.Runtime with { CaTrustBundlePem = [ca + "\n" + ca] });

        static void AssertInvalid(string expectedField, MtlsCredentialData data)
        {
            Assert.False(MtlsCredentials.TryLoad(data, out _, out var invalidFields));
            Assert.Equal((expectedField, false), Assert.Single(invalidFields));
        }
    }

    [Fact]
    public void ValidatePeerCertificate_EnforcesPolicyErrorsNonCaEkuAndExactSingleUriSan()
    {
        using TestRegionalCa ca = new();
        string spiffe = TestRegionalCa.BuildSpiffeId("worker");
        MtlsCredentialData valid = ca.CreateLeaf([spiffe], [TestRegionalCa.ServerAuthOid]);

        Assert.True(Validate(valid));
        Assert.True(Validate(valid, SslPolicyErrors.RemoteCertificateNameMismatch));

        Assert.False(MtlsCertificateValidator.ValidatePeerCertificate(
            null, SslPolicyErrors.None, spiffe, MtlsCertificateValidator.ServerAuthOid));
        Assert.False(Validate(valid, SslPolicyErrors.RemoteCertificateNotAvailable));
        Assert.False(Validate(valid, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.False(Validate(valid, SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors));

        // Ordinal SPIFFE comparison must reject casing differences.
        Assert.False(Validate(ca.CreateLeaf([spiffe.Replace("/app/test-app/", "/app/TEST-APP/", StringComparison.Ordinal)], [TestRegionalCa.ServerAuthOid])));

        // Wrong EKU (role confusion) and missing EKU must be rejected.
        Assert.False(Validate(ca.CreateLeaf([spiffe], [TestRegionalCa.ClientAuthOid])));
        Assert.False(Validate(ca.CreateLeaf([spiffe], [])));

        // CA=true leaf must be rejected even if EKU and SPIFFE match.
        Assert.False(Validate(ca.CreateLeaf([spiffe], [TestRegionalCa.ServerAuthOid], isCa: true)));

        // Multiple URI SANs must be rejected even when one matches, as must zero URI SANs.
        Assert.False(Validate(ca.CreateLeaf(
            [spiffe, TestRegionalCa.BuildSpiffeId("worker", siteId: 999999)], [TestRegionalCa.ServerAuthOid])));
        Assert.False(Validate(ca.CreateLeaf([], [TestRegionalCa.ServerAuthOid])));

        bool Validate(MtlsCredentialData leaf, SslPolicyErrors errors = SslPolicyErrors.None)
        {
            using X509Certificate2 certificate = X509Certificate2.CreateFromPem(leaf.LeafCertificatePem);
            return MtlsCertificateValidator.ValidatePeerCertificate(certificate, errors, spiffe, MtlsCertificateValidator.ServerAuthOid);
        }
    }

    [Fact]
    public async Task MtlsHttpProxyHandler_RejectsPlaintextHttpImmediately()
    {
        using RuntimeMtlsCredentialProvider provider = CreateDefaultRuntimeProvider();
        using HttpMessageInvoker invoker = new(new MtlsHttpProxyHandler(provider));
        using HttpRequestMessage plaintext = new(HttpMethod.Get, "http://127.0.0.1:28080/api/hello");

        await Assert.ThrowsAsync<InvalidOperationException>(() => invoker.SendAsync(plaintext, CancellationToken.None));
    }
}
