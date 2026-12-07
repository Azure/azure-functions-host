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
    private LiveLogsSessionLogProcessor()
    {
    }

    public static LiveLogsSessionLogProcessor Instance { get; } = new();

    public override void OnEnd(LogRecord data)
    {
        if (Activity.Current?.GetBaggageItem(ScriptConstants.LiveLogsSessionAIKey) is { Length: > 0 } sessionId)
        {
            IReadOnlyList<KeyValuePair<string, object>> attributes = data.Attributes;
            if (!ContainsSessionId(attributes))
            {
                var updated = new List<KeyValuePair<string, object>>((attributes?.Count ?? 0) + 1);
                if (attributes is not null)
                {
                    updated.AddRange(attributes);
                }

                updated.Add(new(ScriptConstants.LiveLogsSessionAIKey, sessionId));
                data.Attributes = updated;
            }
        }

        base.OnEnd(data);
    }

    private static bool ContainsSessionId(IReadOnlyList<KeyValuePair<string, object>> attributes)
    {
        if (attributes is null)
        {
            return false;
        }

        for (int i = 0; i < attributes.Count; i++)
        {
            if (string.Equals(attributes[i].Key, ScriptConstants.LiveLogsSessionAIKey, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
