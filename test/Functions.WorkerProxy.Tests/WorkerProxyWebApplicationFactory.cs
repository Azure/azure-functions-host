// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Azure.Functions.Mtls;
using Azure.Functions.WorkerProxy.Rpc;
using Azure.Functions.WorkerProxy.State;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Azure.Functions.WorkerProxy.Tests;

internal sealed class WorkerProxyWebApplicationFactory : WebApplicationFactory<global::Program>
{
    private readonly IReadOnlyDictionary<string, string?> _configurationValues;
    private readonly Action<IServiceCollection>? _configureServices;
    private readonly bool _assignDefaultMtls;
    private readonly List<IDisposable> _disposables = [];

    public WorkerProxyWebApplicationFactory(
        IReadOnlyDictionary<string, string?>? configurationValues = null,
        Action<IServiceCollection>? configureServices = null,
        bool assignDefaultMtls = false)
    {
        Dictionary<string, string?> values = configurationValues is null ? [] : new Dictionary<string, string?>(configurationValues);
        values.TryAdd("WEBSITE_POD_NAME", "test-worker-pod");
        values.TryAdd(ManagementTokenTestData.KeySetting, ManagementTokenTestData.Key);
        values.TryAdd($"{WorkerProxyOptions.SectionName}:{nameof(WorkerProxyOptions.ManagementPort)}", "0");
        values.TryAdd($"{WorkerProxyOptions.SectionName}:{nameof(WorkerProxyOptions.RuntimeGrpcPort)}", "0");
        values.TryAdd($"{WorkerProxyOptions.SectionName}:{nameof(WorkerProxyOptions.WorkerGrpcPort)}", "0");
        values.TryAdd($"{WorkerProxyOptions.SectionName}:{nameof(WorkerProxyOptions.HttpPort)}", "0");
        _configurationValues = values;
        _configureServices = configureServices;
        _assignDefaultMtls = assignDefaultMtls;
        UseKestrel();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting(WebHostDefaults.ServerUrlsKey, string.Empty);
        builder.UseSetting(WebHostDefaults.PreferHostingUrlsKey, bool.FalseString);
        builder.ConfigureAppConfiguration(configuration =>
        {
            configuration.Sources.Clear();
            configuration.AddInMemoryCollection(_configurationValues);
        });
        builder.ConfigureServices(services => _configureServices?.Invoke(services));
    }

    public HttpClient CreateWorkerProxyClient(bool authenticate = true)
    {
        EnsureAssignedIfConfigured();
        HttpClient client = new() { BaseAddress = NormalizeAddress(GetEndpoints().GetManagementAddress()) };
        if (authenticate)
        {
            client.DefaultRequestHeaders.Add(ManagementTokenTestData.HeaderName, CreateSiteToken());
        }

        return client;
    }

    public string CreateSiteToken() => ManagementTokenTestData.Create(
        Services.GetRequiredService<IOptions<WorkerProxyOptions>>().Value.PodName,
        _configurationValues[ManagementTokenTestData.KeySetting]);

    public Uri GetFunctionRpcAddress(FunctionRpcRelaySide side)
    {
        EnsureAssignedIfConfigured();
        return NormalizeAddress(GetEndpoints().GetRelayAddress(side));
    }

    public HttpClient CreateHttpForwardingClient(MtlsCredentialData? runtimeMtls = null)
    {
        EnsureAssignedIfConfigured();
        (SocketsHttpHandler handler, MtlsCredentials credentials) =
            WorkerProxyMtlsTestHelper.CreateRuntimeMtlsHandler(runtimeMtls, allowAutoRedirect: false);
        _disposables.Add(credentials);
        return new HttpClient(handler, disposeHandler: true)
        {
            BaseAddress = NormalizeAddress(GetEndpoints().GetHttpAddress())
        };
    }

    public SocketsHttpHandler CreateRuntimeMtlsHandler(MtlsCredentialData? runtimeMtls = null)
    {
        EnsureAssignedIfConfigured();
        (SocketsHttpHandler handler, MtlsCredentials credentials) =
            WorkerProxyMtlsTestHelper.CreateRuntimeMtlsHandler(runtimeMtls, allowAutoRedirect: false);
        _disposables.Add(credentials);
        return handler;
    }

    public void AssignDefaultMtls(string appName = "test-app", string groupName = "http")
    {
        WorkerPodStateManager manager = Services.GetRequiredService<WorkerPodStateManager>();
        if (manager.TryGetMtlsCredentials(out _))
        {
            return;
        }

        manager.Assign(WorkerProxyMtlsTestHelper.CreateDefaultWorkerAssignment(appName, groupName));
    }

    public override async ValueTask DisposeAsync()
    {
        try
        {
            await base.DisposeAsync();
        }
        finally
        {
            foreach (IDisposable disposable in _disposables)
            {
                disposable.Dispose();
            }

            _disposables.Clear();
        }
    }

    private void EnsureAssignedIfConfigured()
    {
        if (_assignDefaultMtls)
        {
            AssignDefaultMtls();
        }
    }

    private WorkerProxyEndpointConfiguration GetEndpoints()
    {
        return Services.GetRequiredService<WorkerProxyEndpointConfiguration>();
    }

    private static Uri NormalizeAddress(Uri address)
    {
        UriBuilder normalizedAddress = new(address);
        if (IPAddress.TryParse(address.Host.Trim('[', ']'), out IPAddress? ipAddress)
            && (ipAddress.Equals(IPAddress.Any) || ipAddress.Equals(IPAddress.IPv6Any)))
        {
            normalizedAddress.Host = IPAddress.Loopback.ToString();
        }

        return normalizedAddress.Uri;
    }
}
