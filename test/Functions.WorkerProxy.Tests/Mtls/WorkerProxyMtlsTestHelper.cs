// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Azure.Functions.Mtls;
using Azure.Functions.Mtls.Tests;
using Azure.Functions.WorkerProxy.Management;
using Azure.Functions.WorkerProxy.State;

namespace Azure.Functions.WorkerProxy.Tests;

internal static class WorkerProxyMtlsTestHelper
{
    public static MtlsCredentialData DefaultWorkerMtls => TestRegionalCa.DefaultPair.Worker;

    public static string WithDefaultMtls(string assignmentJson)
    {
        JsonObject root = JsonNode.Parse(assignmentJson)!.AsObject();
        root["mtls"] = JsonSerializer.SerializeToNode(DefaultWorkerMtls, WorkerProxyJsonContext.Default.MtlsCredentialData);
        return root.ToJsonString();
    }

    /// <summary>
    /// Assigns the pod with the default WorkerProxy credentials, for tests that do not depend on mTLS.
    /// </summary>
    public static WorkerAssignmentResult Assign(this WorkerPodStateManager manager, WorkerAssignment assignment)
    {
        MtlsCredentials credentials = DefaultWorkerMtls.Load();
        WorkerAssignmentResult result = manager.Assign(assignment, credentials);
        if (result is not WorkerAssignmentResult.Created)
        {
            credentials.Dispose();
        }

        return result;
    }

    /// <summary>
    /// Creates a handler that presents the default Runtime certificate, or a plaintext handler for the other listeners.
    /// </summary>
    public static HttpMessageHandler CreateHandler(Uri address, Action? beforeSend = null)
    {
        return string.Equals(address.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
            ? new RuntimeMtlsHandler(TestRegionalCa.DefaultPair.Runtime.Load(), beforeSend)
            : new SocketsHttpHandler { AllowAutoRedirect = false };
    }

    private sealed class RuntimeMtlsHandler(MtlsCredentials credentials, Action? beforeSend) : DelegatingHandler(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        SslOptions = MtlsCertificateValidator.CreateClientSslOptions(credentials),
    })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            beforeSend?.Invoke();
            return base.SendAsync(request, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            credentials.Dispose();
        }
    }
}
