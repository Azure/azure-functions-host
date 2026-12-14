// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

#nullable enable

namespace Azure.Functions.Mtls;

/// <summary>
/// Maps <see cref="MtlsValidationFailure"/> codes to safe diagnostic messages containing no secret material.
/// </summary>
internal static class MtlsValidationMessages
{
    public static string GetMessage(MtlsValidationFailure failure)
    {
        return failure switch
        {
            MtlsValidationFailure.None => string.Empty,
            MtlsValidationFailure.MissingCredentials => "mTLS credentials are required.",
            MtlsValidationFailure.MissingLeafCertificate => "mTLS leafCertificatePem is required.",
            MtlsValidationFailure.MissingLeafPrivateKey => "mTLS leafPrivateKeyPem is required.",
            MtlsValidationFailure.MissingCaTrustBundle => "mTLS caTrustBundlePem is required.",
            MtlsValidationFailure.EmptyCaTrustBundle => "mTLS caTrustBundlePem must contain at least one certificate.",
            MtlsValidationFailure.MissingCaCertificateEntry => "mTLS caTrustBundlePem entries must be non-empty.",
            MtlsValidationFailure.MissingExpectedPeerSpiffeId => "mTLS expectedPeerSpiffeId is required.",
            MtlsValidationFailure.InvalidExpectedPeerSpiffeId => "mTLS expectedPeerSpiffeId must be a valid spiffe:// URI.",
            MtlsValidationFailure.InvalidLeafCertificate => "mTLS leafCertificatePem is not a valid X.509 certificate PEM.",
            MtlsValidationFailure.InvalidLeafPrivateKey => "mTLS leafPrivateKeyPem is not a valid private key PEM.",
            MtlsValidationFailure.LeafKeyMismatch => "mTLS leafPrivateKeyPem does not match leafCertificatePem.",
            MtlsValidationFailure.InvalidCaCertificate => "mTLS caTrustBundlePem contains an invalid X.509 certificate PEM.",
            _ => "mTLS credentials are invalid.",
        };
    }
}
