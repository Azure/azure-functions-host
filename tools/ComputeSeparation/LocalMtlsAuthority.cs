// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Azure.Functions.ComputeSeparation;

/// <summary>
/// Ephemeral in-memory local CA and host-assignment helper for the ComputeSeparation development harness.
/// </summary>
internal sealed class LocalMtlsAuthority : IDisposable
{
    private static readonly Oid ServerAuthOid = new("1.3.6.1.5.5.7.3.1", "Server Authentication");
    private static readonly Oid ClientAuthOid = new("1.3.6.1.5.5.7.3.2", "Client Authentication");

    private readonly ECDsa _caKey;
    private readonly X509Certificate2 _caCertificate;
    private readonly string _caCertificatePem;
    private readonly string _runtimeSpiffeId;
    private readonly string _workerSpiffeId;
    private readonly ConcurrentDictionary<string, MtlsCredentialPayload> _workerCredentials = new(StringComparer.Ordinal);

    public LocalMtlsAuthority(string stampName, int siteId, string appName)
    {
        _runtimeSpiffeId = $"spiffe://functions.azure.internal/stamp/{stampName}/site/{siteId}/app/{Uri.EscapeDataString(appName)}/gen/0/role/runtime";
        _workerSpiffeId = $"spiffe://functions.azure.internal/stamp/{stampName}/site/{siteId}/app/{Uri.EscapeDataString(appName)}/gen/0/role/worker";

        _caKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = new(
            new X500DistinguishedName("CN=Functions ComputeSeparation Local CA"),
            _caKey,
            HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(certificateAuthority: true, hasPathLengthConstraint: true, pathLengthConstraint: 0, critical: true));
        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, critical: true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));

        DateTimeOffset now = DateTimeOffset.UtcNow;
        _caCertificate = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(30));
        _caCertificatePem = _caCertificate.ExportCertificatePem();
        RuntimeMtls = IssueLeaf(_runtimeSpiffeId, ClientAuthOid, _workerSpiffeId);
    }

    public MtlsCredentialPayload RuntimeMtls { get; }

    public MtlsCredentialPayload GetOrCreateWorkerMtls(string workerProxyName)
        => _workerCredentials.GetOrAdd(workerProxyName, _ => IssueLeaf(_workerSpiffeId, ServerAuthOid, _runtimeSpiffeId));

    // Encrypts the assignment context in the format the Host decrypts: {iv}.{ciphertext}, both base64 (AES-CBC).
    public static string EncryptAssignmentContext(byte[] key, string value)
    {
        using Aes aes = Aes.Create();
        aes.Key = key;
        byte[] cipherText = aes.EncryptCbc(Encoding.UTF8.GetBytes(value), aes.IV);

        return $"{Convert.ToBase64String(aes.IV)}.{Convert.ToBase64String(cipherText)}";
    }

    public void Dispose()
    {
        _caCertificate.Dispose();
        _caKey.Dispose();
    }

    private MtlsCredentialPayload IssueLeaf(string spiffeId, Oid eku, string expectedPeerSpiffeId)
    {
        using ECDsa leafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = new(
            new X500DistinguishedName("CN=functions-local-leaf"),
            leafKey,
            HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(certificateAuthority: false, hasPathLengthConstraint: false, pathLengthConstraint: 0, critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([eku], critical: false));

        SubjectAlternativeNameBuilder san = new();
        san.AddUri(new Uri(spiffeId, UriKind.Absolute));
        request.CertificateExtensions.Add(san.Build(critical: false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));

        Span<byte> serial = stackalloc byte[16];
        RandomNumberGenerator.Fill(serial);
        serial[0] &= 0x7F;
        if (serial[0] == 0)
        {
            serial[0] = 1;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        using X509Certificate2 leaf = request.Create(_caCertificate, now.AddMinutes(-5), now.AddDays(1), serial);

        return new MtlsCredentialPayload(
            leaf.ExportCertificatePem(),
            leafKey.ExportPkcs8PrivateKeyPem(),
            [_caCertificatePem],
            expectedPeerSpiffeId);
    }
}

internal sealed record MtlsCredentialPayload(
    string LeafCertificatePem,
    string LeafPrivateKeyPem,
    string[] CaTrustBundlePem,
    string ExpectedPeerSpiffeId);
