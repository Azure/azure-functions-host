// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure.Functions.WorkerProxy.State;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Azure.Functions.WorkerProxy.Tests.Authentication;

public class ContainerManagementAuthenticationTests
{
    private const string PodName = "test-worker-pod";
    private const string AssignPath = "/admin/worker/assignment";
    private const string Assignment = """
        {"startupMode":"Preconfigured","functionAppName":"test-app","functionGroupName":"test-group","isAlwaysReady":false,
         "environment":{},"functionAppDirectory":""}
        """;

    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);
    private static readonly string OtherKey = Convert.ToBase64String(SHA256.HashData("other-container-key"u8));

    public static TheoryData<string, string, HttpStatusCode> ProtectedRoutes => new()
    {
        { "GET", "/admin/worker/ready", HttpStatusCode.OK },
        { "PUT", AssignPath, HttpStatusCode.Created },
        { "GET", "/admin/worker/state", HttpStatusCode.OK },
        { "POST", "/admin/infra/instanceState", HttpStatusCode.OK }
    };

    [Theory]
    [MemberData(nameof(ProtectedRoutes))]
    public async Task ProtectedRoute_RejectsInvalidSiteTokensBeforeProcessingAndAcceptsValidToken(
        string method, string path, HttpStatusCode success)
    {
        await using WorkerProxyWebApplicationFactory factory = new();
        WorkerPodStateManager manager = factory.Services.GetRequiredService<WorkerPodStateManager>();
        Assert.True(manager.OnWorkerAttached(1));
        Assert.True(manager.OnWorkerStartStream(1, "test-worker"));
        WorkerPodState ready = manager.State;
        using HttpClient client = factory.CreateWorkerProxyClient(authenticate: false);
        using CancellationTokenSource timeout = new(TestTimeout);

        foreach ((string scenario, string[] tokens) in CreateRejectedTokens(factory.CreateSiteToken()))
        {
            using HttpResponseMessage rejected = await SendAsync(client, method, path, tokens, timeout.Token);

            Assert.Equal((scenario, HttpStatusCode.Unauthorized), (scenario, rejected.StatusCode));
            Assert.Empty(await rejected.Content.ReadAsByteArrayAsync(timeout.Token));
        }

        Assert.Same(ready, manager.State);
        using HttpResponseMessage accepted = await SendAsync(client, method, path, [factory.CreateSiteToken()], timeout.Token);
        Assert.Equal(success, accepted.StatusCode);
    }

    [Fact]
    public async Task InstanceReady_RemainsAnonymous()
    {
        await using WorkerProxyWebApplicationFactory factory = new();
        using HttpClient client = factory.CreateWorkerProxyClient(authenticate: false);
        using CancellationTokenSource timeout = new(TestTimeout);

        using HttpResponseMessage response = await client.GetAsync("/admin/instance/ready", timeout.Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("missing", "MissingToken")]
    [InlineData("malformed", "MalformedToken")]
    [InlineData("duplicate", "MalformedToken")]
    [InlineData("expired", "Lifetime")]
    [InlineData("not yet valid", "Lifetime")]
    [InlineData("other audience", "Audience")]
    [InlineData("other issuer", "Issuer")]
    [InlineData("other key", "Signature")]
    [InlineData("other algorithm", "Signature")]
    public async Task RejectedSiteToken_LogsOnlySafeFailureCategory(string scenario, string reason)
    {
        LogCapture capture = new();
        await using WorkerProxyWebApplicationFactory factory = new(
            configureServices: services => services.AddLogging(logging => logging.AddProvider(capture)));
        using HttpClient client = factory.CreateWorkerProxyClient(authenticate: false);
        using CancellationTokenSource timeout = new(TestTimeout);
        string[] tokens = CreateRejectedTokens(factory.CreateSiteToken())
            .Single(entry => string.Equals(entry.Scenario, scenario, StringComparison.Ordinal)).Tokens;

        using HttpResponseMessage response = await SendAsync(client, "PUT", AssignPath, tokens, timeout.Token);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains(capture.Entries, entry => entry.Level is LogLevel.Warning
            && string.Equals(entry.Message, $"Container management authentication failed: {reason}.", StringComparison.Ordinal));
        foreach (string secret in tokens.Append(ManagementTokenTestData.Key).Append(OtherKey).Append("private-customer"))
        {
            Assert.DoesNotContain(secret, capture.Text, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("private-invalid-key")]
    [InlineData("c2hvcnQ=")]
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    public async Task Startup_RejectsMissingOrInvalidContainerKeyWithoutEchoingIt(string? key)
    {
        await using WorkerProxyWebApplicationFactory factory = new(
            new Dictionary<string, string?> { [ManagementTokenTestData.KeySetting] = key });

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(() => factory.Services);

        Assert.Contains(ManagementTokenTestData.KeySetting, exception.Message, StringComparison.Ordinal);
        if (!string.IsNullOrWhiteSpace(key))
        {
            Assert.DoesNotContain(key, exception.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SiteToken_ValidatesWithHexOrBase64ContainerKey(bool hex)
    {
        byte[] keyBytes = SHA256.HashData("encoded-container-key"u8);
        string key = hex ? Convert.ToHexString(keyBytes) : Convert.ToBase64String(keyBytes);
        await using WorkerProxyWebApplicationFactory factory = new(
            new Dictionary<string, string?> { [ManagementTokenTestData.KeySetting] = key });
        using HttpClient client = factory.CreateWorkerProxyClient();
        using CancellationTokenSource timeout = new(TestTimeout);

        using HttpResponseMessage response = await client.PostAsync("/admin/infra/instanceState", content: null, timeout.Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static (string Scenario, string[] Tokens)[] CreateRejectedTokens(string validToken)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;

        return
        [
            ("missing", []),
            ("malformed", ["private-customer-token"]),
            ("duplicate", [validToken, validToken]),
            ("expired", [ManagementTokenTestData.Create(PodName, notBefore: now.AddMinutes(-20), expires: now.AddMinutes(-6))]),
            ("not yet valid", [ManagementTokenTestData.Create(PodName, notBefore: now.AddMinutes(6), expires: now.AddMinutes(16))]),
            ("other audience", [ManagementTokenTestData.Create("private-customer-pod")]),
            ("other issuer", [ManagementTokenTestData.Create(PodName, issuer: "https://private-customer-issuer")]),
            ("other key", [ManagementTokenTestData.Create(PodName, OtherKey)]),
            ("other algorithm", [ManagementTokenTestData.Create(PodName, algorithm: "HS512")])
        ];
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, string method, string path, string[] tokens, CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(new HttpMethod(method), path);
        if (string.Equals(method, "PUT", StringComparison.Ordinal))
        {
            request.Content = new StringContent(
                WorkerProxyMtlsTestHelper.WithDefaultMtls(Assignment), Encoding.UTF8, "application/json");
        }

        if (tokens.Length > 0)
        {
            request.Headers.TryAddWithoutValidation(ManagementTokenTestData.HeaderName, tokens);
        }

        return await client.SendAsync(request, cancellationToken);
    }

    private sealed class LogCapture : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        public string Text => string.Join(Environment.NewLine, Entries.Select(entry => entry.Message));

        public ILogger CreateLogger(string categoryName) => new Logger(Entries);

        public void Dispose()
        {
        }

        private sealed class Logger(ConcurrentQueue<(LogLevel Level, string Message)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => entries.Enqueue((logLevel, formatter(state, exception)));
        }
    }
}
