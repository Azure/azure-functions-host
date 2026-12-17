// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

namespace Microsoft.Azure.WebJobs.Script.WebHost.Management
{
    public class TriggersOperationResult
    {
        /// <summary>
        /// Gets or sets a value indicating whether the operation was successful.
        /// </summary>
        public bool Success { get; set; }

        /// <summary>
        /// Gets or sets the error string in the case of a failed operation.
        /// </summary>
        public string Error { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether the platform reported that it didn't store the payload when its store
        /// had to succeed (Flex Consumption). Key and function writes fail when this is set, so the caller retries.
        /// </summary>
        public bool PlatformStoreFailed { get; set; }
    }
}
