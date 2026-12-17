// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.Azure.WebJobs.Script.WebHost.Security.Authorization.Policies;

namespace Microsoft.Azure.WebJobs.Script.WebHost.Diagnostics.HealthChecks
{
    public sealed class HealthCheckAuthMiddleware(
        RequestDelegate next, IPolicyEvaluator policy, IAuthorizationPolicyProvider provider)
    {
        private readonly RequestDelegate _next = next ?? throw new ArgumentNullException(nameof(next));
        private readonly IPolicyEvaluator _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        private readonly IAuthorizationPolicyProvider _provider = provider ?? throw new ArgumentNullException(nameof(provider));

        // Client-supplied identity headers that must never be trusted on the health check
        // branch. The platform (EasyAuth) normally strips these before the host sees them,
        // but the health check pipeline runs upstream of the in-process EasyAuth middleware
        // on some SKUs (e.g. Linux Consumption). A caller could therefore forge these headers
        // to inject an admin identity and read the expanded health document. We strip them
        // here so authentication only honors keys or a validated admin token.
        private static readonly string[] ClientPrincipalHeaders =
        [
            ScriptConstants.EasyAuthIdentityHeader,
            "x-ms-client-principal-id",
            "x-ms-client-principal-name",
            "x-ms-client-principal-idp",
        ];

        public async Task InvokeAsync(HttpContext context)
        {
            ArgumentNullException.ThrowIfNull(context);

            StripClientSuppliedIdentityHeaders(context.Request);

            // We only authenticate if ?expand=true is present, as that reveals more information.
            if (!HealthCheckHelpers.IsExpandedHealthCheck(context.Request))
            {
                await _next(context);
                return;
            }

            AuthorizationPolicy policy = await _provider.GetPolicyAsync(PolicyNames.AdminAuthLevel)
                .ConfigureAwait(false);

            AuthenticateResult authentication = await _policy.AuthenticateAsync(policy, context)
                .ConfigureAwait(false);

            if (!authentication.Succeeded)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            PolicyAuthorizationResult authorization = await _policy.AuthorizeAsync(
                policy, authentication, context, null).ConfigureAwait(false);

            if (!authorization.Succeeded)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            await _next(context);
        }

        private static void StripClientSuppliedIdentityHeaders(HttpRequest request)
        {
            foreach (string header in ClientPrincipalHeaders)
            {
                request.Headers.Remove(header);
            }
        }
    }
}
