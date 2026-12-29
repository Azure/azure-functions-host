// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.WebJobs.Host.Executors;
using Microsoft.Azure.WebJobs.Host.Scale;
using Microsoft.Azure.WebJobs.Host.Storage;
using Microsoft.Azure.WebJobs.Script.Config;
using Microsoft.Azure.WebJobs.Script.Description;
using Microsoft.Azure.WebJobs.Script.ExtensionBundle;
using Microsoft.Azure.WebJobs.Script.WebHost;
using Microsoft.Azure.WebJobs.Script.WebHost.Management;
using Microsoft.Azure.WebJobs.Script.Workers;
using Microsoft.Azure.WebJobs.Script.Workers.Rpc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.WebJobs.Script.Tests;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;
using static Microsoft.Azure.WebJobs.Script.Tests.TestHelpers;
using FunctionMetadata = Microsoft.Azure.WebJobs.Script.Description.FunctionMetadata;

namespace Microsoft.Azure.WebJobs.Script.Tests.Managment
{
    public class FunctionsSyncManagerTests : IDisposable
    {
        private const string DefaultTestTaskHub = "TestHubValue";
        private const string DefaultTestConnection = "DurableStorage";
        private const string SyncManagerLogCategory = "Microsoft.Azure.WebJobs.Script.WebHost.Management.FunctionsSyncManager";

        private readonly string _testRootScriptPath;
        private readonly string _testHostConfigFilePath;
        private readonly ScriptApplicationHostOptions _hostOptions;
        private readonly FunctionsSyncManager _functionsSyncManager;
        private readonly Dictionary<string, string> _vars;
        private readonly StringBuilder _contentBuilder;
        private readonly MockHttpHandler _mockHttpHandler;
        private readonly TestLoggerProvider _loggerProvider;
        private readonly Mock<IScriptWebHostEnvironment> _mockWebHostEnvironment;
        private readonly Mock<IEnvironment> _mockEnvironment;
        private readonly HostNameProvider _hostNameProvider;
        private readonly Mock<ISecretManagerProvider> _secretManagerProviderMock;
        private readonly Mock<ISecretManager> _secretManagerMock;
        private readonly TestScriptHostService _scriptHostManager; // To refresh underlying IConfiguration for IAzureBlobStorageProvider
        private readonly IHostIdProvider _hostIdProvider;
        private readonly IOptionsMonitor<ScriptApplicationHostOptions> _optionsMonitor;
        private readonly ILoggerFactory _loggerFactory;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IFunctionMetadataManager _functionMetadataManager;
        private readonly IAzureBlobStorageProvider _azureBlobStorageProvider;
        private readonly IScriptHostManager _syncScriptHostManager;
        private string _function1;
        private bool _emptyContent;
        private bool _secretsEnabled;
        private JObject _testHostOptions;
        private string _sku = ScriptConstants.DynamicSku;
        private string _targetGroup;
        private string _setTriggersDisabled;

