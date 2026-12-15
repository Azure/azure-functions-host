// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.WebJobs.Script.Config;
using Microsoft.Azure.WebJobs.Script.Configuration;
using Microsoft.Azure.WebJobs.Script.ExtensionBundle;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.WebJobs.Script.Tests;
using Moq;
using NuGet.Versioning;
using Xunit;

namespace Microsoft.Azure.WebJobs.Script.Tests.ExtensionBundle
{
    public class ExtensionBundleCleanupServiceTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string _homeDirectory;

        public ExtensionBundleCleanupServiceTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            _homeDirectory = Path.Combine(_tempRoot, "home");
            Directory.CreateDirectory(_homeDirectory);
        }

        public void Dispose()
        {
            FileUtility.Instance = null;
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }

        [Fact]
        public async Task CleanupAsync_RemovesStaleBundlesAndEmptyBundleIdDirectory()
        {
            DateTime now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
            string bundlesRoot = Path.Combine(_homeDirectory, "data", "Functions", ScriptConstants.ExtensionBundleDirectory);

            // Stale version with .lastused > 7 days old
            string staleVersionPath = CreateBundleDirectory(bundlesRoot, ScriptConstants.DefaultExtensionBundleId, "1.8.1", now.AddDays(-10), useMarker: true);
            // Active version with .lastused < 7 days old
            string activeVersionPath = CreateBundleDirectory(bundlesRoot, ScriptConstants.DefaultExtensionBundleId, "3.20.0", now.AddDays(-2), useMarker: true);
            // Stale version under a different bundle ID without .lastused (falls back to bundle.json timestamp)
            string oldIdBundleRoot = Path.Combine(bundlesRoot, "Custom.ExtensionBundle");
            string oldIdVersionPath = CreateBundleDirectory(bundlesRoot, "Custom.ExtensionBundle", "1.0.0", now.AddDays(-8), useMarker: false);

            var environment = CreateAppServiceEnvironment();
            var service = CreateService(environment, utcNowProvider: () => now);

            await service.CleanupAsync(CancellationToken.None);

            Assert.False(Directory.Exists(staleVersionPath));
            Assert.True(Directory.Exists(activeVersionPath));
            Assert.False(Directory.Exists(oldIdVersionPath));
            Assert.False(Directory.Exists(oldIdBundleRoot));
        }

        [Theory]
        [InlineData("true")]
        [InlineData("1")]
        public async Task CleanupAsync_KillSwitchEnabled_DoesNotDeleteStaleBundles(string killSwitchValue)
        {
            DateTime now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
            string bundlesRoot = Path.Combine(_homeDirectory, "data", "Functions", ScriptConstants.ExtensionBundleDirectory);
            string staleVersionPath = CreateBundleDirectory(bundlesRoot, ScriptConstants.DefaultExtensionBundleId, "1.8.1", now.AddDays(-30), useMarker: true);

            var environment = CreateAppServiceEnvironment();
            var configuration = CreateConfiguration(new Dictionary<string, string>
            {
                { EnvironmentSettingNames.ExtensionBundleCleanupDisabled, killSwitchValue }
            });
            var service = CreateService(environment, utcNowProvider: () => now, configuration: configuration);

            await service.CleanupAsync(CancellationToken.None);

            Assert.True(Directory.Exists(staleVersionPath));
        }

        [Fact]
        public async Task CleanupAsync_DoesNotTouchProbingPaths()
        {
            DateTime now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
            string probingRoot = Path.Combine(_homeDirectory, "site", "wwwroot", ScriptConstants.AzureFunctionsSystemDirectoryName, ScriptConstants.ExtensionBundleDirectory);
            string probingBundlePath = CreateBundleDirectory(probingRoot, ScriptConstants.DefaultExtensionBundleId, "1.8.1", now.AddDays(-30), useMarker: false);

            var environment = CreateAppServiceEnvironment();
            var service = CreateService(environment, utcNowProvider: () => now);

            await service.CleanupAsync(CancellationToken.None);

            Assert.True(Directory.Exists(probingBundlePath));
        }

        [Fact]
        public async Task CleanupAsync_NonAppServiceEnvironment_DoesNothing()
        {
            DateTime now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
            string bundlesRoot = Path.Combine(_homeDirectory, "data", "Functions", ScriptConstants.ExtensionBundleDirectory);
            string staleVersionPath = CreateBundleDirectory(bundlesRoot, ScriptConstants.DefaultExtensionBundleId, "1.8.1", now.AddDays(-30), useMarker: true);

            var environment = new TestEnvironment(new Dictionary<string, string>
            {
                { EnvironmentSettingNames.AzureWebsiteHomePath, _homeDirectory }
            });
            var service = CreateService(environment, utcNowProvider: () => now);

            await service.CleanupAsync(CancellationToken.None);

            Assert.True(Directory.Exists(staleVersionPath));
        }

        [Fact]
        public async Task CleanupAsync_DeleteFailure_RetriesAndLogsWarningWithoutThrowing()
        {
            DateTime now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
            string bundlesRoot = Path.Combine(_homeDirectory, "data", "Functions", ScriptConstants.ExtensionBundleDirectory);
            string bundleIdDir = Path.Combine(bundlesRoot, ScriptConstants.DefaultExtensionBundleId);
            string versionDir = Path.Combine(bundleIdDir, "1.8.1");
            string markerPath = Path.Combine(versionDir, ScriptConstants.ExtensionBundleLastUsedFileName);

            var fileSystem = new Mock<IFileSystem>();
            var dirBase = new Mock<DirectoryBase>();
            var fileBase = new Mock<FileBase>();
            fileSystem.SetupGet(f => f.Directory).Returns(dirBase.Object);
            fileSystem.SetupGet(f => f.File).Returns(fileBase.Object);

            dirBase.Setup(d => d.Exists(bundlesRoot)).Returns(true);
            dirBase.Setup(d => d.Exists(versionDir)).Returns(true);
            dirBase.Setup(d => d.EnumerateDirectories(bundlesRoot)).Returns(new[] { bundleIdDir });
            dirBase.Setup(d => d.EnumerateDirectories(bundleIdDir)).Returns(new[] { versionDir });
            dirBase.Setup(d => d.EnumerateFileSystemEntries(bundleIdDir)).Returns(new[] { versionDir });
            fileBase.Setup(f => f.Exists(markerPath)).Returns(true);
            fileBase.Setup(f => f.GetLastWriteTimeUtc(markerPath)).Returns(now.AddDays(-10));
            dirBase.Setup(d => d.Delete(versionDir, true)).Throws(new IOException("File in use"));

            FileUtility.Instance = fileSystem.Object;

            var loggerProvider = new TestLoggerProvider();
            using var loggerFactory = new LoggerFactory();
            loggerFactory.AddProvider(loggerProvider);

            var service = new ExtensionBundleCleanupService(
                CreateAppServiceEnvironment(),
                CreateConfiguration(),
                loggerFactory,
                Options.Create(new ScriptJobHostOptions()),
                ExtensionBundleCleanupService.DefaultRetentionPeriod,
                ExtensionBundleCleanupService.DefaultCleanupInterval,
                TimeSpan.Zero,
                () => now);

            await service.CleanupAsync(CancellationToken.None);

            dirBase.Verify(d => d.Delete(versionDir, true), Times.Exactly(3));
            Assert.Contains(loggerProvider.GetAllLogMessages(), m => m.Level == LogLevel.Warning && m.FormattedMessage.Contains(versionDir));
        }

        [Fact]
        public async Task CleanupAsync_BundleBecomesActiveDuringRetry_DoesNotDeleteOnNextAttempt()
        {
            DateTime now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
            string bundlesRoot = Path.Combine(_homeDirectory, "data", "Functions", ScriptConstants.ExtensionBundleDirectory);
            string bundleIdDir = Path.Combine(bundlesRoot, ScriptConstants.DefaultExtensionBundleId);
            string versionDir = Path.Combine(bundleIdDir, "1.8.1");
            string markerPath = Path.Combine(versionDir, ScriptConstants.ExtensionBundleLastUsedFileName);

            DateTime currentLastUsed = now.AddDays(-10);

            var fileSystem = new Mock<IFileSystem>();
            var dirBase = new Mock<DirectoryBase>();
            var fileBase = new Mock<FileBase>();
            fileSystem.SetupGet(f => f.Directory).Returns(dirBase.Object);
            fileSystem.SetupGet(f => f.File).Returns(fileBase.Object);

            dirBase.Setup(d => d.Exists(bundlesRoot)).Returns(true);
            dirBase.Setup(d => d.Exists(versionDir)).Returns(true);
            dirBase.Setup(d => d.EnumerateDirectories(bundlesRoot)).Returns(new[] { bundleIdDir });
            dirBase.Setup(d => d.EnumerateDirectories(bundleIdDir)).Returns(new[] { versionDir });
            dirBase.Setup(d => d.EnumerateFileSystemEntries(bundleIdDir)).Returns(new[] { versionDir });
            fileBase.Setup(f => f.Exists(markerPath)).Returns(true);
            fileBase.Setup(f => f.GetLastWriteTimeUtc(markerPath)).Returns(() => currentLastUsed);
            dirBase.Setup(d => d.Delete(versionDir, true))
                .Callback(() => currentLastUsed = now)
                .Throws(new IOException("File in use"));

            FileUtility.Instance = fileSystem.Object;

            var service = new ExtensionBundleCleanupService(
                CreateAppServiceEnvironment(),
                CreateConfiguration(),
                NullLoggerFactory.Instance,
                Options.Create(new ScriptJobHostOptions()),
                ExtensionBundleCleanupService.DefaultRetentionPeriod,
                ExtensionBundleCleanupService.DefaultCleanupInterval,
                TimeSpan.Zero,
                () => now);

            await service.CleanupAsync(CancellationToken.None);

            dirBase.Verify(d => d.Delete(versionDir, true), Times.Once);
        }

        [Fact]
        public async Task CleanupAsync_BundleLockedByAnotherInstance_SkipsDeletionUntilReleased()
        {
            DateTime now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
            string bundlesRoot = Path.Combine(_homeDirectory, "data", "Functions", ScriptConstants.ExtensionBundleDirectory);
            string staleVersionPath = CreateBundleDirectory(bundlesRoot, ScriptConstants.DefaultExtensionBundleId, "1.8.1", now.AddDays(-10), useMarker: true);

            var service = CreateService(CreateAppServiceEnvironment(), utcNowProvider: () => now);

            Assert.True(ExtensionBundleManager.TryAcquireBundleVersionLock(staleVersionPath, out Stream lockStream));
            Assert.NotNull(lockStream);

            try
            {
                await service.CleanupAsync(CancellationToken.None);
                Assert.True(Directory.Exists(staleVersionPath));
            }
            finally
            {
                lockStream.Dispose();
            }

            await service.CleanupAsync(CancellationToken.None);
            Assert.False(Directory.Exists(staleVersionPath));
        }

        [Fact]
        public async Task ExecuteAsync_RunsRecurringCleanupAndStopsOnCancellation()
        {
            DateTime now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
            string bundlesRoot = Path.Combine(_homeDirectory, "data", "Functions", ScriptConstants.ExtensionBundleDirectory);
            string versionPath = CreateBundleDirectory(bundlesRoot, ScriptConstants.DefaultExtensionBundleId, "1.8.1", now.AddDays(-6), useMarker: true);

            var service = new ExtensionBundleCleanupService(
                CreateAppServiceEnvironment(),
                CreateConfiguration(),
                NullLoggerFactory.Instance,
                Options.Create(new ScriptJobHostOptions()),
                ExtensionBundleCleanupService.DefaultRetentionPeriod,
                TimeSpan.FromMilliseconds(50),
                TimeSpan.Zero,
                () => now);

            using var cts = new CancellationTokenSource();
            await service.StartAsync(cts.Token);

            // Initially 6 days old (< 7 day retention), so it should still exist after the first pass.
            await Task.Delay(100);
            Assert.True(Directory.Exists(versionPath));

            // Advance clock so the bundle becomes 8 days old; the recurring pass should delete it.
            now = now.AddDays(2);
            await TestHelpers.Await(() => !Directory.Exists(versionPath), timeout: 3000);

            Assert.False(Directory.Exists(versionPath));

            cts.Cancel();
            await service.StopAsync(CancellationToken.None);
        }

        [Fact]
        public async Task ExtensionBundleManager_ActiveDownloadedBundle_PeriodicallyRenewsLastUsedMarker()
        {
            DateTime now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
            string downloadRoot = Path.Combine(_homeDirectory, "data", "Functions", ScriptConstants.ExtensionBundleDirectory, ScriptConstants.DefaultExtensionBundleId);
            string downloadedVersion = CreateBundleDirectory(
                Path.Combine(_homeDirectory, "data", "Functions", ScriptConstants.ExtensionBundleDirectory),
                ScriptConstants.DefaultExtensionBundleId,
                "3.20.0",
                now.AddDays(-10),
                useMarker: false);

            var options = new ExtensionBundleOptions
            {
                Id = ScriptConstants.DefaultExtensionBundleId,
                Version = VersionRange.Parse("[3.*, 4.0.0)"),
                DownloadPath = downloadRoot
            };

            using var manager = new ExtensionBundleManager(
                options,
                CreateAppServiceEnvironment(),
                NullLoggerFactory.Instance,
                new FunctionsHostingConfigOptions(),
                Mock.Of<IHttpClientFactory>(),
                TimeSpan.FromMilliseconds(50),
                () => now);

            Assert.True(manager.TryLocateExtensionBundle(out string bundlePath));
            Assert.Equal(downloadedVersion, bundlePath);

            string markerPath = Path.Combine(downloadedVersion, ScriptConstants.ExtensionBundleLastUsedFileName);
            DateTime initialMarkerTime = File.GetLastWriteTimeUtc(markerPath);

            // Advance simulated time past the 1-hour throttle so the renewal timer refreshes .lastused.
            now = now.AddHours(2);
            await TestHelpers.Await(() => File.GetLastWriteTimeUtc(markerPath) > initialMarkerTime, timeout: 3000);

            Assert.True(File.GetLastWriteTimeUtc(markerPath) >= now.AddSeconds(-1));
        }

        [Fact]
        public void TryLocateExtensionBundle_DownloadedBundle_CreatesLastUsedMarker()
        {
            string downloadRoot = Path.Combine(_homeDirectory, "data", "Functions", ScriptConstants.ExtensionBundleDirectory, ScriptConstants.DefaultExtensionBundleId);
            string probingRoot = Path.Combine(_homeDirectory, "probing", ScriptConstants.DefaultExtensionBundleId);
            string downloadedVersion = CreateBundleDirectory(
                Path.Combine(_homeDirectory, "data", "Functions", ScriptConstants.ExtensionBundleDirectory),
                ScriptConstants.DefaultExtensionBundleId,
                "3.20.0",
                DateTime.UtcNow.AddDays(-10),
                useMarker: false);

            var options = new ExtensionBundleOptions
            {
                Id = ScriptConstants.DefaultExtensionBundleId,
                Version = VersionRange.Parse("[3.*, 4.0.0)"),
                DownloadPath = downloadRoot
            };
            options.ProbingPaths.Add(probingRoot);

            var manager = new ExtensionBundleManager(
                options,
                CreateAppServiceEnvironment(),
                NullLoggerFactory.Instance,
                new FunctionsHostingConfigOptions(),
                Mock.Of<IHttpClientFactory>());

            Assert.True(manager.TryLocateExtensionBundle(out string bundlePath));
            Assert.Equal(downloadedVersion, bundlePath);
            Assert.True(File.Exists(Path.Combine(downloadedVersion, ScriptConstants.ExtensionBundleLastUsedFileName)));
        }

        [Fact]
        public void TryLocateExtensionBundle_ProbingPathBundle_DoesNotCreateLastUsedMarker()
        {
            string probingRoot = Path.Combine(_homeDirectory, "probing");
            string probingVersion = CreateBundleDirectory(
                probingRoot,
                ScriptConstants.DefaultExtensionBundleId,
                "3.20.0",
                DateTime.UtcNow.AddDays(-10),
                useMarker: false);

            var options = new ExtensionBundleOptions
            {
                Id = ScriptConstants.DefaultExtensionBundleId,
                Version = VersionRange.Parse("[3.*, 4.0.0)"),
                DownloadPath = Path.Combine(_homeDirectory, "data", "Functions", ScriptConstants.ExtensionBundleDirectory, ScriptConstants.DefaultExtensionBundleId)
            };
            options.ProbingPaths.Add(Path.Combine(probingRoot, ScriptConstants.DefaultExtensionBundleId));

            var manager = new ExtensionBundleManager(
                options,
                CreateAppServiceEnvironment(),
                NullLoggerFactory.Instance,
                new FunctionsHostingConfigOptions(),
                Mock.Of<IHttpClientFactory>());

            Assert.True(manager.TryLocateExtensionBundle(out string bundlePath));
            Assert.Equal(probingVersion, bundlePath);
            Assert.False(File.Exists(Path.Combine(probingVersion, ScriptConstants.ExtensionBundleLastUsedFileName)));
        }

        private IEnvironment CreateAppServiceEnvironment(IDictionary<string, string> extraSettings = null)
        {
            var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { EnvironmentSettingNames.AzureWebsiteHomePath, _homeDirectory },
                { EnvironmentSettingNames.AzureWebsiteName, "test-site" },
                { EnvironmentSettingNames.AzureWebsiteInstanceId, "instance-1" }
            };

            if (extraSettings != null)
            {
                foreach (var kvp in extraSettings)
                {
                    settings[kvp.Key] = kvp.Value;
                }
            }

            return new TestEnvironment(settings);
        }

        private static IConfiguration CreateConfiguration(IDictionary<string, string> settings = null)
        {
            return new ConfigurationBuilder()
                .AddInMemoryCollection(settings ?? new Dictionary<string, string>())
                .Build();
        }

        private static ExtensionBundleCleanupService CreateService(IEnvironment environment, Func<DateTime> utcNowProvider, IConfiguration configuration = null)
        {
            return new ExtensionBundleCleanupService(
                environment,
                configuration ?? CreateConfiguration(),
                NullLoggerFactory.Instance,
                Options.Create(new ScriptJobHostOptions()),
                ExtensionBundleCleanupService.DefaultRetentionPeriod,
                ExtensionBundleCleanupService.DefaultCleanupInterval,
                TimeSpan.Zero,
                utcNowProvider);
        }

        private static string CreateBundleDirectory(string bundlesRoot, string bundleId, string version, DateTime lastWriteUtc, bool useMarker)
        {
            string versionDir = Path.Combine(bundlesRoot, bundleId, version);
            Directory.CreateDirectory(versionDir);

            string metadataPath = Path.Combine(versionDir, ScriptConstants.ExtensionBundleMetadataFile);
            File.WriteAllText(metadataPath, "{}");
            File.SetLastWriteTimeUtc(metadataPath, lastWriteUtc);

            if (useMarker)
            {
                string markerPath = Path.Combine(versionDir, ScriptConstants.ExtensionBundleLastUsedFileName);
                File.WriteAllText(markerPath, string.Empty);
                File.SetLastWriteTimeUtc(markerPath, lastWriteUtc);
            }

            return versionDir;
        }
    }
}
