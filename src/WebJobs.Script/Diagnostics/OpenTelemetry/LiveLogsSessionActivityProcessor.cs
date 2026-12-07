// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System.Diagnostics;
using OpenTelemetry;

namespace Microsoft.Azure.WebJobs.Script.Diagnostics.OpenTelemetry;

/// <summary>
/// Copies the live logs session id from baggage to a tag so the portal can filter spans by session.
/// </summary>
internal sealed class LiveLogsSessionActivityProcessor : BaseProcessor<Activity>
{
    private LiveLogsSessionActivityProcessor()
    {
    }

    public static LiveLogsSessionActivityProcessor Instance { get; } = new();

    public override void OnStart(Activity data)
    {
        // Tag at start (not end) so the tag is present before any exporting processor captures the span.
        if (data.GetBaggageItem(ScriptConstants.LiveLogsSessionAIKey) is { Length: > 0 } sessionId)
        {
            data.SetTag(ScriptConstants.LiveLogsSessionAIKey, sessionId);
        }

        base.OnStart(data);
    }
}
