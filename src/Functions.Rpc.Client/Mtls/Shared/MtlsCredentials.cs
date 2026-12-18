// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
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
    private SslStreamCertificateContext? _serverCertificateContext;
    private X509ChainPolicy? _serverChainPolicy;

    private MtlsCredentials(
        X509Certificate2 leafCertificate,
        X509Certificate2Collection trustBundle,
        string expectedPeerSpiffeId)
    {
        LeafCertificate = leafCertificate;
        TrustBundle = trustBundle;
        ExpectedPeerSpiffeId = expectedPeerSpiffeId;
    }

    public X509Certificate2 LeafCertificate { get; }

    public X509Certificate2Collection TrustBundle { get; }

    public string ExpectedPeerSpiffeId { get; }

    /// <summary>
    /// Checks structural presence of the required mTLS wire fields without performing cryptographic parsing.
    /// </summary>
    public static bool TryValidatePresence(
        string? leafCertificatePem,
        string? leafPrivateKeyPem,
        IReadOnlyList<string?>? caTrustBundlePem,
        string? expectedPeerSpiffeId,
        [NotNullWhen(false)] out string? invalidField)
    {
        if (string.IsNullOrWhiteSpace(leafCertificatePem))
        {
            invalidField = "leafCertificatePem";
            return false;
        }

        if (string.IsNullOrWhiteSpace(leafPrivateKeyPem))
        {
            invalidField = "leafPrivateKeyPem";
            return false;
        }

        if (caTrustBundlePem is null || caTrustBundlePem.Count == 0)
        {
            invalidField = "caTrustBundlePem";
            return false;
        }

        for (int i = 0; i < caTrustBundlePem.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(caTrustBundlePem[i]))
            {
                invalidField = "caTrustBundlePem";
                return false;
            }
        }

        if (string.IsNullOrWhiteSpace(expectedPeerSpiffeId))
        {
            invalidField = "expectedPeerSpiffeId";
            return false;
        }

        invalidField = null;

        return true;
    }

    /// <summary>
    /// Loads leaf certificate, private key, and CA trust bundle completely in memory in a single pass.
    /// </summary>
    public static bool TryLoad(
        string? leafCertificatePem,
        string? leafPrivateKeyPem,
        IReadOnlyList<string?>? caTrustBundlePem,
        string? expectedPeerSpiffeId,
        [NotNullWhen(true)] out MtlsCredentials? credentials,
        [NotNullWhen(false)] out string? invalidField)
    {
        credentials = null;
        if (!TryValidatePresence(leafCertificatePem, leafPrivateKeyPem, caTrustBundlePem, expectedPeerSpiffeId, out invalidField))
        {
            return false;
        }

        X509Certificate2? leafCertificate = null;
        X509Certificate2Collection trustBundle = [];

        try
        {
            try
            {
                leafCertificate = LoadLeafCertificateWithPrivateKey(leafCertificatePem!, leafPrivateKeyPem!);
            }
            catch (Exception exception) when (exception is ArgumentException or CryptographicException)
            {
                invalidField = "leafCertificatePem";
                return false;
            }

            if (!leafCertificate.HasPrivateKey)
            {
                invalidField = "leafPrivateKeyPem";
                DisposeAll(leafCertificate, trustBundle);
                return false;
            }

            for (int i = 0; i < caTrustBundlePem!.Count; i++)
            {
                X509Certificate2Collection parsed = [];
                try
                {
                    parsed.ImportFromPem(caTrustBundlePem[i]!);
                    if (parsed.Count != 1)
                    {
                        DisposeCollection(parsed);
                        invalidField = "caTrustBundlePem";
                        DisposeAll(leafCertificate, trustBundle);
                        return false;
                    }

                    trustBundle.Add(parsed[0]);
                }
                catch (Exception exception) when (exception is ArgumentException or CryptographicException)
                {
                    DisposeCollection(parsed);
                    invalidField = "caTrustBundlePem";
                    DisposeAll(leafCertificate, trustBundle);
                    return false;
                }
            }

            credentials = new MtlsCredentials(leafCertificate, trustBundle, expectedPeerSpiffeId!);
            leafCertificate = null;
            invalidField = null;

            return true;
        }
        catch
        {
            DisposeAll(leafCertificate, trustBundle);
            throw;
        }
    }

    internal SslStreamCertificateContext GetServerCertificateContext()
    {
        SslStreamCertificateContext? context = Volatile.Read(ref _serverCertificateContext);
        if (context is null)
        {
            SslStreamCertificateContext created = SslStreamCertificateContext.Create(
                LeafCertificate,
                additionalCertificates: null,
                offline: true);
            context = Interlocked.CompareExchange(ref _serverCertificateContext, created, null) ?? created;
        }

        return context;
    }

    internal X509ChainPolicy GetServerChainPolicy()
    {
        X509ChainPolicy? policy = Volatile.Read(ref _serverChainPolicy);
        if (policy is null)
        {
            X509ChainPolicy created = MtlsCertificateValidator.CreateChainPolicy(TrustBundle, MtlsCertificateValidator.ClientAuthOid);
            policy = Interlocked.CompareExchange(ref _serverChainPolicy, created, null) ?? created;
        }

        return policy;
    }

    public void Dispose()
    {
        DisposeAll(LeafCertificate, TrustBundle);
    }

    /// <inheritdoc />
    public override string ToString()
    {
        return nameof(MtlsCredentials);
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
        DisposeCollection(trustBundle);
    }

    private static void DisposeCollection(X509Certificate2Collection collection)
    {
        foreach (X509Certificate2 certificate in collection)
        {
            certificate.Dispose();
        }

        collection.Clear();
    }
}
