// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Azure.Functions.Mtls;
using Azure.Functions.WorkerProxy.Http;
using Azure.Functions.WorkerProxy.State;

namespace Azure.Functions.WorkerProxy.Management;

/// <summary>
/// Validates bound assignment requests and captures immutable identity without accessing worker state.
/// </summary>
internal static class WorkerAssignRequestValidator
{
    /// <summary>
    /// Creates an assignment from a valid request, or collects ordered field errors without exposing environment entries.
    /// </summary>
    public static bool TryCreateAssignment(
        WorkerAssignRequest request,
        [NotNullWhen(true)] out WorkerAssignment? assignment,
        out IReadOnlyList<RequestValidationError> validationErrors)
    {
        assignment = null;
        List<RequestValidationError> errors = [];
        validationErrors = errors;
        WorkerStartupMode? startupMode = ValidateStartupMode(request.StartupMode, errors);

        if (string.IsNullOrWhiteSpace(request.FunctionAppName))
        {
            errors.Add(new(WorkerApiErrorCodes.Required, "functionAppName"));
        }

        if (string.IsNullOrWhiteSpace(request.FunctionGroupName))
        {
            errors.Add(new(WorkerApiErrorCodes.Required, "functionGroupName"));
        }

        if (request.MaxHttpConcurrency is < 0 or > 1000
            || (request.MaxHttpConcurrency is 0 && string.Equals(request.FunctionGroupName, "http", StringComparison.OrdinalIgnoreCase)))
        {
            errors.Add(new(WorkerApiErrorCodes.InvalidValue, "maxHttpConcurrency"));
        }

        if (request.HttpProxyEndpoint is { } httpProxyEndpoint
            && !WorkerHttpProxyEndpointResolver.TryResolve(
                httpProxyEndpoint, WorkerProxyEndpointConfiguration.HttpListenerScheme, out _))
        {
            errors.Add(new(WorkerApiErrorCodes.InvalidValue, "httpProxyEndpoint"));
        }

        if (request.IsAlwaysReady is null)
        {
            errors.Add(new(WorkerApiErrorCodes.Required, "isAlwaysReady"));
        }

        if (request.FunctionAppDirectory is null
            || (startupMode is WorkerStartupMode.SpecializationRequired && string.IsNullOrWhiteSpace(request.FunctionAppDirectory)))
        {
            errors.Add(new(WorkerApiErrorCodes.Required, "functionAppDirectory"));
        }

        Dictionary<string, string> environment = ValidateAndCopyEnvironment(request.Environment, errors);
        MtlsCredentialData? mtls = ValidateMtls(request.Mtls, errors);

        if (errors.Count > 0
            || startupMode is not { } selectedStartupMode
            || request.FunctionAppName is not { } functionAppName
            || request.FunctionGroupName is not { } functionGroupName
            || request.FunctionAppDirectory is not { } functionAppDirectory
            || request.IsAlwaysReady is not { } isAlwaysReady
            || mtls is null)
        {
            return false;
        }

        assignment = new(
            selectedStartupMode,
            functionAppName,
            functionGroupName,
            isAlwaysReady,
            environment,
            functionAppDirectory,
            mtls,
            request.MaxHttpConcurrency,
            request.HttpProxyEndpoint,
            request.ConfigLastModifiedTime,
            request.ContentLastModifiedTime);

        return true;
    }

