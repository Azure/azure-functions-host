// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Linq;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Azure.Functions.WorkerProxy.Authentication;

/// <summary>
/// Authenticates platform management calls with the <c>x-ms-site-token</c> JWT that the platform signs with this
/// container's own <c>CONTAINER_ENCRYPTION_KEY</c> and addresses to this pod.
/// </summary>
internal sealed partial class ContainerManagementAuthenticationHandler(
    IOptionsMonitor<ContainerManagementAuthenticationHandler.Credentials> options,
    IOptions<WorkerProxyOptions> workerProxyOptions,
    ILoggerFactory loggerFactory,
    UrlEncoder encoder) : AuthenticationHandler<ContainerManagementAuthenticationHandler.Credentials>(options, loggerFactory, encoder)
{
    internal const string SchemeName = "ContainerManagement";
    internal const string SiteTokenHeader = "x-ms-site-token";
    internal const string Issuer = "https://legion.core.azurewebsites.net";
    internal const string KeySetting = "CONTAINER_ENCRYPTION_KEY";

    // The platform's existing site-token lifetime tolerance.
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);
    private static readonly JsonWebTokenHandler TokenHandler = new() { MaximumTokenSizeInBytes = 4096 };

    private enum FailureReason
    {
        MissingToken,
        MalformedToken,
        Signature,
        Issuer,
        Audience,
        Lifetime
    }

    internal static void AddServices(IServiceCollection services)
    {
        services.AddOptions<Credentials>(SchemeName)
            .Configure<IConfiguration>(static (credentials, configuration) =>
                credentials.SigningKey = CreateSigningKey(configuration[KeySetting]))
            .Validate(static credentials => credentials.SigningKey is not null,
                $"{KeySetting} must be 64 hexadecimal characters, or base64, that decode to at least 32 bytes.")
            .ValidateOnStart();
        services.AddAuthentication()
            .AddScheme<Credentials, ContainerManagementAuthenticationHandler>(SchemeName, configureOptions: null);
        services.AddAuthorization(static options => options.AddPolicy(SchemeName,
            static policy => policy.AddAuthenticationSchemes(SchemeName).RequireAuthenticatedUser()));
    }

    /// <inheritdoc />
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        // Requests without the header stay quiet here; protected routes still challenge them.
        if (!Request.Headers.TryGetValue(SiteTokenHeader, out StringValues token))
        {
            return AuthenticateResult.NoResult();
        }

        string podName = workerProxyOptions.Value.PodName;
        FailureReason? failure = token is [string value] && !value.Contains(',', StringComparison.Ordinal)
            ? await ValidateAsync(value, podName)
            : FailureReason.MalformedToken;
        if (failure is { } reason)
        {
            Log.AuthenticationRejected(Logger, reason);
            return AuthenticateResult.Fail("Container management authentication failed.");
        }

        ClaimsIdentity identity = new([new Claim(ClaimTypes.NameIdentifier, podName)], Scheme.Name);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    /// <inheritdoc />
    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (!Request.Headers.ContainsKey(SiteTokenHeader))
        {
            Log.AuthenticationRejected(Logger, FailureReason.MissingToken);
        }

        return base.HandleChallengeAsync(properties);
    }

    private async Task<FailureReason?> ValidateAsync(string token, string podName)
    {
        TokenValidationResult result = await TokenHandler.ValidateTokenAsync(token, new TokenValidationParameters
        {
            IssuerSigningKey = Options.SigningKey,
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            ValidTypes = ["JWT"],
            // Issuer and audience comparisons are case-insensitive, matching the Host's site-token validation.
            IssuerValidator = static (issuer, _, _) => string.Equals(issuer, Issuer, StringComparison.OrdinalIgnoreCase)
                ? issuer
                : throw new SecurityTokenInvalidIssuerException(),
            AudienceValidator = (audiences, _, _) => audiences.Contains(podName, StringComparer.OrdinalIgnoreCase),
            ClockSkew = ClockSkew,
            LogValidationExceptions = false
        });

        return result.IsValid ? null : result.Exception switch
        {
            SecurityTokenInvalidIssuerException => FailureReason.Issuer,
            SecurityTokenInvalidAudienceException => FailureReason.Audience,
            SecurityTokenInvalidLifetimeException or SecurityTokenExpiredException or SecurityTokenNotYetValidException
                or SecurityTokenNoExpirationException => FailureReason.Lifetime,
            // A disallowed algorithm is also reported as a signature failure.
            SecurityTokenInvalidSignatureException => FailureReason.Signature,
            _ => FailureReason.MalformedToken
        };
    }

    private static SymmetricSecurityKey? CreateSigningKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            // Match the platform's key convention: 64 characters is a 256-bit hex key; other values are base64.
            byte[] key = value.Length == 64 ? Convert.FromHexString(value) : Convert.FromBase64String(value);
            return key.Length >= 32 ? new SymmetricSecurityKey(key) : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Holds the receiving container's site-token signing key.
    /// </summary>
    internal sealed class Credentials : AuthenticationSchemeOptions
    {
        public SymmetricSecurityKey? SigningKey { get; set; }
    }

    private static partial class Log
    {
        [LoggerMessage(0, LogLevel.Warning, "Container management authentication failed: {Reason}.")]
        public static partial void AuthenticationRejected(ILogger logger, FailureReason reason);
    }
}
