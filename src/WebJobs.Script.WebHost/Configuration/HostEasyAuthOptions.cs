// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Azure.WebJobs.Hosting;

namespace Microsoft.Azure.WebJobs.Script.WebHost.Configuration
{
    public class HostEasyAuthOptions : IOptionsFormatter
    {
        public bool SiteAuthEnabled { get; set; }

        public string SiteAuthClientId { get; set; }

        /// <summary>
        /// Formats the options for startup logging. Only the enablement flag is emitted;
        /// <see cref="SiteAuthClientId"/> and other configuration are intentionally excluded.
        /// </summary>
        /// <returns>A JSON representation of the options to log.</returns>
        public string Format()
        {
            return JsonSerializer.Serialize(new LogEntry(SiteAuthEnabled), HostEasyAuthOptionsJsonContext.Default.LogEntry);
        }

        internal readonly record struct LogEntry(bool SiteAuthEnabled);
    }

    [JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Serialization, WriteIndented = true)]
    [JsonSerializable(typeof(HostEasyAuthOptions.LogEntry))]
    internal partial class HostEasyAuthOptionsJsonContext : JsonSerializerContext;
}
