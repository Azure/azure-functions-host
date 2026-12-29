// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System.Text.Json.Serialization;
using Azure.Functions.Rpc.Client;

namespace Azure.Functions.Host.WorkerLink;

/// <summary>
/// Request body for linking a worker through <c>PUT /admin/workers/{workerId}</c>.
/// </summary>
public sealed class WorkerLinkRequest
{
    /// <summary>
    /// Gets or sets the required runtime-facing gRPC endpoint of WorkerProxy, supplied either as a
    /// scheme-less <c>host:port</c> authority (normalized to <c>https://host:port</c>) or an explicit
    /// <c>https://host:port</c> URI. The endpoint must be reachable from this runtime.
    /// </summary>
    [JsonPropertyName("workerGrpcEndpoint")]
    public string? WorkerGrpcEndpoint { get; set; }

    /// <summary>
    /// Gets or sets the required platform Runtime identity for Worker-state publication.
    /// The identity must be a nested JSON object; serialized JSON strings are not accepted.
    /// Omitted or null identities are rejected.
    /// Unknown identity fields are ignored.
    /// </summary>
    [JsonPropertyName("runtimeIdentity")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkerLinkRuntimeIdentity? RuntimeIdentity { get; set; }
}
