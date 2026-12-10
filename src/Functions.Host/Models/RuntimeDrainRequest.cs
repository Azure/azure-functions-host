// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System.Text.Json.Serialization;

namespace Azure.Functions.Host.Models;

/// <summary>
/// Requests the scheduling mode for an irreversible Runtime drain.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class RuntimeDrainRequest
{
    /// <summary>
    /// Gets or sets the exact <c>Phased</c> or <c>Immediate</c> drain mode.
    /// </summary>
    [JsonPropertyName("drainMode")]
    public string? DrainMode { get; set; }
}