    private static MtlsCredentialData? ValidateMtls(WorkerMtlsRequest? mtls, List<RequestValidationError> errors)
    {
        if (mtls is null)
        {
            errors.Add(new(WorkerApiErrorCodes.Required, "mtls"));
            return null;
        }

        int initialErrorCount = errors.Count;

        if (string.IsNullOrWhiteSpace(mtls.LeafCertificatePem))
        {
            errors.Add(new(WorkerApiErrorCodes.Required, "mtls.leafCertificatePem"));
        }

        if (string.IsNullOrWhiteSpace(mtls.LeafPrivateKeyPem))
        {
            errors.Add(new(WorkerApiErrorCodes.Required, "mtls.leafPrivateKeyPem"));
        }

        ImmutableArray<string>.Builder? caBuilder = null;
        if (mtls.CaTrustBundlePem is null)
        {
            errors.Add(new(WorkerApiErrorCodes.Required, "mtls.caTrustBundlePem"));
        }
        else if (mtls.CaTrustBundlePem.Length == 0)
        {
            errors.Add(new(WorkerApiErrorCodes.InvalidValue, "mtls.caTrustBundlePem"));
        }
        else
        {
            caBuilder = ImmutableArray.CreateBuilder<string>(mtls.CaTrustBundlePem.Length);
            foreach (string? caPem in mtls.CaTrustBundlePem)
            {
                if (string.IsNullOrWhiteSpace(caPem))
                {
                    errors.Add(new(WorkerApiErrorCodes.InvalidValue, "mtls.caTrustBundlePem"));
                    caBuilder = null;
                    break;
                }

                caBuilder.Add(caPem);
            }
        }

        if (string.IsNullOrWhiteSpace(mtls.ExpectedPeerSpiffeId))
        {
            errors.Add(new(WorkerApiErrorCodes.Required, "mtls.expectedPeerSpiffeId"));
        }
        else if (!MtlsCertificateValidator.IsValidSpiffeId(mtls.ExpectedPeerSpiffeId))
        {
            errors.Add(new(WorkerApiErrorCodes.InvalidValue, "mtls.expectedPeerSpiffeId"));
        }

        if (errors.Count > initialErrorCount
            || mtls.LeafCertificatePem is null
            || mtls.LeafPrivateKeyPem is null
            || caBuilder is null
            || mtls.ExpectedPeerSpiffeId is null)
        {
            return null;
        }

        MtlsCredentialData data = new(
            mtls.LeafCertificatePem,
            mtls.LeafPrivateKeyPem,
            caBuilder.MoveToImmutable(),
            mtls.ExpectedPeerSpiffeId);

        if (!MtlsCredentials.TryValidate(data, out MtlsValidationFailure failure))
        {
            string target = failure switch
            {
                MtlsValidationFailure.InvalidLeafCertificate => "mtls.leafCertificatePem",
                MtlsValidationFailure.InvalidLeafPrivateKey or MtlsValidationFailure.LeafKeyMismatch => "mtls.leafPrivateKeyPem",
                MtlsValidationFailure.InvalidCaCertificate => "mtls.caTrustBundlePem",
                MtlsValidationFailure.InvalidExpectedPeerSpiffeId => "mtls.expectedPeerSpiffeId",
                _ => "mtls",
            };
            errors.Add(new(WorkerApiErrorCodes.InvalidValue, target));
            return null;
        }

        return data;
    }

    private static WorkerStartupMode? ValidateStartupMode(string? value, List<RequestValidationError> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add(new(WorkerApiErrorCodes.Required, "startupMode"));
            return null;
        }

        if (string.Equals(value, nameof(WorkerStartupMode.Preconfigured), StringComparison.Ordinal))
        {
            return WorkerStartupMode.Preconfigured;
        }

        if (string.Equals(value, nameof(WorkerStartupMode.SpecializationRequired), StringComparison.Ordinal))
        {
            return WorkerStartupMode.SpecializationRequired;
        }

        errors.Add(new(WorkerApiErrorCodes.InvalidValue, "startupMode"));
        return null;
    }

    private static Dictionary<string, string> ValidateAndCopyEnvironment(
        IReadOnlyDictionary<string, string?>? source, List<RequestValidationError> errors)
    {
        Dictionary<string, string> environment = new(StringComparer.Ordinal);
        if (source is null)
        {
            errors.Add(new(WorkerApiErrorCodes.Required, "environment"));
            return environment;
        }

        foreach ((string key, string? value) in source)
        {
            if (string.IsNullOrEmpty(key) || value is null)
            {
                // Report the invalid field once without exposing environment keys or values.
                errors.Add(new(WorkerApiErrorCodes.InvalidValue, "environment"));
                break;
            }

            environment.Add(key, value);
        }

        return environment;
    }
}
