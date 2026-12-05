// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.WebJobs.Script.Config;
using Microsoft.Azure.WebJobs.Script.Description;
using Microsoft.Azure.WebJobs.Script.Diagnostics;
using Microsoft.Azure.WebJobs.Script.Eventing;
using Microsoft.Azure.WebJobs.Script.Workers;
using Microsoft.Azure.WebJobs.Script.Workers.Profiles;
using Microsoft.Azure.WebJobs.Script.Workers.Rpc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.WebJobs.Script.Tests;
using Moq;
using Xunit;

namespace Microsoft.Azure.WebJobs.Script.Tests.Workers.Rpc
{
    public class WebHostRpcWorkerChannelManagerTests
    {
        private readonly IScriptEventManager _eventManager;
        private readonly IEnvironment _testEnvironment;
        private readonly IRpcServer _rpcServer;
        private readonly TestLoggerProvider _loggerProvider;
        private readonly ILoggerFactory _loggerFactory;
        private readonly LanguageWorkerOptions _languageWorkerOptions;
        private readonly Mock<IRpcWorkerProcessFactory> _rpcWorkerProcessFactory;
        private readonly IRpcWorkerChannelFactory _rpcWorkerChannelFactory;
        private readonly IOptionsMonitor<ScriptApplicationHostOptions> _optionsMonitor;
        private readonly IOptionsMonitor<LanguageWorkerOptions> _workerOptionsMonitor;
        private readonly Mock<IWorkerProcess> _rpcWorkerProcess;
        private readonly TestLogger _testLogger;
        private readonly IConfiguration _emptyConfig;
        private readonly TestSystemRuntimeInformation _testSysRuntimeInfo = new TestSystemRuntimeInformation();

        private WebHostRpcWorkerChannelManager _rpcWorkerChannelManager;
        private IWorkerProfileManager _workerProfileManager;

        private string _scriptRootPath = @"c:\testing\FUNCTIONS-TEST";
        private IDictionary<string, string> _capabilities = new Dictionary<string, string>()
            {
                { "StandbyModeEnabled", "true" }
            };

        public WebHostRpcWorkerChannelManagerTests()
        {
            _eventManager = new ScriptEventManager();
            _rpcServer = new TestRpcServer();
            _loggerProvider = new TestLoggerProvider();
            _loggerFactory = new LoggerFactory();
            _testEnvironment = new TestEnvironment();
            _loggerFactory.AddProvider(_loggerProvider);
            _rpcWorkerProcess = new Mock<IWorkerProcess>();
            _languageWorkerOptions = new LanguageWorkerOptions
            {
                WorkerConfigs = TestHelpers.GetTestWorkerConfigs()
            };

            var workerProfileLogger = new TestLogger<WorkerProfileManager>();
            _workerProfileManager = new WorkerProfileManager(workerProfileLogger, _testEnvironment);

            var applicationHostOptions = new ScriptApplicationHostOptions
            {
                IsSelfHost = true,
                ScriptPath = @"c:\testing\FUNCTIONS-TEST\test$#"
            };

            _optionsMonitor = TestHelpers.CreateOptionsMonitor(applicationHostOptions);

            _workerOptionsMonitor = TestHelpers.CreateOptionsMonitor(_languageWorkerOptions);

            _rpcWorkerProcessFactory = new Mock<IRpcWorkerProcessFactory>();
            _rpcWorkerProcessFactory.Setup(m => m.Create(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<RpcWorkerConfig>())).Returns(_rpcWorkerProcess.Object);

            _testLogger = new TestLogger("WebHostLanguageWorkerChannelManagerTests");
            _rpcWorkerChannelFactory = new TestRpcWorkerChannelFactory(_eventManager, _testLogger, _scriptRootPath);
            _emptyConfig = new ConfigurationBuilder().Build();
            _rpcWorkerChannelManager = CreateChannelManager(workerRuntime: "node");
        }

        [Fact]
        public async Task CreateChannels_Succeeds()
        {
            string language = RpcWorkerConstants.JavaLanguageWorkerName;
            IRpcWorkerChannel javaWorkerChannel = CreateTestChannel(language);
            var initializedChannel = await _rpcWorkerChannelManager.GetChannelAsync(language);
            IRpcWorkerChannel javaWorkerChannel2 = CreateTestChannel(RpcWorkerConstants.JavaLanguageWorkerName);

            Assert.NotNull(initializedChannel);
            Assert.Equal(javaWorkerChannel.Id, initializedChannel.Id);
            Assert.Equal(_rpcWorkerChannelManager.GetChannels(RpcWorkerConstants.JavaLanguageWorkerName).Count(), 2);

            // test case insensitivity
            Assert.Equal(_rpcWorkerChannelManager.GetChannels("Java").Count(), 2);
        }

        [Fact]
        public async Task ShutdownStandByChannels_Succeeds()
        {
            var testMetricsLogger = new TestMetricsLogger();
            _rpcWorkerChannelManager = CreateChannelManager(RpcWorkerConstants.JavaLanguageWorkerName, metrics: testMetricsLogger);

            IRpcWorkerChannel javaWorkerChannel = CreateTestChannel(RpcWorkerConstants.JavaLanguageWorkerName);

            IRpcWorkerChannel nodeWorkerChannel = CreateTestChannel(RpcWorkerConstants.NodeLanguageWorkerName);

            _rpcWorkerChannelManager.ScheduleShutdownStandbyChannels();
            Assert.True(AreRequiredMetricsEmitted(testMetricsLogger));
            var initializedChannel = await _rpcWorkerChannelManager.GetChannelAsync(RpcWorkerConstants.NodeLanguageWorkerName);
            Assert.Null(initializedChannel);
            Assert.Null(_rpcWorkerChannelManager.GetChannels(RpcWorkerConstants.NodeLanguageWorkerName));
            initializedChannel = await _rpcWorkerChannelManager.GetChannelAsync(RpcWorkerConstants.JavaLanguageWorkerName);
            Assert.NotNull(initializedChannel);
            Assert.Equal(javaWorkerChannel.Id, initializedChannel.Id);
        }

