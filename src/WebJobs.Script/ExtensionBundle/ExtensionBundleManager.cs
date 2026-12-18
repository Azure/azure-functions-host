// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.WebJobs.Script.Config;
using Microsoft.Azure.WebJobs.Script.Configuration;
using Microsoft.Azure.WebJobs.Script.Diagnostics;
using Microsoft.Azure.WebJobs.Script.Diagnostics.Extensions;
using Microsoft.Azure.WebJobs.Script.Models;
using Microsoft.Azure.WebJobs.Script.Properties;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using NuGet.Versioning;

namespace Microsoft.Azure.WebJobs.Script.ExtensionBundle
{
    public class ExtensionBundleManager : IExtensionBundleManager
    {
        private const string ExtensionBundleClientName = nameof(ExtensionBundleManager);
        private const int StagingPublishAttempts = 5;
        private static readonly TimeSpan StaleStagingDirectoryAge = TimeSpan.FromHours(1);
        private readonly IEnvironment _environment;
        private readonly ExtensionBundleOptions _options;
        private readonly FunctionsHostingConfigOptions _configOption;
        private readonly ILogger _logger;
        private readonly string _cdnUri;
        private readonly string _platformReleaseChannel;
        private readonly IHttpClientFactory _httpClientFactory;
        private string _extensionBundleVersion;
        private bool _repairSkippedLogged;

        public ExtensionBundleManager(ExtensionBundleOptions options, IEnvironment environment, ILoggerFactory loggerFactory, FunctionsHostingConfigOptions configOption, IHttpClientFactory httpClientFactory)
        {
            _environment = environment ?? throw new ArgumentNullException(nameof(environment));
            _logger = loggerFactory.CreateLogger<ExtensionBundleManager>() ?? throw new ArgumentNullException(nameof(loggerFactory));
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _configOption = configOption ?? throw new ArgumentNullException(nameof(configOption));
            _cdnUri = _environment.GetEnvironmentVariable(EnvironmentSettingNames.ExtensionBundleSourceUri) ?? ScriptConstants.ExtensionBundleDefaultSourceUri;
            _platformReleaseChannel = _environment.GetEnvironmentVariable(EnvironmentSettingNames.AntaresPlatformReleaseChannel) ?? ScriptConstants.LatestPlatformChannelNameUpper;
            _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        }

        private enum InstallStage
        {
            Download,
            StagingExtraction,
            Repair,
        }

        /// <summary>
        /// Gets or sets the total time allowed to verify an existing unmarked bundle, covering the download and the repair.
        /// When it expires, the existing bundle is used as-is so that startup is never blocked by a slow download or file system.
        /// </summary>
        internal TimeSpan UnverifiedBundleVerificationTimeout { get; set; } = TimeSpan.FromMinutes(1);

        internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

        /// <summary>
        /// Gets or sets how long a failed verification of an unmarked bundle suppresses further attempts.
        /// Transient CDN or file system failures are retried after this interval instead of on every start or never again.
        /// </summary>
        internal TimeSpan VerificationRetryInterval { get; set; } = TimeSpan.FromHours(24);

        public async Task<ExtensionBundleDetails> GetExtensionBundleDetails()
        {
            if (IsExtensionBundleConfigured())
            {
                if (_extensionBundleVersion == null && TryLocateExtensionBundle(out string path))
                {
                    _extensionBundleVersion = Path.GetFileName(path);
                }

                _extensionBundleVersion = _extensionBundleVersion ?? await GetLatestMatchingBundleVersionAsync();

                return new ExtensionBundleDetails()
                {
                    Id = _options.Id,
                    Version = _extensionBundleVersion
                };
            }

            return null;
        }

        public bool IsExtensionBundleConfigured()
        {
            return !string.IsNullOrEmpty(_options.Id) && !string.IsNullOrEmpty(_options.Version?.OriginalString);
        }

        public bool IsLegacyExtensionBundle()
        {
            return IsExtensionBundleConfigured()
                && _options.Id == ScriptConstants.DefaultExtensionBundleId
                && (_options.Version.MaxVersion <= ScriptConstants.ExtensionBundleVersionTwo && !_options.Version.IsMaxInclusive);
        }

        /// <summary>
        /// Attempts to locate the extension bundle inside the probing paths and download paths. If the extension bundle is not found then it will download the extension bundle.
        /// </summary>
        /// <returns>Path of the extension bundle.</returns>
        public async Task<string> GetExtensionBundlePath()
        {
            var client = _httpClientFactory.CreateClient(ExtensionBundleClientName);
            return await GetBundle(client);
        }

