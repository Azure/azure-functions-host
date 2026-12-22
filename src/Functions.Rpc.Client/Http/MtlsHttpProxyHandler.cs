// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

#nullable enable

using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Azure.Functions.Mtls;

namespace Azure.Functions.Rpc.Client;

/// <summary>
/// Primary HTTP handler for split-compute Runtime -> WorkerProxy (<c>:28080</c>) HTTP forwarding.
/// Enforces HTTPS-only destinations and lazily initializes a TLS 1.3 mTLS <see cref="SocketsHttpHandler"/> once specialization credentials arrive.
/// </summary>
internal sealed class MtlsHttpProxyHandler : HttpMessageHandler
{
    private readonly RuntimeMtlsCredentialProvider _credentialProvider;
    private readonly Lock _syncLock = new();
    private HttpMessageInvoker? _invoker;
    private bool _disposed;

    public MtlsHttpProxyHandler(RuntimeMtlsCredentialProvider credentialProvider)
    {
        _credentialProvider = credentialProvider ?? throw new ArgumentNullException(nameof(credentialProvider));
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

        if (request.RequestUri is not { IsAbsoluteUri: true } uri
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Outbound worker HTTP forwarding requires an absolute HTTPS endpoint.");
        }

        HttpMessageInvoker invoker = await GetOrCreateInvokerAsync(cancellationToken).ConfigureAwait(false);

        return await invoker.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            HttpMessageInvoker? invoker;
            lock (_syncLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                invoker = _invoker;
                _invoker = null;
            }

            invoker?.Dispose();
        }

        base.Dispose(disposing);
    }

    private async Task<HttpMessageInvoker> GetOrCreateInvokerAsync(CancellationToken cancellationToken)
    {
        HttpMessageInvoker? existing = Volatile.Read(ref _invoker);
        if (existing is not null)
        {
            return existing;
        }

        MtlsCredentials credentials = await _credentialProvider.WaitForCredentialsAsync(cancellationToken).ConfigureAwait(false);

        lock (_syncLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_invoker is not null)
            {
                return _invoker;
            }

            SocketsHttpHandler handler = CreateSocketsHttpHandler(credentials);
            _invoker = new HttpMessageInvoker(handler, disposeHandler: true);

            return _invoker;
        }
    }

    internal static SocketsHttpHandler CreateSocketsHttpHandler(MtlsCredentials credentials)
    {
        ArgumentNullException.ThrowIfNull(credentials);

        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            SslOptions = MtlsCertificateValidator.CreateClientSslOptions(credentials),
        };
    }
}
