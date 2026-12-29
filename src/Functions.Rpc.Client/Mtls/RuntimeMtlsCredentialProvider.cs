// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using Azure.Functions.Mtls;

namespace Azure.Functions.Rpc.Client;

/// <summary>
/// Owns the Runtime pod's in-memory mTLS credentials and coordinates readiness with outbound WorkerProxy links.
/// </summary>
internal sealed class RuntimeMtlsCredentialProvider : IDisposable
{
    private readonly TaskCompletionSource<MtlsCredentials> _credentials = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Loads the credentials delivered by specialization, which happens at most once. Invalid credentials fail every
    /// waiting and future link immediately.
    /// </summary>
    internal void Load(MtlsCredentialData data)
    {
        if (!MtlsCredentials.TryLoad(data, out MtlsCredentials? loaded, out var invalidFields))
        {
            WorkerLinkException failure = new(
                WorkerLinkFailureReason.Unavailable,
                $"Runtime workerMtls ({invalidFields[0].Field}) is invalid.");
            TryFail(failure);
            throw failure;
        }

        if (!_credentials.TrySetResult(loaded))
        {
            loaded.Dispose();
            throw new InvalidOperationException("Runtime mTLS credentials are already loaded or can no longer be loaded.");
        }
    }

    internal Task<MtlsCredentials> WaitForCredentialsAsync(CancellationToken cancellationToken)
        => _credentials.Task.WaitAsync(cancellationToken);

    public void Dispose()
    {
        if (!TryFail(new ObjectDisposedException(nameof(RuntimeMtlsCredentialProvider)))
            && _credentials.Task.IsCompletedSuccessfully)
        {
            _credentials.Task.Result.Dispose();
        }
    }

    private bool TryFail(Exception exception)
    {
        bool failed = _credentials.TrySetException(exception);
        _ = _credentials.Task.Exception; // Observe the failure; no link may be waiting for it.

        return failed;
    }
}
