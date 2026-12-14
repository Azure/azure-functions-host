// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

#nullable enable

using System;
using System.Formats.Asn1;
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
    private const string SpiffeScheme = "spiffe";
    private const string SpiffePrefix = "spiffe://";
    private const string SubjectAlternativeNameOid = "2.5.29.17";
    private static readonly Asn1Tag UriSanTag = new(TagClass.ContextSpecific, tagValue: 6, isConstructed: false);

    /// <summary>
    /// Extended Key Usage OID required on WorkerProxy server leaf certificates (<c>id-kp-serverAuth</c>).
    /// </summary>
    public static readonly Oid ServerAuthOid = new("1.3.6.1.5.5.7.3.1", "Server Authentication");

    /// <summary>
    /// Extended Key Usage OID required on Runtime client leaf certificates (<c>id-kp-clientAuth</c>).
    /// </summary>
    public static readonly Oid ClientAuthOid = new("1.3.6.1.5.5.7.3.2", "Client Authentication");

    /// <summary>
    /// Checks whether a string is a syntactically valid SPIFFE ID URI with a trust domain and workload path.
    /// </summary>
    public static bool IsValidSpiffeId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)
            || !string.Equals(value, value.Trim(), StringComparison.Ordinal)
            || !value.StartsWith(SpiffePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        return string.Equals(uri.Scheme, SpiffeScheme, StringComparison.Ordinal)
            && !string.IsNullOrEmpty(uri.Host)
            && uri.Port == -1
            && string.IsNullOrEmpty(uri.UserInfo)
            && string.IsNullOrEmpty(uri.Query)
            && string.IsNullOrEmpty(uri.Fragment)
            && uri.AbsolutePath.Length > 1;
    }

    /// <summary>
    /// Builds an in-memory custom-root <see cref="X509ChainPolicy"/> scoped exclusively to the pod's Regional CA trust bundle.
    /// </summary>
    public static X509ChainPolicy CreateChainPolicy(X509Certificate2Collection trustBundle, Oid requiredPeerEku)
    {
        ArgumentNullException.ThrowIfNull(trustBundle);
        ArgumentNullException.ThrowIfNull(requiredPeerEku);

        X509ChainPolicy policy = new()
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck,
            DisableCertificateDownloads = true,
            VerificationTimeIgnored = true,
        };
        policy.CustomTrustStore.AddRange(trustBundle);
        policy.ApplicationPolicy.Add(requiredPeerEku);

        return policy;
    }

    /// <summary>
    /// Creates fail-closed TLS 1.3 client authentication options for Runtime outbound connections to WorkerProxy.
    /// </summary>
    public static SslClientAuthenticationOptions CreateClientSslOptions(MtlsCredentials credentials)
    {
        ArgumentNullException.ThrowIfNull(credentials);

        X509Certificate2 leafCertificate = credentials.LeafCertificate;

        return new SslClientAuthenticationOptions
        {
            EnabledSslProtocols = SslProtocols.Tls13,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            ClientCertificates = new X509CertificateCollection { leafCertificate },
            // Set both ClientCertificates and LocalCertificateSelectionCallback so SslStream never filters
            // out the leaf certificate based on server issuer-DN hints.
            LocalCertificateSelectionCallback = (_, _, _, _, _) => leafCertificate,
            CertificateChainPolicy = CreateChainPolicy(credentials.TrustBundle, ServerAuthOid),
            RemoteCertificateValidationCallback = (_, certificate, chain, sslPolicyErrors) =>
                ValidatePeerCertificate(certificate, chain, sslPolicyErrors, credentials.ExpectedPeerSpiffeId, ServerAuthOid),
        };
    }

    /// <summary>
    /// Creates fail-closed TLS 1.3 server authentication options for WorkerProxy inbound listeners from Runtime.
    /// </summary>
    public static SslServerAuthenticationOptions CreateServerSslOptions(MtlsCredentials credentials)
    {
        ArgumentNullException.ThrowIfNull(credentials);

        return new SslServerAuthenticationOptions
        {
            ServerCertificate = credentials.LeafCertificate,
            ClientCertificateRequired = true,
            EnabledSslProtocols = SslProtocols.Tls13,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            CertificateChainPolicy = CreateChainPolicy(credentials.TrustBundle, ClientAuthOid),
            RemoteCertificateValidationCallback = (_, certificate, chain, sslPolicyErrors) =>
                ValidatePeerCertificate(certificate, chain, sslPolicyErrors, credentials.ExpectedPeerSpiffeId, ClientAuthOid),
        };
    }

    /// <summary>
    /// Validates the peer leaf certificate after <see cref="X509ChainPolicy"/> verification:
    /// rejects all errors except name mismatch, verifies non-CA leaf and required EKU, and enforces an exact single SPIFFE URI SAN.
    /// </summary>
    public static bool ValidatePeerCertificate(
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors sslPolicyErrors,
        string expectedPeerSpiffeId,
        Oid requiredPeerEku)
    {
        if (certificate is not X509Certificate2 cert2
            || string.IsNullOrEmpty(expectedPeerSpiffeId)
            || requiredPeerEku is null
            || (sslPolicyErrors & ~SslPolicyErrors.RemoteCertificateNameMismatch) != SslPolicyErrors.None)
        {
            return false;
        }

        bool hasRequiredEku = false;
        string? matchedUri = null;

        foreach (X509Extension extension in cert2.Extensions)
        {
            if (extension is X509BasicConstraintsExtension basicConstraints && basicConstraints.CertificateAuthority)
            {
                return false;
            }

            if (extension is X509EnhancedKeyUsageExtension ekuExtension)
            {
                foreach (Oid oid in ekuExtension.EnhancedKeyUsages)
                {
                    if (string.Equals(oid.Value, requiredPeerEku.Value, StringComparison.Ordinal))
                    {
                        hasRequiredEku = true;
                        break;
                    }
                }
            }

            if (extension is X509SubjectAlternativeNameExtension
                || string.Equals(extension.Oid?.Value, SubjectAlternativeNameOid, StringComparison.Ordinal))
            {
                if (!TryReadSingleUriSan(extension.RawData, ref matchedUri))
                {
                    return false;
                }
            }
        }

        if (!hasRequiredEku)
        {
            return false;
        }

        return string.Equals(matchedUri, expectedPeerSpiffeId, StringComparison.Ordinal);
    }

    private static bool TryReadSingleUriSan(byte[] rawData, ref string? matchedUri)
    {
        try
        {
            AsnReader reader = new(rawData, AsnEncodingRules.DER);
            AsnReader generalNames = reader.ReadSequence();
            reader.ThrowIfNotEmpty();

            while (generalNames.HasData)
            {
                Asn1Tag tag = generalNames.PeekTag();
                if (tag.TagClass == TagClass.ContextSpecific && tag.TagValue == 6)
                {
                    if (tag.IsConstructed)
                    {
                        return false;
                    }

                    string uri = generalNames.ReadCharacterString(UniversalTagNumber.IA5String, UriSanTag);
                    if (matchedUri is not null)
                    {
                        return false;
                    }

                    matchedUri = uri;
                }
                else
                {
                    generalNames.ReadEncodedValue();
                }
            }

            return true;
        }
        catch (AsnContentException)
        {
            return false;
        }
    }
}