        public FunctionsSyncManagerTests()
        {
            _secretsEnabled = true;
            _testRootScriptPath = Path.GetTempPath();
            _testHostConfigFilePath = Path.Combine(_testRootScriptPath, ScriptConstants.HostMetadataFileName);
            FileUtility.DeleteFileSafe(_testHostConfigFilePath);

            _hostOptions = new ScriptApplicationHostOptions
            {
                ScriptPath = Path.Combine("x:", "root"),
                IsSelfHost = false,
                LogPath = Path.Combine("x:", "tmp", "log"),
                SecretsPath = Path.Combine("x:", "secrets")
            };

            var jobHostOptions = new ScriptJobHostOptions
            {
                RootScriptPath = _hostOptions.ScriptPath,
                RootLogPath = _hostOptions.LogPath
            };

            string testHostName = "appName.azurewebsites.net";
            _vars = new Dictionary<string, string>
            {
                { EnvironmentSettingNames.WebSiteAuthEncryptionKey, TestHelpers.GenerateKeyHexString() },
                { EnvironmentSettingNames.AzureWebsiteHostName, testHostName }
            };

            ResetMockFileSystem();

            _loggerProvider = new TestLoggerProvider();
            var loggerFactory = new LoggerFactory();
            loggerFactory.AddProvider(_loggerProvider);
            _contentBuilder = new StringBuilder();
            _mockHttpHandler = new MockHttpHandler(_contentBuilder);
            var httpClientFactory = TestHelpers.CreateHttpClientFactory(_mockHttpHandler);
            var factory = new TestOptionsFactory<ScriptApplicationHostOptions>(_hostOptions);
            var tokenSource = new TestChangeTokenSource<ScriptApplicationHostOptions>();
            var changeTokens = new[] { tokenSource };
            var optionsMonitor = new OptionsMonitor<ScriptApplicationHostOptions>(factory, changeTokens, factory);
            _secretManagerProviderMock = new Mock<ISecretManagerProvider>(MockBehavior.Strict);
            _secretManagerMock = new Mock<ISecretManager>(MockBehavior.Strict);
            _secretManagerProviderMock.SetupGet(p => p.Current).Returns(_secretManagerMock.Object);
            _secretManagerProviderMock.SetupGet(p => p.SecretsEnabled).Returns(() => _secretsEnabled);
            var hostSecretsInfo = new HostSecretsInfo();
            hostSecretsInfo.MasterKey = "aaa";
            hostSecretsInfo.FunctionKeys = new Dictionary<string, string>
                {
                    { "TestHostFunctionKey1", "aaa" },
                    { "TestHostFunctionKey2", "bbb" }
                };
            hostSecretsInfo.SystemKeys = new Dictionary<string, string>
                {
                    { "TestSystemKey1", "aaa" },
                    { "TestSystemKey2", "bbb" }
                };
            _secretManagerMock.Setup(p => p.GetHostSecretsAsync()).ReturnsAsync(hostSecretsInfo);
            Dictionary<string, string> functionSecretsResponse = new Dictionary<string, string>()
                {
                    { "TestFunctionKey1", "aaa" },
                    { "TestFunctionKey2", "bbb" }
                };
            _secretManagerMock.Setup(p => p.GetFunctionSecretsAsync("function1")).ReturnsAsync(functionSecretsResponse);
            _secretManagerMock.Setup(p => p.ClearCache());

            var configuration = ScriptSettingsManager.BuildDefaultConfiguration();
            var hostIdProviderMock = new Mock<IHostIdProvider>(MockBehavior.Strict);
            hostIdProviderMock.Setup(p => p.GetHostIdAsync(CancellationToken.None)).ReturnsAsync("testhostid123");
            _mockWebHostEnvironment = new Mock<IScriptWebHostEnvironment>(MockBehavior.Strict);
            _mockWebHostEnvironment.SetupGet(p => p.InStandbyMode).Returns(false);
            _mockEnvironment = new Mock<IEnvironment>(MockBehavior.Strict);
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteArmCacheEnabled)).Returns("1");
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteContainerReady)).Returns("1");
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.CoreToolsEnvironment)).Returns((string)null);
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AppKind)).Returns((string)null);
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.FunctionWorkerRuntime)).Returns("dotnet");
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.WebSiteAuthEncryptionKey)).Returns("1");
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteInstanceId)).Returns("1");
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteHostName)).Returns(testHostName);
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.SkipSslValidation)).Returns((string)null);
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebJobsSecretStorageType)).Returns("blob");
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.KubernetesServiceHost)).Returns("");
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.PodNamespace)).Returns("");
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.ManagedEnvironment)).Returns((string)null);
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteName)).Returns((string)null);
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteSlotName)).Returns((string)null);
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebJobsFeatureFlags)).Returns((string)null);
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteSku)).Returns(() => _sku);
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.FunctionsTargetGroup)).Returns(() => _targetGroup);
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.FunctionsDisableSetTriggers)).Returns(() => _setTriggersDisabled);
            _mockEnvironment.Setup(p => p.Platform).Returns(System.Runtime.InteropServices.OSPlatform.Windows);

            _hostNameProvider = new HostNameProvider(_mockEnvironment.Object);

            var workerRuntimeResolverMock = new Mock<IWorkerRuntimeResolver>(MockBehavior.Strict);
            workerRuntimeResolverMock.Setup(p => p.GetWorkerRuntime(It.IsAny<string>())).Returns((string)null);

            var functionMetadataProvider = new HostFunctionMetadataProvider(optionsMonitor, NullLogger<HostFunctionMetadataProvider>.Instance, new TestMetricsLogger(), workerRuntimeResolverMock.Object);
            var defaultProvider = new FunctionMetadataProvider(NullLogger<FunctionMetadataProvider>.Instance, null, functionMetadataProvider, new OptionsWrapper<FunctionsHostingConfigOptions>(new FunctionsHostingConfigOptions()), _mockEnvironment.Object);
            var functionMetadataManager = TestFunctionMetadataManager.GetFunctionMetadataManager(new OptionsWrapper<ScriptJobHostOptions>(jobHostOptions), defaultProvider, null, loggerFactory, new TestOptionsMonitor<LanguageWorkerOptions>(CreateLanguageWorkerConfigSettings()));

            _scriptHostManager = new TestScriptHostService(configuration);
            var azureBlobStorageProvider = TestHelpers.GetAzureBlobStorageProvider(configuration, scriptHostManager: _scriptHostManager);

            var mockHostOptionsProvider = new Mock<IHostOptionsProvider>(MockBehavior.Strict);
            mockHostOptionsProvider.Setup(p => p.GetOptions()).Returns(() => _testHostOptions);
            var mockScriptHostManager = new Mock<IScriptHostManager>(MockBehavior.Strict);
            var scriptHostManagerServiceProviderMock = mockScriptHostManager.As<IServiceProvider>();
            scriptHostManagerServiceProviderMock.Setup(p => p.GetService(typeof(IHostOptionsProvider))).Returns(() => mockHostOptionsProvider.Object);

            var concurrencyOptions = new ConcurrencyOptions
            {
                DynamicConcurrencyEnabled = true,
                MaximumFunctionConcurrency = 100,
                CPUThreshold = 0.85f
            };
            var extensions = new JObject()
            {
                { "testExtension1", new JObject()  { { "p1", 1 }, { "p2", 2 } } },
                { "testExtension2", new JObject()  { { "p1", 1 }, { "p2", 2 }, { "pwd", "secret password!" } } }
            };
            _testHostOptions = new JObject
            {
                { "extensions", extensions },
                { "concurrency", JObject.FromObject(concurrencyOptions) }
            };

            _hostIdProvider = hostIdProviderMock.Object;
            _optionsMonitor = optionsMonitor;
            _loggerFactory = loggerFactory;
            _httpClientFactory = httpClientFactory;
            _functionMetadataManager = functionMetadataManager;
            _azureBlobStorageProvider = azureBlobStorageProvider;
            _syncScriptHostManager = mockScriptHostManager.Object;

            _functionsSyncManager = CreateFunctionsSyncManager();
        }

        private FunctionsSyncManager CreateFunctionsSyncManager(IMeshServiceClient meshServiceClient = null)
        {
            return new FunctionsSyncManager(
                _hostIdProvider,
                _optionsMonitor,
                _loggerFactory.CreateLogger<FunctionsSyncManager>(),
                _httpClientFactory,
                _secretManagerProviderMock.Object,
                _mockWebHostEnvironment.Object,
                _mockEnvironment.Object,
                _hostNameProvider,
                _functionMetadataManager,
                _azureBlobStorageProvider,
                _syncScriptHostManager,
                meshServiceClient);
        }

        private string GetExpectedTriggersPayload(string postedConnection = DefaultTestConnection, string postedTaskHub = DefaultTestTaskHub, string durableVersion = "V2")
        {
            JArray triggers = new JArray();

            void AddDurableExtendedProperties(JObject f)
            {
                if (postedTaskHub != null)
                {
                    f.Add("taskHubName", postedTaskHub);
                }
                if (postedConnection != null && durableVersion == "V2")
                {
                    f.Add("storageProvider", new JObject { { "connectionStringName", "DurableConnection" } });
                }
            }

            JObject f1 = new JObject
            {
                { "authLevel", "anonymous" },
                { "type", "httpTrigger" },
                { "direction", "in" },
                { "name", "req" },
                { "functionName", "function1" }
            };
            if (_mockEnvironment.Object.IsFlexConsumptionSku())
            {
                f1.Add("functionGroup", "http");
            }
            triggers.Add(f1);

            JObject f2 = new JObject
            {
                { "name", "myQueueItem" },
                { "type", "orchestrationTrigger" },
                { "direction", "in" },
                { "queueName", "myqueue-items" },
                { "connection", postedConnection ?? string.Empty },
                { "functionName", "function2" }
            };
            if (_mockEnvironment.Object.IsFlexConsumptionSku())
            {
                f2.Add("functionGroup", "durable");
            }
            AddDurableExtendedProperties(f2);
            triggers.Add(f2);

            JObject f3 = new JObject
            {
                { "name", "myQueueItem" },
                { "type", "activityTrigger" },
                { "direction", "in" },
                { "queueName", "myqueue-items" },
                { "connection", postedConnection  ?? string.Empty },
                { "functionName", "function3" }
            };
            if (_mockEnvironment.Object.IsFlexConsumptionSku())
            {
                f3.Add("functionGroup", "durable");
            }
            AddDurableExtendedProperties(f3);
            triggers.Add(f3);

            return triggers.ToString(Formatting.None);
        }

        private void ResetMockFileSystem(string hostJsonContent = null, string extensionsJsonContent = null)
        {
            var fileSystem = CreateFileSystem(_hostOptions, hostJsonContent, extensionsJsonContent);
            FileUtility.Instance = fileSystem;
        }

        [Fact]
        public async Task GetTriggersAsync_ReturnsExpectedContent()
        {
            // Act
            var result = await _functionsSyncManager.GetTriggersAsync();

            // Assert
            Assert.True(result.Success);
            Assert.Null(result.Error);
            Assert.NotNull(result.Content);

            var content = JObject.Parse(result.Content);
            var triggers = content["triggers"];
            Assert.Equal(GetExpectedTriggersPayload(durableVersion: "V1"), triggers.ToString(Formatting.None));
        }

        [Theory]
        [InlineData(false, false, false)]
        [InlineData(false, false, true)]
        [InlineData(false, true, false)]
        [InlineData(false, true, true)]
        [InlineData(true, false, false)]
        [InlineData(true, false, true)]
        [InlineData(true, true, false)]
        [InlineData(true, true, true)]
        public async Task GetTriggersAsync_DurableVersionLookup_OverridesOnlyTheSelectedSource(bool selectedSource, bool legacyCheck, bool useBundles)
        {
            _mockEnvironment.Setup(value => value.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteName)).Returns("TestHubValue");
            _vars[EnvironmentSettingNames.AzureWebJobsFeatureFlags] = legacyCheck ? ScriptConstants.FeatureFlagEnableLegacyDurableVersionCheck : null;
            using TestScopedEnvironmentVariable environment = new(_vars);
            SetupDurableExtension(GetHostConfig(new JObject(), useBundles).ToString(), durableExtensionJsonVersion: "2.0.0.0");
            string metadataPath = Path.Combine(_hostOptions.ScriptPath, "selected-extensions");
            string probingPath = null;
            Mock<IExtensionPathProvider> paths = new(MockBehavior.Strict);
            paths.SetupGet(value => value.UseExtensionBundles).Returns(!selectedSource);
            if (selectedSource)
            {
                paths.Setup(value => value.TryResolveExtensionsMetadataPath(_hostOptions.ScriptPath, out metadataPath, out probingPath)).Returns(true);
                Mock.Get(FileUtility.Instance.File).Setup(value => value.Open(
                    Path.Combine(metadataPath, ScriptConstants.ExtensionsMetadataFileName), It.IsAny<FileMode>(), It.IsAny<FileAccess>(), It.IsAny<FileShare>()))
                    .Returns(() => new MemoryStream(Encoding.UTF8.GetBytes(GetExtensionsJson("1.8.3.0"))));
            }

            Mock.Get(_syncScriptHostManager).As<IServiceProvider>()
                .Setup(value => value.GetService(typeof(IExtensionPathProvider))).Returns(paths.Object);

            var result = await _functionsSyncManager.GetTriggersAsync();

            bool usesV1 = selectedSource || (legacyCheck && useBundles);
            Assert.True(result.Success);
            Assert.Equal(GetExpectedTriggersPayload(postedConnection: null, postedTaskHub: usesV1 ? null : "TestHubValue", durableVersion: usesV1 ? "V1" : "V2"),
                JObject.Parse(result.Content)["triggers"].ToString(Formatting.None));
            paths.Verify(value => value.TryResolveExtensionsMetadataPath(_hostOptions.ScriptPath, out metadataPath, out probingPath),
                selectedSource ? Times.Once() : Times.Never());
        }

        [Fact]
        public async Task TrySyncTriggers_StandbyMode_ReturnsFalse()
        {
            using (var env = new TestScopedEnvironmentVariable(_vars))
            {
                _mockWebHostEnvironment.SetupGet(p => p.InStandbyMode).Returns(true);
                var result = await _functionsSyncManager.TrySyncTriggersAsync();
                Assert.False(result.Success);
                var expectedMessage = "Invalid environment for SyncTriggers operation.";
                Assert.Equal(expectedMessage, result.Error);
            }
        }

        [Fact]
        public async Task TrySyncTriggers_PlaceholderWarmupPayload_DoesNotPublish()
        {
            // Repro for the SyncTriggers race in azure-functions-host#10169.
            //
            // When a specialization times out (the placeholder env-reload exceeds its 30s
            // timeout), the host is torn down but an inbound (foreground) SyncTriggers request
            // that raced the deploy can still be served by the host while it is only exposing
            // the placeholder "WarmUp" function. InStandbyMode has already latched to false by
            // this point (placeholder mode is cleared early during specialization), so the
            // existing standby guard does NOT catch this window. The result is that the
            // placeholder WarmUp trigger payload gets published via SetTriggers, and because
            // foreground syncs bypass the hash blob the app can stay stuck showing only WarmUp.
            //
            // Fix 1: while the active host is still the placeholder/standby host (its job host
            // options report IsStandbyConfiguration), SyncTriggers must never publish, so the
            // placeholder WarmUp trigger payload can't reach the FrontEnd.
            var warmupMetadata = new FunctionMetadata
            {
                Name = Microsoft.Azure.WebJobs.Script.WebHost.WarmUpConstants.FunctionName,
                ScriptFile = "run.csx"
            };
            warmupMetadata.Bindings.Add(new BindingMetadata
            {
                Name = "req",
                Type = "httpTrigger",
                Direction = BindingDirection.In,
                Raw = new JObject
                {
                    { "authLevel", "anonymous" },
                    { "type", "httpTrigger" },
                    { "direction", "in" },
                    { "name", "req" },
                    { "methods", new JArray("get", "post") },
                    { "route", "{x:regex(^(warmup|csharphttpwarmup)$)}" }
                }
            });

            var metadataManagerMock = new Mock<IFunctionMetadataManager>(MockBehavior.Strict);
            metadataManagerMock
                .Setup(m => m.GetFunctionMetadata(It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>()))
                .Returns(ImmutableArray.Create(warmupMetadata));

            // Keep the test on the minimal-payload path; the guard must prevent the publish
            // regardless of whether the ARM cache (extended payload) is enabled.
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteArmCacheEnabled)).Returns("0");

            // The active host is still the placeholder/standby host during the specialization
            // race window. Model that by exposing a job host whose options report the standby
            // configuration - this is the reliable signal the guard checks (InStandbyMode and the
            // webhost-level options both latch out of standby too early to catch this window).
            var standbyJobHostOptions = new OptionsWrapper<ScriptJobHostOptions>(new ScriptJobHostOptions { IsStandbyConfiguration = true });
            var standbyScriptHostManagerMock = new Mock<IScriptHostManager>(MockBehavior.Strict);
            standbyScriptHostManagerMock.As<IServiceProvider>()
                .Setup(p => p.GetService(typeof(IOptions<ScriptJobHostOptions>)))
                .Returns(standbyJobHostOptions);

            var syncManager = new FunctionsSyncManager(
                _hostIdProvider,
                _optionsMonitor,
                _loggerFactory.CreateLogger<FunctionsSyncManager>(),
                _httpClientFactory,
                _secretManagerProviderMock.Object,
                _mockWebHostEnvironment.Object,
                _mockEnvironment.Object,
                _hostNameProvider,
                metadataManagerMock.Object,
                _azureBlobStorageProvider,
                standbyScriptHostManagerMock.Object,
                null);

            using (var env = new TestScopedEnvironmentVariable(_vars))
            {
                _mockHttpHandler.Reset();

                // Foreground sync (isBackgroundSync: false) - the racing inbound request.
                var result = await syncManager.TrySyncTriggersAsync();

                // No SetTriggers request should have been made for a placeholder-only payload.
                Assert.Equal(0, _mockHttpHandler.RequestCount);
                Assert.Equal(0, _contentBuilder.Length);

                // The standby guard blocks the publish and reports failure, matching the existing
                // standby/placeholder skip contract (surfaced as a 500 by the admin/host/synctriggers endpoint).
                Assert.False(result.Success);
                Assert.Equal("Active host is in standby configuration. Skipping SyncTriggers to avoid publishing placeholder triggers.", result.Error);
            }
        }

        [Theory]
        [InlineData(HttpStatusCode.OK)]
        [InlineData(HttpStatusCode.BadRequest)]
        public async Task TrySyncTriggers_FallbackPayloadFitsWithinLimit(HttpStatusCode statusCode)
        {
            // create a dummy file that pushes us over size
            string maxString = new string('x', ScriptConstants.MaxTriggersStringLength + 1);
            _function1 = $"{{ bindings: [], test: '{maxString}'}}";
            _mockHttpHandler.MockStatusCode = statusCode;

            using (var env = new TestScopedEnvironmentVariable(_vars))
            {
                Assert.True(_functionsSyncManager.ArmCacheEnabled);

                var result = await _functionsSyncManager.TrySyncTriggersAsync();
                VerifySyncOutcome(result, LogLevel.Debug);
                Assert.Contains(_loggerProvider.GetAllLogMessages(), m => m.Level == LogLevel.Warning && m.FormattedMessage.EndsWith("Reverting to minimal format.", StringComparison.Ordinal));

                string syncString = _contentBuilder.ToString();
                Assert.True(Encoding.UTF8.GetByteCount(syncString) < ScriptConstants.MaxTriggersStringLength);
                var syncContent = JObject.Parse(syncString);

                Assert.Equal(3, syncContent.Count);
                Assert.Equal("testhostid123", syncContent["hostId"]);

                JArray triggers = (JArray)syncContent["triggers"];
                Assert.Equal(2, triggers.Count);

                JObject hostConfig = (JObject)syncContent["hostConfig"];
                Assert.Equal(2, hostConfig.Count);
            }
        }

        [Theory]
        [InlineData("1", HttpStatusCode.BadRequest, LogLevel.Error)]
        [InlineData("0", HttpStatusCode.BadRequest, LogLevel.Error)]
        [InlineData("1", HttpStatusCode.RequestEntityTooLarge, LogLevel.Error)]
        [InlineData("1", HttpStatusCode.OK, LogLevel.Debug)]
        [InlineData("1", HttpStatusCode.InternalServerError, LogLevel.Debug)]
        public async Task TrySyncTriggers_OversizedMinimalPayload_LogsErrorOnlyForSizeRejections(string armCacheEnabled, HttpStatusCode statusCode, LogLevel expectedLevel)
        {
            string route = new string('x', ScriptConstants.MaxTriggersStringLength + 1);
            SetHttpTriggerRoute(route);
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteArmCacheEnabled)).Returns(armCacheEnabled);
            _mockHttpHandler.MockStatusCode = statusCode;

            using var env = new TestScopedEnvironmentVariable(_vars);
            var result = await _functionsSyncManager.TrySyncTriggersAsync();

            VerifySyncOutcome(result, expectedLevel);
            var payload = JObject.Parse(_contentBuilder.ToString());
            Assert.Null(payload["functions"]);
            Assert.Equal(route, (string)payload["triggers"][0]["route"]);
        }

        [Theory]
        [InlineData(0, LogLevel.Debug)]
        [InlineData(1, LogLevel.Error)]
        public async Task TrySyncTriggers_DirectMinimalPayload_UsesUtf8ByteLimit(int bytesOverLimit, LogLevel expectedLevel)
        {
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteArmCacheEnabled)).Returns("0");
            _mockHttpHandler.MockStatusCode = HttpStatusCode.RequestEntityTooLarge;
            using var env = new TestScopedEnvironmentVariable(_vars);

            // Measure the envelope so the multibyte request lands exactly at the limit or one byte over.
            const string prefix = "\u00e9";
            SetHttpTriggerRoute(prefix);
            var baseline = await _functionsSyncManager.GetTriggersAsync();
            ResetMockFileSystem();
            int size = ScriptConstants.MaxTriggersStringLength + bytesOverLimit;
            SetHttpTriggerRoute(prefix + new string('x', size - Encoding.UTF8.GetByteCount(baseline.Content)));

            var result = await _functionsSyncManager.TrySyncTriggersAsync();

            Assert.True(_contentBuilder.Length <= ScriptConstants.MaxTriggersStringLength);
            Assert.Equal(size, Encoding.UTF8.GetByteCount(_contentBuilder.ToString()));
            VerifySyncOutcome(result, expectedLevel);
        }

        [Fact]
        public async Task TrySyncTriggers_OversizedExtendedPayload_LogsDebug()
        {
            string metadata = new string('\u00e9', ScriptConstants.MaxTriggersStringLength / 2);
            _function1 = $"{{ bindings: [], test: '{metadata}'}}";
            _mockHttpHandler.MockStatusCode = HttpStatusCode.BadRequest;

            using var env = new TestScopedEnvironmentVariable(_vars);
            var result = await _functionsSyncManager.TrySyncTriggersAsync();

            string content = _contentBuilder.ToString();
            Assert.True(Encoding.UTF8.GetByteCount(content) > ScriptConstants.MaxTriggersStringLength);
            Assert.NotNull(JObject.Parse(content)["functions"]);
            VerifySyncOutcome(result, LogLevel.Debug);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TrySyncTriggers_OversizedMinimalPayloadOnKubernetes_LogsDebug(bool isContainerApp)
        {
            SetupKubernetesEnvironment(isContainerApp);
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteArmCacheEnabled)).Returns("0");
            _mockHttpHandler.MockStatusCode = HttpStatusCode.BadRequest;
            SetHttpTriggerRoute(new string('x', ScriptConstants.MaxTriggersStringLength + 1));

            using var env = new TestScopedEnvironmentVariable(_vars);
            var result = await _functionsSyncManager.TrySyncTriggersAsync();

            VerifySyncOutcome(result, LogLevel.Debug);
            Assert.Equal("/api/operations/settriggers", _mockHttpHandler.LastRequest.RequestUri.AbsolutePath);
            Assert.True(_contentBuilder.Length > ScriptConstants.MaxTriggersStringLength);
        }

        private void SetHttpTriggerRoute(string route)
        {
            _function1 = $$"""
                {
                    "scriptFile": "main.py",
                    "bindings": [
                        { "name": "req", "type": "httpTrigger", "direction": "in", "authLevel": "anonymous", "route": "{{route}}" }
                    ]
                }
                """;
        }

        private void VerifySyncOutcome(TriggersOperationResult result, LogLevel expectedLevel)
        {
            Assert.Equal(1, _mockHttpHandler.RequestCount);
            bool expectedSuccess = _mockHttpHandler.MockStatusCode is HttpStatusCode.OK;
            Assert.Equal(expectedSuccess, result.Success);
            Assert.Equal(expectedSuccess ? null : $"SyncTriggers call failed (StatusCode={_mockHttpHandler.MockStatusCode}).", result.Error);

            var logs = _loggerProvider.GetAllLogMessages().Where(m => string.Equals(m.Category, SyncManagerLogCategory, StringComparison.Ordinal));
            var outcome = Assert.Single(logs, m => m.Level == LogLevel.Error || m.FormattedMessage.StartsWith("SyncTriggers call ", StringComparison.Ordinal));
            Assert.Equal(expectedLevel, outcome.Level);
            string expectedMessage = result.Error ?? "SyncTriggers call succeeded.";
            if (expectedLevel == LogLevel.Error)
            {
                int size = Encoding.UTF8.GetByteCount(_contentBuilder.ToString());
                expectedMessage += $" The minimal payload size of {size} bytes exceeds the limit of {ScriptConstants.MaxTriggersStringLength} bytes.";
            }

            Assert.Equal(expectedMessage, outcome.FormattedMessage);
        }

        [Fact]
        public async Task TrySyncTriggers_LocalEnvironment_ReturnsFalse()
        {
            using (var env = new TestScopedEnvironmentVariable(_vars))
            {
                _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.CoreToolsEnvironment)).Returns("1");
                var result = await _functionsSyncManager.TrySyncTriggersAsync();
                Assert.False(result.Success);
                var expectedMessage = "Invalid environment for SyncTriggers operation.";
                Assert.Equal(expectedMessage, result.Error);
            }
        }

        private void SetupKubernetesEnvironment(bool isContainerApp)
        {
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable("FUNCTIONS_API_SERVER")).Returns("https://appname.azurewebsites.net");
            if (isContainerApp)
            {
                _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.ManagedEnvironment)).Returns("true");
                _mockEnvironment.Setup(p => p.GetEnvironmentVariable("CONTAINER_APP_NAME")).Returns("appname");
                _mockEnvironment.Setup(p => p.GetEnvironmentVariable("CONTAINER_APP_NAMESPACE")).Returns("appns");
                _mockEnvironment.Setup(p => p.GetEnvironmentVariable("CONTAINER_APP_REVISION")).Returns("appname--r1");
            }
            else
            {
                _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.KubernetesServiceHost)).Returns("kubhost");
                _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.PodNamespace)).Returns("podns");
            }
        }

        [Fact]
        public async Task TrySyncTriggers_ManagedAppEnv_WithNo_AzureWebJobsStorage_ReturnsTrue()
        {
            _vars.Add("AzureWebJobsStorage", null);
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteArmCacheEnabled)).Returns("0");

            using (var env = new TestScopedEnvironmentVariable(_vars))
            {
                SetupKubernetesEnvironment(isContainerApp: true);

                // _functionsSyncManager is initialized in the constructor with all the secrets from environment,
                // so HostAzureBlobStorageProvider will have AzureWebJobsStorage defined in both ActiveHostConfigurationSource
                // and the WebHost IConfiguration source from DI.
                // The TestScopedEnvironmentVariable only changes the WebHost level IConfiguration
                // When it is set to empty/null, the connection string from the ActiveHostConfigurationSource wins (never changed since it is set in
                // constructor as mentioned).
                // Therefore, we need to force refresh the configuration with an ActiveHostChanged event. This is because setting an empty/null environment variable
                // removes it, but will not remove it from the ActiveHostConfigurationSource.
                _scriptHostManager.OnActiveHostChanged();
                var result = await _functionsSyncManager.TrySyncTriggersAsync(isBackgroundSync: true);
                Assert.True(result.Success);
                VerifyResultWithCacheOff(durableVersion: "V1");
            }
        }

        [Fact]
        public async Task TrySyncTriggers_KubernetesManagedEnv_WithNo_AzureWebJobsStorage_ReturnsTrue()
        {
            _vars.Add("AzureWebJobsStorage", null);
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteArmCacheEnabled)).Returns("0");

            using (var env = new TestScopedEnvironmentVariable(_vars))
            {
                SetupKubernetesEnvironment(isContainerApp: false);

                // _functionsSyncManager is initialized in the constructor with all the secrets from environment,
                // so HostAzureBlobStorageProvider will have AzureWebJobsStorage defined in both ActiveHostConfigurationSource
                // and the WebHost IConfiguration source from DI.
                // The TestScopedEnvironmentVariable only changes the WebHost level IConfiguration
                // When it is set to empty/null, the connection string from the ActiveHostConfigurationSource wins (never changed since it is set in
                // constructor as mentioned).
                // Therefore, we need to force refresh the configuration with an ActiveHostChanged event. This is because setting an empty/null environment variable
                // removes it, but will not remove it from the ActiveHostConfigurationSource.
                _scriptHostManager.OnActiveHostChanged();
                var result = await _functionsSyncManager.TrySyncTriggersAsync(isBackgroundSync: true);
                Assert.True(result.Success);
                VerifyResultWithCacheOff(durableVersion: "V1");
            }
        }

        [Fact]
        public void ArmCacheEnabled_VerifyDefault()
        {
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteArmCacheEnabled)).Returns((string)null);
            Assert.True(_functionsSyncManager.ArmCacheEnabled);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TrySyncTriggers_PostsExpectedContent(bool cacheEnabled)
        {
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteArmCacheEnabled)).Returns(cacheEnabled ? "1" : "0");

            using (var env = new TestScopedEnvironmentVariable(_vars))
            {
                Assert.Equal(_functionsSyncManager.ArmCacheEnabled, cacheEnabled);

                // Act
                var syncResult = await _functionsSyncManager.TrySyncTriggersAsync();

                // Assert
                Assert.True(syncResult.Success, "SyncTriggers should return success true");
                Assert.True(string.IsNullOrEmpty(syncResult.Error), "Error should be null or empty");

                // verify expected headers
                Assert.Equal(ScriptConstants.FunctionsUserAgent, _mockHttpHandler.LastRequest.Headers.UserAgent.ToString());
                Assert.True(_mockHttpHandler.LastRequest.Headers.Contains(ScriptConstants.AntaresLogIdHeaderName));
                Assert.NotEmpty(_mockHttpHandler.LastRequest.Headers.GetValues(ScriptConstants.SiteTokenHeaderName));

                if (cacheEnabled)
                {
                    VerifyResultWithCacheOn(durableVersion: "V1");
                }
                else
                {
                    VerifyResultWithCacheOff(durableVersion: "V1");
                }
            }
        }

        [Theory]
        [InlineData(ScriptConstants.DynamicSku, FunctionGroups.Http, false)]
        [InlineData(ScriptConstants.FlexConsumptionSku, null, true)]
        [InlineData(ScriptConstants.FlexConsumptionSku, FunctionGroups.Durable, false)]
        [InlineData(ScriptConstants.FlexConsumptionSku, FunctionGroups.Http, true)]
        public async Task TrySyncTriggers_NotifiesPlatform_OnlyOnFlexHttpWorkers(string sku, string targetGroup, bool expectNotify)
        {
            _sku = sku;
            _targetGroup = targetGroup;

            var meshServiceClientMock = new Mock<IMeshServiceClient>(MockBehavior.Strict);
            meshServiceClientMock.Setup(p => p.NotifyTriggersChanged()).Returns(Task.CompletedTask);
            var syncManager = CreateFunctionsSyncManager(meshServiceClientMock.Object);

            using (var env = new TestScopedEnvironmentVariable(_vars))
            {
                var syncResult = await syncManager.TrySyncTriggersAsync();

                Assert.True(syncResult.Success, $"SyncTriggers should return success true. Error: '{syncResult.Error}'");
                Assert.False(syncResult.PlatformStoreFailed);
                Assert.Equal(1, _mockHttpHandler.RequestCount);
                meshServiceClientMock.Verify(
                    p => p.NotifyTriggersChanged(),
                    expectNotify ? Times.Once() : Times.Never());
            }
        }

        [Theory]
        [InlineData(HttpStatusCode.BadGateway, true)]
        [InlineData(HttpStatusCode.GatewayTimeout, true)]
        [InlineData(HttpStatusCode.InternalServerError, false)]
        public async Task TrySyncTriggers_FlexHttpWorker_FailsOnlyWhenPlatformStoreFails(HttpStatusCode platformStatus, bool expectStoreFailed)
        {
            _sku = ScriptConstants.FlexConsumptionSku;
            _targetGroup = FunctionGroups.Http;

            var meshServiceClientMock = new Mock<IMeshServiceClient>(MockBehavior.Strict);
            meshServiceClientMock.Setup(p => p.NotifyTriggersChanged())
                .ThrowsAsync(new HttpRequestException("simulated platform response", null, platformStatus));
            var syncManager = CreateFunctionsSyncManager(meshServiceClientMock.Object);

            using (var env = new TestScopedEnvironmentVariable(_vars))
            {
                var syncResult = await syncManager.TrySyncTriggersAsync();

                // The SQL publish happens either way; only a 502 or 504 from the platform fails the sync.
                Assert.Equal(1, _mockHttpHandler.RequestCount);
                Assert.Equal(!expectStoreFailed, syncResult.Success);
                Assert.Equal(expectStoreFailed, syncResult.PlatformStoreFailed);
                Assert.Equal(expectStoreFailed ? "Platform didn't store the triggers payload." : null, syncResult.Error);
            }
        }

        [Fact]
        public async Task TrySyncTriggers_FlexHttpWorker_NotifiesInParallelWithPublish()
        {
            _sku = ScriptConstants.FlexConsumptionSku;
            _targetGroup = FunctionGroups.Http;

            var notification = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var meshServiceClientMock = new Mock<IMeshServiceClient>(MockBehavior.Strict);
            meshServiceClientMock.Setup(p => p.NotifyTriggersChanged()).Returns(notification.Task);
            var syncManager = CreateFunctionsSyncManager(meshServiceClientMock.Object);

            using (var env = new TestScopedEnvironmentVariable(_vars))
            {
                var syncTask = syncManager.TrySyncTriggersAsync();

                // The SQL publish happens while the platform is still holding the notification.
                await TestHelpers.Await(() => _mockHttpHandler.RequestCount == 1, timeout: 5000);
                Assert.False(syncTask.IsCompleted);

                notification.SetResult();
                var syncResult = await syncTask;
                Assert.True(syncResult.Success, $"SyncTriggers should return success true. Error: '{syncResult.Error}'");
            }
        }

        [Fact]
        public async Task TrySyncTriggers_FlexHttpWorker_BackgroundSyncDoesNotNotify()
        {
            _sku = ScriptConstants.FlexConsumptionSku;
            _targetGroup = FunctionGroups.Http;

            var meshServiceClientMock = new Mock<IMeshServiceClient>(MockBehavior.Strict);
            var syncManager = CreateFunctionsSyncManager(meshServiceClientMock.Object);

            using (var env = new TestScopedEnvironmentVariable(_vars))
            {
                // No stored hash, so the background sync publishes.
                var hashBlob = await syncManager.GetHashBlobAsync();
                if (hashBlob != null)
                {
                    await hashBlob.DeleteIfExistsAsync();
                }

                var syncResult = await syncManager.TrySyncTriggersAsync(isBackgroundSync: true);

                Assert.True(syncResult.Success, $"SyncTriggers should return success true. Error: '{syncResult.Error}'");
                Assert.Equal(1, _mockHttpHandler.RequestCount);
                meshServiceClientMock.Verify(p => p.NotifyTriggersChanged(), Times.Never());
            }
        }

        [Fact]
        public async Task TrySyncTriggers_SetTriggersDisabled_SkipsPublishAndBackgroundSync()
        {
            _sku = ScriptConstants.FlexConsumptionSku;
            _targetGroup = FunctionGroups.Http;
            _setTriggersDisabled = "1";

            var meshServiceClientMock = new Mock<IMeshServiceClient>(MockBehavior.Strict);
            meshServiceClientMock.Setup(p => p.NotifyTriggersChanged()).Returns(Task.CompletedTask);
            var syncManager = CreateFunctionsSyncManager(meshServiceClientMock.Object);

            using (var env = new TestScopedEnvironmentVariable(_vars))
            {
                // Foreground: the platform is notified and stores the payload; nothing is published to SQL.
                var syncResult = await syncManager.TrySyncTriggersAsync();
                Assert.True(syncResult.Success, $"SyncTriggers should return success true. Error: '{syncResult.Error}'");
                Assert.Equal(0, _mockHttpHandler.RequestCount);
                meshServiceClientMock.Verify(p => p.NotifyTriggersChanged(), Times.Once());

                // Background: nothing to do without the SQL publish.
                syncResult = await syncManager.TrySyncTriggersAsync(isBackgroundSync: true);
                Assert.True(syncResult.Success, $"SyncTriggers should return success true. Error: '{syncResult.Error}'");
                Assert.Equal(0, _mockHttpHandler.RequestCount);
                meshServiceClientMock.Verify(p => p.NotifyTriggersChanged(), Times.Once());
            }
        }

        [Fact]
        public async Task TrySyncTriggers_SetTriggersDisabled_PlatformUnreachable_FailsTheSync()
        {
            _sku = ScriptConstants.FlexConsumptionSku;
            _targetGroup = FunctionGroups.Http;
            _setTriggersDisabled = "1";

            var meshServiceClientMock = new Mock<IMeshServiceClient>(MockBehavior.Strict);
            meshServiceClientMock.Setup(p => p.NotifyTriggersChanged())
                .ThrowsAsync(new HttpRequestException("simulated mesh failure"));
            var syncManager = CreateFunctionsSyncManager(meshServiceClientMock.Object);

            using (var env = new TestScopedEnvironmentVariable(_vars))
            {
                // The platform's store is the only copy, so a failed notification fails the sync.
                var syncResult = await syncManager.TrySyncTriggersAsync();
                Assert.False(syncResult.Success);
                Assert.True(syncResult.PlatformStoreFailed);
                Assert.Equal(0, _mockHttpHandler.RequestCount);
            }
        }

        [Fact]
        public async Task TrySyncTriggers_SetTriggersDisabled_NonHttpGroupWorker_PublishesToSql()
        {
            _sku = ScriptConstants.FlexConsumptionSku;
            _targetGroup = FunctionGroups.Durable;
            _setTriggersDisabled = "1";

            var meshServiceClientMock = new Mock<IMeshServiceClient>(MockBehavior.Strict);
            var syncManager = CreateFunctionsSyncManager(meshServiceClientMock.Object);

            using (var env = new TestScopedEnvironmentVariable(_vars))
            {
                // This worker doesn't notify the platform, so the SQL publish isn't skipped.
                var syncResult = await syncManager.TrySyncTriggersAsync();
                Assert.True(syncResult.Success, $"SyncTriggers should return success true. Error: '{syncResult.Error}'");
                Assert.False(syncResult.PlatformStoreFailed);
                Assert.Equal(1, _mockHttpHandler.RequestCount);
                meshServiceClientMock.Verify(p => p.NotifyTriggersChanged(), Times.Never());
            }
        }

        private void VerifyResultWithCacheOn(string connection = DefaultTestConnection, string expectedTaskHub = "TestHubValue", string durableVersion = "V2")
        {
            var result = VerifyResultCommon(connection, expectedTaskHub, durableVersion);

            // verify functions
            var functions = (JArray)result["functions"];
            Assert.Equal(3, functions.Count);

            // verify secrets
            var secrets = (JObject)result["secrets"];
            var hostSecrets = (JObject)secrets["host"];
            Assert.Equal("aaa", (string)hostSecrets["master"]);
            var hostFunctionSecrets = (JObject)hostSecrets["function"];
            Assert.Equal("aaa", (string)hostFunctionSecrets["TestHostFunctionKey1"]);
            Assert.Equal("bbb", (string)hostFunctionSecrets["TestHostFunctionKey2"]);
            var systemSecrets = (JObject)hostSecrets["system"];
            Assert.Equal("aaa", (string)systemSecrets["TestSystemKey1"]);
            Assert.Equal("bbb", (string)systemSecrets["TestSystemKey2"]);

            var functionSecrets = (JArray)secrets["function"];
            Assert.Equal(1, functionSecrets.Count);
            var function1Secrets = (JObject)functionSecrets[0];
            Assert.Equal("function1", function1Secrets["name"]);
            Assert.Equal("aaa", (string)function1Secrets["secrets"]["TestFunctionKey1"]);
            Assert.Equal("bbb", (string)function1Secrets["secrets"]["TestFunctionKey2"]);
        }

        private void VerifyResultWithCacheOff(string durableVersion)
        {
            var result = VerifyResultCommon(durableVersion: durableVersion);

            Assert.Null(result["functions"]);
        }

        public JObject VerifyResultCommon(string connection = DefaultTestConnection, string expectedTaskHub = "TestHubValue", string durableVersion = "V2")
        {
            string expectedTriggersPayload = GetExpectedTriggersPayload(postedConnection: connection, postedTaskHub: expectedTaskHub, durableVersion);

            var result = JObject.Parse(_contentBuilder.ToString());
            Assert.Equal("testhostid123", result["hostId"]);

            // verify triggers
            var triggers = result["triggers"];
            Assert.Equal(expectedTriggersPayload, triggers.ToString(Formatting.None));

            var logs = _loggerProvider.GetAllLogMessages().Where(m => m.Category.Equals(SyncManagerLogCategory)).ToList();
            var log = logs[0];
            int startIdx = log.FormattedMessage.IndexOf("Content=") + 8;
            int endIdx = log.FormattedMessage.LastIndexOf(')');
            var triggersLog = log.FormattedMessage.Substring(startIdx, endIdx - startIdx).Trim();
            var logObject = JObject.Parse(triggersLog);

            Assert.Equal("testhostid123", logObject["hostId"]);
            Assert.Equal(expectedTriggersPayload, logObject["triggers"].ToString(Formatting.None));
            Assert.False(triggersLog.Contains("secrets"));

            // verify hostConfig by spot checking a couple properties
            var hostConfig = result["hostConfig"];
            Assert.Equal(2, hostConfig["extensions"]["testExtension2"]["p2"]);
            Assert.Equal("[Hidden Credential]", hostConfig["extensions"]["testExtension2"]["pwd"]);
            Assert.Equal(0.85f, (float)hostConfig["concurrency"]["CPUThreshold"]);

            return result;
        }

        [Fact]
        public async Task TrySyncTriggers_SecretsEnabled_ClearsSecretsCache()
        {
            using (var env = new TestScopedEnvironmentVariable(_vars))
            {
                var result = await _functionsSyncManager.TrySyncTriggersAsync();
                Assert.True(result.Success);

                _secretManagerMock.Verify(p => p.ClearCache(), Times.Once);
            }
        }

        [Fact]
        public async Task TrySyncTriggers_SecretsDisabled_DoesNotClearSecretsCache()
        {
            _secretsEnabled = false;

            using (var env = new TestScopedEnvironmentVariable(_vars))
            {
                var result = await _functionsSyncManager.TrySyncTriggersAsync();
                Assert.True(result.Success);

                _secretManagerMock.Verify(p => p.ClearCache(), Times.Never);
                _secretManagerProviderMock.Verify(p => p.Current, Times.Never);
                _secretManagerProviderMock.Verify(p => p.SecretsEnabled, Times.Exactly(2));
            }
        }

        [Fact]
        public async Task TrySyncTriggers_BackgroundSync_DoesNotPostsEmptyContent()
        {
            _emptyContent = true;

            using (var env = new TestScopedEnvironmentVariable(_vars))
            {
                var syncResult = await _functionsSyncManager.TrySyncTriggersAsync(isBackgroundSync: true);
                Assert.Equal(0, _mockHttpHandler.RequestCount);
                Assert.Equal(0, _contentBuilder.Length);
                Assert.True(syncResult.Success);
                Assert.Null(syncResult.Error);

                var logs = _loggerProvider.GetAllLogMessages().Where(m => m.Category.Equals(SyncManagerLogCategory)).Select(p => p.FormattedMessage).ToArray();
                Assert.Equal("No functions found. Skipping Sync operation.", logs.Single());
            }
        }

        [Fact]
        public async Task TrySyncTriggers_BackgroundSync_PostsExpectedContent()
        {
            using (var env = new TestScopedEnvironmentVariable(_vars))
            {
                var hashBlob = await _functionsSyncManager.GetHashBlobAsync();
                if (hashBlob != null)
                {
                    await hashBlob.DeleteIfExistsAsync();
                }

                var syncResult = await _functionsSyncManager.TrySyncTriggersAsync(isBackgroundSync: true);
                Assert.True(syncResult.Success);
                Assert.Null(syncResult.Error);
                Assert.Equal(1, _mockHttpHandler.RequestCount);
                var result = JObject.Parse(_contentBuilder.ToString());
                var triggers = result["triggers"];
                Assert.Equal(GetExpectedTriggersPayload(durableVersion: "V1"), triggers.ToString(Formatting.None));

                string hash = string.Empty;
                var downloadResponse = await hashBlob.DownloadAsync();
                using (StreamReader reader = new StreamReader(downloadResponse.Value.Content))
                {
                    hash = reader.ReadToEnd();
                }
                Assert.Equal(64, hash.Length);

                // verify log statements
                var logMessages = _loggerProvider.GetAllLogMessages().Where(m => m.Category.Equals(SyncManagerLogCategory)).Select(p => p.FormattedMessage).ToArray();
                Assert.True(logMessages[0].StartsWith("Making SyncTriggers request"));
                var startIdx = logMessages[0].IndexOf("Content=") + 8;
                var endIdx = logMessages[0].LastIndexOf(')');
                var sanitizedContent = logMessages[0].Substring(startIdx, endIdx - startIdx);
                var sanitizedObject = JObject.Parse(sanitizedContent);
                JToken value = null;
                var secretsLogged = sanitizedObject.TryGetValue("secrets", out value);
                Assert.False(secretsLogged);
                Assert.Equal("SyncTriggers call succeeded.", logMessages[1]);
                Assert.Equal($"SyncTriggers hash updated to '{hash}'", logMessages[2]);

                // now sync again - don't expect a sync triggers call this time
                _loggerProvider.ClearAllLogMessages();
                ResetMockFileSystem();
                _mockHttpHandler.Reset();
                syncResult = await _functionsSyncManager.TrySyncTriggersAsync(isBackgroundSync: true);
                Assert.Equal(0, _mockHttpHandler.RequestCount);
                Assert.Equal(0, _contentBuilder.Length);
                Assert.True(syncResult.Success);
                Assert.Null(syncResult.Error);

                logMessages = _loggerProvider.GetAllLogMessages().Where(m => m.Category.Equals(SyncManagerLogCategory)).Select(p => p.FormattedMessage).ToArray();
                Assert.Equal(1, logMessages.Length);
                Assert.Equal($"SyncTriggers hash (Last='{hash}', Current='{hash}')", logMessages[0]);

                // simulate a function change resulting in a new hash value
                ResetMockFileSystem("{}");
                _mockHttpHandler.Reset();
                syncResult = await _functionsSyncManager.TrySyncTriggersAsync(isBackgroundSync: true);
                Assert.Equal(1, _mockHttpHandler.RequestCount);
                Assert.True(syncResult.Success);
                Assert.Null(syncResult.Error);
            }
        }

        [Fact]
        public async Task TrySyncTriggers_BackgroundSync_SetTriggersFailure_HashNotUpdated()
        {
            using (var env = new TestScopedEnvironmentVariable(_vars))
            {
                var hashBlob = await _functionsSyncManager.GetHashBlobAsync();
                if (hashBlob != null)
                {
                    await hashBlob.DeleteIfExistsAsync();
                }

                _mockHttpHandler.MockStatusCode = HttpStatusCode.InternalServerError;
                var syncResult = await _functionsSyncManager.TrySyncTriggersAsync(isBackgroundSync: true);
                Assert.False(syncResult.Success);
                string expectedErrorMessage = "SyncTriggers call failed (StatusCode=InternalServerError).";
                Assert.Equal(expectedErrorMessage, syncResult.Error);
                Assert.Equal(1, _mockHttpHandler.RequestCount);
                var result = JObject.Parse(_contentBuilder.ToString());
                var triggers = result["triggers"];
                Assert.Equal(GetExpectedTriggersPayload(durableVersion: "V1"), triggers.ToString(Formatting.None));
                bool hashBlobExists = await hashBlob.ExistsAsync();
                Assert.False(hashBlobExists);

                // verify log statements
                var logMessages = _loggerProvider.GetAllLogMessages().Where(m => m.Category.Equals(SyncManagerLogCategory)).Select(p => p.FormattedMessage).ToArray();

                Assert.True(logMessages[0].Contains("Content="));
                Assert.Equal(expectedErrorMessage, logMessages[1]);
            }
        }

        [Fact]
        public async Task TrySyncTriggers_NoDurableTaskHub_UsesBundles_V2DefaultsPosted()
        {
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteName)).Returns("TestHubValue");

            using (var env = new TestScopedEnvironmentVariable(_vars))
            {
                var durableConfig = new JObject();

                var hostConfig = GetHostConfig(durableConfig, useBundles: true);

                // See what happens when extension.json is not present but bundles are used.
                SetupDurableExtension(hostConfig.ToString(), durableExtensionJsonVersion: null);

                // Act
                var syncResult = await _functionsSyncManager.TrySyncTriggersAsync();

                // Assert
                Assert.True(syncResult.Success, "SyncTriggers should return success true");
                Assert.True(string.IsNullOrEmpty(syncResult.Error), "Error should be null or empty");

                VerifyResultWithCacheOn(expectedTaskHub: "TestHubValue", connection: null);
            }

        }

        [Fact]
        public async Task TrySyncTriggers_NoDurableTaskHub_DurableV1ExtensionJson_V1DefaultsPosted()
        {
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteName)).Returns("TestHubValue");

            using (var env = new TestScopedEnvironmentVariable(_vars))
            {
                var durableConfig = new JObject();

                var hostConfig = GetHostConfig(durableConfig, useBundles: false);

                // See what happens when extension.json is not present but bundles are used.
                SetupDurableExtension(hostConfig.ToString(), durableExtensionJsonVersion: "1.8.3.0");

                // Act
                var syncResult = await _functionsSyncManager.TrySyncTriggersAsync();

                // Assert
                Assert.True(syncResult.Success, "SyncTriggers should return success true");
                Assert.True(string.IsNullOrEmpty(syncResult.Error), "Error should be null or empty");

                VerifyResultWithCacheOn(expectedTaskHub: null, connection: null, durableVersion: "V1");
            }
        }

        [Fact]
        public async Task TrySyncTriggers_NoDurableTaskHub_DurableV2ExtensionJson_CleanSiteName_V2DefaultsPosted()
        {
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteName)).Returns("TestHubValue");

            using (var env = new TestScopedEnvironmentVariable(_vars))
            {
                var durableConfig = new JObject();

                var hostConfig = GetHostConfig(durableConfig, useBundles: false);

                // See what happens when extension.json is not present but bundles are used.
                SetupDurableExtension(hostConfig.ToString(), durableExtensionJsonVersion: "2.0.0.0");

                // Act
                var syncResult = await _functionsSyncManager.TrySyncTriggersAsync();

                // Assert
                Assert.True(syncResult.Success, "SyncTriggers should return success true");
                Assert.True(string.IsNullOrEmpty(syncResult.Error), "Error should be null or empty");

                VerifyResultWithCacheOn(expectedTaskHub: "TestHubValue", connection: null);
            }
        }


        [Fact]
        public async Task TrySyncTriggers_NoDurableTaskHub_DurableV2ExtensionJson_InvalidSiteName_V2DefaultsPosted()
        {
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteName)).Returns("Test_Hub_Value");

            using (var env = new TestScopedEnvironmentVariable(_vars))
            {
                var durableConfig = new JObject();

                var hostConfig = GetHostConfig(durableConfig, useBundles: false);

                // See what happens when extension.json is not present but bundles are used.
                SetupDurableExtension(hostConfig.ToString(), durableExtensionJsonVersion: "2.0.0.0");

                // Act
                var syncResult = await _functionsSyncManager.TrySyncTriggersAsync();

                // Assert
                Assert.True(syncResult.Success, "SyncTriggers should return success true");
                Assert.True(string.IsNullOrEmpty(syncResult.Error), "Error should be null or empty");

                VerifyResultWithCacheOn(expectedTaskHub: "TestHubValue", connection: null);
            }
        }

        [Fact]
        public async Task TrySyncTriggers_DurableV1ExtensionJson_V1ConfigPosted()
        {
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteName)).Returns("TestHubValue");

            using (var env = new TestScopedEnvironmentVariable(_vars))
            {
                var durableConfig = new JObject();

                durableConfig["hubName"] = "DurableTask";
                durableConfig["azureStorageConnectionStringName"] = "DurableConnection";

                var hostConfig = GetHostConfig(durableConfig, useBundles: false);

                // See what happens when extension.json is not present but bundles are used.
                SetupDurableExtension(hostConfig.ToString(), durableExtensionJsonVersion: "1.8.3.0");

                // Act
                var syncResult = await _functionsSyncManager.TrySyncTriggersAsync();

                // Assert
                Assert.True(syncResult.Success, "SyncTriggers should return success true");
                Assert.True(string.IsNullOrEmpty(syncResult.Error), "Error should be null or empty");

                VerifyResultWithCacheOn(expectedTaskHub: "DurableTask", connection: "DurableConnection", durableVersion: "V1");
            }
        }

        [Fact]
        public async Task TrySyncTriggers_DurableV2ExtensionJson_V2ConfigPosted()
        {
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteName)).Returns("TestHubValue");

            using (var env = new TestScopedEnvironmentVariable(_vars))
            {
                var durableConfig = new JObject();

                durableConfig["hubName"] = "DurableTask";

                var azureStorageConfig = new JObject();
                azureStorageConfig["connectionStringName"] = "DurableConnection";
                durableConfig["storageProvider"] = azureStorageConfig;

                var hostConfig = GetHostConfig(durableConfig, useBundles: false);

                // See what happens when extension.json is not present but bundles are used.
                SetupDurableExtension(hostConfig.ToString(), durableExtensionJsonVersion: "2.0.0.0");

                // Act
                var syncResult = await _functionsSyncManager.TrySyncTriggersAsync();

                // Assert
                Assert.True(syncResult.Success, "SyncTriggers should return success true");
                Assert.True(string.IsNullOrEmpty(syncResult.Error), "Error should be null or empty");

                VerifyResultWithCacheOn(expectedTaskHub: "DurableTask", connection: "DurableConnection");
            }
        }

        [Theory]
        [InlineData("DurableMsSQLProviderPayload", "DurableMsSQLProviderPayload")]
        [InlineData("DurableAdditionalPayload", "DurableMsSQLProviderPayload")] // Payload trimed to the minimum payload
        [InlineData("DurableHasHubNameAndOrchestrationConfig", "DurableHasHubNameAndOrchestrationConfigPayload")]
        [InlineData("DurableHasStorageAndActivityConfig", "DurableHasStorageAndActivityConfigPayload")]
        [InlineData("Empty", "EmptyDurablePayload")]
        public async Task TrySyncTriggers_DurableV2ExtensionJson_StorageProviderPosted(string scenarioName, string expectedPayload)
        {
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteName)).Returns("TestHubValue");
            using (var env = new TestScopedEnvironmentVariable(_vars))
            {
                var durableConfig = GetDurableConfig(scenarioName);

                var hostConfig = GetHostConfig(durableConfig, useBundles: false);

                // See what happens when extension.json is not present but bundles are used.
                SetupDurableExtension(hostConfig.ToString(), durableExtensionJsonVersion: "2.0.0.0");

                // Act
                var syncResult = await _functionsSyncManager.TrySyncTriggersAsync();

                // Assert
                Assert.True(syncResult.Success, "SyncTriggers should return success true");
                Assert.True(string.IsNullOrEmpty(syncResult.Error), "Error should be null or empty");

                //Verify Result
                var result = JObject.Parse(_contentBuilder.ToString());
                var triggers = result["triggers"];
                var triggersString = triggers.ToString();
                Assert.Equal(GetPayloadFromFile($"{expectedPayload}.json"), triggers.ToString());
            }
        }

        private JObject GetDurableConfig(string scenarioName)
        {
            var durableConfig = new JObject();
            durableConfig["hubName"] = "DurableTask";

            var azureStorageConfig = new JObject();
            azureStorageConfig["type"] = "mssql";
            azureStorageConfig["connectionStringName"] = "SQLDB_Connection";
            azureStorageConfig["taskEventLockTimeout"] = "00:02:00";
            azureStorageConfig["createDatabaseIfNotExists"] = true;
            durableConfig["storageProvider"] = azureStorageConfig;
            durableConfig["maxConcurrentActivityFunctions"] = 12;
            durableConfig["maxConcurrentOrchestratorFunctions"] = 10;

            switch (scenarioName)
            {
                case "DurableMsSQLProviderPayload":
                    return durableConfig;
                case "DurableAdditionalPayload":
                    // These additional parameters are exptected to be ignored.
                    durableConfig["extendedSessionsEnabled"] = true;
                    durableConfig["extendedSessionIdleTimeoutInSeconds"] = 30;
                    return durableConfig;
                case "DurableHasHubNameAndOrchestrationConfig":
                    durableConfig = new JObject();
                    durableConfig["hubName"] = "DurableTask";
                    durableConfig["maxConcurrentOrchestratorFunctions"] = 10;
                    return durableConfig;
                case "DurableHasStorageAndActivityConfig":
                    durableConfig = new JObject();
                    azureStorageConfig = new JObject();
                    azureStorageConfig["type"] = "mssql";
                    azureStorageConfig["connectionStringName"] = "SQLDB_Connection";
                    azureStorageConfig["taskEventLockTimeout"] = "00:02:00";
                    azureStorageConfig["createDatabaseIfNotExists"] = true;
                    durableConfig["storageProvider"] = azureStorageConfig;
                    durableConfig["maxConcurrentActivityFunctions"] = 12;
                    return durableConfig;
                case "Empty":
                    return new JObject();
                default: return new JObject();
            }

        }


        private string GetPayloadFromFile(string fileName)
        {
            var fullPath = Path.Combine("Management", "Payload", fileName);
            return File.ReadAllText(fullPath);
        }


        [Fact]
        public async Task UpdateHashAsync_Succeeds()
        {
            var hashBlobClient = await _functionsSyncManager.GetHashBlobAsync();
            await hashBlobClient.DeleteIfExistsAsync();

            // add the hash when it doesn't exist
            await _functionsSyncManager.UpdateHashAsync(hashBlobClient, "hash1");

            // read the hash and make sure the value is what we wrote
            string result;
            var downloadResponse = await hashBlobClient.DownloadAsync();
            using (StreamReader reader = new StreamReader(downloadResponse.Value.Content))
            {
                result = reader.ReadToEnd();
            }
            Assert.Equal("hash1", result);

            // now update the existing hash to a new value
            await _functionsSyncManager.UpdateHashAsync(hashBlobClient, "hash2");

            downloadResponse = await hashBlobClient.DownloadAsync();
            using (StreamReader reader = new StreamReader(downloadResponse.Value.Content))
            {
                result = reader.ReadToEnd();
            }
            Assert.Equal("hash2", result);
        }

        private void VerifyLoggedInvalidOperationException(string errorMessage)
        {
            Exception[] messages = _loggerProvider.GetAllLogMessages().Where(m => m.Category.Equals(SyncManagerLogCategory)).Where(p => p.Level == LogLevel.Error).Select(p => p.Exception).ToArray();
            Assert.Equal(1, messages.Length);
            Assert.True(messages[0] is InvalidOperationException);
            Assert.Equal(errorMessage, messages[0].Message);
        }

        private void SetupDurableExtension(string hostJson, string durableExtensionJsonVersion)
        {
            string extensionJson = durableExtensionJsonVersion != null ? GetExtensionsJson(durableExtensionJsonVersion) : null;
            ResetMockFileSystem(hostJsonContent: hostJson, extensionsJsonContent: extensionJson);
        }

        private JObject GetHostConfig(JObject durableConfig, bool useBundles = false)
        {
            var extensionsConfig = new JObject();
            if (durableConfig != null)
            {
                extensionsConfig.Add("durableTask", durableConfig);
            }

            var hostConfig = new JObject
            {
                { "extensions", extensionsConfig }
            };

            if (useBundles)
            {
                var extensionBundleConfig = new JObject();
                extensionBundleConfig["id"] = "Microsoft.Azure.Functions.ExtensionBundle";
                extensionBundleConfig["version"] = "[4.*, 5.0.0)";
                hostConfig["extensionBundle"] = extensionBundleConfig;
            }

            return hostConfig;
        }

        private string GetExtensionsJson(string durableVersion)
        {
            var durableExtension = new JObject();
            durableExtension["name"] = "DurableTask";
            durableExtension["typeName"] = $"Microsoft.Azure.WebJobs.Extensions.DurableTask.DurableTaskWebJobsStartup, Microsoft.Azure.WebJobs.Extensions.DurableTask, Version={durableVersion}, Culture=neutral, PublicKeyToken=014045d636e89289";
            var extensions = new JArray();
            extensions.Add(durableExtension);
            var extensionJson = new JObject();
            extensionJson["extensions"] = extensions;
            return extensionJson.ToString();
        }

        [Theory]
        [InlineData("")]
        [InlineData("notaconnectionstring")]
        public async Task CheckAndUpdateHashAsync_ReturnsExpectedValue(string storageConnectionString)
        {
            _vars.Add("AzureWebJobsStorage", storageConnectionString);
            using (var env = new TestScopedEnvironmentVariable(_vars))
            {
                // _functionsSyncManager is initialized in the constructor with all the secrets from environment,
                // so HostAzureBlobStorageProvider will have AzureWebJobsStorage defined in both ActiveHostConfigurationSource
                // and the WebHost IConfiguration source from DI.
                // The TestScopedEnvironmentVariable only changes the WebHost level IConfiguration (so if it is overriden to
                // "notaconnectionstring" the test behaves as expected.
                // When it is set to empty, the connection string from the ActiveHostConfigurationSource wins (never changed since it is set in
                // constructor as mentioned).
                // Therefore, we need to force refresh the configuration with an ActiveHostChanged event. This is because setting an empty environment variable
                // removes it, but will not remove it from the ActiveHostConfigurationSource.
                _scriptHostManager.OnActiveHostChanged();
                var blob = await _functionsSyncManager.GetHashBlobAsync();
                Assert.Null(blob);
            }
        }

        [Theory]
        [InlineData(1, "http://sitename/operations/settriggers")]
        [InlineData(0, "https://sitename/operations/settriggers")]
        public void Disables_Ssl_If_SkipSslValidation_Enabled(int skipSslValidation, string syncTriggersUri)
        {
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.SkipSslValidation)).Returns(skipSslValidation.ToString());
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteHostName)).Returns("sitename");

            var httpRequest = _functionsSyncManager.BuildSetTriggersRequest();
            Assert.Equal(syncTriggersUri, httpRequest.RequestUri.AbsoluteUri);
            Assert.Equal(HttpMethod.Post, httpRequest.Method);
        }

        [Theory]
        [InlineData(null, "sitename", "https://sitename.azurewebsites.net/operations/settriggers")]
        [InlineData("hostname", null, "https://hostname/operations/settriggers")]
        public void Use_Website_Name_If_Website_Hostname_Is_Not_Available(string hostName, string siteName, string expectedSyncTriggersUri)
        {
            _hostNameProvider.Reset();
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteName)).Returns(siteName);
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteHostName)).Returns(hostName);

            var httpRequest = _functionsSyncManager.BuildSetTriggersRequest();
            Assert.Equal(expectedSyncTriggersUri, httpRequest.RequestUri.AbsoluteUri);
            Assert.Equal(HttpMethod.Post, httpRequest.Method);
        }

        [Theory]
        [InlineData("KUBERNETES_SERVICE_HOST", "http://k8se-build-service.k8se-system.svc.cluster.local:8181/api/operations/settriggers")]
        [InlineData(null, "https://appname.azurewebsites.net/operations/settriggers")]
        public void Managed_Kubernetes_Environment_SyncTrigger_Url_Validation(string kubernetesServiceHost, string expectedSyncTriggersUri)
        {
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.KubernetesServiceHost)).Returns(kubernetesServiceHost);
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable(EnvironmentSettingNames.PodNamespace)).Returns("POD_NAMESPACE");
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable("BUILD_SERVICE_HOSTNAME")).Returns("");
            _mockEnvironment.Setup(p => p.GetEnvironmentVariable("FUNCTIONS_API_SERVER")).Returns("");

            var httpRequest = _functionsSyncManager.BuildSetTriggersRequest();
            Assert.Equal(expectedSyncTriggersUri, httpRequest.RequestUri.AbsoluteUri);
            Assert.Equal(HttpMethod.Post, httpRequest.Method);
        }

        [Fact]
        public async Task GetSyncTriggersPayload_DeduplicatesFunctionMetadataByName_KeepsFirstOccurrence()
        {
            // Create two FunctionMetadata objects with the same name but different authLevels
            var duplicateName = "DuplicateFunction";
            var firstMetadata = new FunctionMetadata
            {
                Name = duplicateName,
                ScriptFile = "file1.csx"
            };
            firstMetadata.Bindings.Add(new BindingMetadata
            {
                Name = "req",
                Type = "httpTrigger",
                Direction = BindingDirection.In,
                Raw = new JObject
                    {
                        { "authLevel", "function" },
                        { "type", "httpTrigger" },
                        { "direction", "in" },
                        { "name", "req" }
                    }
            });
            firstMetadata.Bindings.Add(new BindingMetadata
            {
                Name = "$return",
                Type = "http",
                Direction = BindingDirection.Out,
                Raw = new JObject
                    {
                        { "type", "http" },
                        { "direction", "out" },
                        { "name", "$return" }
                    }
            });

            var secondMetadata = new FunctionMetadata
            {
                Name = duplicateName,
                ScriptFile = "file2.csx"
            };
            secondMetadata.Bindings.Add(new BindingMetadata
            {
                Name = "req",
                Type = "httpTrigger",
                Direction = BindingDirection.In,
                Raw = new JObject
                    {
                        { "authLevel", "anonymous" },
                        { "type", "httpTrigger" },
                        { "direction", "in" },
                        { "name", "req" }
                    }
            });
            secondMetadata.Bindings.Add(new BindingMetadata
            {
                Name = "$return",
                Type = "http",
                Direction = BindingDirection.Out,
                Raw = new JObject
                    {
                        { "type", "http" },
                        { "direction", "out" },
                        { "name", "$return" }
                    }
            });

            var functionMetadataManagerMock = new Mock<IFunctionMetadataManager>(MockBehavior.Strict);
            functionMetadataManagerMock
                .Setup(m => m.GetFunctionMetadata(It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>()))
                .Returns(ImmutableArray.Create(firstMetadata, secondMetadata));

            var environmentMock = new Mock<IEnvironment>();
            environmentMock.Setup(e => e.GetEnvironmentVariable(EnvironmentSettingNames.WebSiteAuthEncryptionKey))
                                .Returns("non-null value");
            environmentMock.Setup(e => e.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteArmCacheEnabled))
                                .Returns("0");

            var hostNameProviderMock = new Mock<HostNameProvider>(environmentMock.Object) { CallBase = true };

            var scriptAppHostOptions = new ScriptApplicationHostOptions
            {
                ScriptPath = "somePath",
                IsSelfHost = false,
                LogPath = "rootLogPath"
            };

            var optionsMonitorMock = new Mock<IOptionsMonitor<ScriptApplicationHostOptions>>();
            optionsMonitorMock.Setup(m => m.CurrentValue).Returns(scriptAppHostOptions);
            optionsMonitorMock.Setup(m => m.Get(It.IsAny<string>())).Returns(scriptAppHostOptions);

            var syncManager = new FunctionsSyncManager(
                Mock.Of<IHostIdProvider>(),
                optionsMonitorMock.Object,
                NullLogger<FunctionsSyncManager>.Instance,
                Mock.Of<IHttpClientFactory>(),
                Mock.Of<ISecretManagerProvider>(),
                Mock.Of<IScriptWebHostEnvironment>(),
                environmentMock.Object,
                hostNameProviderMock.Object,
                functionMetadataManagerMock.Object,
                Mock.Of<IAzureBlobStorageProvider>(),
                Mock.Of<IScriptHostManager>());

            // Use the public GetTriggersAsync method (main change is in a private method wrapped by this)
            var result = await syncManager.GetTriggersAsync();

            var content = JObject.Parse(result.Content);
            var triggers = content["triggers"] as JArray;
            Assert.NotNull(triggers);
            Assert.Single(triggers);
            Assert.Equal(duplicateName, triggers[0]["functionName"]?.ToString());
            // check authLevel to verify first occurrence was kept
            Assert.Equal("function", triggers[0]["authLevel"]?.ToString());
        }

        private static LanguageWorkerOptions CreateLanguageWorkerConfigSettings()
        {
            return new LanguageWorkerOptions
            {
                WorkerConfigs = TestHelpers.GetTestWorkerConfigs()
            };
        }

        private IFileSystem CreateFileSystem(ScriptApplicationHostOptions hostOptions, string hostJsonContent = null, string extensionsJsonContent = null)
        {
            var rootPath = hostOptions.ScriptPath;

            var fullFileSystem = new FileSystem();
            var fileSystem = new Mock<IFileSystem>();
            var fileBase = new Mock<FileBase>();
            var dirBase = new Mock<DirectoryBase>();

            fileSystem.SetupGet(f => f.Path).Returns(fullFileSystem.Path);
            fileSystem.SetupGet(f => f.File).Returns(fileBase.Object);
            fileBase.Setup(f => f.Exists(Path.Combine(rootPath, "host.json"))).Returns(true);

            var durableConfig = new JObject
            {
                { "HubName", "TestHubValue" },
                { "azureStorageConnectionStringName", "DurableStorage" }
            };
            var extensionsConfig = new JObject
            {
                { "durableTask", durableConfig }
            };
            var defaultHostConfig = new JObject
            {
                { "extensions", extensionsConfig }
            };
            hostJsonContent = hostJsonContent ?? defaultHostConfig.ToString();
            var testHostJsonStream = new MemoryStream(Encoding.UTF8.GetBytes(hostJsonContent));
            testHostJsonStream.Position = 0;
            fileBase.Setup(f => f.Open(Path.Combine(rootPath, @"host.json"), It.IsAny<FileMode>(), It.IsAny<FileAccess>(), It.IsAny<FileShare>())).Returns(testHostJsonStream);

            if (extensionsJsonContent != null)
            {
                string extensionJsonPath = Path.Combine(Path.Combine(rootPath, "bin"), "extensions.json");
                fileBase.Setup(f => f.Exists(extensionJsonPath)).Returns(true);
                var testExtensionsJsonStream = new MemoryStream(Encoding.UTF8.GetBytes(extensionsJsonContent));
                testExtensionsJsonStream.Position = 0;
                fileBase.Setup(f => f.Open(extensionJsonPath, It.IsAny<FileMode>(), It.IsAny<FileAccess>(), It.IsAny<FileShare>())).Returns(testExtensionsJsonStream);
            }

            fileSystem.SetupGet(f => f.Directory).Returns(dirBase.Object);
            dirBase.Setup(d => d.Exists(rootPath)).Returns(true);
            dirBase.Setup(d => d.Exists(Path.Combine(rootPath, "bin"))).Returns(true);
            dirBase.Setup(d => d.Exists(Path.Combine(rootPath, @"function1"))).Returns(true);
            dirBase.Setup(d => d.Exists(Path.Combine(rootPath, @"function2"))).Returns(true);
            dirBase.Setup(d => d.Exists(Path.Combine(rootPath, @"function3"))).Returns(true);
            dirBase.Setup(d => d.EnumerateDirectories(rootPath))
                .Returns(() =>
                {
                    if (_emptyContent)
                    {
                        return new string[0];
                    }
                    else
                    {
                        return new[]
                        {
                            Path.Combine(rootPath, "bin"),
                            Path.Combine(rootPath, "function2"),
                            Path.Combine(rootPath, "function1"),
                            Path.Combine(rootPath, "function3")
                        };
                    }
                });

            _function1 = @"{
  ""scriptFile"": ""main.py"",
  ""disabled"": false,
  ""bindings"": [
    {
      ""authLevel"": ""anonymous"",
      ""type"": ""httpTrigger"",
      ""direction"": ""in"",
      ""name"": ""req""
    },
    {
      ""type"": ""http"",
      ""direction"": ""out"",
      ""name"": ""$return""
    }
  ]
}";
            var function2 = @"{
  ""disabled"": false,
  ""scriptFile"": ""main.js"",
  ""bindings"": [
    {
      ""name"": ""myQueueItem"",
      ""type"": ""orchestrationTrigger"",
      ""direction"": ""in"",
      ""queueName"": ""myqueue-items"",
      ""connection"": """"
    }
  ]
}";

            var function3 = @"{
  ""disabled"": false,
  ""scriptFile"": ""main.js"",
  ""bindings"": [
    {
      ""name"": ""myQueueItem"",
      ""type"": ""activityTrigger"",
      ""direction"": ""in"",
      ""queueName"": ""myqueue-items"",
      ""connection"": """"
    }
  ]
}";
            fileBase.Setup(f => f.Exists(Path.Combine(rootPath, @"function1\function.json"))).Returns(true);
            fileBase.Setup(f => f.Exists(Path.Combine(rootPath, @"function1\main.py"))).Returns(true);
            fileBase.Setup(f => f.ReadAllText(Path.Combine(rootPath, @"function1\function.json"))).Returns(_function1);
            fileBase.Setup(f => f.Open(Path.Combine(rootPath, @"function1\function.json"), It.IsAny<FileMode>(), It.IsAny<FileAccess>(), It.IsAny<FileShare>())).Returns(() =>
            {
                return new MemoryStream(Encoding.UTF8.GetBytes(_function1));
            });
            fileBase.Setup(f => f.Exists(Path.Combine(rootPath, @"function2\function.json"))).Returns(true);
            fileBase.Setup(f => f.Exists(Path.Combine(rootPath, @"function2\main.js"))).Returns(true);
            fileBase.Setup(f => f.ReadAllText(Path.Combine(rootPath, @"function2\function.json"))).Returns(function2);
            fileBase.Setup(f => f.Open(Path.Combine(rootPath, @"function2\function.json"), It.IsAny<FileMode>(), It.IsAny<FileAccess>(), It.IsAny<FileShare>())).Returns(() =>
            {
                return new MemoryStream(Encoding.UTF8.GetBytes(function2));
            });
            fileBase.Setup(f => f.Exists(Path.Combine(rootPath, @"function3\function.json"))).Returns(true);
            fileBase.Setup(f => f.Exists(Path.Combine(rootPath, @"function3\main.js"))).Returns(true);
            fileBase.Setup(f => f.ReadAllText(Path.Combine(rootPath, @"function3\function.json"))).Returns(function3);
            fileBase.Setup(f => f.Open(Path.Combine(rootPath, @"function3\function.json"), It.IsAny<FileMode>(), It.IsAny<FileAccess>(), It.IsAny<FileShare>())).Returns(() =>
            {
                return new MemoryStream(Encoding.UTF8.GetBytes(function3));
            });

            return fileSystem.Object;
        }

        public void Dispose()
        {
            // Clean up mock IFileSystem
            FileUtility.Instance = null;
            Environment.SetEnvironmentVariable(EnvironmentSettingNames.WebSiteAuthEncryptionKey, string.Empty);
            Environment.SetEnvironmentVariable("WEBSITE_SITE_NAME", string.Empty);
            FileUtility.DeleteFileSafe(_testHostConfigFilePath);
        }

        private class MockHttpHandler : HttpClientHandler
        {
            private StringBuilder _content;

            public MockHttpHandler(StringBuilder content)
            {
                _content = content;
                MockStatusCode = HttpStatusCode.OK;
            }

            public int RequestCount { get; set; }

            public HttpStatusCode MockStatusCode { get; set; }

            public HttpRequestMessage LastRequest { get; set; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                LastRequest = request;
                RequestCount++;
                _content.Append(await request.Content.ReadAsStringAsync());
                return new HttpResponseMessage(MockStatusCode);
            }

            public void Reset()
            {
                LastRequest = null;
                _content.Clear();
                RequestCount = 0;
            }
        }
    }
}
