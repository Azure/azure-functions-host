// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System.Threading.Tasks;

namespace Microsoft.Azure.WebJobs.Script.WebHost.Management
{
    public interface IFunctionsSyncManager
    {
        /// <summary>
        /// Sync function triggers with Antares infrastructure.
        /// </summary>
        /// <param name="isBackgroundSync">Indicates whether this is a background sync operation.</param>
        /// <returns>The <see cref="TriggersOperationResult"/> for the request.</returns>
        Task<TriggersOperationResult> TrySyncTriggersAsync(bool isBackgroundSync = false);

        /// <summary>
        /// Notifies the platform to store the current triggers payload, without publishing to Antares. Used when a
        /// retried delete finds nothing to delete, so a store that failed on the first attempt is repeated.
        /// </summary>
        /// <returns>The <see cref="TriggersOperationResult"/> for the request; <see cref="TriggersOperationResult.PlatformStoreFailed"/> is set when the platform didn't store it.</returns>
        Task<TriggersOperationResult> TryNotifyPlatformTriggersStoreAsync();

        /// <summary>
        /// Get function triggers payload.
        /// </summary>
        /// <returns>The <see cref="TriggersResult"/> for the request.</returns>
        Task<TriggersResult> GetTriggersAsync();
    }
}