        /// <summary>
        /// Attempts to locate the extension bundle inside the probing paths and download paths. If the extension bundle is not found then it will download the extension bundle.
        /// </summary>
        /// <param name="httpClient">HttpClient used to download the extension bundle.</param>
        /// <returns>Path of the extension bundle.</returns>
        public async Task<string> GetExtensionBundlePath(HttpClient httpClient)
        {
            return await GetBundle(httpClient);
        }

        private async Task<string> GetBundle(HttpClient httpClient)
        {
            bool bundleFound = TryLocateExtensionBundle(out string bundlePath, out bool shouldAttemptVerification);

            if (_environment.IsAppService()
                || _environment.IsCoreTools()
                || _environment.IsAnyLinuxConsumption()
                || _environment.IsContainer())
            {
                if (!bundleFound || _options.EnsureLatest)
                {
                    string latestBundleVersion = await GetLatestMatchingBundleVersionAsync(httpClient);
                    if (string.IsNullOrEmpty(latestBundleVersion))
                    {
                        return null;
                    }

                    _extensionBundleVersion = latestBundleVersion;
                    bundlePath = await DownloadExtensionBundleAsync(latestBundleVersion, httpClient);
                }
                else if (shouldAttemptVerification)
                {
                    // Verify the same version that was found locally, so repairing never changes the bundle version in use.
                    bundlePath = await VerifyExtensionBundleAsync(bundlePath, Path.GetFileName(bundlePath), httpClient);
                }
            }

            return bundlePath;
        }

        internal bool TryLocateExtensionBundle(out string bundlePath)
        {
            return TryLocateExtensionBundle(out bundlePath, out _);
        }

        private bool TryLocateExtensionBundle(out string bundlePath, out bool shouldAttemptVerification)
        {
            bundlePath = null;
            shouldAttemptVerification = false;
            string bundleMetatdataFile = null;
            var paths = new List<string>(_options.ProbingPaths)
                {
                    _options.DownloadPath
                };

            for (int i = 0; i < paths.Count; i++)
            {
                var path = paths[i];
                _logger.LocateExtensionBundle(_options.Id, path);
                if (FileUtility.DirectoryExists(path))
                {
                    var bundleDirectories = FileUtility.EnumerateDirectories(path);
                    string version = FindBestVersionMatch(_options.Version, bundleDirectories, _options.Id, _configOption);

                    if (!string.IsNullOrEmpty(version))
                    {
                        bundlePath = Path.Combine(path, version);
                        bundleMetatdataFile = Path.Combine(bundlePath, ScriptConstants.ExtensionBundleMetadataFile);
                        if (!string.IsNullOrEmpty(bundleMetatdataFile) && FileUtility.FileExists(bundleMetatdataFile))
                        {
                            // Only the download path is written by the host, so only bundles there carry an install completion marker.
                            bool isDownloadPath = i == paths.Count - 1;
                            shouldAttemptVerification = isDownloadPath && !IsBundleUsable(bundlePath);
                            _logger.ExtensionBundleFound(bundlePath);
                            break;
                        }
                        else
                        {
                            bundlePath = null;
                        }
                    }
                }
            }
            return bundlePath != null;
        }

        private static bool IsBundleInstallationComplete(string bundlePath)
        {
            return FileUtility.FileExists(Path.Combine(bundlePath, ScriptConstants.ExtensionBundleMetadataFile))
                && FileUtility.FileExists(Path.Combine(bundlePath, ScriptConstants.ExtensionBundleInstallCompleteMarkerFile));
        }

        /// <summary>
        /// Gets a value indicating whether a downloaded bundle can be used without verifying it against a fresh download.
        /// A bundle whose verification recently failed (for example, because the CDN is unreachable) is used as-is,
        /// matching the behavior of earlier hosts, and verification is retried only after <see cref="VerificationRetryInterval"/>.
        /// </summary>
        private bool IsBundleUsable(string bundlePath)
        {
            if (!FileUtility.FileExists(Path.Combine(bundlePath, ScriptConstants.ExtensionBundleMetadataFile)))
            {
                return false;
            }

            if (IsBundleInstallationComplete(bundlePath))
            {
                return true;
            }

            if (_options.DisableRepair || _configOption.ExtensionBundleRepairDisabled)
            {
                if (!_repairSkippedLogged)
                {
                    _repairSkippedLogged = true;
                    _logger.ExtensionBundleRepairSkipped(bundlePath);
                }

                return true;
            }

            string attemptedMarker = Path.Combine(bundlePath, ScriptConstants.ExtensionBundleVerificationAttemptedMarkerFile);
            return FileUtility.FileExists(attemptedMarker)
                && DateTime.UtcNow - FileUtility.Instance.File.GetLastWriteTimeUtc(attemptedMarker) < VerificationRetryInterval;
        }

