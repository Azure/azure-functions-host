// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure.Functions.Mtls;
using Azure.Functions.Mtls.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Azure.WebJobs.Script;
using Microsoft.Azure.WebJobs.Script.Description;
using Microsoft.Azure.WebJobs.Script.Grpc.Messages;
using Microsoft.Azure.WebJobs.Script.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Azure.Functions.Rpc.Client.Tests;

public sealed partial class WorkerChannelRegistryTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task PostScaleIn_HttpAlwaysReady_UsesSharedDrainAndPreservesOnDemand(int retained)
    {
        RegistryHarness harness = new();
        await using WorkerChannelRegistry registry = harness.Registry;
        FunctionMetadata function = CreateHttpFunction();
        ChannelControl first = CreateHttpWorker("always-first", true, 7);
        ChannelControl second = CreateHttpWorker("always-second", true, 13);
        ChannelControl onDemand = CreateHttpWorker("on-demand", false, 17);
        await LinkAndReadyWorkersAsync(harness, registry, function, first, second, onDemand);
        ScriptInvocationContext firstWork = CreateScaleInInvocation(function);
        ScriptInvocationContext secondWork = CreateScaleInInvocation(function);
        Assert.True(first.Channel.TryDispatchInvocation(firstWork));
        Assert.True(second.Channel.TryDispatchInvocation(secondWork));
        await first.ReadRequestAsync(StreamingMessage.ContentOneofCase.InvocationRequest);
        await second.ReadRequestAsync(StreamingMessage.ContentOneofCase.InvocationRequest);
        await using ScaleInApiHost host = await ScaleInApiHost.StartAsync(registry);
        using HttpResponseMessage onDemandRejection = await host.PostAsync(
            """{"functionGroup":"http","isAlwaysReady":false,"desiredWorkerCount":0}""");
        Assert.Equal(HttpStatusCode.BadRequest, onDemandRejection.StatusCode);
        Assert.True(onDemand.Channel.IsReadyForInvocations);
        string body = $$"""{"functionGroup":"HtTp","isAlwaysReady":true,"desiredWorkerCount":{{retained}}}""";
        using HttpResponseMessage response = await host.PostAsync(body);
        using HttpResponseMessage repeated = await host.PostAsync(body);
        Assert.Equal(2 - retained, await ReadNewlyDrainingWorkerCountAsync(response));
        Assert.Equal(0, await ReadNewlyDrainingWorkerCountAsync(repeated));
        Assert.Equal(retained, new[] { first, second }.Count(worker => worker.Channel.IsReadyForInvocations));
        Assert.Equal(0, first.DisposeCount + second.DisposeCount);
        Assert.True(onDemand.Channel.IsReadyForInvocations);
        Assert.Equal(0, onDemand.DisposeCount);
        await CompleteHttpWorkAsync(first, firstWork);
        await CompleteHttpWorkAsync(second, secondWork);
        await WaitUntilAsync(() => first.DisposeCount + second.DisposeCount == 2 - retained);
        using HttpResponseMessage afterRemoval = await host.PostAsync(body);
        Assert.Equal(0, await ReadNewlyDrainingWorkerCountAsync(afterRemoval));
    }

    [Fact]
    public async Task PostScaleIn_ConcurrentHttpTargets_SelectEachWorkerOnlyOnce()
    {
        RegistryHarness harness = new();
        await using WorkerChannelRegistry registry = harness.Registry;
        FunctionMetadata function = CreateHttpFunction();
        ChannelControl first = CreateHttpWorker("first", true, 10);
        ChannelControl second = CreateHttpWorker("second", true, 10);
        await LinkAndReadyWorkersAsync(harness, registry, function, first, second);
        ScriptInvocationContext firstWork = CreateScaleInInvocation(function);
        ScriptInvocationContext secondWork = CreateScaleInInvocation(function);
        Assert.True(first.Channel.TryDispatchInvocation(firstWork));
        Assert.True(second.Channel.TryDispatchInvocation(secondWork));
        await first.ReadRequestAsync(StreamingMessage.ContentOneofCase.InvocationRequest);
        await second.ReadRequestAsync(StreamingMessage.ContentOneofCase.InvocationRequest);
        await using ScaleInApiHost host = await ScaleInApiHost.StartAsync(registry);
        Task<HttpResponseMessage> retainOne = host.PostAsync(
            """{"functionGroup":"http","isAlwaysReady":true,"desiredWorkerCount":1}""");
        Task<HttpResponseMessage> retainNone = host.PostAsync(
            """{"functionGroup":"http","isAlwaysReady":true,"desiredWorkerCount":0}""");
        using HttpResponseMessage one = await retainOne.WaitAsync(TestTimeout);
        using HttpResponseMessage none = await retainNone.WaitAsync(TestTimeout);
        Assert.Equal(2, (await ReadNewlyDrainingWorkerCountAsync(one)) + await ReadNewlyDrainingWorkerCountAsync(none));
        Assert.False(first.Channel.IsReadyForInvocations);
        Assert.False(second.Channel.IsReadyForInvocations);
        Assert.Equal(0, first.DisposeCount + second.DisposeCount);
        await CompleteHttpWorkAsync(first, firstWork);
        await CompleteHttpWorkAsync(second, secondWork);
        await first.Transport.DisposeStarted.WaitAsync(TestTimeout);
        await second.Transport.DisposeStarted.WaitAsync(TestTimeout);
    }

    [Fact]
    public async Task PostScaleIn_HttpAlwaysReady_ActualHttpResponseCompletesBeforeRemoval()
    {
        TaskCompletionSource responseStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource finishResponse = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestMtlsPair pair = TestRegionalCa.DefaultPair;
        MtlsCredentialData serverData = new(pair.WorkerLeaf.CertificatePem, pair.WorkerLeaf.PrivateKeyPem, [pair.CaCertificatePem], pair.RuntimeSpiffeId);
        Assert.True(MtlsCredentials.TryLoad(serverData, out MtlsCredentials serverCredentials, out _));
        using MtlsCredentials ownedServerCredentials = serverCredentials;
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen =>
            listen.UseHttps(new TlsHandshakeCallbackOptions
            {
                OnConnection = _ => ValueTask.FromResult(MtlsCertificateValidator.CreateServerSslOptions(ownedServerCredentials)),
            })));
        await using WebApplication worker = builder.Build();
        worker.Run(async context =>
        {
            await context.Response.WriteAsync("started");
            await context.Response.Body.FlushAsync();
            responseStarted.TrySetResult();
            await finishResponse.Task.WaitAsync(context.RequestAborted);
            await context.Response.WriteAsync("-finished");
        });
        await worker.StartAsync();
        using ServiceProvider proxyServices = new ServiceCollection()
            .AddLogging()
            .AddRpcClientServices()
            .BuildServiceProvider();
        proxyServices.GetRequiredService<IRuntimeMtlsCredentialProvider>().SetCredentials(
            pair.RuntimeLeaf.CertificatePem,
            pair.RuntimeLeaf.PrivateKeyPem,
            [pair.CaCertificatePem],
            pair.WorkerSpiffeId);
        RegistryHarness harness = new();
        await using WorkerChannelRegistry registry = harness.Registry;
        ChannelControl selected = new("http-always", functionGroupName: "http", isAlwaysReady: true, maxHttpConcurrency: 10)
        {
            HttpProxyService = proxyServices.GetRequiredService<IHttpProxyService>(),
            HttpUri = worker.Urls.Single(),
        };
        FunctionMetadata function = CreateHttpFunction();
        await LinkAndReadyWorkersAsync(harness, registry, function, selected);
        using MemoryStream responseBody = new();
        DefaultHttpContext httpContext = new();
        httpContext.Request.Method = "GET";
        httpContext.Request.Scheme = "http";
        httpContext.Request.Host = new("runtime");
        httpContext.Items[ScriptConstants.AzureFunctionsHttpTriggerContext] = new object();
        httpContext.Response.Body = responseBody;
        Mock<IHttpResponseFeature> responseFeature = new();
        responseFeature.SetupGet(feature => feature.Headers).Returns(new HeaderDictionary());
        responseFeature.SetupProperty(feature => feature.StatusCode, StatusCodes.Status200OK);
        Func<object, Task> completeResponse = null;
        object completionState = null;
        responseFeature.Setup(feature => feature.OnCompleted(It.IsAny<Func<object, Task>>(), It.IsAny<object>()))
            .Callback((Func<object, Task> callback, object state) =>
            {
                completeResponse = callback;
                completionState = state;
            });
        httpContext.Features.Set(responseFeature.Object);
        ScriptInvocationContext invocation = CreateScaleInInvocation(function);
        invocation.Inputs = [("req", DataType.String, httpContext.Request)];
        Assert.True(selected.Channel.TryDispatchInvocation(invocation));
        Task<StreamingMessage> invocationRequest = selected.ReadRequestAsync(StreamingMessage.ContentOneofCase.InvocationRequest);
        if (await Task.WhenAny(invocationRequest, invocation.ResultSource.Task) == invocation.ResultSource.Task)
        {
            await invocation.ResultSource.Task;
        }

        await invocationRequest;
        await responseStarted.Task.WaitAsync(TestTimeout);
        Task rpcResponse = selected.Channel.InvokeResponse(new()
        {
            InvocationId = invocation.ExecutionContext.InvocationId.ToString(),
            Result = new() { Status = StatusResult.Types.Status.Success },
        });
        using RuntimeStateManager stateManager = new(registry, Mock.Of<IHostApplicationLifetime>(), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<RuntimeStateManager>.Instance);
        await stateManager.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => stateManager.Current.HttpCapacity == 10);
        await using ScaleInApiHost host = await ScaleInApiHost.StartAsync(registry);
        try
        {
            using HttpResponseMessage response = await host.PostAsync(
                """{"functionGroup":"http","isAlwaysReady":true,"desiredWorkerCount":0}""");
            Assert.Equal(1, await ReadNewlyDrainingWorkerCountAsync(response));
            await WaitUntilAsync(() => stateManager.Current.HttpCapacity == 0);
            Assert.False(selected.Channel.IsReadyForInvocations);
            Assert.False(selected.Transport.DisposeStarted.IsCompleted);
            Assert.False(rpcResponse.IsCompleted);
            Assert.False(invocation.ResultSource.Task.IsCompleted);
        }
        finally
        {
            // Even a failed ordering assertion must release the real streaming response.
            finishResponse.TrySetResult();
        }

        await rpcResponse.WaitAsync(TestTimeout);
        Assert.NotNull(await invocation.ResultSource.Task.WaitAsync(TestTimeout));
        Assert.Equal("started-finished", Encoding.UTF8.GetString(responseBody.ToArray()));
        Assert.False(selected.Transport.DisposeStarted.IsCompleted);
        await completeResponse(completionState);
        await selected.Transport.DisposeStarted.WaitAsync(TestTimeout);
        await stateManager.StopAsync(CancellationToken.None);
    }

    private static ChannelControl CreateHttpWorker(string id, bool isAlwaysReady, int concurrency)
        => new(id, functionGroupName: "http", isAlwaysReady: isAlwaysReady, maxHttpConcurrency: concurrency);

    private static FunctionMetadata CreateHttpFunction()
    {
        FunctionMetadata function = new() { Name = "HttpFunction", Language = "external" };
        function.Bindings.Add(new() { Name = "req", Type = "httpTrigger", Direction = BindingDirection.In });
        return function;
    }

    private static async Task CompleteHttpWorkAsync(ChannelControl worker, ScriptInvocationContext context)
    {
        await worker.Channel.InvokeResponse(new()
        {
            InvocationId = context.ExecutionContext.InvocationId.ToString(),
            Result = new() { Status = StatusResult.Types.Status.Success },
        });
        await context.ResultSource.Task.WaitAsync(TestTimeout);
    }
}
