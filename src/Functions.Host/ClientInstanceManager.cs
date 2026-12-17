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
using Microsoft.Extensions.DependencyInjection;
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
        if (assignmentContext is null)
        {
            return Task.FromResult<string?>("Assignment context is required.");
        }

        if (assignmentContext.IsWarmupRequest)
        {
            return Task.FromResult<string?>(null);
        }

        WorkerMtlsContext? mtls = assignmentContext.WorkerMtls;
        if (mtls is null)
        {
            return Task.FromResult<string?>("workerMtls is required in split-compute mode.");
        }

        if (!MtlsCredentials.TryLoad(
            mtls.LeafCertificatePem,
            mtls.LeafPrivateKeyPem,
            mtls.CaTrustBundlePem,
            mtls.ExpectedPeerSpiffeId,
            out MtlsCredentials? credentials,
            out string? invalidField))
        {
            return Task.FromResult<string?>($"workerMtls.{invalidField} is missing or invalid.");
        }

        credentials.Dispose();

        return Task.FromResult<string?>(null);
    }

    /// <inheritdoc />
    protected override Task<string?> ApplyContextAsync(HostAssignmentContext assignmentContext)
    {
        ArgumentNullException.ThrowIfNull(assignmentContext);

        WorkerMtlsContext? mtls = assignmentContext.WorkerMtls;
        _mtlsCredentials.Load(
            mtls?.LeafCertificatePem,
            mtls?.LeafPrivateKeyPem,
            mtls?.CaTrustBundlePem,
            mtls?.ExpectedPeerSpiffeId);

        return Task.FromResult<string?>(null);
    }

    internal static void LoadMtlsCredentials(IServiceProvider services, WorkerMtlsContext mtls)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(mtls);

        services.GetRequiredService<RuntimeMtlsCredentialProvider>().Load(
            mtls.LeafCertificatePem,
            mtls.LeafPrivateKeyPem,
            mtls.CaTrustBundlePem,
            mtls.ExpectedPeerSpiffeId);
    }
}