        [Fact]
        public async Task ShutdownStandByChannels_WorkerRuntinmeDotNet_Succeeds()
        {
            var testMetricsLogger = new TestMetricsLogger();
            _rpcWorkerChannelManager = CreateChannelManager(RpcWorkerConstants.DotNetLanguageWorkerName, metrics: testMetricsLogger);

            IRpcWorkerChannel javaWorkerChannel = CreateTestChannel(RpcWorkerConstants.JavaLanguageWorkerName);
            IRpcWorkerChannel nodeWorkerChannel = CreateTestChannel(RpcWorkerConstants.NodeLanguageWorkerName);

            _rpcWorkerChannelManager.ScheduleShutdownStandbyChannels();
            Assert.True(AreRequiredMetricsEmitted(testMetricsLogger));
            IRpcWorkerChannel initializedChannel = await _rpcWorkerChannelManager.GetChannelAsync(RpcWorkerConstants.NodeLanguageWorkerName);
            Assert.Null(initializedChannel);
            initializedChannel = await _rpcWorkerChannelManager.GetChannelAsync(RpcWorkerConstants.JavaLanguageWorkerName);
            Assert.Null(initializedChannel);
        }

        [Fact]
        public async Task ShutdownChannels_Succeeds()
        {
            string javaWorkerId = Guid.NewGuid().ToString();
            IRpcWorkerChannel javaWorkerChannel = CreateTestChannel(RpcWorkerConstants.JavaLanguageWorkerName);

            string nodeWorkerId = Guid.NewGuid().ToString();
            IRpcWorkerChannel nodeWorkerChannel = CreateTestChannel(RpcWorkerConstants.NodeLanguageWorkerName);

            // Shutdown
            await _rpcWorkerChannelManager.ShutdownChannelsAsync();
            Assert.Null(_rpcWorkerChannelManager.GetChannels(RpcWorkerConstants.JavaLanguageWorkerName));
            Assert.Null(_rpcWorkerChannelManager.GetChannels(RpcWorkerConstants.NodeLanguageWorkerName));

            // Verify disposed
            IRpcWorkerChannel initializedChannel = await _rpcWorkerChannelManager.GetChannelAsync(RpcWorkerConstants.NodeLanguageWorkerName);
            Assert.Null(initializedChannel);
            initializedChannel = await _rpcWorkerChannelManager.GetChannelAsync(RpcWorkerConstants.JavaLanguageWorkerName);
            Assert.Null(initializedChannel);
        }

        [Fact]
        public async Task ShutdownStandyChannels_WorkerRuntime_Node_Set()
        {
            var testMetricsLogger = new TestMetricsLogger();
            _rpcWorkerChannelManager = CreateChannelManager(RpcWorkerConstants.NodeLanguageWorkerName, metrics: testMetricsLogger);

            IRpcWorkerChannel javaWorkerChannel = CreateTestChannel(RpcWorkerConstants.JavaLanguageWorkerName);

            _rpcWorkerChannelManager.ScheduleShutdownStandbyChannels();
            Assert.True(AreRequiredMetricsEmitted(testMetricsLogger));
            var initializedChannel = await _rpcWorkerChannelManager.GetChannelAsync(RpcWorkerConstants.JavaLanguageWorkerName);
            Assert.Null(initializedChannel);
        }

        [Theory]
        [InlineData("nOde", RpcWorkerConstants.NodeLanguageWorkerName)]
        [InlineData("Node", RpcWorkerConstants.NodeLanguageWorkerName)]
        [InlineData("PowerShell", RpcWorkerConstants.PowerShellLanguageWorkerName)]
        [InlineData("pOwerShell", RpcWorkerConstants.PowerShellLanguageWorkerName)]
        [InlineData("python", RpcWorkerConstants.PythonLanguageWorkerName)]
        [InlineData("pythoN", RpcWorkerConstants.PythonLanguageWorkerName)]
        public async Task SpecializeAsync_ReadOnly_KeepsProcessAlive(string runtime, string languageWorkerName)
        {
            var testMetricsLogger = new TestMetricsLogger();
            _optionsMonitor.CurrentValue.IsFileSystemReadOnly = true;

            _rpcWorkerChannelManager = CreateChannelManager(runtime, metrics: testMetricsLogger);

            var workerConfigs = _workerOptionsMonitor.CurrentValue.WorkerConfigs;
            workerConfigs.Add(new RpcWorkerConfig
            {
                Description = TestHelpers.GetTestWorkerDescription("powershell", ".ps1", workerIndexing: true),
                CountOptions = new WorkerProcessCountOptions()
            });
            workerConfigs.Add(new RpcWorkerConfig
            {
                Description = TestHelpers.GetTestWorkerDescription("python", ".py", workerIndexing: true),
                CountOptions = new WorkerProcessCountOptions()
            });

            IRpcWorkerChannel workerChannel = CreateTestChannel(languageWorkerName);

            await _rpcWorkerChannelManager.SpecializeAsync();
            // Wait for debounce task to start
            await TestHelpers.Await(() =>
            {
                return testMetricsLogger.EventsBegan.Contains(MetricEventNames.SpecializationScheduleShutdownStandbyChannels)
                && testMetricsLogger.EventsEnded.Contains(MetricEventNames.SpecializationScheduleShutdownStandbyChannels);
            }, pollingInterval: 500);

            // Verify logs
            var traces = _testLogger.GetLogMessages();
            var functionLoadLogs = traces.Where(m => string.Equals(m.FormattedMessage, "SendFunctionEnvironmentReloadRequest called"));
            Assert.True(functionLoadLogs.Count() == 1);

            // Verify channel
            var initializedChannel = await _rpcWorkerChannelManager.GetChannelAsync(languageWorkerName);
            Assert.Equal(workerChannel, initializedChannel);
        }

        [Fact]
        public async Task SpecializeAsync_Java_KeepsProcessAlive()
        {
            var testMetricsLogger = new TestMetricsLogger();
            _testEnvironment.SetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteZipDeployment, "0");

