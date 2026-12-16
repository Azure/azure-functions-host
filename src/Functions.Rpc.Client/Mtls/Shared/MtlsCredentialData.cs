// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

#nullable enable

using System;
using System.Collections.Immutable;

namespace Azure.Functions.Mtls;

/// <summary>
/// Captures immutable PEM mTLS credential inputs for assignment replay equality.
/// </summary>
internal sealed class MtlsCredentialData(
    string leafCertificatePem,
    string leafPrivateKeyPem,
    ImmutableArray<string> caTrustBundlePem,
    string expectedPeerSpiffeId)
{
    public string LeafCertificatePem { get; } = leafCertificatePem;

    public string LeafPrivateKeyPem { get; } = leafPrivateKeyPem;

    public ImmutableArray<string> CaTrustBundlePem { get; } = caTrustBundlePem;

    public string ExpectedPeerSpiffeId { get; } = expectedPeerSpiffeId;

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
