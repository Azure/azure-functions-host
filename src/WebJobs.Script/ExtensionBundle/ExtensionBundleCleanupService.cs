// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.WebJobs.Script.Diagnostics.Extensions;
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
        private static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromMilliseconds(500);

        private readonly IEnvironment _environment;
        private readonly ILogger _logger;
        private readonly IOptions<ScriptJobHostOptions> _scriptOptions;
        private readonly TimeSpan _retentionPeriod;
        private readonly TimeSpan _retryDelay;
        private readonly Func<DateTime> _utcNowProvider;

        public ExtensionBundleCleanupService(
            IEnvironment environment,
            ILoggerFactory loggerFactory,
            IOptions<ScriptJobHostOptions> scriptOptions)
            : this(environment, loggerFactory, scriptOptions, DefaultRetentionPeriod, DefaultRetryDelay, () => DateTime.UtcNow)
        {
        }

        internal ExtensionBundleCleanupService(
            IEnvironment environment,
            ILoggerFactory loggerFactory,
            IOptions<ScriptJobHostOptions> scriptOptions,
            TimeSpan retentionPeriod,
            TimeSpan retryDelay,
            Func<DateTime> utcNowProvider)
        {
            _environment = environment ?? throw new ArgumentNullException(nameof(environment));
            _logger = loggerFactory?.CreateLogger<ExtensionBundleCleanupService>() ?? throw new ArgumentNullException(nameof(loggerFactory));
            _scriptOptions = scriptOptions ?? throw new ArgumentNullException(nameof(scriptOptions));
            _retentionPeriod = retentionPeriod;
            _retryDelay = retryDelay;
            _utcNowProvider = utcNowProvider ?? throw new ArgumentNullException(nameof(utcNowProvider));
        }

        protected override async Task ExecuteAsync(CancellationToken cancellationToken)
        {
            if (_scriptOptions.Value.IsStandbyConfiguration || _environment.IsExtensionBundleCleanupDisabled())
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

                await CleanupAsync(cancellationToken);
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
            if (_environment.IsExtensionBundleCleanupDisabled())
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

                        DateTime lastUsedUtc = GetLastUsedUtc(versionDir);
                        if (lastUsedUtc >= cutoffUtc)
                        {
                            continue;
                        }

                        // Re-check before deleting in case another instance just started using this version.
                        lastUsedUtc = GetLastUsedUtc(versionDir);
                        if (lastUsedUtc >= cutoffUtc)
                        {
                            continue;
                        }

                        if (await TryDeleteDirectoryAsync(versionDir, recursive: true, logFailure: true, cancellationToken))
                        {
                            _logger.DeletedStaleExtensionBundle(versionDir, lastUsedUtc);
                        }
                    }

                    if (!FileUtility.Instance.Directory.EnumerateFileSystemEntries(bundleIdDir).Any())
                    {
                        await TryDeleteDirectoryAsync(bundleIdDir, recursive: false, logFailure: false, cancellationToken);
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

        private async Task<bool> TryDeleteDirectoryAsync(string path, bool recursive, bool logFailure, CancellationToken cancellationToken)
        {
            Exception lastException = null;

            for (int attempt = 1; attempt <= MaxDeleteAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    if (!FileUtility.DirectoryExists(path))
                    {
                        return false;
                    }

                    FileUtility.Instance.Directory.Delete(path, recursive);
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

            if (logFailure && lastException != null)
            {
                _logger.ErrorDeletingStaleExtensionBundle(lastException, path);
            }

            return false;
        }
    }
}