        private async Task<string> DownloadExtensionBundleAsync(string version, HttpClient httpClient)
        {
            string bundlePath = Path.Combine(_options.DownloadPath, version);
            if (IsBundleUsable(bundlePath))
            {
                _logger.LogInformation($"Skipping bundle download since it already exists at path {bundlePath}");
                return bundlePath;
            }

            if (FileUtility.FileExists(Path.Combine(bundlePath, ScriptConstants.ExtensionBundleMetadataFile)))
            {
                return await VerifyExtensionBundleAsync(bundlePath, version, httpClient);
            }

            await DownloadAndInstallExtensionBundleAsync(bundlePath, version, httpClient, new InstallStageTimings(TimeProvider), CancellationToken.None);
            return IsBundleInstallationComplete(bundlePath) ? bundlePath : null;
        }

        /// <summary>
        /// Verifies an existing bundle that has no install completion marker against a fresh download, restoring missing or incomplete files.
        /// Such a bundle was either installed by an earlier host version or only partially extracted. Earlier hosts used it as-is,
        /// so any failure, including exceeding <see cref="UnverifiedBundleVerificationTimeout"/>, falls back to the existing bundle.
        /// </summary>
        private async Task<string> VerifyExtensionBundleAsync(string bundlePath, string version, HttpClient httpClient)
        {
            _logger.ExtensionBundleInstallIncomplete(bundlePath);

            var timings = new InstallStageTimings(TimeProvider);
            using var verificationTimeout = new CancellationTokenSource(UnverifiedBundleVerificationTimeout, TimeProvider);
            try
            {
                await DownloadAndInstallExtensionBundleAsync(bundlePath, version, httpClient, timings, verificationTimeout.Token);
                if (IsBundleInstallationComplete(bundlePath))
                {
                    _logger.ExtensionBundleVerificationCompleted(bundlePath, timings.TotalMilliseconds, timings.ToString());
                    return bundlePath;
                }

                _logger.ExtensionBundleRepairFailed(bundlePath, timings.TotalMilliseconds, timings.FailedStage, timings.ToString());
            }
            catch (Exception ex)
            {
                _logger.ExtensionBundleRepairFailed(bundlePath, timings.TotalMilliseconds, timings.FailedStage, timings.ToString(), ex);
            }

            WriteVerificationAttemptedMarker(bundlePath);
            return bundlePath;
        }

        private async Task DownloadAndInstallExtensionBundleAsync(string bundlePath, string version, HttpClient httpClient, InstallStageTimings timings, CancellationToken cancellationToken)
        {
            string zipDirectoryPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            string zipFilePath = Path.Combine(zipDirectoryPath, $"{_options.Id}.{version}.zip");

            try
            {
                // construct a string based on os type
                string bundleFlavor = GetBundleFlavorForCurrentEnvironment();
                var zipUri = new Uri($"{_cdnUri}/{ScriptConstants.ExtensionBundleDirectory}/{_options.Id}/{version}/{_options.Id}.{version}_{bundleFlavor}.zip");

                FileUtility.EnsureDirectoryExists(zipDirectoryPath);
                timings.Start(InstallStage.Download);
                if (await TryDownloadZipFileAsync(zipUri, zipFilePath, httpClient, cancellationToken))
                {
                    timings.Complete();
                    await InstallExtensionBundleAsync(zipFilePath, bundlePath, timings, cancellationToken);
                }
            }
            finally
            {
                TryDeleteDirectory(zipDirectoryPath);
            }
        }

        private void WriteVerificationAttemptedMarker(string bundlePath)
        {
            try
            {
                FileUtility.Instance.File.WriteAllText(Path.Combine(bundlePath, ScriptConstants.ExtensionBundleVerificationAttemptedMarkerFile), DateTime.UtcNow.ToString("O"));
            }
            catch (Exception ex)
            {
                _logger.ExtensionBundleFileOperationFailed(bundlePath, ex);
            }
        }

