// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

#nullable enable

using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Azure.Functions.Mtls.Tests;

/// <summary>
/// In-memory ECDSA P-256 Regional CA, shared by the mTLS tests and the local ComputeSeparation harness.
/// </summary>
internal sealed class TestRegionalCa : IDisposable
{
    internal static readonly Oid ServerAuthOid = new("1.3.6.1.5.5.7.3.1", "Server Authentication");
    internal static readonly Oid ClientAuthOid = new("1.3.6.1.5.5.7.3.2", "Client Authentication");

    private static readonly Lazy<TestMtlsPair> DefaultPairLazy = new(static () =>
    {
        using TestRegionalCa ca = new();
        return ca.CreatePair();
    });

    private readonly ECDsa _caKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly X509Certificate2 _caCertificate;

    public TestRegionalCa(string commonName = "Functions Test Regional CA")
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        _caCertificate = CreateRequest(commonName, _caKey, isCa: true).CreateSelfSigned(now.AddDays(-10), now.AddDays(365));
        CertificatePem = _caCertificate.ExportCertificatePem();
    }

    /// <summary>
    /// Gets credentials that let one Runtime and one WorkerProxy trust each other.
    /// </summary>
    public static TestMtlsPair DefaultPair => DefaultPairLazy.Value;

    public string CertificatePem { get; }

    public static string BuildSpiffeId(
        string role, string stamp = "waws-test-001", int siteId = 123456, string appName = "test-app", int gen = 0)
    {
        return $"spiffe://functions.azure.internal/stamp/{stamp}/site/{siteId}/app/{Uri.EscapeDataString(appName)}/gen/{gen}/role/{role}";
    }

    public TestMtlsPair CreatePair(string stamp = "waws-test-001", int siteId = 123456, string appName = "test-app")
    {
        string runtime = BuildSpiffeId("runtime", stamp, siteId, appName);
        string worker = BuildSpiffeId("worker", stamp, siteId, appName);

        return new TestMtlsPair(
            CreateLeaf([runtime], [ClientAuthOid]) with { ExpectedPeerSpiffeId = worker },
            CreateLeaf([worker], [ServerAuthOid]) with { ExpectedPeerSpiffeId = runtime });
    }

    /// <summary>
    /// Creates a leaf certificate and key that trust this CA. The caller supplies the expected peer.
    /// </summary>
    public MtlsCredentialData CreateLeaf(
        string[] uriSans,
        Oid[] ekus,
        bool isCa = false,
        bool selfSigned = false,
        DateTimeOffset? notBefore = null,
        DateTimeOffset? notAfter = null)
    {
        using ECDsa leafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = CreateRequest("functions-pod-leaf", leafKey, isCa);
        if (ekus.Length > 0)
        {
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([.. ekus], critical: false));
        }

        if (uriSans.Length > 0)
        {
            SubjectAlternativeNameBuilder sanBuilder = new();
            Array.ForEach(uriSans, uri => sanBuilder.AddUri(new Uri(uri)));
            request.CertificateExtensions.Add(sanBuilder.Build());
        }

        DateTimeOffset from = notBefore ?? DateTimeOffset.UtcNow.AddMinutes(-5);
        DateTimeOffset to = notAfter ?? DateTimeOffset.UtcNow.AddDays(31);
        using X509Certificate2 leaf = selfSigned
            ? request.CreateSelfSigned(from, to)
            : request.Create(_caCertificate, from, to, RandomNumberGenerator.GetBytes(16));

        return new MtlsCredentialData
        {
            LeafCertificatePem = leaf.ExportCertificatePem(),
            LeafPrivateKeyPem = leafKey.ExportPkcs8PrivateKeyPem(),
            CaTrustBundlePem = [CertificatePem],
        };
    }

    public void Dispose()
    {
        _caCertificate.Dispose();
        _caKey.Dispose();
    }

    private static CertificateRequest CreateRequest(string commonName, ECDsa key, bool isCa)
    {
        X509KeyUsageFlags keyUsage = isCa
            ? X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyCertSign
            : X509KeyUsageFlags.DigitalSignature;
        CertificateRequest request = new($"CN={commonName}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(isCa, hasPathLengthConstraint: false, 0, critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(keyUsage, critical: true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));

        return request;
    }
}

internal sealed record TestMtlsPair(MtlsCredentialData Runtime, MtlsCredentialData Worker);