            _rpcWorkerChannelManager = CreateChannelManager(RpcWorkerConstants.JavaLanguageWorkerName, metrics: testMetricsLogger);

            IRpcWorkerChannel javaWorkerChannel = CreateTestChannel(RpcWorkerConstants.JavaLanguageWorkerName);

            await _rpcWorkerChannelManager.SpecializeAsync();

            // Wait for debounce task to start
            await TestHelpers.Await(() =>
            {
                return testMetricsLogger.EventsBegan.Contains(MetricEventNames.SpecializationScheduleShutdownStandbyChannels)
                && testMetricsLogger.EventsEnded.Contains(MetricEventNames.SpecializationScheduleShutdownStandbyChannels);
            }, pollingInterval: 500);

            // Verify logs
            var traces = _testLogger.GetLogMessages();
            var functionLoadLogs = traces.Where(m => string.Equals(m.FormattedMessage, "SendFunctionEnvironmentReloadRequest called"));
            Assert.True(functionLoadLogs.Count() == 1);

            // Verify channel
            var initializedChannel = await _rpcWorkerChannelManager.GetChannelAsync(RpcWorkerConstants.JavaLanguageWorkerName);
            Assert.Equal(javaWorkerChannel, initializedChannel);
        }

        [Theory]
        [InlineData("7.0", "7.4", true)]
        [InlineData("~7.2", "7.4", true)]
        [InlineData("7.2", "7.6", false)]
        public async Task SpecializeAsync_RedirectedPowerShellAppReusesOnlyMatchingWorker(string request, string warmVersion, bool reuse)
        {
            const string language = RpcWorkerConstants.PowerShellLanguageWorkerName;
            _optionsMonitor.CurrentValue.IsFileSystemReadOnly = true;
            _rpcWorkerChannelManager = CreateChannelManager(language);
            RpcWorkerDescription description = new()
            {
                Language = language,
                DefaultWorkerPath = RpcWorkerConstants.RuntimeVersionPlaceholder,
                SanitizeRuntimeVersionRegex = @"\d+\.?\d*",
                SupportedRuntimeVersions = ["7.4", "7.6"]
            };
            description.FormatWorkerPathIfNeeded(_testSysRuntimeInfo, language, request, _testLogger);
            _languageWorkerOptions.WorkerConfigs.Add(new RpcWorkerConfig { Description = description });
            RpcWorkerConfig warmConfig = new() { Description = new() { Language = language, DefaultRuntimeVersion = warmVersion } };
            IRpcWorkerChannel warmChannel = CreateTestChannel(language, [warmConfig]);

            await _rpcWorkerChannelManager.SpecializeAsync();

            Assert.Same(reuse ? warmChannel : null, await _rpcWorkerChannelManager.GetChannelAsync(language));
        }

        [Fact]
        public async Task SpecializeAsync_Java_ReadOnly_KeepsProcessAlive()
        {
            var testMetricsLogger = new TestMetricsLogger();
            _testEnvironment.SetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteZipDeployment, "1");

            _rpcWorkerChannelManager = CreateChannelManager(RpcWorkerConstants.JavaLanguageWorkerName, metrics: testMetricsLogger);

            IRpcWorkerChannel javaWorkerChannel = CreateTestChannel(RpcWorkerConstants.JavaLanguageWorkerName);

            await _rpcWorkerChannelManager.SpecializeAsync();

            // Wait for debouce task to start
            await TestHelpers.Await(() =>
            {
                return testMetricsLogger.EventsBegan.Contains(MetricEventNames.SpecializationScheduleShutdownStandbyChannels)
                && testMetricsLogger.EventsEnded.Contains(MetricEventNames.SpecializationScheduleShutdownStandbyChannels);
            }, pollingInterval: 500);

            // Verify logs
            var traces = _testLogger.GetLogMessages();
            var functionLoadLogs = traces.Where(m => string.Equals(m.FormattedMessage, "SendFunctionEnvironmentReloadRequest called"));
            Assert.True(functionLoadLogs.Count() == 1);

