// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Azure.Functions.Mtls;

/// <summary>
/// Holds loaded in-memory X.509 mTLS credentials for mutual authentication between Runtime and WorkerProxy.
/// </summary>
internal sealed class MtlsCredentials : IDisposable
{
    private const string CertificatePemLabel = "CERTIFICATE";
    private const string Pkcs8PrivateKeyPemLabel = "PRIVATE KEY";
    private const string EcPrivateKeyPemLabel = "EC PRIVATE KEY";
    private const string RsaPrivateKeyPemLabel = "RSA PRIVATE KEY";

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
    /// Validates raw mTLS wire fields and constructs immutable <see cref="MtlsCredentialData"/> when valid.
    /// </summary>
    public static bool TryValidateFields(
        string? leafCertificatePem,
        string? leafPrivateKeyPem,
        IReadOnlyList<string?>? caTrustBundlePem,
        string? expectedPeerSpiffeId,
        [NotNullWhen(true)] out MtlsCredentialData? data,
        out MtlsValidationFailure failure)
    {
        data = null;

        if (string.IsNullOrWhiteSpace(leafCertificatePem))
        {
            failure = MtlsValidationFailure.MissingLeafCertificate;
            return false;
        }

        if (string.IsNullOrWhiteSpace(leafPrivateKeyPem))
        {
            failure = MtlsValidationFailure.MissingLeafPrivateKey;
            return false;
        }

        if (caTrustBundlePem is null)
        {
            failure = MtlsValidationFailure.MissingCaTrustBundle;
            return false;
        }

        if (caTrustBundlePem.Count == 0)
        {
            failure = MtlsValidationFailure.EmptyCaTrustBundle;
            return false;
        }

        ImmutableArray<string>.Builder caBuilder = ImmutableArray.CreateBuilder<string>(caTrustBundlePem.Count);
        for (int i = 0; i < caTrustBundlePem.Count; i++)
        {
            string? entry = caTrustBundlePem[i];
            if (string.IsNullOrWhiteSpace(entry))
            {
                failure = MtlsValidationFailure.MissingCaCertificateEntry;
                return false;
            }

            caBuilder.Add(entry);
        }

        if (string.IsNullOrWhiteSpace(expectedPeerSpiffeId))
        {
            failure = MtlsValidationFailure.MissingExpectedPeerSpiffeId;
            return false;
        }

        if (!MtlsCertificateValidator.IsValidSpiffeId(expectedPeerSpiffeId))
        {
            failure = MtlsValidationFailure.InvalidExpectedPeerSpiffeId;
            return false;
        }

        data = new MtlsCredentialData(
            leafCertificatePem,
            leafPrivateKeyPem,
            caBuilder.MoveToImmutable(),
            expectedPeerSpiffeId);
        failure = MtlsValidationFailure.None;

        return true;
    }

    /// <summary>
    /// Validates that the supplied credential data parses cleanly into usable X.509 credentials without retaining handles.
    /// </summary>
    public static bool TryValidate(MtlsCredentialData? data, out MtlsValidationFailure failure)
    {
        if (!TryLoad(data, out MtlsCredentials? credentials, out failure))
        {
            return false;
        }

        credentials.Dispose();

        return true;
    }

