// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Functions.Mtls;

namespace Azure.Functions.WorkerProxy.Management;

/// <summary>
/// Describes assignment identity and the caller-selected startup mode.
/// </summary>
/// <remarks>
/// Core assignment fields are required. The directory may be empty for Preconfigured but must be nonblank
/// for SpecializationRequired. Requested versions are retained for attribution and retry comparison,
/// not as evidence of applied configuration.
/// </remarks>
internal sealed class WorkerAssignRequest
{
    /// <summary>
    /// Gets the required, case-sensitive startup mode selected by the caller.
    /// </summary>
    /// <remarks>
    /// <c>Preconfigured</c> means the worker starts with its final application configuration.
    /// <c>SpecializationRequired</c> means the worker requires configuration through specialization.
    /// Assignment currently records either mode without performing specialization.
    /// The raw string is retained so invalid values can be reported as field-level validation errors.
    /// </remarks>
    public string? StartupMode { get; init; }

    public string? FunctionAppName { get; init; }

    public string? FunctionGroupName { get; init; }

    /// <summary>
    /// Gets the optional scheme-less authority used for the externally reachable HTTP origin.
    /// </summary>
    public string? HttpProxyEndpoint { get; init; }

    /// <summary>
    /// Gets or sets the optional per-worker HTTP concurrency limit, from 1 through 1000 for HTTP groups.
    /// </summary>
    /// <remarks>
    /// Non-HTTP groups also accept zero. An explicit null is invalid.
    /// </remarks>
    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public int? MaxHttpConcurrency
    {
        get;
        // Unlike init-only properties, source-generated binding calls this setter only when the field is supplied.
        set => field = value ?? throw new JsonException("maxHttpConcurrency must be an integer when supplied.");
    }

    public bool? IsAlwaysReady { get; init; }

    public Dictionary<string, string?>? Environment { get; init; }

    public string? FunctionAppDirectory { get; init; }

    /// <summary>
    /// Gets the requested configuration version in Unix epoch seconds, or null when unspecified.
    /// </summary>
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public long? ConfigLastModifiedTime { get; init; }

    /// <summary>
    /// Gets the requested content version in Unix epoch seconds, or null when unspecified.
    /// </summary>
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public long? ContentLastModifiedTime { get; init; }

    /// <summary>
    /// Gets the required mutual TLS credentials for Runtime-facing <c>:50053</c> and <c>:28080</c> listeners.
    /// </summary>
    public MtlsCredentialData? Mtls { get; init; }
}
