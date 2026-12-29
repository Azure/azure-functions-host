// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Formats.Asn1;
using System.Linq;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Azure.Functions.Mtls;

/// <summary>
/// Provides shared fail-closed TLS 1.3 mTLS policy and SPIFFE URI SAN validation for Runtime and WorkerProxy.
/// </summary>
internal static class MtlsCertificateValidator
{
    private const string SubjectAlternativeNameOid = "2.5.29.17";
    private static readonly Asn1Tag UriSanTag = new(TagClass.ContextSpecific, tagValue: 6);

    /// <summary>
    /// Extended Key Usage OID required on WorkerProxy server leaf certificates (<c>id-kp-serverAuth</c>).
    /// </summary>
    public static readonly Oid ServerAuthOid = new("1.3.6.1.5.5.7.3.1", "Server Authentication");

    /// <summary>
    /// Extended Key Usage OID required on Runtime client leaf certificates (<c>id-kp-clientAuth</c>).
    /// </summary>
    public static readonly Oid ClientAuthOid = new("1.3.6.1.5.5.7.3.2", "Client Authentication");

    /// <summary>
    /// Creates fail-closed TLS 1.3 client authentication options for Runtime outbound connections to WorkerProxy.
    /// </summary>
    public static SslClientAuthenticationOptions CreateClientSslOptions(MtlsCredentials credentials)
    {
        return new SslClientAuthenticationOptions
        {
            EnabledSslProtocols = SslProtocols.Tls13,
            ClientCertificates = new X509CertificateCollection { credentials.LeafCertificate },
            // Set both ClientCertificates and LocalCertificateSelectionCallback so SslStream never filters
            // out the leaf certificate based on server issuer-DN hints.
            LocalCertificateSelectionCallback = (_, _, _, _, _) => credentials.LeafCertificate,
            CertificateChainPolicy = CreateChainPolicy(credentials.TrustBundle, ServerAuthOid),
            RemoteCertificateValidationCallback = (_, certificate, _, sslPolicyErrors) =>
                ValidatePeerCertificate(certificate, sslPolicyErrors, credentials.ExpectedPeerSpiffeId, ServerAuthOid),
        };
    }

    /// <summary>
    /// Creates fail-closed TLS 1.3 server authentication options for WorkerProxy inbound listeners from Runtime.
    /// </summary>
    public static SslServerAuthenticationOptions CreateServerSslOptions(MtlsCredentials credentials)
    {
        return new SslServerAuthenticationOptions
        {
            ServerCertificateContext = credentials.ServerCertificateContext,
            ClientCertificateRequired = true,
            EnabledSslProtocols = SslProtocols.Tls13,
            CertificateChainPolicy = CreateChainPolicy(credentials.TrustBundle, ClientAuthOid),
            RemoteCertificateValidationCallback = (_, certificate, _, sslPolicyErrors) =>
                ValidatePeerCertificate(certificate, sslPolicyErrors, credentials.ExpectedPeerSpiffeId, ClientAuthOid),
        };
    }

    /// <summary>
    /// Validates the peer leaf certificate after <see cref="X509ChainPolicy"/> verification:
    /// rejects all errors except name mismatch, verifies non-CA leaf and required EKU presence, and enforces an exact single SPIFFE URI SAN.
    /// </summary>
    public static bool ValidatePeerCertificate(
        X509Certificate? certificate,
        SslPolicyErrors sslPolicyErrors,
        string expectedPeerSpiffeId,
        Oid requiredPeerEku)
    {
        if (certificate is not X509Certificate2 peer
            || (sslPolicyErrors & ~SslPolicyErrors.RemoteCertificateNameMismatch) != SslPolicyErrors.None)
        {
            return false;
        }

        bool isCertificateAuthority = peer.Extensions.OfType<X509BasicConstraintsExtension>()
            .Any(extension => extension.CertificateAuthority);

        // ApplicationPolicy accepts a certificate that has no EKU extension, so require the EKU explicitly.
        bool hasRequiredEku = peer.Extensions.OfType<X509EnhancedKeyUsageExtension>()
            .SelectMany(extension => extension.EnhancedKeyUsages.Cast<Oid>())
            .Any(oid => string.Equals(oid.Value, requiredPeerEku.Value, StringComparison.Ordinal));

        try
        {
            return !isCertificateAuthority
                && hasRequiredEku
                && ReadUriSans(peer) is [string uri]
                && string.Equals(uri, expectedPeerSpiffeId, StringComparison.Ordinal);
        }
        catch (AsnContentException)
        {
            return false;
        }
    }

    // Trusts only the pod's Regional CA bundle. X509Chain evaluates validity against the current time for each handshake.
    private static X509ChainPolicy CreateChainPolicy(X509Certificate2Collection trustBundle, Oid requiredPeerEku)
    {
        X509ChainPolicy policy = new()
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck,
            DisableCertificateDownloads = true,
        };
        policy.CustomTrustStore.AddRange(trustBundle);
        policy.ApplicationPolicy.Add(requiredPeerEku);

        return policy;
    }

    // .NET exposes DNS and IP subject alternative names, but not URIs.
    private static List<string> ReadUriSans(X509Certificate2 certificate)
    {
        List<string> uris = [];
        foreach (X509Extension extension in certificate.Extensions)
        {
            if (!string.Equals(extension.Oid?.Value, SubjectAlternativeNameOid, StringComparison.Ordinal))
            {
                continue;
            }

            AsnReader reader = new(extension.RawData, AsnEncodingRules.DER);
            AsnReader generalNames = reader.ReadSequence();
            reader.ThrowIfNotEmpty();
            while (generalNames.HasData)
            {
                if (generalNames.PeekTag().HasSameClassAndValue(UriSanTag))
                {
                    uris.Add(generalNames.ReadCharacterString(UniversalTagNumber.IA5String, UriSanTag));
                }
                else
                {
                    generalNames.ReadEncodedValue();
                }
            }
        }

        return uris;
    }
}