        /// <summary>
        /// Extracts a new bundle into a staging directory next to the final bundle directory and then publishes it with a
        /// single directory rename, so other instances sharing the file system never observe a partially extracted bundle.
        /// An existing bundle directory, or one whose rename keeps failing, is repaired in place from the zip instead.
        /// The install completion marker is always written last.
        /// </summary>
        private async Task InstallExtensionBundleAsync(string zipFilePath, string bundlePath, InstallStageTimings timings, CancellationToken cancellationToken)
        {
            FileUtility.EnsureDirectoryExists(_options.DownloadPath);
            CleanupStaleStagingDirectories();
            if (FileUtility.DirectoryExists(bundlePath))
            {
                RepairExtensionBundle(zipFilePath, bundlePath, timings, cancellationToken);
                return;
            }

            // The staging directory name is not a valid version, so it is never selected as a bundle by this or earlier hosts.
            string stagingPath = Path.Combine(_options.DownloadPath, ScriptConstants.ExtensionBundleStagingDirectoryPrefix + Guid.NewGuid().ToString("N"));
            try
            {
                timings.Start(InstallStage.StagingExtraction);
                _logger.ExtractingBundleZip(bundlePath);
                ZipFile.ExtractToDirectory(zipFilePath, stagingPath);
                _logger.ZipExtractionComplete();

                WriteInstallCompleteMarker(stagingPath);

                bool published = await TryPublishStagingDirectoryAsync(stagingPath, bundlePath, cancellationToken);
                timings.Complete();
                if (published)
                {
                    return;
                }

                if (IsBundleInstallationComplete(bundlePath))
                {
                    _logger.ExtensionBundleInstalledByAnotherInstance(bundlePath);
                    return;
                }

                RepairExtensionBundle(zipFilePath, bundlePath, timings, cancellationToken);
            }
            finally
            {
                TryDeleteDirectory(stagingPath);
            }
        }

        private async Task<bool> TryPublishStagingDirectoryAsync(string stagingPath, string bundlePath, CancellationToken cancellationToken)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    FileUtility.Instance.Directory.Move(stagingPath, bundlePath);
                    return true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (FileUtility.DirectoryExists(bundlePath))
                    {
                        // Another instance published the bundle directory first.
                        return false;
                    }

                    if (attempt == StagingPublishAttempts)
                    {
                        // The caller falls back to copying the staged files into the bundle directory.
                        _logger.ExtensionBundleFileOperationFailed(stagingPath, ex);
                        return false;
                    }

