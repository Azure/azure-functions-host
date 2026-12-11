// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.WebJobs.Script.Diagnostics.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Azure.WebJobs.Script.ExtensionBundle
{
    /// <summary>
    /// Background service that cleans up unused downloaded extension bundle folders from persistent storage.
    /// </summary>
    internal sealed class ExtensionBundleCleanupService : BackgroundService
    {
        private const int MaxDeleteAttempts = 3;
        internal static readonly TimeSpan DefaultRetentionPeriod = TimeSpan.FromDays(7);
        internal static readonly TimeSpan DefaultCleanupInterval = TimeSpan.FromDays(1);
        private static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromMilliseconds(500);

        private readonly IEnvironment _environment;
        private readonly IConfiguration _configuration;
        private readonly ILogger _logger;
        private readonly IOptions<ScriptJobHostOptions> _scriptOptions;
        private readonly TimeSpan _retentionPeriod;
        private readonly TimeSpan _cleanupInterval;
        private readonly TimeSpan _retryDelay;
        private readonly Func<DateTime> _utcNowProvider;

        public ExtensionBundleCleanupService(
            IEnvironment environment,
            IConfiguration configuration,
            ILoggerFactory loggerFactory,
            IOptions<ScriptJobHostOptions> scriptOptions)
            : this(environment, configuration, loggerFactory, scriptOptions, DefaultRetentionPeriod, DefaultCleanupInterval, DefaultRetryDelay, () => DateTime.UtcNow)
        {
        }

        internal ExtensionBundleCleanupService(
            IEnvironment environment,
            IConfiguration configuration,
            ILoggerFactory loggerFactory,
            IOptions<ScriptJobHostOptions> scriptOptions,
            TimeSpan retentionPeriod,
            TimeSpan cleanupInterval,
            TimeSpan retryDelay,
            Func<DateTime> utcNowProvider)
        {
            _environment = environment ?? throw new ArgumentNullException(nameof(environment));
            _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
            _logger = loggerFactory?.CreateLogger<ExtensionBundleCleanupService>() ?? throw new ArgumentNullException(nameof(loggerFactory));
            _scriptOptions = scriptOptions ?? throw new ArgumentNullException(nameof(scriptOptions));
            _retentionPeriod = retentionPeriod;
            _cleanupInterval = cleanupInterval;
            _retryDelay = retryDelay;
            _utcNowProvider = utcNowProvider ?? throw new ArgumentNullException(nameof(utcNowProvider));
        }

        protected override async Task ExecuteAsync(CancellationToken cancellationToken)
        {
            if (_scriptOptions.Value.IsStandbyConfiguration || IsCleanupDisabled())
            {
                return;
            }

            try
            {
                if (Utility.IsInPlaceholderSimulationMode || _environment.IsDynamicSku())
                {
                    await Task.Delay(Utility.ColdStartDelayMS, cancellationToken);
                }
                else
                {
                    await Task.Yield();
                }

                while (!cancellationToken.IsCancellationRequested)
                {
                    if (IsCleanupDisabled())
                    {
                        return;
                    }

                    try
                    {
                        await CleanupAsync(cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Unexpected error during extension bundle cleanup.");
                    }

                    if (_cleanupInterval <= TimeSpan.Zero)
                    {
                        break;
                    }

                    await Task.Delay(_cleanupInterval, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Host is shutting down.
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Unexpected error during extension bundle cleanup.");
            }
        }

        internal async Task CleanupAsync(CancellationToken cancellationToken)
        {
            if (IsCleanupDisabled())
            {
                return;
            }

            string bundlesRootPath = GetPersistentDownloadRootPath();
            if (string.IsNullOrEmpty(bundlesRootPath) || !FileUtility.DirectoryExists(bundlesRootPath))
            {
                return;
            }

            DateTime cutoffUtc = _utcNowProvider() - _retentionPeriod;

            foreach (string bundleIdDir in FileUtility.Instance.Directory.EnumerateDirectories(bundlesRootPath))
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    foreach (string versionDir in FileUtility.Instance.Directory.EnumerateDirectories(bundleIdDir))
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        if (GetLastUsedUtc(versionDir) >= cutoffUtc)
                        {
                            continue;
                        }

                        await TryDeleteVersionDirectoryAsync(versionDir, cancellationToken);
                    }

                    if (!FileUtility.Instance.Directory.EnumerateFileSystemEntries(bundleIdDir).Any())
                    {
                        await TryDeleteEmptyDirectoryAsync(bundleIdDir, cancellationToken);
                    }
                }
                catch (DirectoryNotFoundException)
                {
                    // Another instance removed the directory concurrently.
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.ErrorDeletingStaleExtensionBundle(ex, bundleIdDir);
                }
            }
        }

        private bool IsCleanupDisabled()
        {
            string value = _configuration[EnvironmentSettingNames.ExtensionBundleCleanupDisabled];
            return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase)
                || (bool.TryParse(value, out bool disabled) && disabled);
        }

        private string GetPersistentDownloadRootPath()
        {
            string homeDirectory = _environment.GetEnvironmentVariable(EnvironmentSettingNames.AzureWebsiteHomePath);
            if (string.IsNullOrEmpty(homeDirectory))
            {
                return null;
            }

            if (_environment.IsAppService() || _environment.IsAnyLinuxConsumption() || _environment.IsContainer())
            {
                return Path.Combine(homeDirectory, "data", "Functions", ScriptConstants.ExtensionBundleDirectory);
            }

            return null;
        }

        private static DateTime GetLastUsedUtc(string versionDirectory)
        {
            string markerPath = Path.Combine(versionDirectory, ScriptConstants.ExtensionBundleLastUsedFileName);
            if (FileUtility.Instance.File.Exists(markerPath))
            {
                return FileUtility.Instance.File.GetLastWriteTimeUtc(markerPath);
            }

            string metadataPath = Path.Combine(versionDirectory, ScriptConstants.ExtensionBundleMetadataFile);
            if (FileUtility.Instance.File.Exists(metadataPath))
            {
                return FileUtility.Instance.File.GetLastWriteTimeUtc(metadataPath);
            }

            return FileUtility.Instance.Directory.GetLastWriteTimeUtc(versionDirectory);
        }

        private async Task<bool> TryDeleteVersionDirectoryAsync(string versionDir, CancellationToken cancellationToken)
        {
            Exception lastException = null;

            for (int attempt = 1; attempt <= MaxDeleteAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!ExtensionBundleManager.TryAcquireBundleVersionLock(versionDir, out Stream lockStream))
                {
                    if (attempt < MaxDeleteAttempts && _retryDelay > TimeSpan.Zero)
                    {
                        await Task.Delay(_retryDelay, cancellationToken);
                    }

                    continue;
                }

                try
                {
                    DateTime lastUsedUtc;
                    using (lockStream)
                    {
                        if (!FileUtility.DirectoryExists(versionDir))
                        {
                            return false;
                        }

                        lastUsedUtc = GetLastUsedUtc(versionDir);
                        DateTime cutoffUtc = _utcNowProvider() - _retentionPeriod;
                        if (lastUsedUtc >= cutoffUtc)
                        {
                            return false;
                        }

                        FileUtility.Instance.Directory.Delete(versionDir, recursive: true);
                    }

                    TryDeleteLockFile(versionDir);
                    _logger.DeletedStaleExtensionBundle(versionDir, lastUsedUtc);
                    return true;
                }
                catch (DirectoryNotFoundException)
                {
                    return false;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    lastException = ex;
                    if (attempt < MaxDeleteAttempts && _retryDelay > TimeSpan.Zero)
                    {
                        await Task.Delay(_retryDelay, cancellationToken);
                    }
                }
            }

            if (lastException != null)
            {
                _logger.ErrorDeletingStaleExtensionBundle(lastException, versionDir);
            }

            return false;
        }

        private async Task TryDeleteEmptyDirectoryAsync(string path, CancellationToken cancellationToken)
        {
            for (int attempt = 1; attempt <= MaxDeleteAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    if (!FileUtility.DirectoryExists(path))
                    {
                        return;
                    }

                    FileUtility.Instance.Directory.Delete(path, recursive: false);
                    return;
                }
                catch (DirectoryNotFoundException)
                {
                    return;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    if (attempt < MaxDeleteAttempts && _retryDelay > TimeSpan.Zero)
                    {
                        await Task.Delay(_retryDelay, cancellationToken);
                    }
                }
            }
        }

        private static void TryDeleteLockFile(string versionDir)
        {
            string lockPath = ExtensionBundleManager.GetBundleVersionLockPath(versionDir);
            if (string.IsNullOrEmpty(lockPath))
            {
                return;
            }

            try
            {
                if (FileUtility.FileExists(lockPath))
                {
                    FileUtility.Instance.File.Delete(lockPath);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // Another instance may have just opened the lock file.
            }
        }
    }
}
