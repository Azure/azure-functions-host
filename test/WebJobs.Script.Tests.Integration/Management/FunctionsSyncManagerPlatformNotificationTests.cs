// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Azure.WebJobs.Host.Executors;
using Microsoft.Azure.WebJobs.Host.Storage;
using Microsoft.Azure.WebJobs.Script.Config;
using Microsoft.Azure.WebJobs.Script.Description;
using Microsoft.Azure.WebJobs.Script.WebHost;
using Microsoft.Azure.WebJobs.Script.WebHost.Management;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Microsoft.Azure.WebJobs.Script.Tests.Integration.Management
{
    /// <summary>
    /// Tests for the platform triggers store notification in <see cref="FunctionsSyncManager"/>: the platform owns the
    /// store mode and answers 502 or 504 only when its store had to succeed and didn't. Any other failure is logged only.
    /// </summary>
    public class FunctionsSyncManagerPlatformNotificationTests
    {
        [Theory]
        [InlineData(null, true, LogLevel.Information)]
        [InlineData(HttpStatusCode.BadGateway, false, LogLevel.Warning)]
        [InlineData(HttpStatusCode.GatewayTimeout, false, LogLevel.Warning)]
        [InlineData(HttpStatusCode.InternalServerError, true, LogLevel.Warning)]
        public async Task NotifyPlatformTriggersStoreAsync_MapsPlatformStatus(HttpStatusCode? failureStatus, bool expectedStored, LogLevel expectedLevel)
        {
            var mockMesh = new Mock<IMeshServiceClient>(MockBehavior.Strict);
            var notify = mockMesh.Setup(m => m.NotifyTriggersChanged());
            if (failureStatus is { } status)
            {
                notify.ThrowsAsync(new HttpRequestException("simulated platform response", null, status));
            }
            else
            {
                notify.Returns(Task.CompletedTask);
            }

            var logger = new TestLogger<FunctionsSyncManager>();
            var syncManager = CreateSyncManager(mockMesh.Object, logger, targetGroup: FunctionGroups.Http);

            Assert.Equal(expectedStored, await syncManager.NotifyPlatformTriggersStoreAsync());
            mockMesh.Verify(m => m.NotifyTriggersChanged(), Times.Once);
            Assert.Equal(expectedLevel, Assert.Single(logger.GetLogMessages()).Level);
        }

        [Theory]
        [InlineData(null, true)]
        [InlineData("1", false)]
        public async Task NotifyPlatformTriggersStoreAsync_MeshUnreachable_FailsOnlyWhenSetTriggersDisabled(string setTriggersDisabled, bool expectedStored)
        {
            var mockMesh = new Mock<IMeshServiceClient>(MockBehavior.Strict);
            mockMesh.Setup(m => m.NotifyTriggersChanged())
                .ThrowsAsync(new HttpRequestException("simulated mesh failure"));

            var syncManager = CreateSyncManager(mockMesh.Object, new TestLogger<FunctionsSyncManager>(), targetGroup: FunctionGroups.Http, setTriggersDisabled: setTriggersDisabled);

            Assert.Equal(expectedStored, await syncManager.NotifyPlatformTriggersStoreAsync());
        }

        [Fact]
        public async Task NotifyPlatformTriggersStoreAsync_SetTriggersDisabled_AnyPlatformErrorFails()
        {
            var mockMesh = new Mock<IMeshServiceClient>(MockBehavior.Strict);
            mockMesh.Setup(m => m.NotifyTriggersChanged())
                .ThrowsAsync(new HttpRequestException("simulated platform response", null, HttpStatusCode.InternalServerError));

            var syncManager = CreateSyncManager(mockMesh.Object, new TestLogger<FunctionsSyncManager>(), targetGroup: FunctionGroups.Http, setTriggersDisabled: "1");

            Assert.False(await syncManager.NotifyPlatformTriggersStoreAsync());
        }

        [Theory]
        [InlineData(ScriptConstants.DynamicSku, FunctionGroups.Http, false)]
        [InlineData(ScriptConstants.FlexConsumptionSku, null, true)]
        [InlineData(ScriptConstants.FlexConsumptionSku, FunctionGroups.Durable, false)]
        [InlineData(ScriptConstants.FlexConsumptionSku, FunctionGroups.ValidationWorker, false)]
        [InlineData(ScriptConstants.FlexConsumptionSku, "HTTP", true)]
        public async Task TryNotifyPlatformTriggersStoreAsync_NotifiesOnlyFlexHttpWorkers(string sku, string targetGroup, bool expectNotify)
        {
            var mockMesh = new Mock<IMeshServiceClient>(MockBehavior.Strict);
            mockMesh.Setup(m => m.NotifyTriggersChanged())
                .ThrowsAsync(new HttpRequestException("simulated platform response", null, HttpStatusCode.BadGateway));

            var syncManager = CreateSyncManager(mockMesh.Object, new TestLogger<FunctionsSyncManager>(), targetGroup, sku);

            var result = await syncManager.TryNotifyPlatformTriggersStoreAsync();

            Assert.Equal(!expectNotify, result.Success);
            Assert.Equal(expectNotify, result.PlatformStoreFailed);
            Assert.Equal(expectNotify ? "Platform didn't store the triggers payload." : null, result.Error);
            mockMesh.Verify(m => m.NotifyTriggersChanged(), expectNotify ? Times.Once() : Times.Never());
        }

        private static FunctionsSyncManager CreateSyncManager(IMeshServiceClient meshServiceClient, ILogger<FunctionsSyncManager> logger, string targetGroup, string sku = ScriptConstants.FlexConsumptionSku, string setTriggersDisabled = null)
        {
            var environmentMock = new Mock<IEnvironment>();
            environmentMock.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteSku)).Returns(sku);
            environmentMock.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.FunctionsTargetGroup)).Returns(targetGroup);
            environmentMock.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.FunctionsDisableSetTriggers)).Returns(setTriggersDisabled);

            var appHostOptions = new Mock<IOptionsMonitor<ScriptApplicationHostOptions>>();
            appHostOptions.SetupGet(p => p.CurrentValue).Returns(new ScriptApplicationHostOptions { ScriptPath = "/dev/null" });

            var httpClientFactory = new Mock<IHttpClientFactory>();
            httpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(new HttpClient());

            return new FunctionsSyncManager(
                Mock.Of<IHostIdProvider>(),
                appHostOptions.Object,
                logger,
                httpClientFactory.Object,
                Mock.Of<ISecretManagerProvider>(),
                Mock.Of<IScriptWebHostEnvironment>(),
                environmentMock.Object,
                new HostNameProvider(environmentMock.Object),
                Mock.Of<IFunctionMetadataManager>(),
                Mock.Of<IAzureBlobStorageProvider>(),
                Mock.Of<IScriptHostManager>(),
                meshServiceClient);
        }
    }
}