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
/// Enforces HTTPS-only destinations and creates its TLS 1.3 mTLS transport once specialization credentials arrive.
/// </summary>
internal sealed class MtlsHttpProxyHandler(RuntimeMtlsCredentialProvider credentialProvider) : HttpMessageHandler
{
    private readonly Lock _syncLock = new();
    private HttpMessageInvoker? _invoker;
    private bool _disposed;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is not { IsAbsoluteUri: true } uri
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Outbound worker HTTP forwarding requires an absolute HTTPS endpoint.");
        }

        MtlsCredentials credentials = await credentialProvider.WaitForCredentialsAsync(cancellationToken).ConfigureAwait(false);

        return await GetOrCreateInvoker(credentials).SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_syncLock)
            {
                _disposed = true;
                _invoker?.Dispose();
            }
        }

        base.Dispose(disposing);
    }

    private HttpMessageInvoker GetOrCreateInvoker(MtlsCredentials credentials)
    {
        lock (_syncLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            return _invoker ??= new HttpMessageInvoker(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                SslOptions = MtlsCertificateValidator.CreateClientSslOptions(credentials),
            });
        }
    }
}
