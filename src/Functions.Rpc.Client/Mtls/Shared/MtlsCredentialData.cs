// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

#nullable enable

using System;
using System.Collections.Immutable;

namespace Azure.Functions.Mtls;

/// <summary>
/// Captures immutable PEM mTLS credential inputs for validation, loading, and assignment replay equality.
/// </summary>
internal sealed class MtlsCredentialData
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MtlsCredentialData"/> class.
    /// </summary>
    public MtlsCredentialData(
        string leafCertificatePem,
        string leafPrivateKeyPem,
        ImmutableArray<string> caTrustBundlePem,
        string expectedPeerSpiffeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leafCertificatePem);
        ArgumentException.ThrowIfNullOrWhiteSpace(leafPrivateKeyPem);
        if (caTrustBundlePem.IsDefaultOrEmpty)
        {
            throw new ArgumentException("At least one CA trust bundle certificate PEM is required.", nameof(caTrustBundlePem));
        }

        foreach (string caPem in caTrustBundlePem)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(caPem);
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(expectedPeerSpiffeId);

        LeafCertificatePem = leafCertificatePem;
        LeafPrivateKeyPem = leafPrivateKeyPem;
        CaTrustBundlePem = caTrustBundlePem;
        ExpectedPeerSpiffeId = expectedPeerSpiffeId;
    }

    public string LeafCertificatePem { get; }

    public string LeafPrivateKeyPem { get; }

    public ImmutableArray<string> CaTrustBundlePem { get; }

    public string ExpectedPeerSpiffeId { get; }

    /// <summary>
    /// Compares all credential fields using ordinal equality for idempotent assignment replay checks.
    /// </summary>
    public bool IsEquivalentTo(MtlsCredentialData other)
    {
        ArgumentNullException.ThrowIfNull(other);

        if (!string.Equals(LeafCertificatePem, other.LeafCertificatePem, StringComparison.Ordinal)
            || !string.Equals(LeafPrivateKeyPem, other.LeafPrivateKeyPem, StringComparison.Ordinal)
            || !string.Equals(ExpectedPeerSpiffeId, other.ExpectedPeerSpiffeId, StringComparison.Ordinal)
            || CaTrustBundlePem.Length != other.CaTrustBundlePem.Length)
        {
            return false;
        }

        for (int i = 0; i < CaTrustBundlePem.Length; i++)
        {
            if (!string.Equals(CaTrustBundlePem[i], other.CaTrustBundlePem[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc />
    public override string ToString()
    {
        return nameof(MtlsCredentialData);
    }
}
