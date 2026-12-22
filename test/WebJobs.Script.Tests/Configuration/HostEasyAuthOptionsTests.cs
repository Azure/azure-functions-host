// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System.Text.Json;
using Microsoft.Azure.WebJobs.Script.WebHost.Configuration;
using Xunit;

namespace Microsoft.Azure.WebJobs.Script.Tests.Configuration;

public class HostEasyAuthOptionsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Format_EmitsOnlySiteAuthEnabled(bool enabled)
    {
        var options = new HostEasyAuthOptions
        {
            SiteAuthEnabled = enabled,
            SiteAuthClientId = "11111111-2222-3333-4444-555555555555"
        };

        string formatted = options.Format();
        using var parsed = JsonDocument.Parse(formatted);

        Assert.Single(parsed.RootElement.EnumerateObject());
        Assert.Equal(enabled, parsed.RootElement.GetProperty(nameof(HostEasyAuthOptions.SiteAuthEnabled)).GetBoolean());
        Assert.DoesNotContain(options.SiteAuthClientId, formatted, System.StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(HostEasyAuthOptions.SiteAuthClientId), formatted, System.StringComparison.Ordinal);
    }
}
