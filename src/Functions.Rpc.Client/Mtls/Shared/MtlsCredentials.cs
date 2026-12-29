// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;

namespace Azure.Functions.Mtls;

/// <summary>
/// Holds loaded in-memory X.509 mTLS credentials for mutual authentication between Runtime and WorkerProxy.
/// </summary>
internal sealed class MtlsCredentials : IDisposable
{
    private readonly MtlsCredentialData _data;
    private readonly Lazy<SslStreamCertificateContext> _serverCertificateContext;

    private MtlsCredentials(MtlsCredentialData data, X509Certificate2 leafCertificate, X509Certificate2Collection trustBundle)
    {
        _data = data;
        LeafCertificate = leafCertificate;
        TrustBundle = trustBundle;
        _serverCertificateContext = new(
            () => SslStreamCertificateContext.Create(leafCertificate, additionalCertificates: null, offline: true),
            LazyThreadSafetyMode.PublicationOnly);
    }

    public X509Certificate2 LeafCertificate { get; }

    public X509Certificate2Collection TrustBundle { get; }

    public string ExpectedPeerSpiffeId => _data.ExpectedPeerSpiffeId!;

    public SslStreamCertificateContext ServerCertificateContext => _serverCertificateContext.Value;

    /// <summary>
    /// Loads the leaf certificate, private key, and CA trust bundle completely in memory.
    /// </summary>
    /// <param name="data">The PEM inputs.</param>
    /// <param name="credentials">The loaded credentials, owned by the caller.</param>
    /// <param name="invalidFields">
    /// Every missing or blank field or, when all are present, the first field that cannot be loaded.
    /// <c>Missing</c> is <see langword="false"/> for a value that was supplied but is invalid.
    /// </param>
    public static bool TryLoad(
        MtlsCredentialData data,
        [NotNullWhen(true)] out MtlsCredentials? credentials,
        out IReadOnlyList<(string Field, bool Missing)> invalidFields)
    {
        credentials = null;
        invalidFields = FindIncompleteFields(data);
        if (invalidFields.Count > 0)
        {
            return false;
        }

        X509Certificate2? leafCertificate = null;
        X509Certificate2Collection trustBundle = [];
        try
        {
            // An unreadable or mismatched private key is also reported against the certificate.
            invalidFields = [("leafCertificatePem", false)];
            leafCertificate = LoadLeafCertificateWithPrivateKey(data.LeafCertificatePem!, data.LeafPrivateKeyPem!);

            invalidFields = [("caTrustBundlePem", false)];
            foreach (string? caPem in data.CaTrustBundlePem!)
            {
                int expectedCount = trustBundle.Count + 1;
                trustBundle.ImportFromPem(caPem);
                if (trustBundle.Count != expectedCount)
                {
                    return false;
                }
            }

            credentials = new MtlsCredentials(data, leafCertificate, trustBundle);
            invalidFields = [];

            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or CryptographicException)
        {
            return false;
        }
        finally
        {
            if (credentials is null)
            {
                DisposeAll(leafCertificate, trustBundle);
            }
        }
    }

    /// <summary>
    /// Compares every PEM input and the expected peer ordinally, for idempotent assignment replay.
    /// </summary>
    public bool IsEquivalentTo(MtlsCredentials other)
    {
        return string.Equals(_data.LeafCertificatePem, other._data.LeafCertificatePem, StringComparison.Ordinal)
            && string.Equals(_data.LeafPrivateKeyPem, other._data.LeafPrivateKeyPem, StringComparison.Ordinal)
            && string.Equals(_data.ExpectedPeerSpiffeId, other._data.ExpectedPeerSpiffeId, StringComparison.Ordinal)
            && _data.CaTrustBundlePem!.SequenceEqual(other._data.CaTrustBundlePem!, StringComparer.Ordinal);
    }

    public void Dispose()
    {
        DisposeAll(LeafCertificate, TrustBundle);
    }

    private static List<(string Field, bool Missing)> FindIncompleteFields(MtlsCredentialData data)
    {
        List<(string Field, bool Missing)> fields = [];
        if (string.IsNullOrWhiteSpace(data.LeafCertificatePem))
        {
            fields.Add(("leafCertificatePem", true));
        }

        if (string.IsNullOrWhiteSpace(data.LeafPrivateKeyPem))
        {
            fields.Add(("leafPrivateKeyPem", true));
        }

        if (data.CaTrustBundlePem is null || data.CaTrustBundlePem.Length == 0 || data.CaTrustBundlePem.Any(string.IsNullOrWhiteSpace))
        {
            fields.Add(("caTrustBundlePem", data.CaTrustBundlePem is null));
        }

        if (string.IsNullOrWhiteSpace(data.ExpectedPeerSpiffeId))
        {
            fields.Add(("expectedPeerSpiffeId", true));
        }

        return fields;
    }

    private static X509Certificate2 LoadLeafCertificateWithPrivateKey(string certPem, string keyPem)
    {
        X509Certificate2 pemCertificate = X509Certificate2.CreateFromPem(certPem, keyPem);

        // Split compute runs only on Flex Consumption, which is Linux-only, so production always returns here and
        // the private key stays in process memory. The Windows path below is only for local development and tests.
        if (!OperatingSystem.IsWindows())
        {
            return pemCertificate;
        }

        // Windows SChannel cannot use ephemeral CNG keys from CreateFromPem directly, so round-trip through an
        // in-memory PKCS#12 buffer that is zeroed afterward. The re-imported key stays in the user's key store
        // until the certificate is disposed.
        byte[] pfxBytes = pemCertificate.Export(X509ContentType.Pkcs12);
        try
        {
            return X509CertificateLoader.LoadPkcs12(pfxBytes, password: null);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfxBytes);
            pemCertificate.Dispose();
        }
    }

    private static void DisposeAll(X509Certificate2? leafCertificate, X509Certificate2Collection trustBundle)
    {
        leafCertificate?.Dispose();
        foreach (X509Certificate2 certificate in trustBundle)
        {
            certificate.Dispose();
        }
    }
}
