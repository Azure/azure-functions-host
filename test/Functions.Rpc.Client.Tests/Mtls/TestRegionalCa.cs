// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

#nullable enable

using System;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Azure.Functions.Mtls.Tests;

/// <summary>
/// In-memory ECDSA P-256 Regional CA certificate generator for unit and integration mTLS tests.
/// </summary>
internal sealed class TestRegionalCa : IDisposable
{
    internal static readonly Oid ServerAuthOid = new("1.3.6.1.5.5.7.3.1", "Server Authentication");
    internal static readonly Oid ClientAuthOid = new("1.3.6.1.5.5.7.3.2", "Client Authentication");

    private static readonly Lazy<TestMtlsPair> DefaultPairLazy = new(CreateDefaultPair);

    private readonly ECDsa _caKey;
    private readonly X509Certificate2 _caCertificate;

    public TestRegionalCa(string commonName = "Functions BYOC Test Regional CA")
    {
        _caKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = new(
            new X500DistinguishedName($"CN={commonName}"),
            _caKey,
            HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(certificateAuthority: true, hasPathLengthConstraint: true, pathLengthConstraint: 0, critical: true));
        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, critical: true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));

        DateTimeOffset now = DateTimeOffset.UtcNow;
        _caCertificate = request.CreateSelfSigned(now.AddDays(-10), now.AddDays(365));
        CaCertificatePem = _caCertificate.ExportCertificatePem();
    }

    public static TestMtlsPair DefaultPair => DefaultPairLazy.Value;

    public string CaCertificatePem { get; }

    public X509Certificate2 CaCertificate => _caCertificate;

    public static string BuildSpiffeId(
        string stamp = "waws-test-001",
        int siteId = 123456,
        string appName = "test-app",
        int gen = 0,
        string role = "worker")
    {
        return $"spiffe://functions.azure.internal/stamp/{stamp}/site/{siteId}/app/{Uri.EscapeDataString(appName)}/gen/{gen}/role/{role}";
    }

    public TestLeafKeyPair CreateRuntimeLeaf(
        string? spiffeId = null,
        DateTimeOffset? notBefore = null,
        DateTimeOffset? notAfter = null)
    {
        return CreateLeaf(
            spiffeIds: [spiffeId ?? BuildSpiffeId(role: "runtime")],
            ekus: [ClientAuthOid],
            notBefore: notBefore,
            notAfter: notAfter);
    }

    public TestLeafKeyPair CreateWorkerLeaf(
        string? spiffeId = null,
        DateTimeOffset? notBefore = null,
        DateTimeOffset? notAfter = null)
    {
        return CreateLeaf(
            spiffeIds: [spiffeId ?? BuildSpiffeId(role: "worker")],
            ekus: [ServerAuthOid],
            notBefore: notBefore,
            notAfter: notAfter);
    }

    public TestLeafKeyPair CreateLeaf(
        string[]? spiffeIds = null,
        Oid[]? ekus = null,
        bool isCa = false,
        bool includeBasicConstraints = true,
        DateTimeOffset? notBefore = null,
        DateTimeOffset? notAfter = null,
        bool selfSigned = false,
        string subjectName = "CN=functions-pod-leaf")
    {
        using ECDsa leafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = new(
            new X500DistinguishedName(subjectName),
            leafKey,
            HashAlgorithmName.SHA256);

        if (includeBasicConstraints)
        {
            request.CertificateExtensions.Add(
                new X509BasicConstraintsExtension(
                    certificateAuthority: isCa,
                    hasPathLengthConstraint: false,
                    pathLengthConstraint: 0,
                    critical: true));
        }

        X509KeyUsageFlags keyUsage = isCa
            ? X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign
            : X509KeyUsageFlags.DigitalSignature;
        request.CertificateExtensions.Add(new X509KeyUsageExtension(keyUsage, critical: true));

        if (ekus is { Length: > 0 })
        {
            OidCollection oidCollection = [];
            foreach (Oid eku in ekus)
            {
                oidCollection.Add(eku);
            }

            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(oidCollection, critical: false));
        }

        if (spiffeIds is { Length: > 0 })
        {
            SubjectAlternativeNameBuilder sanBuilder = new();
            foreach (string uri in spiffeIds)
            {
                sanBuilder.AddUri(new Uri(uri, UriKind.Absolute));
            }

            request.CertificateExtensions.Add(sanBuilder.Build(critical: false));
        }

        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));

        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset effectiveNotBefore = notBefore ?? now.AddMinutes(-5);
        DateTimeOffset effectiveNotAfter = notAfter ?? now.AddDays(31);

        using X509Certificate2 leafCert = selfSigned
            ? request.CreateSelfSigned(effectiveNotBefore, effectiveNotAfter)
            : CreateSignedLeaf(request, effectiveNotBefore, effectiveNotAfter);

        return new TestLeafKeyPair(leafCert.ExportCertificatePem(), leafKey.ExportPkcs8PrivateKeyPem());
    }

    public static X509Certificate2 LoadCertificateWithPrivateKeyForTest(string certPem, string keyPem)
    {
        X509Certificate2 pemCert = X509Certificate2.CreateFromPem(certPem, keyPem);
        if (!OperatingSystem.IsWindows())
        {
            return pemCert;
        }

        byte[] pfxBytes = pemCert.Export(X509ContentType.Pkcs12);
        try
        {
            return X509CertificateLoader.LoadPkcs12(pfxBytes, password: null);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfxBytes);
            pemCert.Dispose();
        }
    }

    public static ImmutableArray<string> TrustBundle(params string[] caPems)
    {
        return ImmutableArray.Create(caPems);
    }

    public void Dispose()
    {
        _caCertificate.Dispose();
        _caKey.Dispose();
    }

    private X509Certificate2 CreateSignedLeaf(CertificateRequest request, DateTimeOffset notBefore, DateTimeOffset notAfter)
    {
        Span<byte> serial = stackalloc byte[16];
        RandomNumberGenerator.Fill(serial);
        serial[0] &= 0x7F;
        if (serial[0] == 0)
        {
            serial[0] = 1;
        }

        return request.Create(_caCertificate, notBefore, notAfter, serial);
    }

    private static TestMtlsPair CreateDefaultPair()
    {
        using TestRegionalCa ca = new();
        string runtimeSpiffe = BuildSpiffeId(role: "runtime");
        string workerSpiffe = BuildSpiffeId(role: "worker");
        TestLeafKeyPair runtimeLeaf = ca.CreateRuntimeLeaf(runtimeSpiffe);
        TestLeafKeyPair workerLeaf = ca.CreateWorkerLeaf(workerSpiffe);

        return new TestMtlsPair(ca.CaCertificatePem, runtimeLeaf, workerLeaf, runtimeSpiffe, workerSpiffe);
    }
}

internal sealed record TestLeafKeyPair(string CertificatePem, string PrivateKeyPem);

internal sealed record TestMtlsPair(
    string CaCertificatePem,
    TestLeafKeyPair RuntimeLeaf,
    TestLeafKeyPair WorkerLeaf,
    string RuntimeSpiffeId,
    string WorkerSpiffeId);
