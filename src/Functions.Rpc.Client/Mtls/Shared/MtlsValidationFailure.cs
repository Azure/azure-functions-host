// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

#nullable enable

namespace Azure.Functions.Mtls;

/// <summary>
/// Identifies why an mTLS credential payload failed validation or loading without exposing secret material.
/// </summary>
internal enum MtlsValidationFailure
{
    None,
    MissingCredentials,
    MissingLeafCertificate,
    MissingLeafPrivateKey,
    MissingCaTrustBundle,
    EmptyCaTrustBundle,
    MissingCaCertificateEntry,
    MissingExpectedPeerSpiffeId,
    InvalidExpectedPeerSpiffeId,
    InvalidLeafCertificate,
    InvalidLeafPrivateKey,
    LeafKeyMismatch,
    InvalidCaCertificate,
}
