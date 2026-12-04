// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using Microsoft.Azure.WebJobs.Extensions.Http;

namespace Microsoft.Azure.WebJobs.Script.Workers.Http
{
    /// <summary>
    /// Route mapping for a custom handler HTTP worker.
    /// </summary>
    internal sealed class HttpWorkerRoute
    {
        /// <summary>
        /// Gets or sets route template.
        /// </summary>
        public string Route { get; set; }

        /// <summary>
        /// Gets or sets the authorization level.
        /// </summary>
        public AuthorizationLevel? AuthorizationLevel { get; set; }

        /// <summary>
        /// Gets or sets the function name. When not set, the name is derived from the route position (http-handler{n}).
        /// </summary>
        public string Name { get; set; }

        /// <summary>
        /// Gets or sets the HTTP methods the route accepts. When not set or empty, all methods are accepted.
        /// </summary>
        public string[] Methods { get; set; }
    }
}
