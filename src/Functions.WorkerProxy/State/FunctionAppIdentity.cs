// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System.Text.Json.Serialization;

namespace Azure.Functions.WorkerProxy.State;

/// <summary>
/// Identifies a function app in the platform's pod identity contract.
/// </summary>
/// <param name="AppName">The function app name.</param>
/// <param name="SiteId">The platform site identifier.</param>
/// <param name="StampName">The stamp hosting the function app.</param>
// The JSON names are fixed by the platform's pod identity contract and must not follow the C# member names.
internal sealed record FunctionAppIdentity(
    [property: JsonRequired, JsonPropertyName("functionAppName")] string AppName,
    [property: JsonRequired, JsonPropertyName("functionAppSiteId")] int SiteId,
    [property: JsonRequired, JsonPropertyName("antaresStampName")] string StampName);
