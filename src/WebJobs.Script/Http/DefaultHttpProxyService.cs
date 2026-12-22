// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Azure.WebJobs.Script.Config;
using Microsoft.Azure.WebJobs.Script.Description;
using Microsoft.Azure.WebJobs.Script.Exceptions;
using Microsoft.Azure.WebJobs.Script.Workers;
using Microsoft.Extensions.Logging;
using Yarp.ReverseProxy.Forwarder;

namespace Microsoft.Azure.WebJobs.Script.Http
{
    internal class DefaultHttpProxyService : IHttpProxyService, IDisposable
    {
        private readonly HttpMessageHandler _handler;
        private readonly IHttpForwarder _httpForwarder;
        private readonly HttpMessageInvoker _messageInvoker;
        private readonly ForwarderRequestConfig _forwarderRequestConfig;
        private readonly ILogger<DefaultHttpProxyService> _logger;
        private readonly HttpTransformer _httpTransformer = ScriptInvocationRequestTransformer.Instance;

        public DefaultHttpProxyService(IHttpForwarder httpForwarder, ILogger<DefaultHttpProxyService> logger)
            : this(httpForwarder, logger, CreateDefaultHandler())
        {
        }

        internal DefaultHttpProxyService(
            IHttpForwarder httpForwarder,
            ILogger<DefaultHttpProxyService> logger,
            HttpMessageHandler primaryHandler)
        {
            _httpForwarder = httpForwarder ?? throw new ArgumentNullException(nameof(httpForwarder));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _handler = primaryHandler ?? throw new ArgumentNullException(nameof(primaryHandler));

            _messageInvoker = new HttpMessageInvoker(new RetryProxyHandler(_handler, logger));

            _forwarderRequestConfig = new ForwarderRequestConfig
            {
                ActivityTimeout = TimeSpan.FromSeconds(240)
            };
        }

        private static SocketsHttpHandler CreateDefaultHandler()
        {
            return new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false
            };
        }

        public void Dispose()
        {
            _handler?.Dispose();
            _messageInvoker?.Dispose();
        }

        public async Task EnsureSuccessfulForwardingAsync(ScriptInvocationContext context)
        {
            if (!context.Properties.TryGetValue(ScriptConstants.HttpProxyTask, out Task<ForwarderError> forwardingTask))
            {
                throw new InvalidOperationException("The function invocation context is missing the forwarding task property.");
            }

            ForwarderError httpProxyTaskResult = await forwardingTask;

            if (httpProxyTaskResult is not ForwarderError.None)
            {
                _logger.LogDebug($"The function invocation failed to proxy the request with ForwarderError: {httpProxyTaskResult}");

                Exception forwarderException = null;
                if (context.TryGetHttpRequest(out HttpRequest request))
                {
                    forwarderException = request.HttpContext.GetForwarderErrorFeature()?.Exception;
                }

                if (request.HttpContext.RequestAborted.IsCancellationRequested)
                {
                    // Client disconnected, nothing we can do here but inform
                    _logger.LogInformation("The client disconnected while the function was processing the request.");
                }
                else
                {
                    throw new HttpForwardingException($"Failed to proxy request with ForwarderError: {httpProxyTaskResult}", forwarderException);
                }
            }
        }

        public void StartForwarding(ScriptInvocationContext context, Uri httpUri)
        {
            ArgumentNullException.ThrowIfNull(context);

            if (context.Inputs is null || !context.Inputs.Any())
            {
                throw new InvalidOperationException($"The function {context.FunctionMetadata.Name} can not be evaluated since it has no inputs.");
            }

            if (!context.TryGetHttpRequest(out HttpRequest httpRequest))
            {
                throw new InvalidOperationException($"Cannot proxy the HttpTrigger function {context.FunctionMetadata.Name} without an input of type {nameof(HttpRequest)}.");
            }

            HttpContext httpContext = httpRequest.HttpContext;
            httpContext.Items[ScriptConstants.HttpProxyingEnabled] = bool.TrueString;

            // add invocation id as correlation id, override existing header if present
            httpRequest.Headers[ScriptConstants.HttpProxyCorrelationHeader] = context.ExecutionContext.InvocationId.ToString();

            // Add the script invocation context for later observation of the ScriptInvocationResult task.
            // This helps track failures/cancellations that should halt retrying the http request.
            httpContext.Items[ScriptConstants.HttpProxyScriptInvocationContext] = context;

            Task<ForwarderError> forwardingTask = ForwardWithSuppressedTelemetryAsync(httpContext, httpUri.ToString());
            context.Properties[ScriptConstants.HttpProxyTask] = forwardingTask;
        }

        private async Task<ForwarderError> ForwardWithSuppressedTelemetryAsync(HttpContext httpContext, string uri)
        {
            // Task.Yield() ensures we enter a fresh async scope before setting the AsyncLocal value,
            // preventing cross-scope contamination into the synchronous calling context.
            await Task.Yield();

            try
            {
                ScriptTelemetryProcessor.SuppressDependencyTelemetry.Value = true;
                return await _httpForwarder.SendAsync(httpContext, uri, _messageInvoker, _forwarderRequestConfig, _httpTransformer);
            }
            finally
            {
                ScriptTelemetryProcessor.SuppressDependencyTelemetry.Value = false;
            }
        }
    }
}