                    // On Windows, a handle opened on a newly extracted file (for example by an antivirus scan) briefly fails the rename.
                    await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), cancellationToken);
                }
            }
        }

        /// <summary>
        /// Restores missing or incomplete files directly from the zip, so an intact bundle is verified without extracting it.
        /// Existing files are never deleted because other instances may be loading assemblies from them.
        /// Earlier hosts use a bundle as soon as bundle.json exists, so bundle.json is restored after every other file and
        /// the install completion marker is written last.
        /// </summary>
        private void RepairExtensionBundle(string zipFilePath, string bundlePath, InstallStageTimings timings, CancellationToken cancellationToken)
        {
            timings.Start(InstallStage.Repair);
            int restoredFileCount = 0;
            string bundleRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(bundlePath)) + Path.DirectorySeparatorChar;
            string metadataPath = bundleRoot + ScriptConstants.ExtensionBundleMetadataFile;
            string installCompleteMarkerPath = bundleRoot + ScriptConstants.ExtensionBundleInstallCompleteMarkerFile;
            string verificationAttemptedMarkerPath = bundleRoot + ScriptConstants.ExtensionBundleVerificationAttemptedMarkerFile;
            using ZipArchive archive = ZipFile.OpenRead(zipFilePath);
            (ZipArchiveEntry Entry, string DestinationPath)? metadata = null;
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Directory entries have no name.
                if (string.IsNullOrEmpty(entry.Name))
                {
                    continue;
                }

                string destinationPath = GetBundleDestinationPath(bundleRoot, entry.FullName);
                if (string.Equals(destinationPath, installCompleteMarkerPath, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(destinationPath, verificationAttemptedMarkerPath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (string.Equals(destinationPath, metadataPath, StringComparison.OrdinalIgnoreCase))
                {
                    metadata = (entry, destinationPath);
                    continue;
                }

                if (TryRestoreFile(entry, destinationPath))
                {
                    restoredFileCount++;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (metadata is var (metadataEntry, metadataDestinationPath) && TryRestoreFile(metadataEntry, metadataDestinationPath))
            {
                restoredFileCount++;
            }

            WriteInstallCompleteMarker(bundlePath);
            long repairMilliseconds = timings.Complete();

            _logger.ExtensionBundleRepaired(bundlePath, restoredFileCount, repairMilliseconds);
        }

        /// <summary>
        /// Resolves a zip entry to its destination under <paramref name="bundleRoot"/>. The comparison is ordinal because a
        /// path that stays under the bundle keeps the exact root prefix on every OS, while a case-insensitive match could accept
        /// a sibling directory on a case-sensitive file system.
        /// </summary>
        private static string GetBundleDestinationPath(string bundleRoot, string entryName)
        {
            string destinationPath = Path.GetFullPath(Path.Combine(bundleRoot, entryName));
            if (!destinationPath.StartsWith(bundleRoot, StringComparison.Ordinal))
            {
                throw new IOException($"Zip entry '{entryName}' is outside the bundle directory.");
            }

            return destinationPath;
        }

        private bool TryRestoreFile(ZipArchiveEntry entry, string destinationPath)
        {
            // An interrupted extraction leaves files missing or truncated, so a matching length means the file is intact.
            var destinationFile = FileUtility.FileInfoFromFileName(destinationPath);
            if (destinationFile.Exists && destinationFile.Length == entry.Length)
            {
                return false;
            }

            FileUtility.EnsureDirectoryExists(destinationFile.DirectoryName);
            ReplaceFileAtomically(entry, destinationFile.FullName);
            return true;
        }

        /// <summary>
        /// Extracts the entry next to its destination and then renames it over the destination, so a concurrent repair or an
        /// interrupted extraction never leaves a partially written file at a path that readers trust once the bundle is marked complete.
        /// </summary>
        private void ReplaceFileAtomically(ZipArchiveEntry entry, string destinationFile)
        {
            // The temporary name does not end with the original extension, so it is never picked up as an assembly or metadata file.
            string temporaryFile = Path.Combine(Path.GetDirectoryName(destinationFile), $".{Path.GetFileName(destinationFile)}.{Guid.NewGuid():N}.repair");
            try
            {
                entry.ExtractToFile(temporaryFile);

                // System.IO.Abstractions 2.x has no overwriting move.
                File.Move(temporaryFile, destinationFile, overwrite: true);
            }
            finally
            {
                try
                {
                    FileUtility.Instance.File.Delete(temporaryFile);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.ExtensionBundleFileOperationFailed(temporaryFile, ex);
                }
            }
        }

        /// <summary>
        /// Writes the install completion marker. Only its existence is checked; the content is for diagnostics, and the
        /// bundle id and version are not included because they are already the marker's parent directory names.
        /// The marker is written to a per-instance temporary file and then moved into place, so it appears only once complete
        /// and instances repairing the same directory concurrently do not fail on each other's open marker.
        /// </summary>
        private void WriteInstallCompleteMarker(string directoryPath)
        {
            string markerPath = Path.Combine(directoryPath, ScriptConstants.ExtensionBundleInstallCompleteMarkerFile);
            string temporaryPath = $"{markerPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (Stream stream = FileUtility.Instance.File.Create(temporaryPath))
                using (var writer = new System.Text.Json.Utf8JsonWriter(stream))
                {
                    writer.WriteStartObject();
                    writer.WriteString("hostVersion", ScriptHost.Version);
                    writer.WriteString("installedAtUtc", DateTime.UtcNow);
                    writer.WriteEndObject();
                }

                try
                {
                    FileUtility.Instance.File.Move(temporaryPath, markerPath);
                }
                catch (IOException) when (FileUtility.FileExists(markerPath))
                {
                    // Another instance published its marker first.
                }
            }
            finally
            {
                try
                {
                    FileUtility.Instance.File.Delete(temporaryPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.ExtensionBundleFileOperationFailed(temporaryPath, ex);
                }
            }
        }

        private void CleanupStaleStagingDirectories()
        {
            // Staging directories left behind by an instance that stopped mid-install. The age threshold avoids
            // deleting a directory that another instance is still extracting into.
            try
            {
                DateTime threshold = DateTime.UtcNow - StaleStagingDirectoryAge;
                foreach (string directory in FileUtility.Instance.Directory.EnumerateDirectories(_options.DownloadPath, ScriptConstants.ExtensionBundleStagingDirectoryPrefix + "*"))
                {
                    // Only directories named by InstallExtensionBundleAsync are removed, so a similarly named directory in a configured download path is kept.
                    string suffix = Path.GetFileName(directory).Substring(ScriptConstants.ExtensionBundleStagingDirectoryPrefix.Length);
                    if (Guid.TryParseExact(suffix, "N", out _)
                        && FileUtility.Instance.Directory.GetLastWriteTimeUtc(directory) < threshold)
                    {
                        TryDeleteDirectory(directory);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.ExtensionBundleFileOperationFailed(_options.DownloadPath, ex);
            }
        }

        private void TryDeleteDirectory(string path)
        {
            try
            {
                if (FileUtility.DirectoryExists(path))
                {
                    FileUtility.Instance.Directory.Delete(path, recursive: true);
                }
            }
            catch (Exception ex)
            {
                _logger.ExtensionBundleFileOperationFailed(path, ex);
            }
        }

        private string GetBundleFlavorForCurrentEnvironment()
        {
            if (_environment.IsWindowsAzureManagedHosting())
            {
                return ScriptConstants.ExtensionBundleForAppServiceWindows;
            }

            if (_environment.IsLinuxAzureManagedHosting())
            {
                return ScriptConstants.ExtensionBundleForAppServiceLinux;
            }

            return ScriptConstants.ExtensionBundleForNonAppServiceEnvironment;
        }

        private async Task<bool> TryDownloadZipFileAsync(Uri zipUri, string filePath, HttpClient httpClient, CancellationToken cancellationToken = default)
        {
            string azureRef = string.Empty;
            try
            {
                _logger.DownloadingZip(zipUri, filePath);

                using var response = await httpClient.GetAsync(zipUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

                // Log AzureRef header if present (debug level to avoid noise in normal operations)
                response.TryGetAzureRef(out azureRef);

                response.EnsureSuccessStatusCode();

                using var fileStream = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 4096, useAsync: true);
                await response.Content.CopyToAsync(fileStream, cancellationToken);
                await fileStream.FlushAsync(cancellationToken);

                _logger.DownloadComplete(zipUri, filePath);

                return true;
            }
            catch (HttpRequestException ex)
            {
                var statusCode = ex.StatusCode;
                _logger.ErrorDownloadingExtensionBundleZipHttpRequest(
                    ex,
                    zipUri,
                    statusCode,
                    ex.HttpRequestError,
                    filePath,
                    GetDiskUsageSafe(filePath),
                    azureRef);
                return false;
            }
            catch (IOException ex)
            {
                _logger.ErrorDownloadingExtensionBundleZipIO(
                    ex,
                    zipUri,
                    filePath,
                    GetDiskUsageSafe(filePath),
                    azureRef);
                return false;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The caller's verification time limit expired; it reports the failure and falls back to the existing bundle.
                throw;
            }
            catch (Exception ex)
            {
                // Non-HttpRequestException path: log as unexpected without HTTP-specific fields.
                _logger.ErrorDownloadingExtensionBundleZipUnexpected(
                    ex,
                    zipUri,
                    filePath,
                    GetDiskUsageSafe(filePath),
                    azureRef);

                return false;
            }
        }

        private string GetDiskUsageSafe(string path)
        {
            try
            {
                var root = Path.GetPathRoot(path);
                if (string.IsNullOrEmpty(root))
                {
                    return "error=RootPathNotFound";
                }

                var di = new DriveInfo(root);
                const double BytesPerMB = 1024d * 1024d;
                double freeMb = di.AvailableFreeSpace / BytesPerMB;
                double totalMb = di.TotalSize / BytesPerMB;
                return $"free={freeMb:F2}MB total={totalMb:F2}MB";
            }
            catch (Exception ex)
            {
                return FormatDiskError(ex);
            }
        }

        private static string FormatDiskError(Exception ex)
        {
            var msg = ex.Message?.Replace(Environment.NewLine, " ").Trim();
            if (!string.IsNullOrEmpty(msg) && msg.Length > 200)
            {
                msg = msg.Substring(0, 200) + "...";
            }
            return $"error={ex.GetType().Name}: {msg}";
        }

        private async Task<string> GetLatestMatchingBundleVersionAsync()
        {
            var client = _httpClientFactory.CreateClient(ExtensionBundleClientName);
            return await GetLatestMatchingBundleVersionAsync(client);
        }

        private async Task<string> GetLatestMatchingBundleVersionAsync(HttpClient httpClient)
        {
            var uri = new Uri($"{_cdnUri}/{ScriptConstants.ExtensionBundleDirectory}/{_options.Id}/{ScriptConstants.ExtensionBundleVersionIndexFile}");
            _logger.FetchingVersionInfo(_options.Id, uri);

            var response = await httpClient.GetAsync(uri);
            if (!response.IsSuccessStatusCode)
            {
                _logger.ErrorFetchingVersionInfo(_options.Id);
                return null;
            }

            var content = await response.Content.ReadAsStringAsync();
            var bundleVersions = JsonConvert.DeserializeObject<IEnumerable<string>>(content);

            var matchingBundleVersion = FindBestVersionMatch(_options.Version, bundleVersions, _options.Id, _configOption);

            if (string.IsNullOrEmpty(matchingBundleVersion))
            {
                _logger.MatchingBundleNotFound(_options.Version.OriginalString);
            }

            return matchingBundleVersion;
        }

        internal string FindBestVersionMatch(VersionRange versionRange, IEnumerable<string> versions, string bundleId, FunctionsHostingConfigOptions configOption)
        {
            var bundleVersions = versions.Select(p =>
            {
                var dirName = Path.GetFileName(p);
                NuGetVersion.TryParse(dirName, out NuGetVersion version);
                if (version != null)
                {
                    version = versionRange.Satisfies(version) ? version : null;
                }
                return version;
            }).Where(v => v != null).OrderByDescending(version => version.Version).ToList();

            var matchingVersion = ResolvePlatformReleaseChannelVersion(bundleVersions);

            if (bundleId != ScriptConstants.DefaultExtensionBundleId)
            {
                return matchingVersion?.ToString();
            }

            // Check to see if there is a max bundle version set via hosting configuration, if yes then use that instead of the one
            // available on VM or local machine. Only use MaximumBundleV3Version or MaximumBundleV4Version if the version configured
            // by the customer resolved to version higher than the version set via hosting config.
            if (!string.IsNullOrEmpty(configOption.MaximumBundleV3Version)
                && matchingVersion?.Major == ScriptConstants.ExtensionBundleV3MajorVersion)
            {
                var maximumBundleV3Version = NuGetVersion.Parse(configOption.MaximumBundleV3Version);
                matchingVersion = matchingVersion > maximumBundleV3Version ? maximumBundleV3Version : matchingVersion;
                return matchingVersion?.ToString();
            }

            if (!string.IsNullOrEmpty(configOption.MaximumBundleV4Version)
                && matchingVersion?.Major == ScriptConstants.ExtensionBundleV4MajorVersion)
            {
                var maximumBundleV4Version = NuGetVersion.Parse(configOption.MaximumBundleV4Version);
                matchingVersion = matchingVersion > maximumBundleV4Version
                                ? maximumBundleV4Version
                                : matchingVersion;
            }

            return matchingVersion?.ToString();
        }

        private NuGetVersion ResolvePlatformReleaseChannelVersion(IList<NuGetVersion> orderedByDescBundles) => _platformReleaseChannel.ToUpper() switch
        {
            ScriptConstants.StandardPlatformChannelNameUpper or ScriptConstants.ExtendedPlatformChannelNameUpper => GetStandardOrExtendedBundleVersion(orderedByDescBundles),
            ScriptConstants.LatestPlatformChannelNameUpper or "" => GetLatestBundleVersion(orderedByDescBundles),
            _ => HandleUnknownPlatformReleaseChannelName(orderedByDescBundles)
        };

        // Standard: Resolves to the version prior to the latest(n-1), if that version is available.
        // Extended: Resolves to the version two releases prior to the latest(n-2), if that version is available.
        // However, Functions and Rapid Update should treat Standard and Extended the same, resolving to n-1.
        private NuGetVersion GetStandardOrExtendedBundleVersion(IList<NuGetVersion> orderedByDescBundlesList)
        {
            var latest = orderedByDescBundlesList.FirstOrDefault();

            if (orderedByDescBundlesList.Count > 1)
            {
                var previous = orderedByDescBundlesList[1];
                _logger.LogInformation("Applying platform release channel configuration {platformReleaseChannelName}. Previous bundle version {previous} will be used instead of latest version {latest}.", _platformReleaseChannel, previous, latest);

                // These channels should resolve to the version prior to latest. This list is in descending order, which makes latest [0], and prior-to-latest [1].
                return previous;
            }

            // keep the latest version, log a notice
            _logger.LogWarning("Unable to apply platform release channel configuration {platformReleaseChannelName}. Only one matching bundle version is available. {latestBundleVersion} will be used", _platformReleaseChannel, latest);
            return latest;
        }

        private NuGetVersion GetLatestBundleVersion(IList<NuGetVersion> orderedByDescBundlesList)
        {
            var latest = orderedByDescBundlesList.FirstOrDefault();
            if (string.Equals(_platformReleaseChannel.ToUpper(), ScriptConstants.LatestPlatformChannelNameUpper))
            {
                _logger.LogInformation("Applying platform release channel configuration {platformReleaseChannelName}. Bundle version {latest} will be used", _platformReleaseChannel, latest);
            }
            return latest;
        }

        private NuGetVersion HandleUnknownPlatformReleaseChannelName(IList<NuGetVersion> orderedByDescBundlesList)
        {
            var latest = GetLatestBundleVersion(orderedByDescBundlesList);
            _logger.LogWarning("Unknown platform release channel name {platformReleaseChannelName}. The latest bundle version, {latestBundleVersion}, will be used.", _platformReleaseChannel, latest);
            return latest;
        }

        public async Task<string> GetExtensionBundleBinPathAsync()
        {
            string bundlePath = await GetExtensionBundlePath();

            if (string.IsNullOrEmpty(bundlePath))
            {
                return null;
            }

            string binPath = string.Empty;

            if (_environment.IsWindowsAzureManagedHosting())
            {
                if (Environment.Is64BitProcess)
                {
                    //bin_v3/win-x64
                    binPath = Path.Combine(bundlePath, ScriptConstants.ExtensionBundleV3BinDirectoryName, ScriptConstants.Windows64BitRID);
                }
                else
                {
                    //bin_v3/win-x86
                    binPath = Path.Combine(bundlePath, ScriptConstants.ExtensionBundleV3BinDirectoryName, ScriptConstants.Windows32BitRID);
                }
            }

            if (_environment.IsLinuxAzureManagedHosting())
            {
                // linux only has 64 bit version of process - bin_v3/linux-x64
                binPath = Path.Combine(bundlePath, ScriptConstants.ExtensionBundleV3BinDirectoryName, ScriptConstants.Linux64BitRID);
            }

            // Check if RR direcory exist if not fallback to non RR binaries
            binPath = FileUtility.DirectoryExists(binPath) ? binPath : Path.Combine(bundlePath, "bin");

            // if no bin directory is present something is wrong
            return FileUtility.DirectoryExists(binPath) ? binPath : null;
        }

        public string GetOutdatedBundleVersion()
        {
            // If the extension bundle version is not set or if the extension bundle is not the default one,
            // return empty string
            if (string.IsNullOrEmpty(_extensionBundleVersion) ||
                !string.Equals(_options?.Id, ScriptConstants.DefaultExtensionBundleId, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            // Extract the major version number from the version string
            int dotIndex = _extensionBundleVersion.IndexOf('.');
            if (dotIndex <= 0 || !int.TryParse(_extensionBundleVersion.AsSpan(0, dotIndex), out var majorVersion) || majorVersion == 0)
            {
                return null;
            }

            int latestMajorVersion = ScriptConstants.ExtensionBundleV4MajorVersion;

            // Return the version if it's outdated
            if (majorVersion < latestMajorVersion)
            {
                return _extensionBundleVersion;
            }

            return null;
        }

        /// <summary>
        /// Records how long each install stage ran, so a slow or failed bundle verification shows where startup time went.
        /// Stages that never started are left out instead of being reported as 0 ms.
        /// </summary>
        private sealed class InstallStageTimings(TimeProvider timeProvider)
        {
            private readonly long _startTimestamp = timeProvider.GetTimestamp();
            private readonly List<string> _completedStages = [];
            private InstallStage? _currentStage;
            private long _currentStageStartTimestamp;

            public long TotalMilliseconds => ElapsedMilliseconds(_startTimestamp);

            /// <summary>
            /// Gets the stage that was running when the install stopped, or "None" if every started stage completed.
            /// </summary>
            public string FailedStage => _currentStage?.ToString() ?? "None";

            public void Start(InstallStage stage)
            {
                _currentStage = stage;
                _currentStageStartTimestamp = timeProvider.GetTimestamp();
            }

            public long Complete()
            {
                long elapsedMilliseconds = ElapsedMilliseconds(_currentStageStartTimestamp);
                _completedStages.Add($"{_currentStage}={elapsedMilliseconds}ms");
                _currentStage = null;
                return elapsedMilliseconds;
            }

            public override string ToString()
            {
                return _currentStage is null
                    ? string.Join(", ", _completedStages)
                    : string.Join(", ", _completedStages.Append($"{_currentStage}={ElapsedMilliseconds(_currentStageStartTimestamp)}ms (incomplete)"));
            }

            private long ElapsedMilliseconds(long startTimestamp) => (long)timeProvider.GetElapsedTime(startTimestamp).TotalMilliseconds;
        }
    }
}