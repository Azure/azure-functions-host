// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System.Collections.Generic;
using Newtonsoft.Json;

namespace Microsoft.Azure.WebJobs.Script.WebHost.Models
{
    /// <summary>
    /// Mutual TLS credentials delivered during Runtime specialization for split-compute WorkerProxy connections.
    /// </summary>
    /// <remarks>
    /// Used only in compute-separation mode (<c>Azure.Functions.Host</c>); ignored by the standard WebHost.
    /// </remarks>
    public sealed class WorkerMtlsContext
    {
        /// <summary>
        /// Gets or sets the PEM-encoded leaf client certificate for this Runtime pod.
        /// </summary>
        [JsonProperty("leafCertificatePem")]
        public string LeafCertificatePem { get; set; }

        /// <summary>
        /// Gets or sets the PEM-encoded private key corresponding to <see cref="LeafCertificatePem"/>.
        /// </summary>
        [JsonProperty("leafPrivateKeyPem")]
        public string LeafPrivateKeyPem { get; set; }

        /// <summary>
        /// Gets or sets the PEM-encoded Regional CA trust bundle certificate(s) used to verify peer WorkerProxy certificates.
        /// </summary>
        [JsonProperty("caTrustBundlePem")]
        public List<string> CaTrustBundlePem { get; set; }

        /// <summary>
        /// Gets or sets the exact SPIFFE URI SAN expected on peer WorkerProxy certificates.
        /// </summary>
        [JsonProperty("expectedPeerSpiffeId")]
        public string ExpectedPeerSpiffeId { get; set; }

        /// <inheritdoc />
        public override string ToString()
        {
            return nameof(WorkerMtlsContext);
        }
    }
}
