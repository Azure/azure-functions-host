// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Azure.WebJobs.Script;
using Microsoft.Azure.WebJobs.Script.Configuration;
using Microsoft.Azure.WebJobs.Script.Description;
using Microsoft.Azure.WebJobs.Script.ExtensionBundle;
using Microsoft.Azure.WebJobs.Script.Grpc.Messages;
using Microsoft.Azure.WebJobs.Script.Grpc.TokenServiceProxy;
using Microsoft.Azure.WebJobs.Script.Host;
using Microsoft.Azure.WebJobs.Script.Http;
using Microsoft.Azure.WebJobs.Script.Metrics;
using Microsoft.Azure.WebJobs.Script.Workers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace Azure.Functions.Rpc.Client.Tests;

public sealed class RpcClientServiceCollectionExtensionsTests
{
    [Fact]
    public void AddRpcClientServices_RegistersClientLifecycleAsSingletons()
    {
        ServiceCollection services = new();

        IServiceCollection result = services.AddRpcClientServices();

        Assert.Same(services, result);
        AssertSingleton<IWorkerHostConfigurationParser, WorkerHostConfigurationParser>(services);
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(WorkerHostConfigurationParser));
        AssertSingleton<RuntimeMtlsCredentialProvider, RuntimeMtlsCredentialProvider>(services);
        ServiceDescriptor mtlsProvider = Assert.Single(services.Where(descriptor => descriptor.ServiceType == typeof(IRuntimeMtlsCredentialProvider)));
        Assert.Equal(ServiceLifetime.Singleton, mtlsProvider.Lifetime);
        Assert.NotNull(mtlsProvider.ImplementationFactory);
        ServiceDescriptor httpProxy = Assert.Single(services.Where(descriptor => descriptor.ServiceType == typeof(IHttpProxyService)));
        Assert.Equal(ServiceLifetime.Singleton, httpProxy.Lifetime);
        Assert.NotNull(httpProxy.ImplementationFactory);
        AssertSingleton<IRpcClientFactory, RpcClientFactory>(services);
        AssertSingleton<IDuplexChannelFactory<StreamingMessage>, FunctionRpcDuplexChannelFactory>(services);
        AssertSingleton<IRpcClientWorkerChannelFactory, RpcClientWorkerChannelFactory>(services);
        AssertRegistryServices(services);
        AssertSingleton<IExtensionPathProvider, RpcClientExtensionPathProvider>(services);
        AssertSingleton<IRuntimeDrainManager, RuntimeDrainManager>(services);
        AssertSingleton<IWorkerFunctionMetadataProvider, RpcClientWorkerFunctionMetadataProvider>(services);
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(RpcClientScriptHostStartupCoordinator));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IHostedService));
        services.AddLogging();
        using ServiceProvider serviceProvider = services.BuildServiceProvider();
        Assert.True(serviceProvider.GetRequiredService<IOptions<FunctionMetadataOptions>>().Value.UseWorkerRuntimeFromMetadata);
        Assert.Equal("Microsoft.Azure.WebJobs.Script.Http.DefaultHttpProxyService",
            serviceProvider.GetRequiredService<IHttpProxyService>().GetType().FullName);
        Assert.Same(serviceProvider.GetRequiredService<RuntimeMtlsCredentialProvider>(),
            serviceProvider.GetRequiredService<IRuntimeMtlsCredentialProvider>());

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() => services.AddRpcClientServices());
        Assert.Contains(nameof(RpcClientServiceCollectionExtensions.AddRpcClientServices), exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddRpcClientServices_RuntimeDrainUsesRootHostLifetime()
    {
        FakeTimeProvider time = new();
        Mock<IRuntimeDrainWorkerManager> workers = new(MockBehavior.Strict);
        workers.Setup(value => value.CloseAdmission()).Returns(new RuntimeDrainStart(
            ["non-http-1", "non-http-2"], ["http-1"]));
        workers.Setup(value => value.BeginDrainingWorkers(It.IsAny<IReadOnlyList<string>>()));
        using IHost host = new HostBuilder()
            .ConfigureServices(services =>
            {
                services.AddRpcClientServices();
                services.AddSingleton(workers.Object);
                services.AddSingleton<TimeProvider>(time);
            })
            .Build();
        await host.StartAsync();
        RuntimeDrainManager manager = Assert.IsType<RuntimeDrainManager>(
            host.Services.GetRequiredService<IRuntimeDrainManager>());
        manager.BeginDrain(RuntimeDrainMode.Phased);

        await host.StopAsync();
        await manager.ScheduleCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        time.Advance(TimeSpan.FromMinutes(1));

        workers.Verify(value => value.BeginDrainingWorkers(It.IsAny<IReadOnlyList<string>>()), Times.Once);
    }

    [Fact]
    public void AddRpcClientServices_ReportsSpecificProxyValidationFailures()
    {
        ServiceCollection services = new();
        services.AddRpcClientServices();
        services.Configure<TokenServiceProxyOptions>(options =>
        {
            options.Enabled = true;
            options.MaxRequestBodyBytes = 0;
            options.MaxHostRequests = 0;
        });
        using ServiceProvider provider = services.BuildServiceProvider();

        OptionsValidationException error = Assert.Throws<OptionsValidationException>(() =>
            provider.GetRequiredService<IOptions<TokenServiceProxyOptions>>().Value);

        Assert.Equal(
        [
            $"{nameof(TokenServiceProxyOptions.MaxRequestBodyBytes)} must be greater than zero.",
            $"{nameof(TokenServiceProxyOptions.MaxHostRequests)} must be greater than zero."
        ], error.Failures);
    }

    [Fact]
    public void AddRpcClientServices_DisabledProxyDoesNotValidateUnusedSettings()
    {
        ServiceCollection services = new();
        services.AddRpcClientServices();
        services.Configure<TokenServiceProxyOptions>(options =>
        {
            options.MaxRequestBodyBytes = 0;
            options.RequestTimeout = TimeSpan.Zero;
        });
        using ServiceProvider provider = services.BuildServiceProvider();

        TokenServiceProxyOptions options = provider.GetRequiredService<IOptions<TokenServiceProxyOptions>>().Value;

        Assert.False(options.Enabled);
        Assert.Equal(0, options.MaxRequestBodyBytes);
        Assert.Equal(TimeSpan.Zero, options.RequestTimeout);
    }

    [Fact]
    public void AddRpcClientWebHostServices_RegistersHostLifecycleWithoutDuplicatingMetadataProvider()
    {
        ServiceCollection services = new();
        services.AddSingleton(Mock.Of<IFunctionMetadataProvider>());
        IHostedService scriptHost = Mock.Of<IHostedService>();

        IServiceCollection result = services.AddRpcClientWebHostServices(_ => scriptHost);

        Assert.Same(services, result);
        AssertRegistryServices(services);
        AssertSingleton<IWorkerFunctionMetadataProvider, RpcClientWorkerFunctionMetadataProvider>(services);
        AssertSingleton<IFunctionMetadataProvider, RpcClientFunctionMetadataProvider>(services);
        ServiceDescriptor coordinator = Assert.Single(services.Where(descriptor => descriptor.ServiceType == typeof(RpcClientScriptHostStartupCoordinator)));
        Assert.Equal(ServiceLifetime.Singleton, coordinator.Lifetime);
        Assert.NotNull(coordinator.ImplementationFactory);
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IHostedService) &&
            descriptor.ImplementationType == typeof(HttpWorkerIdleMonitor) && descriptor.Lifetime == ServiceLifetime.Singleton);
        AssertSingleton<RuntimeStateManager, RuntimeStateManager>(services);
        ServiceDescriptor runtimeState = Assert.Single(services.Where(descriptor => descriptor.ServiceType == typeof(IRuntimeStateManager)));
        Assert.Equal(ServiceLifetime.Singleton, runtimeState.Lifetime);
        Assert.NotNull(runtimeState.ImplementationFactory);
        ServiceDescriptor[] hostedServices = [.. services.Where(descriptor => descriptor.ServiceType == typeof(IHostedService) &&
            descriptor.ImplementationFactory is not null)];
        Assert.Equal(2, hostedServices.Length);
        Assert.All(hostedServices, descriptor =>
        {
            Assert.Equal(ServiceLifetime.Singleton, descriptor.Lifetime);
            Assert.NotNull(descriptor.ImplementationFactory);
        });
        Assert.Throws<InvalidOperationException>(() => services.AddRpcClientWebHostServices(_ => scriptHost));
    }

    [Fact]
    public void AddRpcClientScriptHostServices_RegistersRootRegistryBeforeChildServices()
    {
        var rootRegistry = new Mock<IWorkerChannelRegistry>(MockBehavior.Strict);
        var metadataProvider = new Mock<IWorkerFunctionMetadataProvider>(MockBehavior.Strict);
        using ServiceProvider rootServiceProvider = new ServiceCollection()
            .AddSingleton(rootRegistry.Object)
            .AddSingleton(metadataProvider.Object)
            .BuildServiceProvider();
        ServiceCollection services = new();

        IServiceCollection result = services.AddRpcClientScriptHostServices(rootServiceProvider);

        Assert.Same(services, result);
        ServiceDescriptor registryDescriptor = Assert.Single(services.Where(service => service.ServiceType == typeof(IWorkerChannelRegistry)));
        Assert.Same(rootRegistry.Object, registryDescriptor.ImplementationInstance);
        ServiceDescriptor metadataDescriptor = Assert.Single(services.Where(service => service.ServiceType == typeof(IWorkerFunctionMetadataProvider)));
        Assert.Same(metadataProvider.Object, metadataDescriptor.ImplementationInstance);
        Assert.DoesNotContain(services, service => service.ServiceType == typeof(IWorkerInvocationTracker));
        Assert.True(services.IndexOf(registryDescriptor) <
            services.IndexOf(services.Single(service => service.ServiceType == typeof(IRpcClientFunctionInvocationDispatcher))));
        AssertSingleton<IRpcClientFunctionInvocationDispatcher, RpcClientFunctionInvocationDispatcher>(services);
        AssertSingleton<IFunctionInvocationDispatcherFactory, RpcClientFunctionInvocationDispatcherFactory>(services);
        AssertSingleton<IScriptHostWorkerManager, RpcClientScriptHostWorkerManager>(services);
        AssertSingleton(services, typeof(IWorkerFunctionDescriptorProviderFactory),
            "Microsoft.Azure.WebJobs.Script.Description.RpcWorkerFunctionDescriptorProviderFactory");
        AssertSingleton(services, typeof(IScriptHostLifecycleService),
            "Azure.Functions.Rpc.Client.RpcClientScriptHostLifecycleService");
    }

    [Fact]
    public async Task AddRpcClientScriptHostServices_ChildDisposalDoesNotDisposeRootRegistryOrChannels()
    {
        bool channelDisposed = false;
        var rootRegistry = new Mock<IWorkerChannelRegistry>(MockBehavior.Strict);
        var metadataProvider = new Mock<IWorkerFunctionMetadataProvider>(MockBehavior.Strict);
        rootRegistry.Setup(registry => registry.DisposeAsync())
            .Callback(() => channelDisposed = true)
            .Returns(ValueTask.CompletedTask);
        using ServiceProvider rootServiceProvider = new ServiceCollection()
            .AddSingleton(rootRegistry.Object)
            .AddSingleton(metadataProvider.Object)
            .BuildServiceProvider();
        ServiceCollection services = new();
        services.AddRpcClientScriptHostServices(rootServiceProvider);

        await using (ServiceProvider childServiceProvider = services.BuildServiceProvider())
        {
            Assert.Same(rootRegistry.Object, childServiceProvider.GetRequiredService<IWorkerChannelRegistry>());
        }

        rootRegistry.Verify(registry => registry.DisposeAsync(), Times.Never);
        Assert.False(channelDisposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClientCompositionReplacesDefaultPathsRegardlessOfCommonRegistrationOrder(bool commonFirst)
    {
        ServiceCollection services = new();
        services.AddLogging();
        if (commonFirst)
        {
            ScriptHostBuilderExtensions.AddCommonServices(services);
        }

        services.AddRpcClientServices();
        if (!commonFirst)
        {
            ScriptHostBuilderExtensions.AddCommonServices(services);
        }

        AssertSingleton<IExtensionPathProvider, RpcClientExtensionPathProvider>(services);
        await using ServiceProvider provider = services.BuildServiceProvider();
        Assert.IsType<RpcClientExtensionPathProvider>(provider.GetRequiredService<IExtensionPathProvider>());
        Assert.Same(provider.GetRequiredService<IExtensionPathProvider>(), provider.GetRequiredService<IExtensionPathProvider>());
    }

    [Fact]
    public void RegistrationMethods_ValidateArguments()
    {
        ServiceCollection services = new();
        using ServiceProvider rootServiceProvider = new ServiceCollection().BuildServiceProvider();

        Assert.Throws<ArgumentNullException>(() => RpcClientServiceCollectionExtensions.AddRpcClientServices(null));
        Assert.Throws<ArgumentNullException>(() => RpcClientServiceCollectionExtensions.AddRpcClientWebHostServices(null, _ => Mock.Of<IHostedService>()));
        Assert.Throws<ArgumentNullException>(() => services.AddRpcClientWebHostServices(null));
        Assert.Throws<ArgumentNullException>(() =>
            RpcClientServiceCollectionExtensions.AddRpcClientScriptHostServices(null, rootServiceProvider));
        Assert.Throws<ArgumentNullException>(() => services.AddRpcClientScriptHostServices(null));
        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(
            () => services.AddRpcClientScriptHostServices(rootServiceProvider));
        Assert.Contains(nameof(RpcClientServiceCollectionExtensions.AddRpcClientServices), exception.Message, StringComparison.Ordinal);
    }

    private static void AssertSingleton<TService, TImplementation>(IServiceCollection services)
    {
        ServiceDescriptor descriptor = Assert.Single(services.Where(service => service.ServiceType == typeof(TService)));
        Assert.Equal(ServiceLifetime.Singleton, descriptor.Lifetime);
        Assert.Equal(typeof(TImplementation), descriptor.ImplementationType);
    }

    private static void AssertRegistryServices(IServiceCollection services)
    {
        AssertSingleton<WorkerChannelRegistry, WorkerChannelRegistry>(services);
        foreach (Type serviceType in new[]
        {
            typeof(IWorkerChannelRegistry),
            typeof(IHostConfigurationSourceProvider),
            typeof(IRuntimeDrainWorkerManager)
        })
        {
            ServiceDescriptor descriptor = Assert.Single(services.Where(service => service.ServiceType == serviceType));
            Assert.Equal(ServiceLifetime.Singleton, descriptor.Lifetime);
            Assert.NotNull(descriptor.ImplementationFactory);
        }
    }

    private static void AssertSingleton(IServiceCollection services, Type serviceType, string implementationTypeName)
    {
        ServiceDescriptor descriptor = Assert.Single(services.Where(service => service.ServiceType == serviceType));
        Assert.Equal(ServiceLifetime.Singleton, descriptor.Lifetime);
        Assert.Equal(implementationTypeName, descriptor.ImplementationType?.FullName);
    }
}
