// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

#nullable enable

namespace Azure.Functions.Mtls;

/// <summary>
/// PEM inputs for <see cref="MtlsCredentials"/>. This is also the <c>mtls</c> payload of <c>PUT /admin/worker/assignment</c>.
/// </summary>
internal sealed record MtlsCredentialData
{
    public string? LeafCertificatePem { get; init; }

    public string? LeafPrivateKeyPem { get; init; }

    public string?[]? CaTrustBundlePem { get; init; }

    public string? ExpectedPeerSpiffeId { get; init; }

    // A record prints every property by default, which would expose the private key.
    public override string ToString() => nameof(MtlsCredentialData);
}
