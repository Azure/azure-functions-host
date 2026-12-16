// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Functions.Mtls;
using Azure.Functions.Mtls.Tests;
using Azure.Functions.WorkerProxy.Management;
using Azure.Functions.WorkerProxy.State;

namespace Azure.Functions.WorkerProxy.Tests;

internal static class WorkerProxyMtlsTestHelper
{
    public static MtlsCredentialData DefaultWorkerMtlsData
    {
        get
        {
            TestMtlsPair pair = TestRegionalCa.DefaultPair;
            return new MtlsCredentialData(
                pair.WorkerLeaf.CertificatePem,
                pair.WorkerLeaf.PrivateKeyPem,
                [pair.CaCertificatePem],
                pair.RuntimeSpiffeId);
        }
    }

    public static WorkerMtlsRequest DefaultWorkerMtlsRequest
    {
        get
        {
            TestMtlsPair pair = TestRegionalCa.DefaultPair;
            return new WorkerMtlsRequest
            {
                LeafCertificatePem = pair.WorkerLeaf.CertificatePem,
                LeafPrivateKeyPem = pair.WorkerLeaf.PrivateKeyPem,
                CaTrustBundlePem = [pair.CaCertificatePem],
                ExpectedPeerSpiffeId = pair.RuntimeSpiffeId,
            };
        }
    }

    public static JsonObject CreateDefaultMtlsJsonNode()
    {
        string json = JsonSerializer.Serialize(DefaultWorkerMtlsRequest, WorkerProxyJsonContext.Default.WorkerMtlsRequest);
        return JsonNode.Parse(json)!.AsObject();
    }

    public static string WithDefaultMtls(string assignmentJson)
    {
        JsonObject root = JsonNode.Parse(assignmentJson)!.AsObject();
        root["mtls"] = CreateDefaultMtlsJsonNode();
        return root.ToJsonString();
    }

    public static WorkerAssignment CreateDefaultWorkerAssignment(
        string appName = "test-app",
        string groupName = "http",
        bool isAlwaysReady = false,
        int? maxHttpConcurrency = null,
        string? httpProxyEndpoint = null)
    {
        return new WorkerAssignment(
            WorkerStartupMode.Preconfigured,
            appName,
            groupName,
            isAlwaysReady,
            new Dictionary<string, string>(),
            string.Empty,
            DefaultWorkerMtlsData,
            maxHttpConcurrency,
            httpProxyEndpoint);
    }

    public static (SocketsHttpHandler Handler, MtlsCredentials Credentials) CreateRuntimeMtlsHandler(
        MtlsCredentialData? runtimeMtls = null,
        bool allowAutoRedirect = false)
    {
        TestMtlsPair pair = TestRegionalCa.DefaultPair;
        MtlsCredentialData data = runtimeMtls ?? new MtlsCredentialData(
            pair.RuntimeLeaf.CertificatePem,
            pair.RuntimeLeaf.PrivateKeyPem,
            [pair.CaCertificatePem],
            pair.WorkerSpiffeId);

        if (!MtlsCredentials.TryLoad(
            data.LeafCertificatePem,
            data.LeafPrivateKeyPem,
            data.CaTrustBundlePem,
            data.ExpectedPeerSpiffeId,
            out MtlsCredentials? credentials,
            out string? invalidField))
        {
            throw new System.InvalidOperationException($"Failed to load test runtime mTLS credentials ({invalidField}).");
        }

        SocketsHttpHandler handler = new()
        {
            AllowAutoRedirect = allowAutoRedirect,
            UseCookies = false,
            SslOptions = MtlsCertificateValidator.CreateClientSslOptions(credentials),
        };

        return (handler, credentials);
    }
}
