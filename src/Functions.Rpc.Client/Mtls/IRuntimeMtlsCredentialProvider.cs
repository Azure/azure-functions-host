// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

#nullable enable

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Azure.Functions.Rpc.Client;

/// <summary>
/// Validates and stores in-memory Runtime mTLS credentials delivered during split-compute specialization.
/// </summary>
public interface IRuntimeMtlsCredentialProvider
{
    /// <summary>
    /// Gets a value indicating whether Runtime mTLS credentials have been loaded.
    /// </summary>
    bool IsReady { get; }

    /// <summary>
    /// Validates raw mTLS credential fields and PEM payloads without retaining certificate handles or logging secrets.
    /// </summary>
    /// <param name="leafCertificatePem">The PEM-encoded Runtime leaf client certificate.</param>
    /// <param name="leafPrivateKeyPem">The PEM-encoded private key matching <paramref name="leafCertificatePem"/>.</param>
    /// <param name="caTrustBundlePem">The PEM-encoded Regional CA trust bundle certificate(s).</param>
    /// <param name="expectedPeerSpiffeId">The expected WorkerProxy SPIFFE URI SAN.</param>
    /// <param name="error">A safe validation error message containing no secret material when validation fails.</param>
    /// <returns><see langword="true"/> when the credentials are valid; otherwise, <see langword="false"/>.</returns>
    bool TryValidate(
        string? leafCertificatePem,
        string? leafPrivateKeyPem,
        IReadOnlyList<string?>? caTrustBundlePem,
        string? expectedPeerSpiffeId,
        [NotNullWhen(false)] out string? error);

    /// <summary>
    /// Loads validated mTLS credentials in memory and signals waiters that outbound WorkerProxy mTLS connections may proceed.
    /// </summary>
    /// <param name="leafCertificatePem">The PEM-encoded Runtime leaf client certificate.</param>
    /// <param name="leafPrivateKeyPem">The PEM-encoded private key matching <paramref name="leafCertificatePem"/>.</param>
    /// <param name="caTrustBundlePem">The PEM-encoded Regional CA trust bundle certificate(s).</param>
    /// <param name="expectedPeerSpiffeId">The expected WorkerProxy SPIFFE URI SAN.</param>
    void SetCredentials(
        string? leafCertificatePem,
        string? leafPrivateKeyPem,
        IReadOnlyList<string?>? caTrustBundlePem,
        string? expectedPeerSpiffeId);
}
