// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

#nullable enable

using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Azure.Functions.Mtls;
using Azure.Functions.Mtls.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Azure.Functions.Rpc.Client.Tests;

internal sealed class TestFunctionRpcServer : IAsyncDisposable
{
    private readonly WebApplication _application;
    private readonly MtlsCredentials _serverCredentials;

    private TestFunctionRpcServer(WebApplication application, Uri endpoint, TestFunctionRpcService service, MtlsCredentials serverCredentials)
    {
        _application = application;
        Endpoint = endpoint;
        Service = service;
        _serverCredentials = serverCredentials;
    }

    internal Uri Endpoint { get; }

    internal TestFunctionRpcService Service { get; }

    internal static async Task<TestFunctionRpcServer> StartAsync(bool mapService = true, MtlsCredentialData? serverMtls = null)
    {
        TestMtlsPair pair = TestRegionalCa.DefaultPair;
        MtlsCredentialData credentialData = serverMtls ?? new MtlsCredentialData(
            pair.WorkerLeaf.CertificatePem,
            pair.WorkerLeaf.PrivateKeyPem,
            [pair.CaCertificatePem],
            pair.RuntimeSpiffeId);
        if (!MtlsCredentials.TryLoad(credentialData, out MtlsCredentials? credentials, out MtlsValidationFailure failure))
        {
            throw new InvalidOperationException($"Failed to load test server mTLS credentials: {failure}");
        }

        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0, listenOptions =>
            {
                listenOptions.Protocols = HttpProtocols.Http2;
                listenOptions.UseHttps(new TlsHandshakeCallbackOptions
                {
                    OnConnection = _ => ValueTask.FromResult(MtlsCertificateValidator.CreateServerSslOptions(credentials)),
                });
            });
        });
        builder.Services.AddSingleton<TestFunctionRpcService>();
        builder.Services.AddGrpc(options =>
        {
            options.MaxReceiveMessageSize = int.MaxValue;
            options.MaxSendMessageSize = int.MaxValue;
        });

        WebApplication application = builder.Build();
        if (mapService)
        {
            application.MapGrpcService<TestFunctionRpcService>();
        }

        try
        {
            await application.StartAsync();

            IServer server = application.Services.GetRequiredService<IServer>();
            IServerAddressesFeature addresses = server.Features.Get<IServerAddressesFeature>()!;
            Uri endpoint = new(addresses.Addresses.Single());
            TestFunctionRpcService service = application.Services.GetRequiredService<TestFunctionRpcService>();

            return new TestFunctionRpcServer(application, endpoint, service, credentials);
        }
        catch
        {
            credentials.Dispose();
            await application.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _application.StopAsync();
            await _application.DisposeAsync();
        }
        finally
        {
            _serverCredentials.Dispose();
        }
    }
}
