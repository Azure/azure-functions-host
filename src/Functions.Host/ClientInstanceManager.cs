// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;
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
    private readonly IRuntimeMtlsCredentialProvider _mtlsCredentials;

    public ClientInstanceManager(
        IHttpClientFactory httpClientFactory,
        IScriptWebHostEnvironment webHostEnvironment,
        IEnvironment environment,
        ILogger<ClientInstanceManager> logger,
        IMetricsLogger metricsLogger,
        IMeshServiceClient meshServiceClient,
        IRuntimeMtlsCredentialProvider mtlsCredentials)
        : base(httpClientFactory, webHostEnvironment, environment, logger, metricsLogger, meshServiceClient)
    {
        _mtlsCredentials = mtlsCredentials ?? throw new ArgumentNullException(nameof(mtlsCredentials));
    }

    /// <inheritdoc />
    public override Task<string> ValidateContext(HostAssignmentContext assignmentContext)
    {
        if (assignmentContext is null)
        {
            return Task.FromResult("Assignment context is required.");
        }

        if (assignmentContext.IsWarmupRequest)
        {
            return Task.FromResult<string>(null!);
        }

        WorkerMtlsContext? mtls = assignmentContext.WorkerMtls;
        if (mtls is null)
        {
            return Task.FromResult("workerMtls is required in split-compute mode.");
        }

        IReadOnlyList<string?>? trustBundle = CopyTrustBundleOrNull(mtls.CaTrustBundlePem);
        if (!_mtlsCredentials.TryValidate(
            mtls.LeafCertificatePem,
            mtls.LeafPrivateKeyPem,
            trustBundle,
            mtls.ExpectedPeerSpiffeId,
            out string? error))
        {
            return Task.FromResult(error);
        }

        return Task.FromResult<string>(null!);
    }

    /// <inheritdoc />
    protected override Task<string> ApplyContextAsync(HostAssignmentContext assignmentContext)
    {
        ArgumentNullException.ThrowIfNull(assignmentContext);

        if (assignmentContext.IsWarmupRequest)
        {
            return Task.FromResult<string>(null!);
        }

        WorkerMtlsContext mtls = assignmentContext.WorkerMtls
            ?? throw new InvalidOperationException("workerMtls is required in split-compute mode.");

        IReadOnlyList<string?>? trustBundle = CopyTrustBundleOrNull(mtls.CaTrustBundlePem);
        _mtlsCredentials.SetCredentials(
            mtls.LeafCertificatePem,
            mtls.LeafPrivateKeyPem,
            trustBundle,
            mtls.ExpectedPeerSpiffeId);

        return Task.FromResult<string>(null!);
    }

    private static IReadOnlyList<string?>? CopyTrustBundleOrNull(IList<string>? source)
    {
        if (source is null)
        {
            return null;
        }

        string?[] copy = new string?[source.Count];
        for (int i = 0; i < source.Count; i++)
        {
            copy[i] = source[i];
        }

        return copy;
    }
}
