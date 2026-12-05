// Licensed under the MIT License. See License.txt in the project root for license information.

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Azure.WebJobs.Hosting;

namespace Microsoft.Azure.WebJobs.Script.Workers.Rpc
{
    public class LanguageWorkerOptions : IOptionsFormatter
    {
        public IList<RpcWorkerConfig> WorkerConfigs { get; set; }

        internal RpcWorkerDescription RedirectedPowerShellWorker =>
            WorkerConfigs?.Select(config => config.Description).FirstOrDefault(description => description.RetiredPowerShellVersion is not null);

        public string Format()
        {
            return JsonSerializer.Serialize(this, typeof(LanguageWorkerOptions), LanguageWorkerOptionsJsonSerializerContext.Default);
        }
    }

    [JsonSourceGenerationOptions(WriteIndented = true)]
    [JsonSerializable(typeof(LanguageWorkerOptions))]
    internal partial class LanguageWorkerOptionsJsonSerializerContext : JsonSerializerContext
    {
    }
}