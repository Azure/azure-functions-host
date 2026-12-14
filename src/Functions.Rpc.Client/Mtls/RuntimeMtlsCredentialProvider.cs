// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Azure.Functions.Mtls;

namespace Azure.Functions.Rpc.Client;

/// <summary>
/// Owns the Runtime pod's in-memory mTLS credentials and coordinates readiness with outbound WorkerProxy links.
/// </summary>
internal sealed class RuntimeMtlsCredentialProvider : IRuntimeMtlsCredentialProvider, IDisposable
{
    private readonly Lock _syncLock = new();
    private readonly TaskCompletionSource<MtlsCredentials> _credentialsReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private MtlsCredentials? _credentials;
    private bool _disposed;

    /// <inheritdoc />
    public bool IsReady
    {
        get
        {
            lock (_syncLock)
            {
                return !_disposed && _credentials is not null;
            }
        }
    }

    /// <inheritdoc />
    public bool TryValidate(
        string? leafCertificatePem,
        string? leafPrivateKeyPem,
        IReadOnlyList<string?>? caTrustBundlePem,
        string? expectedPeerSpiffeId,
        [NotNullWhen(false)] out string? error)
    {
        if (!MtlsCredentials.TryValidateFields(
            leafCertificatePem,
            leafPrivateKeyPem,
            caTrustBundlePem,
            expectedPeerSpiffeId,
            out MtlsCredentialData? data,
            out MtlsValidationFailure failure))
        {
            error = MtlsValidationMessages.GetMessage(failure);
            return false;
        }

        if (!MtlsCredentials.TryValidate(data, out failure))
        {
            error = MtlsValidationMessages.GetMessage(failure);
            return false;
        }

        error = null;

        return true;
    }

    /// <inheritdoc />
    public void SetCredentials(
        string? leafCertificatePem,
        string? leafPrivateKeyPem,
        IReadOnlyList<string?>? caTrustBundlePem,
        string? expectedPeerSpiffeId)
    {
        if (!MtlsCredentials.TryValidateFields(
            leafCertificatePem,
            leafPrivateKeyPem,
            caTrustBundlePem,
            expectedPeerSpiffeId,
            out MtlsCredentialData? data,
            out MtlsValidationFailure failure))
        {
            throw new InvalidOperationException(MtlsValidationMessages.GetMessage(failure));
        }

        if (!MtlsCredentials.TryLoad(data, out MtlsCredentials? loaded, out failure))
        {
            throw new InvalidOperationException(MtlsValidationMessages.GetMessage(failure));
        }

        MtlsCredentials? unused = null;
        try
        {
            lock (_syncLock)
            {
                if (_disposed)
                {
                    unused = loaded;
                    throw new ObjectDisposedException(nameof(RuntimeMtlsCredentialProvider));
                }

                if (_credentials is not null)
                {
                    unused = loaded;
                    return;
                }

                _credentials = loaded;
                _credentialsReady.TrySetResult(loaded);
            }
        }
        finally
        {
            unused?.Dispose();
        }
    }

    internal Task<MtlsCredentials> WaitForCredentialsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_syncLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_credentials is { } ready)
            {
                return Task.FromResult(ready);
            }
        }

        return _credentialsReady.Task.WaitAsync(cancellationToken);
    }

    internal bool TryGetCredentials([NotNullWhen(true)] out MtlsCredentials? credentials)
    {
        lock (_syncLock)
        {
            if (_disposed || _credentials is null)
            {
                credentials = null;
                return false;
            }

            credentials = _credentials;
            return true;
        }
    }

    public void Dispose()
    {
        MtlsCredentials? credentials;
        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            credentials = _credentials;
            _credentials = null;
            if (_credentialsReady.TrySetException(new ObjectDisposedException(nameof(RuntimeMtlsCredentialProvider))))
            {
                _ = _credentialsReady.Task.Exception;
            }
        }

        credentials?.Dispose();
    }
}