            // Verify channel
            var initializedChannel = await _rpcWorkerChannelManager.GetChannelAsync(RpcWorkerConstants.JavaLanguageWorkerName);
            Assert.Equal(javaWorkerChannel, initializedChannel);
        }

        [Theory]
        [InlineData(RpcWorkerConstants.NodeLanguageWorkerName)]
        [InlineData(RpcWorkerConstants.PowerShellLanguageWorkerName)]
        [InlineData(RpcWorkerConstants.PythonLanguageWorkerName)]
        public async Task SpecializeAsync_NotReadOnly_KillsProcess(string languageWorkerName)
        {
            var testMetricsLogger = new TestMetricsLogger();
            // This is an invalid setting configuration, but just to show that run from zip is NOT set
            _testEnvironment.SetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteZipDeployment, "0");

            _rpcWorkerChannelManager = CreateChannelManager(languageWorkerName, metrics: testMetricsLogger);

            IRpcWorkerChannel workerChannel = CreateTestChannel(languageWorkerName);

            await _rpcWorkerChannelManager.SpecializeAsync();

            // Verify logs
            var traces = _testLogger.GetLogMessages();
            Assert.True(traces.Count() == 0);

            // Verify channel
            var initializedChannel = await _rpcWorkerChannelManager.GetChannelAsync(languageWorkerName);
            Assert.Null(initializedChannel);
        }

        [Theory]
        [InlineData(RpcWorkerConstants.NodeLanguageWorkerName, "--inspect 9800")]
        [InlineData(RpcWorkerConstants.PowerShellLanguageWorkerName, "-force")]
        [InlineData(RpcWorkerConstants.PythonLanguageWorkerName, "-i input")]
        [InlineData(RpcWorkerConstants.JavaLanguageWorkerName, "-D")]
        public async Task SpecializeAsync_LanguageWorkerArguments_KillsProcess(string languageWorkerName, string argument)
        {
            var testMetricsLogger = new TestMetricsLogger();
            _testEnvironment.SetEnvironmentVariable(EnvironmentSettingNames.FunctionWorkerRuntime, languageWorkerName);
            _testEnvironment.SetEnvironmentVariable(EnvironmentSettingNames.FunctionsExtensionVersion, "~3");
            _testEnvironment.SetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteZipDeployment, "1");

            _optionsMonitor.CurrentValue.IsFileSystemReadOnly = true;

            var workerConfigs = _workerOptionsMonitor.CurrentValue.WorkerConfigs;
            workerConfigs.Add(new RpcWorkerConfig
            {
                Description = TestHelpers.GetTestWorkerDescription("powershell", ".ps1", workerIndexing: true),
                CountOptions = new WorkerProcessCountOptions()
            });
            workerConfigs.Add(new RpcWorkerConfig
            {
                Description = TestHelpers.GetTestWorkerDescription("python", ".py", workerIndexing: true),
                CountOptions = new WorkerProcessCountOptions()
            });

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    [$"{RpcWorkerConstants.LanguageWorkersSectionName}:{languageWorkerName}:{WorkerConstants.WorkerDescriptionArguments}"] = argument
                })
                .Build();
            _rpcWorkerChannelManager = CreateChannelManager(languageWorkerName, metrics: testMetricsLogger, config: config);

            IRpcWorkerChannel workerChannel = CreateTestChannel(languageWorkerName);

            await _rpcWorkerChannelManager.SpecializeAsync();

            // Verify logs
            var traces = _testLogger.GetLogMessages();
            Assert.True(traces.Count() == 0);

            // Verify channel
            var initializedChannel = await _rpcWorkerChannelManager.GetChannelAsync(languageWorkerName);
            Assert.Null(initializedChannel);
        }

        [Theory]
        [InlineData(RpcWorkerConstants.NodeLanguageWorkerName)]
        [InlineData(RpcWorkerConstants.PowerShellLanguageWorkerName)]
        [InlineData(RpcWorkerConstants.PythonLanguageWorkerName)]
        public async Task SpecializeAsync_Node_V2CompatibilityWithV3Extension_KillsProcess(string languageWorkerName)
        {
            var testMetricsLogger = new TestMetricsLogger();
            _testEnvironment.SetEnvironmentVariable(EnvironmentSettingNames.FunctionsV2CompatibilityModeKey, "true");
            _testEnvironment.SetEnvironmentVariable(EnvironmentSettingNames.FunctionsExtensionVersion, "~3");

            _rpcWorkerChannelManager = CreateChannelManager(languageWorkerName, metrics: testMetricsLogger);

            IRpcWorkerChannel workerChannel = CreateTestChannel(languageWorkerName);

            await _rpcWorkerChannelManager.SpecializeAsync();

            // Verify logs
            var traces = _testLogger.GetLogMessages();
            Assert.True(traces.Count() == 0);

            // Verify channel
            var initializedChannel = await _rpcWorkerChannelManager.GetChannelAsync(languageWorkerName);
            Assert.Null(initializedChannel);
        }

        [Fact]
        public async Task ShutdownStandbyChannels_WorkerRuntime_Not_Set()
        {
            IRpcWorkerChannel javaWorkerChannel = CreateTestChannel(RpcWorkerConstants.JavaLanguageWorkerName);

            await _rpcWorkerChannelManager.ShutdownChannelsAsync();

            IRpcWorkerChannel initializedChannel = await _rpcWorkerChannelManager.GetChannelAsync(RpcWorkerConstants.JavaLanguageWorkerName);
            Assert.Null(initializedChannel);
        }

        [Fact]
        public async Task ShutdownChannelsIfExist_Succeeds()
        {
            IRpcWorkerChannel javaWorkerChannel1 = CreateTestChannel(RpcWorkerConstants.JavaLanguageWorkerName);
            IRpcWorkerChannel javaWorkerChannel2 = CreateTestChannel(RpcWorkerConstants.JavaLanguageWorkerName);

            await _rpcWorkerChannelManager.ShutdownChannelIfExistsAsync(RpcWorkerConstants.JavaLanguageWorkerName, javaWorkerChannel1.Id);
            await _rpcWorkerChannelManager.ShutdownChannelIfExistsAsync(RpcWorkerConstants.JavaLanguageWorkerName, javaWorkerChannel2.Id);

            var channels = _rpcWorkerChannelManager.GetChannels(RpcWorkerConstants.JavaLanguageWorkerName);
            Assert.Equal(0, channels.Values.Count);

            var initializedChannel = await _rpcWorkerChannelManager.GetChannelAsync(RpcWorkerConstants.JavaLanguageWorkerName);
            Assert.Null(initializedChannel);
        }

        [Fact]
        public void ShutdownChannelsIfExist_Race_Succeeds()
        {
            // This test covers an issue that was fixed by https://github.com/Azure/azure-functions-host/pull/9738
            // To repro, it requires ShutdownChannelIfExistsAsync to be called by multiple threads simultaneously. Using
            // Tasks did not repro, so using Semaphores and Threads for more precise timing. We run this several times
            // just to ensure it's not continuing to repro (it did not repro on every invocation).

            IEnumerable<bool> RunRaceTest()
            {
                var channel = CreateTestChannel(RpcWorkerConstants.JavaLanguageWorkerName);

                int count = 4;
                SemaphoreSlim semaphore = new(0, count);
                List<Thread> threads = new();
                ConcurrentBag<bool> results = new();

                for (int i = 0; i < count; i++)
                {
                    Thread t = new(() =>
                    {
                        // Pause threads here. They will all be released simultaneously.
                        semaphore.Wait();
                        results.Add(_rpcWorkerChannelManager.ShutdownChannelIfExistsAsync(RpcWorkerConstants.JavaLanguageWorkerName, channel.Id).GetAwaiter().GetResult());
                    });
                    t.Start();
                    threads.Add(t);
                }

                // Release all threads.
                semaphore.Release(count);

                foreach (Thread t in threads)
                {
                    t.Join();
                }

                return results;
            }

            for (int i = 0; i < 50; i++)
            {
                var results = RunRaceTest();
                Assert.Single(results, true);
            }
        }

        [Fact]
        public async Task ShutdownChannelsIfExistsAsync_StopsWorkerInvocations()
        {
            IRpcWorkerChannel javaWorkerChannel = CreateTestChannel(RpcWorkerConstants.JavaLanguageWorkerName);
            Guid invocationId = Guid.NewGuid();
            ScriptInvocationContext scriptInvocationContext = new ScriptInvocationContext()
            {
                ExecutionContext = new ExecutionContext()
                {
                    InvocationId = invocationId
                }
            };
            (javaWorkerChannel as TestRpcWorkerChannel).SendInvocationRequest(scriptInvocationContext);
            Assert.True(javaWorkerChannel.IsExecutingInvocation(invocationId.ToString()));
            Exception workerException = new Exception("Worker exception");
            // Channel is removed immediately but is not failed immediately
            await _rpcWorkerChannelManager.ShutdownChannelIfExistsAsync(RpcWorkerConstants.JavaLanguageWorkerName, javaWorkerChannel.Id, workerException);

            var channels = _rpcWorkerChannelManager.GetChannels(RpcWorkerConstants.JavaLanguageWorkerName);
            Assert.Equal(0, channels.Values.Count);

            var initializedChannel = await _rpcWorkerChannelManager.GetChannelAsync(RpcWorkerConstants.JavaLanguageWorkerName);
            Assert.Null(initializedChannel);
            // Execution will be terminated in the background - giving it 10 seconds
            await TestHelpers.Await(() =>
            {
                return !javaWorkerChannel.IsExecutingInvocation(invocationId.ToString());
            }, 10000);
            Assert.False(javaWorkerChannel.IsExecutingInvocation(invocationId.ToString()));
        }

        [Fact]
        public async Task InitializeLanguageWorkerChannel_ThrowsOnProcessStartup()
        {
            var rpcWorkerChannelFactory = new TestRpcWorkerChannelFactory(_eventManager, null, _scriptRootPath, throwOnProcessStartUp: true);
            var rpcWorkerChannelManager = CreateChannelManager(null, rpcWorkerChannelFactory);
            var rpcWorkerChannel = await rpcWorkerChannelManager.InitializeLanguageWorkerChannel(_languageWorkerOptions.WorkerConfigs, "test", _scriptRootPath);
            var ex = await Assert.ThrowsAsync<AggregateException>(async () => await rpcWorkerChannelManager.GetChannelAsync("test"));
            Assert.Contains("Process startup failed", ex.InnerException.Message);
        }

        [Fact]
        public async void WorkerWarmup_VerifyLogs()
        {
            var testMetricsLogger = new TestMetricsLogger();
            _testEnvironment.SetEnvironmentVariable(EnvironmentSettingNames.FunctionWorkerRuntime, RpcWorkerConstants.JavaLanguageWorkerName);
            _rpcWorkerChannelManager = CreateChannelManager(RpcWorkerConstants.JavaLanguageWorkerName, metrics: testMetricsLogger);

            IRpcWorkerChannel javaWorkerChannel = CreateTestChannel(RpcWorkerConstants.JavaLanguageWorkerName);

            await _rpcWorkerChannelManager.WorkerWarmupAsync();

            // Verify logs
            var traces = _testLogger.GetLogMessages();
            var functionLoadLogs = traces.Where(m => string.Equals(m.FormattedMessage, "SendWorkerWarmupRequest called"));
            Assert.True(functionLoadLogs.Count() == 1);
        }

        [Fact]
        public async Task ShutdownChannelIfExistsAsync_CallsShutdownWithException()
        {
            var testChannel = new Mock<IRpcWorkerChannel>();
            testChannel.Setup(c => c.Id).Returns("testWorker1");
            testChannel.As<IDisposable>();

            _rpcWorkerChannelManager.AddOrUpdateWorkerChannels(RpcWorkerConstants.JavaLanguageWorkerName, testChannel.Object);
            _rpcWorkerChannelManager.SetInitializedWorkerChannel(RpcWorkerConstants.JavaLanguageWorkerName, testChannel.Object);

            var workerException = new InvalidOperationException("Worker failed");
            bool result = await _rpcWorkerChannelManager.ShutdownChannelIfExistsAsync(RpcWorkerConstants.JavaLanguageWorkerName, "testWorker1", workerException);

            Assert.True(result);
            await TestHelpers.Await(() =>
                testChannel.Invocations.Any(i => string.Equals(i.Method.Name, nameof(IRpcWorkerChannel.Shutdown), StringComparison.Ordinal)),
                pollingInterval: 50);

            testChannel.Verify(c => c.Shutdown(workerException), Times.Once);
        }

        [Fact]
        public async Task ShutdownChannelIfExistsAsync_CallsShutdownWithNull_WhenNoException()
        {
            var testChannel = new Mock<IRpcWorkerChannel>();
            testChannel.Setup(c => c.Id).Returns("testWorker1");
            testChannel.As<IDisposable>();

            _rpcWorkerChannelManager.AddOrUpdateWorkerChannels(RpcWorkerConstants.NodeLanguageWorkerName, testChannel.Object);
            _rpcWorkerChannelManager.SetInitializedWorkerChannel(RpcWorkerConstants.NodeLanguageWorkerName, testChannel.Object);

            bool result = await _rpcWorkerChannelManager.ShutdownChannelIfExistsAsync(RpcWorkerConstants.NodeLanguageWorkerName, "testWorker1", null);

            Assert.True(result);
            await TestHelpers.Await(() =>
                testChannel.Invocations.Any(i => string.Equals(i.Method.Name, nameof(IRpcWorkerChannel.Shutdown), StringComparison.Ordinal)),
                pollingInterval: 50);

            testChannel.Verify(c => c.Shutdown(null), Times.Once);
        }

        [Fact]
        public async Task ShutdownChannelIfExistsAsync_DisposesChannel()
        {
            var testChannel = new Mock<IRpcWorkerChannel>();
            testChannel.Setup(c => c.Id).Returns("testWorker1");
            var disposableMock = testChannel.As<IDisposable>();

            _rpcWorkerChannelManager.AddOrUpdateWorkerChannels(RpcWorkerConstants.JavaLanguageWorkerName, testChannel.Object);
            _rpcWorkerChannelManager.SetInitializedWorkerChannel(RpcWorkerConstants.JavaLanguageWorkerName, testChannel.Object);

            bool result = await _rpcWorkerChannelManager.ShutdownChannelIfExistsAsync(RpcWorkerConstants.JavaLanguageWorkerName, "testWorker1", null);

            Assert.True(result);
            await TestHelpers.Await(() =>
                disposableMock.Invocations.Any(i => string.Equals(i.Method.Name, nameof(IDisposable.Dispose), StringComparison.Ordinal)),
                pollingInterval: 50);

            disposableMock.Verify(d => d.Dispose(), Times.Once);
        }

        [Fact]
        public async Task ShutdownChannelIfExistsAsync_ReturnsFalse_WhenChannelDoesNotExist()
        {
            var testChannel = new Mock<IRpcWorkerChannel>();
            testChannel.Setup(c => c.Id).Returns("testWorker1");

            _rpcWorkerChannelManager.AddOrUpdateWorkerChannels(RpcWorkerConstants.JavaLanguageWorkerName, testChannel.Object);
            _rpcWorkerChannelManager.SetInitializedWorkerChannel(RpcWorkerConstants.JavaLanguageWorkerName, testChannel.Object);

            bool result = await _rpcWorkerChannelManager.ShutdownChannelIfExistsAsync(RpcWorkerConstants.JavaLanguageWorkerName, "nonexistent", null);

            Assert.False(result);
            testChannel.Verify(c => c.Shutdown(It.IsAny<Exception>()), Times.Never);
        }

        [Fact]
        public async Task ScheduleShutdownStandbyChannels_CallsShutdownWithNull_OnStandbyChannels()
        {
            _optionsMonitor.CurrentValue.IsFileSystemReadOnly = false;
            _testEnvironment.SetEnvironmentVariable(EnvironmentSettingNames.FunctionWorkerRuntime, null);
            _testEnvironment.SetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteZipDeployment, null);
            _rpcWorkerChannelManager = CreateChannelManager(RpcWorkerConstants.JavaLanguageWorkerName);

            var javaChannel = new Mock<IRpcWorkerChannel>();
            javaChannel.Setup(c => c.Id).Returns("javaWorker");
            javaChannel.As<IDisposable>();

            var nodeChannel = new Mock<IRpcWorkerChannel>();
            nodeChannel.Setup(c => c.Id).Returns("nodeWorker");
            nodeChannel.As<IDisposable>();

            var pythonChannel = new Mock<IRpcWorkerChannel>();
            pythonChannel.Setup(c => c.Id).Returns("pythonWorker");
            pythonChannel.As<IDisposable>();

            _rpcWorkerChannelManager.AddOrUpdateWorkerChannels(RpcWorkerConstants.JavaLanguageWorkerName, javaChannel.Object);
            _rpcWorkerChannelManager.SetInitializedWorkerChannel(RpcWorkerConstants.JavaLanguageWorkerName, javaChannel.Object);

            _rpcWorkerChannelManager.AddOrUpdateWorkerChannels(RpcWorkerConstants.NodeLanguageWorkerName, nodeChannel.Object);
            _rpcWorkerChannelManager.SetInitializedWorkerChannel(RpcWorkerConstants.NodeLanguageWorkerName, nodeChannel.Object);

            _rpcWorkerChannelManager.AddOrUpdateWorkerChannels(RpcWorkerConstants.PythonLanguageWorkerName, pythonChannel.Object);
            _rpcWorkerChannelManager.SetInitializedWorkerChannel(RpcWorkerConstants.PythonLanguageWorkerName, pythonChannel.Object);

            _rpcWorkerChannelManager.ScheduleShutdownStandbyChannels();

            await TestHelpers.Await(() =>
                nodeChannel.Invocations.Any(i => string.Equals(i.Method.Name, nameof(IRpcWorkerChannel.Shutdown), StringComparison.Ordinal))
                && pythonChannel.Invocations.Any(i => string.Equals(i.Method.Name, nameof(IRpcWorkerChannel.Shutdown), StringComparison.Ordinal)),
                pollingInterval: 50);

            nodeChannel.Verify(c => c.Shutdown(null), Times.Once, "Node channel should be shutdown as it's a standby channel");
            pythonChannel.Verify(c => c.Shutdown(null), Times.Once, "Python channel should be shutdown as it's a standby channel");

            javaChannel.Verify(c => c.Shutdown(null), Times.Never, "Java channel should not be shutdown as it's the worker runtime");
        }

        [Fact]
        public async Task ScheduleShutdownStandbyChannels_DisposesStandbyChannels()
        {
            _rpcWorkerChannelManager = CreateChannelManager(RpcWorkerConstants.JavaLanguageWorkerName);

            var javaChannel = new Mock<IRpcWorkerChannel>();
            javaChannel.Setup(c => c.Id).Returns("javaWorker");
            var javaDisposable = javaChannel.As<IDisposable>();

            var nodeChannel = new Mock<IRpcWorkerChannel>();
            nodeChannel.Setup(c => c.Id).Returns("nodeWorker");
            var nodeDisposable = nodeChannel.As<IDisposable>();

            bool nodeDisposed = false;
            nodeDisposable.Setup(d => d.Dispose()).Callback(() => nodeDisposed = true);

            _rpcWorkerChannelManager.AddOrUpdateWorkerChannels(RpcWorkerConstants.JavaLanguageWorkerName, javaChannel.Object);
            _rpcWorkerChannelManager.SetInitializedWorkerChannel(RpcWorkerConstants.JavaLanguageWorkerName, javaChannel.Object);

            _rpcWorkerChannelManager.AddOrUpdateWorkerChannels(RpcWorkerConstants.NodeLanguageWorkerName, nodeChannel.Object);
            _rpcWorkerChannelManager.SetInitializedWorkerChannel(RpcWorkerConstants.NodeLanguageWorkerName, nodeChannel.Object);

            _rpcWorkerChannelManager.ScheduleShutdownStandbyChannels();

            javaDisposable.Verify(d => d.Dispose(), Times.Never, "Java channel should not be disposed");

            await TestHelpers.Await(() => nodeDisposed, pollingInterval: 50);
            Assert.True(nodeDisposed, "Node channel should be disposed");
        }

        [Fact]
        public async Task ScheduleShutdownStandbyChannels_DoesNotThrow_WhenChannelsAreNotDisposable()
        {
            _rpcWorkerChannelManager = CreateChannelManager(RpcWorkerConstants.JavaLanguageWorkerName);

            var javaChannel = new Mock<IRpcWorkerChannel>();
            javaChannel.Setup(c => c.Id).Returns("javaWorker");

            var nodeChannel = new Mock<IRpcWorkerChannel>();
            nodeChannel.Setup(c => c.Id).Returns("nodeWorker");

            _rpcWorkerChannelManager.AddOrUpdateWorkerChannels(RpcWorkerConstants.JavaLanguageWorkerName, javaChannel.Object);
            _rpcWorkerChannelManager.SetInitializedWorkerChannel(RpcWorkerConstants.JavaLanguageWorkerName, javaChannel.Object);

            _rpcWorkerChannelManager.AddOrUpdateWorkerChannels(RpcWorkerConstants.NodeLanguageWorkerName, nodeChannel.Object);
            _rpcWorkerChannelManager.SetInitializedWorkerChannel(RpcWorkerConstants.NodeLanguageWorkerName, nodeChannel.Object);

            _rpcWorkerChannelManager.ScheduleShutdownStandbyChannels();

            await TestHelpers.Await(() =>
                nodeChannel.Invocations.Any(i => string.Equals(i.Method.Name, nameof(IRpcWorkerChannel.Shutdown), StringComparison.Ordinal)),
                pollingInterval: 50);

            nodeChannel.Verify(c => c.Shutdown(null), Times.Once);
        }

        [Fact]
        public async Task ShutdownChannelsAsync_CallsShutdownWithNull_OnAllChannels()
        {
            var javaChannel = new Mock<IRpcWorkerChannel>();
            javaChannel.Setup(c => c.Id).Returns("javaWorker");
            javaChannel.As<IDisposable>();

            var nodeChannel = new Mock<IRpcWorkerChannel>();
            nodeChannel.Setup(c => c.Id).Returns("nodeWorker");
            nodeChannel.As<IDisposable>();

            var pythonChannel = new Mock<IRpcWorkerChannel>();
            pythonChannel.Setup(c => c.Id).Returns("pythonWorker");
            pythonChannel.As<IDisposable>();

            _rpcWorkerChannelManager.AddOrUpdateWorkerChannels(RpcWorkerConstants.JavaLanguageWorkerName, javaChannel.Object);
            _rpcWorkerChannelManager.SetInitializedWorkerChannel(RpcWorkerConstants.JavaLanguageWorkerName, javaChannel.Object);

            _rpcWorkerChannelManager.AddOrUpdateWorkerChannels(RpcWorkerConstants.NodeLanguageWorkerName, nodeChannel.Object);
            _rpcWorkerChannelManager.SetInitializedWorkerChannel(RpcWorkerConstants.NodeLanguageWorkerName, nodeChannel.Object);

            _rpcWorkerChannelManager.AddOrUpdateWorkerChannels(RpcWorkerConstants.PythonLanguageWorkerName, pythonChannel.Object);
            _rpcWorkerChannelManager.SetInitializedWorkerChannel(RpcWorkerConstants.PythonLanguageWorkerName, pythonChannel.Object);

            await _rpcWorkerChannelManager.ShutdownChannelsAsync();

            javaChannel.Verify(c => c.Shutdown(null), Times.Once);
            nodeChannel.Verify(c => c.Shutdown(null), Times.Once);
            pythonChannel.Verify(c => c.Shutdown(null), Times.Once);
        }

        [Fact]
        public async Task ShutdownChannelsAsync_DisposesAllChannels()
        {
            var javaChannel = new Mock<IRpcWorkerChannel>();
            javaChannel.Setup(c => c.Id).Returns("javaWorker");
            var javaDisposable = javaChannel.As<IDisposable>();

            var nodeChannel = new Mock<IRpcWorkerChannel>();
            nodeChannel.Setup(c => c.Id).Returns("nodeWorker");
            var nodeDisposable = nodeChannel.As<IDisposable>();

            _rpcWorkerChannelManager.AddOrUpdateWorkerChannels(RpcWorkerConstants.JavaLanguageWorkerName, javaChannel.Object);
            _rpcWorkerChannelManager.SetInitializedWorkerChannel(RpcWorkerConstants.JavaLanguageWorkerName, javaChannel.Object);

            _rpcWorkerChannelManager.AddOrUpdateWorkerChannels(RpcWorkerConstants.NodeLanguageWorkerName, nodeChannel.Object);
            _rpcWorkerChannelManager.SetInitializedWorkerChannel(RpcWorkerConstants.NodeLanguageWorkerName, nodeChannel.Object);

            await _rpcWorkerChannelManager.ShutdownChannelsAsync();

            javaDisposable.Verify(d => d.Dispose(), Times.Once);
            nodeDisposable.Verify(d => d.Dispose(), Times.Once);
        }

        [Fact]
        public async Task ShutdownChannelsAsync_ShutdownsMultipleChannelsOfSameLanguage()
        {
            var javaChannel1 = new Mock<IRpcWorkerChannel>();
            javaChannel1.Setup(c => c.Id).Returns("javaWorker1");
            javaChannel1.As<IDisposable>();

            var javaChannel2 = new Mock<IRpcWorkerChannel>();
            javaChannel2.Setup(c => c.Id).Returns("javaWorker2");
            javaChannel2.As<IDisposable>();

            _rpcWorkerChannelManager.AddOrUpdateWorkerChannels(RpcWorkerConstants.JavaLanguageWorkerName, javaChannel1.Object);
            _rpcWorkerChannelManager.SetInitializedWorkerChannel(RpcWorkerConstants.JavaLanguageWorkerName, javaChannel1.Object);

            _rpcWorkerChannelManager.AddOrUpdateWorkerChannels(RpcWorkerConstants.JavaLanguageWorkerName, javaChannel2.Object);
            _rpcWorkerChannelManager.SetInitializedWorkerChannel(RpcWorkerConstants.JavaLanguageWorkerName, javaChannel2.Object);

            await _rpcWorkerChannelManager.ShutdownChannelsAsync();

            javaChannel1.Verify(c => c.Shutdown(null), Times.Once);
            javaChannel2.Verify(c => c.Shutdown(null), Times.Once);
            Assert.Null(_rpcWorkerChannelManager.GetChannels(RpcWorkerConstants.JavaLanguageWorkerName));
        }

        [Fact]
        public async Task ShutdownChannelsAsync_HandlesErroredChannels()
        {
            var javaChannel = new Mock<IRpcWorkerChannel>();
            javaChannel.Setup(c => c.Id).Returns("javaWorker");
            javaChannel.As<IDisposable>();

            _rpcWorkerChannelManager.AddOrUpdateWorkerChannels(RpcWorkerConstants.JavaLanguageWorkerName, javaChannel.Object);
            _rpcWorkerChannelManager.SetExceptionOnInitializedWorkerChannel(RpcWorkerConstants.JavaLanguageWorkerName, javaChannel.Object, new Exception("Test exception"));

            await _rpcWorkerChannelManager.ShutdownChannelsAsync();

            Assert.Null(_rpcWorkerChannelManager.GetChannels(RpcWorkerConstants.JavaLanguageWorkerName));
        }

        [Fact]
        public async Task ShutdownChannelsAsync_UninitializedChannel_DoesNotDeadlock()
        {
            // This test reproduces the race condition where ShutdownChannelsAsync runs while a
            // channel is still initializing (TCS has not been completed). In production this happens
            // when the host shuts down before all worker processes finish their init handshake.
            //
            // The bug: ShutdownChannelsAsync does TryRemove on the runtime key, then awaits the
            // TCS. Meanwhile, the ContinueWith (which would call SetInitializedWorkerChannel) can
            // no longer find the TCS in the dict to call SetResult — so the TCS is never completed
            // and ShutdownChannelsAsync blocks forever.
            //
            // Without a fix, this test will time out.

            var testChannel = _rpcWorkerChannelFactory.Create(
                _scriptRootPath, RpcWorkerConstants.NodeLanguageWorkerName, null, 0,
                _workerOptionsMonitor.CurrentValue.WorkerConfigs);

            // Add the channel to the dict (creates the TCS) but do NOT call
            // SetInitializedWorkerChannel — simulating a channel mid-initialization.
            _rpcWorkerChannelManager.AddOrUpdateWorkerChannels(RpcWorkerConstants.NodeLanguageWorkerName, testChannel);

            // ShutdownChannelsAsync should complete within a reasonable time, not block forever.
            var shutdownTask = _rpcWorkerChannelManager.ShutdownChannelsAsync();
            var completed = await Task.WhenAny(shutdownTask, Task.Delay(TimeSpan.FromSeconds(15)));

            Assert.True(ReferenceEquals(completed, shutdownTask), "ShutdownChannelsAsync deadlocked waiting on an uninitialized channel's TCS.");
            await shutdownTask;
        }

        private WebHostRpcWorkerChannelManager CreateChannelManager(string workerRuntime, IRpcWorkerChannelFactory channelFactory = null, IMetricsLogger metrics = null,
            IConfiguration config = null)
        {
            metrics ??= new TestMetricsLogger();
            channelFactory ??= _rpcWorkerChannelFactory;
            config ??= _emptyConfig;
            var mockWorkerRuntimeResolver = new Mock<IWorkerRuntimeResolver>();
            mockWorkerRuntimeResolver.Setup(m => m.GetWorkerRuntime(It.IsAny<string>())).Returns(workerRuntime);

            return new WebHostRpcWorkerChannelManager(_eventManager, _testEnvironment, _loggerFactory, channelFactory,
                _optionsMonitor, metrics, config, _workerProfileManager, _workerOptionsMonitor, new OptionsWrapper<FunctionsHostingConfigOptions>(new FunctionsHostingConfigOptions()), mockWorkerRuntimeResolver.Object);
        }

        private bool AreRequiredMetricsEmitted(TestMetricsLogger metricsLogger)
        {
            bool hasBegun = false;
            bool hasEnded = false;
            foreach (string begin in metricsLogger.EventsBegan)
            {
                if (begin.Contains(MetricEventNames.SpecializationShutdownStandbyChannels.Substring(0, MetricEventNames.SpecializationShutdownStandbyChannels.IndexOf('{'))))
                {
                    hasBegun = true;
                    break;
                }
            }
            foreach (string end in metricsLogger.EventsEnded)
            {
                if (end.Contains(MetricEventNames.SpecializationShutdownStandbyChannels.Substring(0, MetricEventNames.SpecializationShutdownStandbyChannels.IndexOf('{'))))
                {
                    hasEnded = true;
                    break;
                }
            }
            return hasBegun && hasEnded;
        }

        private IRpcWorkerChannel CreateTestChannel(string language)
        {
            return CreateTestChannel(language, _workerOptionsMonitor.CurrentValue.WorkerConfigs);
        }

        private IRpcWorkerChannel CreateTestChannel(string language, IList<RpcWorkerConfig> workerConfigs)
        {
            var testChannel = _rpcWorkerChannelFactory.Create(_scriptRootPath, language, null, 0, workerConfigs);
            _rpcWorkerChannelManager.AddOrUpdateWorkerChannels(language, testChannel);
            _rpcWorkerChannelManager.SetInitializedWorkerChannel(language, testChannel);
            return testChannel;
        }
    }
}