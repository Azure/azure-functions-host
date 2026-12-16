// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Threading.Tasks;
using Azure.Functions.Mtls;
using Azure.Functions.WorkerProxy.Identity;
using Azure.Functions.WorkerProxy.Rpc;
using Azure.Functions.WorkerProxy.State;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Options;

namespace Azure.Functions.WorkerProxy;

/// <summary>
/// Configures the WorkerProxy Kestrel listeners and resolves requests to their listener roles.
/// </summary>
/// <remarks>
/// Runtime-facing <c>:50053</c> (gRPC) and <c>:28080</c> (HTTP forwarding) listeners enforce TLS 1.3 mTLS
/// using credentials delivered via assignment. Management (<c>:80</c>) and loopback listeners remain plaintext HTTP.
/// </remarks>
internal sealed class WorkerProxyEndpointConfiguration(
    IOptions<WorkerProxyOptions> workerProxyOptions,
    IOptions<TokenServiceProxyWorkerOptions> tokenServiceProxyOptions,
    WorkerPodStateManager stateManager) : IConfigureOptions<KestrelServerOptions>
{
    private const string PlaintextListenerScheme = "http";
    internal const string RuntimeFacingScheme = "https";

    private ListenOptions? _management;
    private ListenOptions? _runtime;
    private ListenOptions? _worker;
    private ListenOptions? _http;
    private ListenOptions? _tokenServiceProxy;

    /// <inheritdoc />
    public void Configure(KestrelServerOptions options)
    {
        WorkerProxyOptions configuredOptions = workerProxyOptions.Value;

        if (_management is not null || _runtime is not null || _worker is not null || _http is not null || _tokenServiceProxy is not null)
        {
            throw new InvalidOperationException("WorkerProxy Kestrel endpoints have already been configured.");
        }

        options.ListenAnyIP(configuredOptions.ManagementPort, listener =>
        {
            listener.Protocols = HttpProtocols.Http1;
            _management = listener;
        });
        options.ListenAnyIP(configuredOptions.RuntimeGrpcPort, listener =>
        {
            listener.Protocols = HttpProtocols.Http2;
            listener.UseHttps(CreateMtlsHandshakeOptions());
            _runtime = listener;
        });
        options.Listen(IPAddress.Loopback, configuredOptions.WorkerGrpcPort, listener =>
        {
            listener.Protocols = HttpProtocols.Http2;
            _worker = listener;
        });
        options.ListenAnyIP(configuredOptions.HttpPort, listener =>
        {
            listener.Protocols = HttpProtocols.Http1;
            listener.UseHttps(CreateMtlsHandshakeOptions());
            _http = listener;
        });
        TokenServiceProxyWorkerOptions tokenServiceProxy = tokenServiceProxyOptions.Value;
        if (tokenServiceProxy.Enabled)
        {
            if (tokenServiceProxy.Port != 0 && (tokenServiceProxy.Port == configuredOptions.ManagementPort
                || tokenServiceProxy.Port == configuredOptions.RuntimeGrpcPort || tokenServiceProxy.Port == configuredOptions.WorkerGrpcPort
                || tokenServiceProxy.Port == configuredOptions.HttpPort))
            {
                throw new OptionsValidationException(TokenServiceProxyWorkerOptions.SectionName, typeof(TokenServiceProxyWorkerOptions),
                    ["The Token Service listener must use a distinct local port."]);
            }

            options.Listen(IPAddress.Loopback, tokenServiceProxy.Port, listener =>
            {
                listener.Protocols = HttpProtocols.Http1;
                _tokenServiceProxy = listener;
            });
        }
    }

    /// <summary>
    /// Determines whether a request arrived on the management listener.
    /// </summary>
    /// <param name="localPort">The local port that accepted the request.</param>
    /// <returns><see langword="true"/> for the management listener; otherwise, <see langword="false"/>.</returns>
    public bool IsManagementPort(int localPort)
    {
        return GetPort(_management) == localPort;
    }

    /// <summary>
    /// Determines whether a request arrived on the HTTP forwarding listener.
    /// </summary>
    /// <param name="localPort">The local port that accepted the request.</param>
    /// <returns><see langword="true"/> for the HTTP forwarding listener; otherwise, <see langword="false"/>.</returns>
    public bool IsHttpPort(int localPort)
    {
        return GetPort(_http) == localPort;
    }

    internal bool IsTokenServiceProxyPort(int localPort) => GetPort(_tokenServiceProxy) == localPort;

    internal Uri GetTokenServiceProxyAddress() => GetAddress(_tokenServiceProxy, "Token Service proxy", PlaintextListenerScheme);

    /// <summary>
    /// Resolves a local listener port to its FunctionRpc relay side.
    /// </summary>
    /// <param name="localPort">The local port that accepted the request.</param>
    /// <param name="side">The resolved relay side.</param>
    /// <returns><see langword="true"/> for a FunctionRpc listener; otherwise, <see langword="false"/>.</returns>
    public bool TryGetRelaySide(int localPort, out FunctionRpcRelaySide side)
    {
        if (GetPort(_runtime) == localPort)
        {
            side = FunctionRpcRelaySide.Runtime;
            return true;
        }

        if (GetPort(_worker) == localPort)
        {
            side = FunctionRpcRelaySide.Worker;
            return true;
        }

        side = default;
        return false;
    }

    internal Uri GetManagementAddress()
    {
        return GetAddress(_management, "management", PlaintextListenerScheme);
    }

    internal Uri GetHttpAddress()
    {
        return GetAddress(_http, "HTTP forwarding", RuntimeFacingScheme);
    }

    internal Uri GetRelayAddress(FunctionRpcRelaySide side)
    {
        return side switch
        {
            FunctionRpcRelaySide.Runtime => GetAddress(_runtime, "runtime", RuntimeFacingScheme),
            FunctionRpcRelaySide.Worker => GetAddress(_worker, "worker", PlaintextListenerScheme),
            _ => throw new ArgumentOutOfRangeException(nameof(side), side, "Unknown relay side.")
        };
    }

    private TlsHandshakeCallbackOptions CreateMtlsHandshakeOptions()
    {
        return new TlsHandshakeCallbackOptions
        {
            OnConnection = _ =>
            {
                if (!stateManager.TryGetMtlsCredentials(out MtlsCredentials? credentials))
                {
                    return ValueTask.FromException<SslServerAuthenticationOptions>(
                        new AuthenticationException("WorkerProxy is not assigned mTLS credentials."));
                }

                return ValueTask.FromResult(MtlsCertificateValidator.CreateServerSslOptions(credentials));
            },
        };
    }

    private static Uri GetAddress(ListenOptions? listener, string listenerName, string scheme)
    {
        IPEndPoint? endpoint = listener?.IPEndPoint;
        if (endpoint is null || endpoint.Port == 0)
        {
            throw new InvalidOperationException($"The WorkerProxy {listenerName} listener has not started.");
        }

        return new UriBuilder(scheme, endpoint.Address.ToString(), endpoint.Port).Uri;
    }

    private static int GetPort(ListenOptions? listener)
    {
        return listener?.IPEndPoint?.Port ?? -1;
    }
}
