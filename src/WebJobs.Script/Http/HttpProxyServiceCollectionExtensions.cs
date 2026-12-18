// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Net.Http;
using Microsoft.Azure.WebJobs.Script.Http;
using Microsoft.Extensions.Logging;
using Yarp.ReverseProxy.Forwarder;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for registering the shared HTTP invocation proxy.
/// </summary>
public static class HttpProxyServiceCollectionExtensions
{
    /// <summary>
    /// Adds the default HTTP invocation proxy and its forwarding dependency.
    /// </summary>
    /// <param name="services">The service collection to update.</param>
    /// <returns>The supplied service collection.</returns>
    public static IServiceCollection AddDefaultHttpProxyService(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddHttpForwarder();
        services.AddSingleton<IHttpProxyService, DefaultHttpProxyService>();

        return services;
    }

    /// <summary>
    /// Adds the default HTTP invocation proxy with a custom primary <see cref="HttpMessageHandler"/> factory.
    /// </summary>
    /// <param name="services">The service collection to update.</param>
    /// <param name="primaryHandlerFactory">Creates the primary handler owned by the HTTP invocation proxy.</param>
    /// <returns>The supplied service collection.</returns>
    internal static IServiceCollection AddDefaultHttpProxyService(
        this IServiceCollection services,
        Func<IServiceProvider, HttpMessageHandler> primaryHandlerFactory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(primaryHandlerFactory);

        services.AddHttpForwarder();
        services.AddSingleton<IHttpProxyService>(provider => new DefaultHttpProxyService(
            provider.GetRequiredService<IHttpForwarder>(),
            provider.GetRequiredService<ILogger<DefaultHttpProxyService>>(),
            primaryHandlerFactory(provider)));

        return services;
    }
}
