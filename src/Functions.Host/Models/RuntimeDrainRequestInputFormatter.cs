// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.Extensions.Logging;

namespace Azure.Functions.Host.Models;

/// <summary>
/// Uses strict System.Text.Json binding for Runtime drain without changing shared Host endpoints.
/// </summary>
internal sealed class RuntimeDrainRequestInputFormatter(ILogger<SystemTextJsonInputFormatter> logger)
    : SystemTextJsonInputFormatter(CreateOptions(), logger)
{
    /// <inheritdoc />
    protected override bool CanReadType(Type type) => type == typeof(RuntimeDrainRequest);

    // Reject case variants and duplicate keys so a body such as {"drainMode":"Phased","DrainMode":"Immediate"}
    // cannot silently pick one mode.
    private static JsonOptions CreateOptions()
    {
        JsonOptions options = new();
        options.JsonSerializerOptions.PropertyNameCaseInsensitive = false;
        options.JsonSerializerOptions.AllowDuplicateProperties = false;

        return options;
    }
}
