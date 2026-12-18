// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Azure.Functions.Mtls;

namespace Azure.Functions.Rpc.Client;

/// <summary>
/// Owns the Runtime pod's in-memory mTLS credentials and coordinates readiness with outbound WorkerProxy links.
/// </summary>
internal sealed class RuntimeMtlsCredentialProvider : IDisposable
{
    private readonly Lock _syncLock = new();
    private readonly TaskCompletionSource<MtlsCredentials> _credentialsReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private MtlsCredentials? _credentials;
    private bool _disposed;

    internal void Load(
        string? leafCertificatePem,
        string? leafPrivateKeyPem,
        IReadOnlyList<string?>? caTrustBundlePem,
        string? expectedPeerSpiffeId)
    {
        if (!MtlsCredentials.TryLoad(
            leafCertificatePem,
            leafPrivateKeyPem,
            caTrustBundlePem,
            expectedPeerSpiffeId,
            out MtlsCredentials? loaded,
            out string? invalidField))
        {
            WorkerLinkException failure = new(
                WorkerLinkFailureReason.Unavailable,
                $"Runtime workerMtls ({invalidField}) is invalid.");
            lock (_syncLock)
            {
                if (_credentialsReady.TrySetException(failure))
                {
                    _ = _credentialsReady.Task.Exception;
                }
            }

            throw failure;
        }

        try
        {
            lock (_syncLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _credentials = loaded;
                loaded = null;
                _credentialsReady.TrySetResult(_credentials);
            }
        }
        finally
        {
            loaded?.Dispose();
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
