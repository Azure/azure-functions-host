// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

#nullable enable

using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Azure.Functions.Mtls.Tests;

internal static class MtlsTestExtensions
{
    internal static MtlsCredentials Load(this MtlsCredentialData data)
        => MtlsCredentials.TryLoad(data, out MtlsCredentials? credentials, out var invalidFields)
            ? credentials
            : throw new InvalidOperationException($"The test mTLS credentials have an invalid {invalidFields[0].Field}.");

    /// <summary>
    /// Makes a fake worker listener present the default WorkerProxy certificate and require the default Runtime certificate.
    /// </summary>
    internal static void UseDefaultWorkerMtls(this ListenOptions listener)
    {
        MtlsCredentials credentials = TestRegionalCa.DefaultPair.Worker.Load();
        listener.ApplicationServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopped.Register(credentials.Dispose);
        listener.UseHttps(new TlsHandshakeCallbackOptions
        {
            OnConnection = _ => ValueTask.FromResult(MtlsCertificateValidator.CreateServerSslOptions(credentials)),
        });
    }
}
