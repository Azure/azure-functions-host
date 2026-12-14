// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

namespace Azure.Functions.WorkerProxy.Management;

/// <summary>
/// Wire payload for WorkerProxy mTLS credentials delivered inside <c>PUT /admin/worker/assignment</c>.
/// </summary>
internal sealed class WorkerMtlsRequest
{
    public string? LeafCertificatePem { get; init; }

    public string? LeafPrivateKeyPem { get; init; }

    public string?[]? CaTrustBundlePem { get; init; }

    public string? ExpectedPeerSpiffeId { get; init; }

    /// <inheritdoc />
    public override string ToString()
    {
        return nameof(WorkerMtlsRequest);
    }
}
