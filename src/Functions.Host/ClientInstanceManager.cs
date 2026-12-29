// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Net.Http;
using System.Threading.Tasks;
using Azure.Functions.Mtls;
using Azure.Functions.Rpc.Client;
using Microsoft.Azure.WebJobs.Script;
using Microsoft.Azure.WebJobs.Script.Diagnostics;
using Microsoft.Azure.WebJobs.Script.WebHost;
using Microsoft.Azure.WebJobs.Script.WebHost.Management;
using Microsoft.Azure.WebJobs.Script.WebHost.Models;
using Microsoft.Extensions.Logging;

namespace Azure.Functions.Host;

/// <summary>
/// Split-compute instance manager that validates and loads <see cref="HostAssignmentContext.WorkerMtls"/>
/// during Runtime specialization without altering standard WebHost specialization behavior.
/// </summary>
internal sealed class ClientInstanceManager : LegionInstanceManager
{
    private readonly RuntimeMtlsCredentialProvider _mtlsCredentials;

    public ClientInstanceManager(
        IHttpClientFactory httpClientFactory,
        IScriptWebHostEnvironment webHostEnvironment,
        IEnvironment environment,
        ILogger<ClientInstanceManager> logger,
        IMetricsLogger metricsLogger,
        IMeshServiceClient meshServiceClient,
        RuntimeMtlsCredentialProvider mtlsCredentials)
        : base(httpClientFactory, webHostEnvironment, environment, logger, metricsLogger, meshServiceClient)
    {
        _mtlsCredentials = mtlsCredentials ?? throw new ArgumentNullException(nameof(mtlsCredentials));
    }

    /// <inheritdoc />
    public override Task<string?> ValidateContext(HostAssignmentContext assignmentContext)
    {
        if (assignmentContext.IsWarmupRequest)
        {
            return Task.FromResult<string?>(null);
        }

        if (assignmentContext.WorkerMtls is null)
        {
            return Task.FromResult<string?>("workerMtls is required in split-compute mode.");
        }

        if (!MtlsCredentials.TryLoad(GetCredentialData(assignmentContext), out MtlsCredentials? credentials, out var invalidFields))
        {
            return Task.FromResult<string?>($"workerMtls.{invalidFields[0].Field} is missing or invalid.");
        }

        credentials.Dispose();

        return Task.FromResult<string?>(null);
    }

    /// <inheritdoc />
    protected override Task<string?> ApplyContextAsync(HostAssignmentContext assignmentContext)
    {
        // A start-context assignment reaches this point without ValidateContext, so workerMtls can still be missing.
        _mtlsCredentials.Load(GetCredentialData(assignmentContext));

        return Task.FromResult<string?>(null);
    }

    private static MtlsCredentialData GetCredentialData(HostAssignmentContext assignmentContext) => new()
    {
        LeafCertificatePem = assignmentContext.WorkerMtls?.LeafCertificatePem,
        LeafPrivateKeyPem = assignmentContext.WorkerMtls?.LeafPrivateKeyPem,
        CaTrustBundlePem = assignmentContext.WorkerMtls?.CaTrustBundlePem?.ToArray(),
        ExpectedPeerSpiffeId = assignmentContext.WorkerMtls?.ExpectedPeerSpiffeId,
    };
}