    /// <summary>
    /// Loads leaf certificate, private key, and CA trust bundle completely in memory.
    /// </summary>
    public static bool TryLoad(
        MtlsCredentialData? data,
        [NotNullWhen(true)] out MtlsCredentials? credentials,
        out MtlsValidationFailure failure)
    {
        credentials = null;

        if (data is null)
        {
            failure = MtlsValidationFailure.MissingCredentials;
            return false;
        }

        if (!MtlsCertificateValidator.IsValidSpiffeId(data.ExpectedPeerSpiffeId))
        {
            failure = MtlsValidationFailure.InvalidExpectedPeerSpiffeId;
            return false;
        }

        if (!HasSinglePemBlock(data.LeafCertificatePem, CertificatePemLabel))
        {
            failure = MtlsValidationFailure.InvalidLeafCertificate;
            return false;
        }

        if (!HasSinglePrivateKeyPemBlock(data.LeafPrivateKeyPem))
        {
            failure = MtlsValidationFailure.InvalidLeafPrivateKey;
            return false;
        }

        X509Certificate2? leafCertificate = null;
        X509Certificate2Collection trustBundle = [];

        try
        {
            try
            {
                using X509Certificate2 parsedCert = X509Certificate2.CreateFromPem(data.LeafCertificatePem);
            }
            catch (Exception exception) when (exception is ArgumentException or CryptographicException)
            {
                failure = MtlsValidationFailure.InvalidLeafCertificate;
                return false;
            }

            try
            {
                leafCertificate = LoadLeafCertificateWithPrivateKey(data.LeafCertificatePem, data.LeafPrivateKeyPem);
            }
            catch (Exception exception) when (exception is ArgumentException or CryptographicException)
            {
                failure = IsPrivateKeyParseable(data.LeafPrivateKeyPem)
                    ? MtlsValidationFailure.LeafKeyMismatch
                    : MtlsValidationFailure.InvalidLeafPrivateKey;
                return false;
            }

            if (!leafCertificate.HasPrivateKey)
            {
                failure = MtlsValidationFailure.LeafKeyMismatch;
                DisposeAll(leafCertificate, trustBundle);
                return false;
            }

            for (int i = 0; i < data.CaTrustBundlePem.Length; i++)
            {
                string caPem = data.CaTrustBundlePem[i];
                if (!HasSinglePemBlock(caPem, CertificatePemLabel))
                {
                    failure = MtlsValidationFailure.InvalidCaCertificate;
                    DisposeAll(leafCertificate, trustBundle);
                    return false;
                }

                try
                {
                    X509Certificate2 caCert = X509Certificate2.CreateFromPem(caPem);
                    trustBundle.Add(caCert);
                }
                catch (Exception exception) when (exception is ArgumentException or CryptographicException)
                {
                    failure = MtlsValidationFailure.InvalidCaCertificate;
                    DisposeAll(leafCertificate, trustBundle);
                    return false;
                }
            }

            credentials = new MtlsCredentials(leafCertificate, trustBundle, data.ExpectedPeerSpiffeId);
            leafCertificate = null;
            failure = MtlsValidationFailure.None;

            return true;
        }
        catch
        {
            DisposeAll(leafCertificate, trustBundle);
            throw;
        }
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
        if (!OperatingSystem.IsWindows())
        {
            return pemCertificate;
        }

        // Windows SChannel cannot use ephemeral CNG keys from CreateFromPem directly.
        // Round-trip through an ephemeral in-memory PKCS#12 buffer and zero the buffer afterward.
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

    private static bool IsPrivateKeyParseable(string keyPem)
    {
        try
        {
            using ECDsa ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(keyPem);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or CryptographicException)
        {
        }

        try
        {
            using RSA rsa = RSA.Create();
            rsa.ImportFromPem(keyPem);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or CryptographicException)
        {
            return false;
        }
    }

    private static bool HasSinglePrivateKeyPemBlock(string pem)
    {
        return HasSinglePemBlock(pem, Pkcs8PrivateKeyPemLabel)
            || HasSinglePemBlock(pem, EcPrivateKeyPemLabel)
            || HasSinglePemBlock(pem, RsaPrivateKeyPemLabel);
    }

    private static bool HasSinglePemBlock(string pem, string expectedLabel)
    {
        ReadOnlySpan<char> span = pem.AsSpan();
        if (!PemEncoding.TryFind(span, out PemFields fields))
        {
            return false;
        }

        if (!span[fields.Label].Equals(expectedLabel.AsSpan(), StringComparison.Ordinal))
        {
            return false;
        }

        ReadOnlySpan<char> prefix = span[..fields.Location.Start];
        ReadOnlySpan<char> suffix = span[fields.Location.End..];

        return prefix.IsWhiteSpace() && suffix.IsWhiteSpace();
    }

    private static void DisposeAll(X509Certificate2? leafCertificate, X509Certificate2Collection trustBundle)
    {
        leafCertificate?.Dispose();
        foreach (X509Certificate2 caCert in trustBundle)
        {
            caCert.Dispose();
        }

        trustBundle.Clear();
    }
}
