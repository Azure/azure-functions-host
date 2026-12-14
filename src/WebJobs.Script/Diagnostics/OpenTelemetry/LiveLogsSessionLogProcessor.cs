// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace Microsoft.Azure.WebJobs.Script.Diagnostics.OpenTelemetry;

/// <summary>
/// Adds the live logs session id from the current activity baggage to log records so the portal can filter logs by session.
/// </summary>
internal sealed class LiveLogsSessionLogProcessor : BaseProcessor<LogRecord>
{
    public override void OnEnd(LogRecord data)
    {
        if (Activity.Current?.GetBaggageItem(ScriptConstants.LiveLogsSessionAIKey) is not { Length: > 0 } sessionId)
        {
            return;
        }

        IReadOnlyList<KeyValuePair<string, object>> attributes = data.Attributes;
        var updated = new List<KeyValuePair<string, object>>((attributes?.Count ?? 0) + 1);
        if (attributes is not null)
        {
            foreach (var attribute in attributes)
            {
                // The active session id is authoritative; drop any existing value for the reserved key.
                if (!string.Equals(attribute.Key, ScriptConstants.LiveLogsSessionAIKey, StringComparison.Ordinal))
                {
                    updated.Add(attribute);
                }
            }
        }

        updated.Add(new(ScriptConstants.LiveLogsSessionAIKey, sessionId));
        data.Attributes = updated;
    }
}
