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
        private const int MaxLoggedIgnoredWorkflowsEntries = 5;
        private readonly IEnvironment _environment;
        private readonly ExtensionBundleOptions _options;
        private readonly FunctionsHostingConfigOptions _configOption;
        private readonly ILogger _logger;
        private readonly string _cdnUri;
        private readonly string _platformReleaseChannel;
        private readonly IHttpClientFactory _httpClientFactory;
        private string _extensionBundleVersion;
        private DisabledWorkflowsBundleVersions _disabledWorkflowsBundleVersions;
        private int _disabledWorkflowsBundleSkipLogged;
        private int _noEnabledWorkflowsBundleLogged;
        private int _workflowsBundleSourceErrorLogged;

        // Set during one bundle selection (selection runs once per host start) to decide whether to fall back to a disabled version.
        private bool _disabledWorkflowsVersionSkipped;
        private bool _enabledLocalWorkflowsBundleFound;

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

        public async Task<ExtensionBundleDetails> GetExtensionBundleDetails()
        {
            if (IsExtensionBundleConfigured())
            {
                if (_extensionBundleVersion == null)
                {
                    _extensionBundleVersion = HasDisabledWorkflowsBundleVersions()
                        ? await WithDisabledWorkflowsFallbackAsync(GetBundleVersionCoreAsync)
                        : await GetBundleVersionCoreAsync(skipDisabledWorkflowsVersions: false);
                }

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
            if (!HasDisabledWorkflowsBundleVersions())
            {
                return await GetBundleCoreAsync(httpClient, skipDisabledWorkflowsVersions: false);
            }

            string bundlePath = await WithDisabledWorkflowsFallbackAsync(skip => GetBundleCoreAsync(httpClient, skip));
            if (bundlePath != null)
            {
                _extensionBundleVersion = Path.GetFileName(bundlePath);
            }

            return bundlePath;
        }

        private async Task<string> GetBundleCoreAsync(HttpClient httpClient, bool skipDisabledWorkflowsVersions)
        {
            bool bundleFound = TryLocateExtensionBundle(out string bundlePath, skipDisabledWorkflowsVersions);
            _enabledLocalWorkflowsBundleFound = bundleFound && skipDisabledWorkflowsVersions;

            if ((_environment.IsAppService()
                || _environment.IsCoreTools()
                || _environment.IsAnyLinuxConsumption()
                || _environment.IsContainer())
                && (!bundleFound || _options.EnsureLatest))
            {
                string latestBundleVersion = await GetLatestMatchingBundleVersionAsync(httpClient, skipDisabledWorkflowsVersions);
                if (string.IsNullOrEmpty(latestBundleVersion))
                {
                    return null;
                }

                _extensionBundleVersion = latestBundleVersion;
                bundlePath = await DownloadExtensionBundleAsync(latestBundleVersion, httpClient);
            }

            return bundlePath;
        }

        private async Task<string> GetBundleVersionCoreAsync(bool skipDisabledWorkflowsVersions)
        {
            if (TryLocateExtensionBundle(out string path, skipDisabledWorkflowsVersions))
            {
                return Path.GetFileName(path);
            }

            var client = _httpClientFactory.CreateClient(ExtensionBundleClientName);
            return await GetLatestMatchingBundleVersionAsync(client, skipDisabledWorkflowsVersions);
        }

        // When workflows bundle versions are disabled, each location skips them, so a location that has only disabled versions
        // is passed over and the next location, then the CDN, is tried. If that finds nothing, or the CDN fails, selection runs
        // again as if nothing were disabled, so that disabling versions never leaves the host without a bundle. It runs again only
        // when a disabled version was skipped and no enabled local bundle was found; otherwise the result, or the error, is the
        // same as when nothing is disabled.
        private async Task<string> WithDisabledWorkflowsFallbackAsync(Func<bool, Task<string>> select)
        {
            _disabledWorkflowsVersionSkipped = false;
            _enabledLocalWorkflowsBundleFound = false;
            try
            {
                string result = await select(true);
                if (result != null || !CanFallBackToDisabledWorkflowsBundle())
                {
                    return result;
                }
            }
            catch (Exception ex) when (!ex.IsFatal() && CanFallBackToDisabledWorkflowsBundle())
            {
                LogWorkflowsBundleSourceError(ex);
            }

            string fallback = await select(false);
            if (fallback != null)
            {
                LogNoEnabledWorkflowsBundle(fallback);
            }

            return fallback;
        }

        private bool CanFallBackToDisabledWorkflowsBundle() => _disabledWorkflowsVersionSkipped && !_enabledLocalWorkflowsBundleFound;

        private bool HasDisabledWorkflowsBundleVersions()
        {
            return string.Equals(_options.Id, ScriptConstants.WorkFlowExtensionBundleId, StringComparison.OrdinalIgnoreCase)
                && GetDisabledWorkflowsBundleVersions(_configOption).Versions.Count > 0;
        }

        private void LogNoEnabledWorkflowsBundle(string bundle)
        {
            if (Interlocked.Exchange(ref _noEnabledWorkflowsBundleLogged, 1) == 0)
            {
                _logger.LogWarning("No workflows extension bundle version that is not disabled by hosting configuration ({disabledVersions}) was found in any location. Bundle {bundle} will be used.", GetDisabledWorkflowsBundleVersions(_configOption).Description, bundle);
            }
        }

        private void LogWorkflowsBundleSourceError(Exception ex)
        {
            if (Interlocked.Exchange(ref _workflowsBundleSourceErrorLogged, 1) == 0)
            {
                _logger.LogWarning(ex, "Unable to get a workflows extension bundle version that is not disabled by hosting configuration ({disabledVersions}) from {bundleSource}.", GetDisabledWorkflowsBundleVersions(_configOption).Description, _cdnUri);
            }
        }

        internal bool TryLocateExtensionBundle(out string bundlePath, bool skipDisabledWorkflowsVersions = true)
        {
            bundlePath = null;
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
                    string version = FindBestVersionMatch(_options.Version, bundleDirectories, _options.Id, _configOption, skipDisabledWorkflowsVersions);

                    if (!string.IsNullOrEmpty(version))
                    {
                        bundlePath = Path.Combine(path, version);
                        bundleMetatdataFile = Path.Combine(bundlePath, ScriptConstants.ExtensionBundleMetadataFile);
                        if (!string.IsNullOrEmpty(bundleMetatdataFile) && FileUtility.FileExists(bundleMetatdataFile))
                        {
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

        private async Task<string> DownloadExtensionBundleAsync(string version, HttpClient httpClient)
        {
            string bundleMetatdataFile = Path.Combine(_options.DownloadPath, version, ScriptConstants.ExtensionBundleMetadataFile);
            string bundlePath = Path.Combine(_options.DownloadPath, version);
            if (FileUtility.FileExists(bundleMetatdataFile))
            {
                _logger.LogInformation($"Skipping bundle download since it already exists at path {bundlePath}");
                return bundlePath;
            }

            string zipDirectoryPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            FileUtility.EnsureDirectoryExists(zipDirectoryPath);

            string zipFilePath = Path.Combine(zipDirectoryPath, $"{_options.Id}.{version}.zip");

            // construct a string based on os type
            string bundleFlavor = GetBundleFlavorForCurrentEnvironment();
            var zipUri = new Uri($"{_cdnUri}/{ScriptConstants.ExtensionBundleDirectory}/{_options.Id}/{version}/{_options.Id}.{version}_{bundleFlavor}.zip");

            if (await TryDownloadZipFileAsync(zipUri, zipFilePath, httpClient))
            {
                FileUtility.EnsureDirectoryExists(bundlePath);

                _logger.ExtractingBundleZip(bundlePath);
                ZipFile.ExtractToDirectory(zipFilePath, bundlePath);
                _logger.ZipExtractionComplete();
            }
            return FileUtility.FileExists(bundleMetatdataFile) ? bundlePath : null;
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

        private async Task<string> GetLatestMatchingBundleVersionAsync(HttpClient httpClient, bool skipDisabledWorkflowsVersions)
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

            var matchingBundleVersion = FindBestVersionMatch(_options.Version, bundleVersions, _options.Id, _configOption, skipDisabledWorkflowsVersions);

            // When only disabled versions match, selection runs again without skipping them, so this is not reported.
            if (string.IsNullOrEmpty(matchingBundleVersion) && !(skipDisabledWorkflowsVersions && HasDisabledWorkflowsBundleVersions()))
            {
                _logger.MatchingBundleNotFound(_options.Version.OriginalString);
            }

            return matchingBundleVersion;
        }

        internal string FindBestVersionMatch(VersionRange versionRange, IEnumerable<string> versions, string bundleId, FunctionsHostingConfigOptions configOption, bool skipDisabledWorkflowsVersions = true)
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

            if (skipDisabledWorkflowsVersions && string.Equals(bundleId, ScriptConstants.WorkFlowExtensionBundleId, StringComparison.OrdinalIgnoreCase))
            {
                return SkipDisabledWorkflowsBundleVersions(matchingVersion, bundleVersions, configOption)?.ToString();
            }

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

        // Skips workflows (Logic Apps) bundle versions that the platform disabled through hosting configuration. The platform
        // disables a version to roll a stamp, or one app, back. When the selected version is disabled, this picks the highest
        // earlier version in this list that is not disabled. A later release that is not disabled is still picked up, so the
        // next rollout needs no configuration change. It returns null when every candidate in this list is disabled, so the
        // caller tries the next location.
        private NuGetVersion SkipDisabledWorkflowsBundleVersions(NuGetVersion matchingVersion, IList<NuGetVersion> orderedByDescBundles, FunctionsHostingConfigOptions configOption)
        {
            if (matchingVersion == null)
            {
                return null;
            }

            ISet<NuGetVersion> disabledVersions = GetDisabledWorkflowsBundleVersions(configOption).Versions;
            if (!disabledVersions.Contains(matchingVersion))
            {
                return matchingVersion;
            }

            _disabledWorkflowsVersionSkipped = true;

            var enabledVersion = orderedByDescBundles.FirstOrDefault(v => v < matchingVersion && !disabledVersions.Contains(v));
            if (enabledVersion != null && Interlocked.Exchange(ref _disabledWorkflowsBundleSkipLogged, 1) == 0)
            {
                _logger.LogInformation("Workflows extension bundle version {disabledVersion} is disabled by hosting configuration. Bundle version {enabledVersion} will be used.", matchingVersion, enabledVersion);
            }

            return enabledVersion;
        }

        // Returns the workflows bundle versions this app must not load: the versions disabled for every app on the stamp
        // ("1.200.12|1.200.13") plus the version disabled for this app only ("app1:1.200.12|app2-staging:1.200.12").
        // Hosting configuration does not change while the host runs, and bundle selection runs many times, so the values
        // are parsed, and any problems logged, once. They are parsed again only when the values differ, as they do in tests.
        private DisabledWorkflowsBundleVersions GetDisabledWorkflowsBundleVersions(FunctionsHostingConfigOptions configOption)
        {
            string stampValue = configOption?.DisabledWorkflowsBundleVersions;
            string appValue = configOption?.DisabledWorkflowsBundleVersionsByApp;

            var cached = _disabledWorkflowsBundleVersions;
            if (cached != null
                && string.Equals(cached.StampValue, stampValue, StringComparison.Ordinal)
                && string.Equals(cached.AppValue, appValue, StringComparison.Ordinal))
            {
                return cached;
            }

            var parsed = ParseDisabledWorkflowsBundleVersions(stampValue, appValue);
            _disabledWorkflowsBundleVersions = parsed;
            return parsed;
        }

        private DisabledWorkflowsBundleVersions ParseDisabledWorkflowsBundleVersions(string stampValue, string appValue)
        {
            var stampVersions = new List<NuGetVersion>();
            var ignoredEntries = new List<string>();
            NuGetVersion appVersion = null;

            foreach (string entry in SplitHostingConfigList(stampValue))
            {
                if (NuGetVersion.TryParse(entry, out NuGetVersion version))
                {
                    stampVersions.Add(version);
                }
                else
                {
                    ignoredEntries.Add(entry);
                }
            }

            // The app is the site name, with "-{slot}" added for a non-production slot. Entries for other apps are skipped.
            // One version per app: the first valid entry for this app is used, and later entries for it are ignored.
            string appName = _environment.GetAzureWebsiteUniqueSlotName();
            foreach (string entry in SplitHostingConfigList(appValue))
            {
                string[] parts = entry.Split(':', StringSplitOptions.TrimEntries);
                if (parts.Length != 2 || parts[0].Length == 0)
                {
                    ignoredEntries.Add(entry);
                    continue;
                }

                if (appName == null || !string.Equals(parts[0], appName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (appVersion != null || !NuGetVersion.TryParse(parts[1], out NuGetVersion version))
                {
                    ignoredEntries.Add(entry);
                    continue;
                }

                appVersion = version;
            }

            var versions = new HashSet<NuGetVersion>(stampVersions);
            if (appVersion != null)
            {
                versions.Add(appVersion);
            }

            string description = $"stamp [{string.Join("|", stampVersions)}], app '{appName}' [{appVersion}]";
            if (versions.Count > 0)
            {
                _logger.LogInformation("Workflows extension bundle versions disabled by hosting configuration: {disabledVersions}.", description);
            }

            if (ignoredEntries.Count > 0)
            {
                _logger.LogWarning("Ignoring {ignoredCount} workflows extension bundle hosting configuration entries that are not valid or repeat this app: {ignoredEntries}.", ignoredEntries.Count, string.Join("|", ignoredEntries.Take(MaxLoggedIgnoredWorkflowsEntries)));
            }

            return new DisabledWorkflowsBundleVersions(stampValue, appValue, versions, description);
        }

        private static string[] SplitHostingConfigList(string value)
        {
            return string.IsNullOrWhiteSpace(value)
                ? Array.Empty<string>()
                : value.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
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

        private sealed class DisabledWorkflowsBundleVersions
        {
            public DisabledWorkflowsBundleVersions(string stampValue, string appValue, ISet<NuGetVersion> versions, string description)
            {
                StampValue = stampValue;
                AppValue = appValue;
                Versions = versions;
                Description = description;
            }

            public string StampValue { get; }

            public string AppValue { get; }

            public ISet<NuGetVersion> Versions { get; }

            public string Description { get; }
        }
    }
}