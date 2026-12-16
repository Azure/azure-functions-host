// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using Azure.Functions.Mtls;
using Azure.Functions.WorkerProxy.Http;

namespace Azure.Functions.WorkerProxy.State;

/// <summary>
/// Captures immutable assignment identity, including the caller-selected startup mode.
/// </summary>
/// <remarks>
/// Environment and app directory participate in retry equality only; this model does not apply them
/// to the worker. Keep environment values out of published pod snapshots and diagnostic output.
/// </remarks>
internal sealed class WorkerAssignment
{
    /// <summary>
    /// Initializes a new instance of the <see cref="WorkerAssignment"/> class.
    /// </summary>
    /// <remarks>
    /// Copies environment entries using ordinal key equality. A directory is required in both modes,
    /// but only SpecializationRequired requires it to be nonblank. No filesystem check is performed.
    /// An omitted HTTP concurrency is normalized here so retry identity and capability publication use the same effective value.
    /// </remarks>
    public WorkerAssignment(
        WorkerStartupMode startupMode,
        string functionAppName,
        string functionGroupName,
        bool isAlwaysReady,
        IReadOnlyDictionary<string, string> environment,
        string functionAppDirectory,
        MtlsCredentialData mtls,
        int? maxHttpConcurrency = null,
        string? httpProxyEndpoint = null,
        long? configLastModifiedTime = null,
        long? contentLastModifiedTime = null)
    {
        if (startupMode is not (WorkerStartupMode.Preconfigured or WorkerStartupMode.SpecializationRequired))
        {
            throw new ArgumentOutOfRangeException(nameof(startupMode));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(functionAppName);
        ArgumentException.ThrowIfNullOrWhiteSpace(functionGroupName);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(functionAppDirectory);
        ArgumentNullException.ThrowIfNull(mtls);
        if (startupMode is WorkerStartupMode.SpecializationRequired)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(functionAppDirectory);
        }

        if (maxHttpConcurrency is < 0 or > 1000
            || (maxHttpConcurrency is 0 && string.Equals(functionGroupName, "http", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentOutOfRangeException(nameof(maxHttpConcurrency),
                "HTTP concurrency must be between 1 and 1000 for HTTP groups, or between 0 and 1000 for other groups.");
        }

        Uri? resolvedHttpProxyEndpoint = null;
        if (httpProxyEndpoint is not null
            && !WorkerHttpProxyEndpointResolver.TryResolve(
                httpProxyEndpoint, WorkerProxyEndpointConfiguration.RuntimeFacingScheme, out resolvedHttpProxyEndpoint))
        {
            throw new ArgumentException("The HTTP proxy endpoint must be a scheme-less authority.", nameof(httpProxyEndpoint));
        }

        foreach ((string key, string value) in environment)
        {
            ArgumentException.ThrowIfNullOrEmpty(key);
            ArgumentNullException.ThrowIfNull(value);
        }

        StartupMode = startupMode;
        FunctionAppName = functionAppName;
        FunctionGroupName = functionGroupName;
        MaxHttpConcurrency = maxHttpConcurrency ?? (string.Equals(functionGroupName, "http", StringComparison.OrdinalIgnoreCase) ? 16 : null);
        IsAlwaysReady = isAlwaysReady;
        // Read-only input can still wrap a mutable dictionary. Freeze it so later caller edits cannot change retry identity.
        Environment = environment.ToFrozenDictionary(StringComparer.Ordinal);
        FunctionAppDirectory = functionAppDirectory;
        Mtls = mtls;
        HttpProxyEndpoint = httpProxyEndpoint;
        ResolvedHttpProxyEndpoint = resolvedHttpProxyEndpoint;
        ConfigLastModifiedTime = configLastModifiedTime;
        ContentLastModifiedTime = contentLastModifiedTime;
    }

    /// <summary>
    /// Gets the startup mode fixed by the accepted assignment.
    /// </summary>
    public WorkerStartupMode StartupMode { get; }

    public string FunctionAppName { get; }

    public string FunctionGroupName { get; }

    /// <summary>
    /// Gets the assignment's effective HTTP concurrency, with no default for non-HTTP groups.
    /// </summary>
    public int? MaxHttpConcurrency { get; }

    public bool IsAlwaysReady { get; }

    public FrozenDictionary<string, string> Environment { get; }

    public string FunctionAppDirectory { get; }

    /// <summary>
    /// Gets the required mutual TLS credentials for Runtime-facing listeners. Never include in snapshots or logs.
    /// </summary>
    public MtlsCredentialData Mtls { get; }

    /// <summary>
    /// Gets the optional scheme-less HTTP proxy authority, retained verbatim for retry identity.
    /// </summary>
    public string? HttpProxyEndpoint { get; }

    /// <summary>
    /// Gets the resolved HTTP proxy origin used to advertise the worker endpoint.
    /// </summary>
    public Uri? ResolvedHttpProxyEndpoint { get; }

    /// <summary>
    /// Gets the requested configuration version, not a confirmed loaded version.
    /// </summary>
    public long? ConfigLastModifiedTime { get; }

    /// <summary>
    /// Gets the requested content version, not a confirmed loaded version.
    /// </summary>
    public long? ContentLastModifiedTime { get; }

    /// <summary>
    /// Compares all assignment fields without depending on dictionary order or the caller's comparer.
    /// </summary>
    public bool IsEquivalentTo(WorkerAssignment other)
    {
        ArgumentNullException.ThrowIfNull(other);

        if (StartupMode != other.StartupMode
            || !string.Equals(FunctionAppName, other.FunctionAppName, StringComparison.Ordinal)
            || !string.Equals(FunctionGroupName, other.FunctionGroupName, StringComparison.Ordinal)
            || MaxHttpConcurrency != other.MaxHttpConcurrency
            || !string.Equals(HttpProxyEndpoint, other.HttpProxyEndpoint, StringComparison.Ordinal)
            || ConfigLastModifiedTime != other.ConfigLastModifiedTime
            || ContentLastModifiedTime != other.ContentLastModifiedTime
            || IsAlwaysReady != other.IsAlwaysReady
            || !string.Equals(FunctionAppDirectory, other.FunctionAppDirectory, StringComparison.Ordinal)
            || !Mtls.IsEquivalentTo(other.Mtls)
            || Environment.Count != other.Environment.Count)
        {
            return false;
        }

        foreach ((string key, string value) in Environment)
        {
            if (!other.Environment.TryGetValue(key, out string? otherValue)
                || !string.Equals(value, otherValue, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}
