// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Dynamic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Azure.WebJobs.Script.Description;
using Microsoft.Azure.WebJobs.Script.Exceptions;
using Microsoft.Azure.WebJobs.Script.Extensions;
using Microsoft.Azure.WebJobs.Script.Http;
using Microsoft.Azure.WebJobs.Script.Workers;
using Microsoft.Azure.WebJobs.Script.Workers.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Moq;
using Moq.Protected;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Microsoft.Azure.WebJobs.Script.Tests.HttpWorker
{
    public class DefaultHttpWorkerServiceTests
    {
        private const string TestFunctionName = "testFunctionName";
        private const string ClientTraceParent = "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01";
        private HttpClient _httpClient;
        private TestEnvironment _testEnvironment;
        private DefaultHttpWorkerService _defaultHttpWorkerService;
        private Guid _testInvocationId;
        private HttpWorkerOptions _httpWorkerOptions;
        private ScriptJobHostOptions _scriptJobHostOptions;
        private ILoggerFactory _testLoggerFactory;
        private int _defaultPort = 8090;
        private TestLogger _testLogger = new TestLogger("ServiceLogger");
        private TestLogger _functionLogger = new TestLogger(TestFunctionName);
        private Mock<IHttpProxyService> _mockHttpProxyService;

        public DefaultHttpWorkerServiceTests()
        {
            _testLoggerFactory = new LoggerFactory();
            _testEnvironment = new TestEnvironment();
            _testInvocationId = Guid.NewGuid();
            _httpWorkerOptions = new HttpWorkerOptions()
            {
                Port = _defaultPort,
                Type = CustomHandlerType.None
            };
            _scriptJobHostOptions = new ScriptJobHostOptions()
            {
                FunctionTimeout = TimeSpan.FromMinutes(15)
            };
            _mockHttpProxyService = new Mock<IHttpProxyService>(MockBehavior.Strict);
        }

        public static IEnumerable<object[]> TestLogs
        {
            get
            {
                yield return new object[] { new HttpScriptInvocationResult() { Logs = new List<string>() { "test log1", "test log2" } } };
                yield return new object[] { new HttpScriptInvocationResult() };
            }
        }

        [Fact]
        public async Task ProcessDefaultInvocationRequest_Succeeds()
        {
            var handlerMock = new Mock<HttpMessageHandler>(MockBehavior.Strict);

            handlerMock.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
                .Callback<HttpRequestMessage, CancellationToken>((request, token) => ValidateDefaultInvocationRequest(request))
                .ReturnsAsync(HttpWorkerTestUtilities.GetValidHttpResponseMessage());

            _httpClient = new HttpClient(handlerMock.Object);
            _defaultHttpWorkerService = new DefaultHttpWorkerService(_httpClient, new OptionsWrapper<HttpWorkerOptions>(_httpWorkerOptions), _testLogger, _testEnvironment, new OptionsWrapper<ScriptJobHostOptions>(_scriptJobHostOptions), _mockHttpProxyService.Object);
            Assert.Equal(_httpClient.Timeout, _scriptJobHostOptions.FunctionTimeout.Value.Add(TimeSpan.FromMinutes(1)));
            var testScriptInvocationContext = HttpWorkerTestUtilities.GetScriptInvocationContext(TestFunctionName, _testInvocationId, _functionLogger);
            await _defaultHttpWorkerService.ProcessDefaultInvocationRequest(testScriptInvocationContext);
            var invocationResult = await testScriptInvocationContext.ResultSource.Task;

            var expectedHttpScriptInvocationResult = HttpWorkerTestUtilities.GetTestHttpScriptInvocationResult();
            var testLogs = _functionLogger.GetLogMessages();
            Assert.True(testLogs.Count() == expectedHttpScriptInvocationResult.Logs.Count());
            Assert.True(testLogs.All(m => m.FormattedMessage.Contains("invocation log")));
            Assert.Equal(expectedHttpScriptInvocationResult.Outputs.Count(), invocationResult.Outputs.Count());
            Assert.Equal(expectedHttpScriptInvocationResult.ReturnValue, invocationResult.Return);
        }

        [Fact]
        public async Task ProcessDefaultInvocationRequest_CustomHandler_EnableRequestForwarding_False()
        {
            var handlerMock = new Mock<HttpMessageHandler>(MockBehavior.Strict);
            var customHandlerOptions = new HttpWorkerOptions()
            {
                Port = _defaultPort,
                Type = CustomHandlerType.Http
            };
            var scriptJobHostOptionsNoTimeout = new ScriptJobHostOptions();
            handlerMock.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
                .Callback<HttpRequestMessage, CancellationToken>((request, token) => ValidateeSimpleHttpTriggerSentAsDefaultInvocationRequest(request))
                .ReturnsAsync(HttpWorkerTestUtilities.GetValidHttpResponseMessageWithJsonRes());

            _httpClient = new HttpClient(handlerMock.Object);
            _defaultHttpWorkerService = new DefaultHttpWorkerService(_httpClient, new OptionsWrapper<HttpWorkerOptions>(customHandlerOptions), _testLogger, _testEnvironment, new OptionsWrapper<ScriptJobHostOptions>(scriptJobHostOptionsNoTimeout), _mockHttpProxyService.Object);
            Assert.Equal(_httpClient.Timeout, TimeSpan.FromMilliseconds(int.MaxValue));
            var testScriptInvocationContext = HttpWorkerTestUtilities.GetSimpleHttpTriggerScriptInvocationContext(TestFunctionName, _testInvocationId, _functionLogger);
            await _defaultHttpWorkerService.InvokeAsync(testScriptInvocationContext);
            var invocationResult = await testScriptInvocationContext.ResultSource.Task;

            var expectedHttpScriptInvocationResult = HttpWorkerTestUtilities.GetHttpScriptInvocationResultWithJsonRes();
            var testLogs = _functionLogger.GetLogMessages();
            var response = invocationResult.Outputs["res"] as ExpandoObject;
            response.TryGetValue<object>("Body", out var body, ignoreCase: true);
            response.TryGetValue<object>("StatusCode", out var statusCode, ignoreCase: true);

            Assert.True(testLogs.Count() == expectedHttpScriptInvocationResult.Logs.Count());
            Assert.True(testLogs.All(m => m.FormattedMessage.Contains("invocation log")));
            Assert.Equal(expectedHttpScriptInvocationResult.Outputs.Count(), invocationResult.Outputs.Count());
            Assert.Equal(expectedHttpScriptInvocationResult.ReturnValue, invocationResult.Return);
            Assert.Equal("my world", body);
            Assert.Equal("201", statusCode);
        }

        [Fact]
        public async Task ProcessDefaultInvocationRequest_DataType_Binary_Succeeds()
        {
            var handlerMock = new Mock<HttpMessageHandler>(MockBehavior.Strict);

            handlerMock.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
                .Callback<HttpRequestMessage, CancellationToken>((request, token) => ValidateDefaultInvocationRequest(request))
                .ReturnsAsync(HttpWorkerTestUtilities.GetValidHttpResponseMessage_DataType_Binary_Data());

            _httpClient = new HttpClient(handlerMock.Object);
            _defaultHttpWorkerService = new DefaultHttpWorkerService(_httpClient, new OptionsWrapper<HttpWorkerOptions>(_httpWorkerOptions), _testLogger, _testEnvironment, new OptionsWrapper<ScriptJobHostOptions>(_scriptJobHostOptions), _mockHttpProxyService.Object);
            var testScriptInvocationContext = HttpWorkerTestUtilities.GetScriptInvocationContext(TestFunctionName, _testInvocationId, _functionLogger, WebJobs.Script.Description.DataType.Binary);
            await _defaultHttpWorkerService.ProcessDefaultInvocationRequest(testScriptInvocationContext);
            var invocationResult = await testScriptInvocationContext.ResultSource.Task;

            var expectedHttpScriptInvocationResult = HttpWorkerTestUtilities.GetTestHttpScriptInvocationResult_DataType_Binary_Outputs();
            var testLogs = _functionLogger.GetLogMessages();
            Assert.True(testLogs.Count() == expectedHttpScriptInvocationResult.Logs.Count());
            Assert.True(testLogs.All(m => m.FormattedMessage.Contains("invocation log")));
            Assert.Equal(expectedHttpScriptInvocationResult.Outputs.Count(), invocationResult.Outputs.Count());

            // Verifies output data is not transformed if dataType is set to binary
            foreach (var expectedOutput in expectedHttpScriptInvocationResult.Outputs)
            {
                string expectedOutputString = Encoding.UTF8.GetString((byte[])expectedOutput.Value);
                string actualOutputString = Encoding.UTF8.GetString((byte[])invocationResult.Outputs[expectedOutput.Key]);
                Assert.Equal(expectedOutputString, actualOutputString);
            }

            string expectedString = Encoding.UTF8.GetString((byte[])expectedHttpScriptInvocationResult.ReturnValue);
            string actualString = Encoding.UTF8.GetString((byte[])invocationResult.Return);
            Assert.Equal(expectedString, actualString);
        }

        [Fact]
        public async Task ProcessDefaultInvocationRequest_BinaryData_Succeeds()
        {
            var handlerMock = new Mock<HttpMessageHandler>(MockBehavior.Strict);

            handlerMock.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
                .Callback<HttpRequestMessage, CancellationToken>((request, token) => ValidateDefaultInvocationRequest(request))
                .ReturnsAsync(HttpWorkerTestUtilities.GetValidHttpResponseMessage_Binary_Data());

            _httpClient = new HttpClient(handlerMock.Object);
            _defaultHttpWorkerService = new DefaultHttpWorkerService(_httpClient, new OptionsWrapper<HttpWorkerOptions>(_httpWorkerOptions), _testLogger, _testEnvironment, new OptionsWrapper<ScriptJobHostOptions>(_scriptJobHostOptions), _mockHttpProxyService.Object);
            var testScriptInvocationContext = HttpWorkerTestUtilities.GetScriptInvocationContext(TestFunctionName, _testInvocationId, _functionLogger);
            await _defaultHttpWorkerService.ProcessDefaultInvocationRequest(testScriptInvocationContext);
            var invocationResult = await testScriptInvocationContext.ResultSource.Task;

            var expectedHttpScriptInvocationResult = HttpWorkerTestUtilities.GetTestHttpScriptInvocationResult_Binary_Outputs();
            var testLogs = _functionLogger.GetLogMessages();
            Assert.True(testLogs.Count() == expectedHttpScriptInvocationResult.Logs.Count());
            Assert.True(testLogs.All(m => m.FormattedMessage.Contains("invocation log")));
            Assert.Equal(expectedHttpScriptInvocationResult.Outputs.Count(), invocationResult.Outputs.Count());

            // Verifies decoding for binary data from base64 encoded string
            foreach (var expectedOutput in expectedHttpScriptInvocationResult.Outputs)
            {
                byte[] expectedOutputData = Convert.FromBase64String((string)expectedOutput.Value);
                string expectedOutputString = Encoding.UTF8.GetString(expectedOutputData);
                string actualOutputString = Encoding.UTF8.GetString((byte[])invocationResult.Outputs[expectedOutput.Key]);
                Assert.Equal(expectedOutputString, actualOutputString);
            }

            byte[] expectedStringData = Convert.FromBase64String((string)expectedHttpScriptInvocationResult.ReturnValue);
            string expectedString = Encoding.UTF8.GetString(expectedStringData);
            string actualString = Encoding.UTF8.GetString((byte[])invocationResult.Return);
            Assert.Equal(expectedString, actualString);
        }

        [Fact]
        public async Task ProcessPing_Succeeds()
        {
            var handlerMock = new Mock<HttpMessageHandler>(MockBehavior.Strict);

            handlerMock.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
                .Callback<HttpRequestMessage, CancellationToken>((request, token) => ValidateSimpleHttpTriggerInvocationRequest(request))
                .ReturnsAsync(HttpWorkerTestUtilities.GetSimpleNotFoundHttpResponseMessage());

            _httpClient = new HttpClient(handlerMock.Object);
            _defaultHttpWorkerService = new DefaultHttpWorkerService(_httpClient, new OptionsWrapper<HttpWorkerOptions>(_httpWorkerOptions), _testLogger, _testEnvironment, new OptionsWrapper<ScriptJobHostOptions>(_scriptJobHostOptions), _mockHttpProxyService.Object);
            await _defaultHttpWorkerService.PingAsync();
            handlerMock.VerifyAll();
        }

        [Fact]
        public async Task ProcessSimpleHttpTriggerInvocationRequest_Succeeds()
        {
            var handlerMock = new Mock<HttpMessageHandler>(MockBehavior.Strict);

            handlerMock.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
                .Callback<HttpRequestMessage, CancellationToken>((request, token) => ValidateSimpleHttpTriggerInvocationRequest(request))
                .ReturnsAsync(HttpWorkerTestUtilities.GetValidSimpleHttpResponseMessage());

            _httpClient = new HttpClient(handlerMock.Object);
            _defaultHttpWorkerService = new DefaultHttpWorkerService(_httpClient, new OptionsWrapper<HttpWorkerOptions>(_httpWorkerOptions), _testLogger, _testEnvironment, new OptionsWrapper<ScriptJobHostOptions>(_scriptJobHostOptions), _mockHttpProxyService.Object);
            var testScriptInvocationContext = HttpWorkerTestUtilities.GetSimpleHttpTriggerScriptInvocationContext(TestFunctionName, _testInvocationId, _functionLogger);
            await _defaultHttpWorkerService.ProcessHttpInAndOutInvocationRequest(testScriptInvocationContext);
            var invocationResult = await testScriptInvocationContext.ResultSource.Task;
            var expectedHttpResponseMessage = HttpWorkerTestUtilities.GetValidSimpleHttpResponseMessage();
            var expectedResponseContent = await expectedHttpResponseMessage.Content.ReadAsStringAsync();

            var testLogs = _functionLogger.GetLogMessages();
            Assert.Equal(0, testLogs.Count());

            Assert.Equal(1, invocationResult.Outputs.Count());
            var httpOutputResponse = invocationResult.Outputs.FirstOrDefault().Value as HttpResponseMessage;
            Assert.NotNull(httpOutputResponse);
            Assert.Equal(expectedHttpResponseMessage.StatusCode, httpOutputResponse.StatusCode);
            Assert.Equal(expectedResponseContent, await httpOutputResponse.Content.ReadAsStringAsync());

            var response = invocationResult.Return as HttpResponseMessage;
            Assert.NotNull(response);
            Assert.Equal(expectedHttpResponseMessage.StatusCode, response.StatusCode);
            Assert.Equal(expectedResponseContent, await response.Content.ReadAsStringAsync());
        }

        [Fact]
        public async Task ProcessSimpleHttpTriggerInvocationRequest_CustomHandler_EnableForwardingHttpRequest_True()
        {
            var handlerMock = new Mock<HttpMessageHandler>(MockBehavior.Strict);
            var customHandlerOptions = new HttpWorkerOptions()
            {
                Port = _defaultPort,
                EnableForwardingHttpRequest = true
            };
            handlerMock.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
                .Callback<HttpRequestMessage, CancellationToken>((request, token) => ValidateSimpleHttpTriggerInvocationRequest(request))
                .ReturnsAsync(HttpWorkerTestUtilities.GetValidSimpleHttpResponseMessage());

            _httpClient = new HttpClient(handlerMock.Object);
            _defaultHttpWorkerService = new DefaultHttpWorkerService(_httpClient, new OptionsWrapper<HttpWorkerOptions>(customHandlerOptions), _testLogger, _testEnvironment, new OptionsWrapper<ScriptJobHostOptions>(_scriptJobHostOptions), _mockHttpProxyService.Object);
            var testScriptInvocationContext = HttpWorkerTestUtilities.GetSimpleHttpTriggerScriptInvocationContext(TestFunctionName, _testInvocationId, _functionLogger);
            await _defaultHttpWorkerService.InvokeAsync(testScriptInvocationContext);
            var invocationResult = await testScriptInvocationContext.ResultSource.Task;
            var expectedHttpResponseMessage = HttpWorkerTestUtilities.GetValidSimpleHttpResponseMessage();
            var expectedResponseContent = await expectedHttpResponseMessage.Content.ReadAsStringAsync();

            var testLogs = _functionLogger.GetLogMessages();
            Assert.Equal(0, testLogs.Count());

            Assert.Equal(1, invocationResult.Outputs.Count());
            var httpOutputResponse = invocationResult.Outputs.FirstOrDefault().Value as HttpResponseMessage;
            Assert.NotNull(httpOutputResponse);
            Assert.Equal(expectedHttpResponseMessage.StatusCode, httpOutputResponse.StatusCode);
            Assert.Equal(expectedResponseContent, await httpOutputResponse.Content.ReadAsStringAsync());

            var response = invocationResult.Return as HttpResponseMessage;
            Assert.NotNull(response);
            Assert.Equal(expectedHttpResponseMessage.StatusCode, response.StatusCode);
            Assert.Equal(expectedResponseContent, await response.Content.ReadAsStringAsync());
        }

        [Theory]
        [InlineData("somePathValue", "http://127.0.0.1:8080/somePathValue")]
        [InlineData("", "http://127.0.0.1:8080/")]
        public void TestBuildAndGetUri(string pathValue, string expectedUriString)
        {
            HttpWorkerOptions testOptions = new HttpWorkerOptions
            {
                Port = 8080,
            };
            DefaultHttpWorkerService defaultHttpWorkerService = new DefaultHttpWorkerService(new HttpClient(), new OptionsWrapper<HttpWorkerOptions>(testOptions), _testLogger, _testEnvironment, new OptionsWrapper<ScriptJobHostOptions>(_scriptJobHostOptions), _mockHttpProxyService.Object);
            Assert.Equal(expectedUriString, defaultHttpWorkerService.BuildAndGetUri(pathValue));
        }

        [Fact]
        public void AddHeadersTest()
        {
            HttpWorkerOptions testOptions = new HttpWorkerOptions();
            DefaultHttpWorkerService defaultHttpWorkerService = new DefaultHttpWorkerService(new HttpClient(), new OptionsWrapper<HttpWorkerOptions>(testOptions), _testLogger, _testEnvironment, new OptionsWrapper<ScriptJobHostOptions>(_scriptJobHostOptions), _mockHttpProxyService.Object);
            HttpRequestMessage input = new HttpRequestMessage();
            string invocationId = Guid.NewGuid().ToString();

            defaultHttpWorkerService.AddHeaders(input, invocationId);
            Assert.Equal(input.Headers.GetValues(HttpWorkerConstants.HostVersionHeaderName).FirstOrDefault(), ScriptHost.Version);
            Assert.Equal(input.Headers.GetValues(HttpWorkerConstants.InvocationIdHeaderName).FirstOrDefault(), invocationId);
        }

        [Fact]
        public async Task ProcessSimpleHttpTriggerInvocationRequest_Sets_ExpectedResult()
        {
            var handlerMock = new Mock<HttpMessageHandler>(MockBehavior.Strict);

            handlerMock.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
                .Callback<HttpRequestMessage, CancellationToken>((request, token) => RequestHandler(request))
                .ReturnsAsync(new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.InternalServerError
                });

            _httpClient = new HttpClient(handlerMock.Object);
            _defaultHttpWorkerService = new DefaultHttpWorkerService(_httpClient, new OptionsWrapper<HttpWorkerOptions>(_httpWorkerOptions), _testLogger, _testEnvironment, new OptionsWrapper<ScriptJobHostOptions>(_scriptJobHostOptions), _mockHttpProxyService.Object);
            var testScriptInvocationContext = HttpWorkerTestUtilities.GetSimpleHttpTriggerScriptInvocationContext(TestFunctionName, _testInvocationId, _functionLogger);
            await _defaultHttpWorkerService.ProcessHttpInAndOutInvocationRequest(testScriptInvocationContext);
            var invocationResult = await testScriptInvocationContext.ResultSource.Task;
            var expectedHttpResponseMessage = HttpWorkerTestUtilities.GetValidSimpleHttpResponseMessage();
            var expectedResponseContent = await expectedHttpResponseMessage.Content.ReadAsStringAsync();

            var testLogs = _functionLogger.GetLogMessages();
            Assert.Equal(0, testLogs.Count());

            Assert.Equal(1, invocationResult.Outputs.Count());
            var httpOutputResponse = invocationResult.Outputs.FirstOrDefault().Value as HttpResponseMessage;
            Assert.NotNull(httpOutputResponse);
            Assert.Equal(HttpStatusCode.InternalServerError, httpOutputResponse.StatusCode);

            var response = invocationResult.Return as HttpResponseMessage;
            Assert.NotNull(response);
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        }

        [Fact]
        public async Task ProcessDefaultInvocationRequest_JsonResponse_Succeeds()
        {
            var handlerMock = new Mock<HttpMessageHandler>(MockBehavior.Strict);

            handlerMock.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
                .Callback<HttpRequestMessage, CancellationToken>((request, token) => RequestHandler(request))
                .ReturnsAsync(HttpWorkerTestUtilities.GetHttpResponseMessageWithJsonContent());

            _httpClient = new HttpClient(handlerMock.Object);
            _defaultHttpWorkerService = new DefaultHttpWorkerService(_httpClient, new OptionsWrapper<HttpWorkerOptions>(_httpWorkerOptions), _testLogger, _testEnvironment, new OptionsWrapper<ScriptJobHostOptions>(_scriptJobHostOptions), _mockHttpProxyService.Object);
            var testScriptInvocationContext = HttpWorkerTestUtilities.GetScriptInvocationContext(TestFunctionName, _testInvocationId, _functionLogger);
            await _defaultHttpWorkerService.ProcessDefaultInvocationRequest(testScriptInvocationContext);
            var invocationResult = await testScriptInvocationContext.ResultSource.Task;
            Assert.Empty(invocationResult.Outputs);
            Assert.Null(invocationResult.Return);
        }

        [Fact]
        public async Task ProcessDefaultInvocationRequest_OkResponse_InvalidBody_Throws()
        {
            var handlerMock = new Mock<HttpMessageHandler>(MockBehavior.Strict);

            handlerMock.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
                .Callback<HttpRequestMessage, CancellationToken>((request, token) => RequestHandler(request))
                .ReturnsAsync(HttpWorkerTestUtilities.GetValidHttpResponseMessage_JsonType_InvalidContent());

            _httpClient = new HttpClient(handlerMock.Object);
            _defaultHttpWorkerService = new DefaultHttpWorkerService(_httpClient, new OptionsWrapper<HttpWorkerOptions>(_httpWorkerOptions), _testLogger, _testEnvironment, new OptionsWrapper<ScriptJobHostOptions>(_scriptJobHostOptions), _mockHttpProxyService.Object);
            var testScriptInvocationContext = HttpWorkerTestUtilities.GetScriptInvocationContext(TestFunctionName, _testInvocationId, _functionLogger);
            await _defaultHttpWorkerService.ProcessDefaultInvocationRequest(testScriptInvocationContext);
            InvalidOperationException recodedEx = await Assert.ThrowsAsync<InvalidOperationException>(async () => await testScriptInvocationContext.ResultSource.Task);
            Assert.Contains("Hello World", recodedEx.Message);
            Assert.Contains("StatusCode: 200", recodedEx.Message);
        }

        [Fact]
        public async Task ProcessDefaultInvocationRequest_InvalidMediaType_Throws()
        {
            var handlerMock = new Mock<HttpMessageHandler>(MockBehavior.Strict);

            handlerMock.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
                .Callback<HttpRequestMessage, CancellationToken>((request, token) => RequestHandler(request))
                .ReturnsAsync(HttpWorkerTestUtilities.GetHttpResponseMessageWithStringContent());

            _httpClient = new HttpClient(handlerMock.Object);
            _defaultHttpWorkerService = new DefaultHttpWorkerService(_httpClient, new OptionsWrapper<HttpWorkerOptions>(_httpWorkerOptions), _testLogger, _testEnvironment, new OptionsWrapper<ScriptJobHostOptions>(_scriptJobHostOptions), _mockHttpProxyService.Object);
            var testScriptInvocationContext = HttpWorkerTestUtilities.GetScriptInvocationContext(TestFunctionName, _testInvocationId, _testLogger);
            await _defaultHttpWorkerService.ProcessDefaultInvocationRequest(testScriptInvocationContext);
            InvalidOperationException recodedEx = await Assert.ThrowsAsync<InvalidOperationException>(async () => await testScriptInvocationContext.ResultSource.Task);
            Assert.True(recodedEx.InnerException is UnsupportedMediaTypeException);
        }

        [Fact]
        public async Task ProcessDefaultInvocationRequest_BadRequestResponse_Throws()
        {
            var handlerMock = new Mock<HttpMessageHandler>(MockBehavior.Strict);

            handlerMock.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
                .Callback<HttpRequestMessage, CancellationToken>((request, token) => RequestHandler(request))
                .ReturnsAsync(new HttpResponseMessage
                {
                    StatusCode = HttpStatusCode.BadRequest
                });

            _httpClient = new HttpClient(handlerMock.Object);
            _defaultHttpWorkerService = new DefaultHttpWorkerService(_httpClient, new OptionsWrapper<HttpWorkerOptions>(_httpWorkerOptions), _testLogger, _testEnvironment, new OptionsWrapper<ScriptJobHostOptions>(_scriptJobHostOptions), _mockHttpProxyService.Object);
            var testScriptInvocationContext = HttpWorkerTestUtilities.GetScriptInvocationContext(TestFunctionName, _testInvocationId, _testLogger);
            await _defaultHttpWorkerService.ProcessDefaultInvocationRequest(testScriptInvocationContext);
            await Assert.ThrowsAsync<HttpRequestException>(async () => await testScriptInvocationContext.ResultSource.Task);
        }

        [Theory]
        [MemberData(nameof(TestLogs))]
        internal void ProcessOutputLogs_Succeeds(HttpScriptInvocationResult httpScriptInvocationResult)
        {
            var handlerMock = new Mock<HttpMessageHandler>(MockBehavior.Strict);

            handlerMock.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
                .Callback<HttpRequestMessage, CancellationToken>((request, token) => RequestHandler(request))
                .ReturnsAsync(HttpWorkerTestUtilities.GetValidHttpResponseMessage());

            _httpClient = new HttpClient(handlerMock.Object);
            _defaultHttpWorkerService = new DefaultHttpWorkerService(_httpClient, new OptionsWrapper<HttpWorkerOptions>(_httpWorkerOptions), _testLogger, _testEnvironment, new OptionsWrapper<ScriptJobHostOptions>(_scriptJobHostOptions), _mockHttpProxyService.Object);
            _defaultHttpWorkerService.ProcessLogsFromHttpResponse(HttpWorkerTestUtilities.GetScriptInvocationContext(TestFunctionName, _testInvocationId, _functionLogger), httpScriptInvocationResult);
            var testLogs = _functionLogger.GetLogMessages();
            if (httpScriptInvocationResult.Logs != null && httpScriptInvocationResult.Logs.Any())
            {
                Assert.True(testLogs.Count() == httpScriptInvocationResult.Logs?.Count());
                Assert.True(testLogs.All(m => m.FormattedMessage.Contains("test log")));
            }
        }

        [Theory]
        [InlineData("someFuntionName", CustomHandlerType.Http, true, "/")]
        [InlineData("someFuntionName", CustomHandlerType.Http, true, "/api/hello", "localhost/api/hello")]
        [InlineData("someFuntionName", CustomHandlerType.Http, false, "someFuntionName")]
        [InlineData("someFuntionName", CustomHandlerType.Http, false, "someFuntionName", "localhost/api/hello")]
        [InlineData("someFuntionName", CustomHandlerType.None, true, "someFuntionName")]
        [InlineData("someFuntionName", CustomHandlerType.None, true, "someFuntionName", "localhost/api/hello")]
        [InlineData("someFuntionName", CustomHandlerType.None, false, "someFuntionName")]
        [InlineData("someFuntionName", CustomHandlerType.None, false, "someFuntionName", "localhost/api/hello")]
        internal void TestPathValue(string functionName, CustomHandlerType type, bool enableForwardingHttpRequest, string expectedValue, string hostValue = "localhost")
        {
            HttpRequest testHttpRequest = HttpWorkerTestUtilities.GetTestHttpRequest(hostValue);
            HttpWorkerOptions testOptions = new HttpWorkerOptions
            {
                Type = type,
                EnableForwardingHttpRequest = enableForwardingHttpRequest,
            };
            DefaultHttpWorkerService defaultHttpWorkerService = new DefaultHttpWorkerService(new HttpClient(), new OptionsWrapper<HttpWorkerOptions>(testOptions), _testLogger, _testEnvironment, new OptionsWrapper<ScriptJobHostOptions>(_scriptJobHostOptions), _mockHttpProxyService.Object);
            string actualValue = defaultHttpWorkerService.GetPathValue(testOptions, functionName, testHttpRequest);
            Assert.Equal(actualValue, expectedValue);
        }

        [Fact]
        public async Task IsWorkerReady_Returns_False()
        {
            var handlerMock = new Mock<HttpMessageHandler>(MockBehavior.Strict);

            handlerMock.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
                .Callback<HttpRequestMessage, CancellationToken>((request, token) => RequestHandler(request))
                .Throws(new HttpRequestException("Invalid http worker service", new SocketException()));

            _httpClient = new HttpClient(handlerMock.Object);
            _defaultHttpWorkerService = new DefaultHttpWorkerService(_httpClient, new OptionsWrapper<HttpWorkerOptions>(_httpWorkerOptions), _testLogger, _testEnvironment, new OptionsWrapper<ScriptJobHostOptions>(_scriptJobHostOptions), _mockHttpProxyService.Object);

            bool workerReady = await _defaultHttpWorkerService.IsWorkerReady(CancellationToken.None);
            Assert.False(workerReady);

            var testLogs = _testLogger.GetLogMessages();
            Assert.True(testLogs.All(m => m.FormattedMessage.Contains("Invalid http worker service")));
        }

        [Fact]
        public async Task IsWorkerReady_Returns_True()
        {
            var handlerMock = new Mock<HttpMessageHandler>(MockBehavior.Strict);

            handlerMock.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
                .Callback<HttpRequestMessage, CancellationToken>((request, token) => RequestHandler(request))
                .ReturnsAsync(HttpWorkerTestUtilities.GetValidHttpResponseMessage());

            _httpClient = new HttpClient(handlerMock.Object);
            _defaultHttpWorkerService = new DefaultHttpWorkerService(_httpClient, new OptionsWrapper<HttpWorkerOptions>(_httpWorkerOptions), _testLogger, _testEnvironment, new OptionsWrapper<ScriptJobHostOptions>(_scriptJobHostOptions), _mockHttpProxyService.Object);

            bool workerReady = await _defaultHttpWorkerService.IsWorkerReady(CancellationToken.None);
            Assert.True(workerReady);
        }

        [Fact]
        public async Task ProxyInvocationRequest_Success()
        {
            var testUri = new Uri("http://localhost:7071/api/test");
            var testInvocationId = Guid.NewGuid();
            var testFunctionName = "TestFunction";

            // When there is a simple HttpTrigger and EnableHttpProxyingRequest is set to true proxy, proxying service should be called and invocation result set to true upon completion
            var testScriptInvocationContext = HttpWorkerTestUtilities.GetSimpleHttpTriggerScriptInvocationContext(testFunctionName, testInvocationId, _functionLogger);
            var mockHttpClient = new Mock<HttpClient>();
            HttpWorkerOptions testOptions = new HttpWorkerOptions
            {
                EnableProxyingHttpRequest = true
            };

            var mockHttpRequest = SetUpMockHttpRequestForProxying();

            // Add the mocked HttpRequest to the ScriptInvocationContext
            testScriptInvocationContext.Inputs = new List<(string Name, DataType Type, object Val)>
            {
                ("req", DataType.Undefined, mockHttpRequest.Object)
            };

            testScriptInvocationContext.Inputs = new List<(string Name, DataType Type, object Val)> { ("req", DataType.Undefined, mockHttpRequest.Object) };

            _mockHttpProxyService
                .Setup(m => m.StartForwarding(testScriptInvocationContext, It.IsAny<Uri>()))
                .Verifiable();

            _mockHttpProxyService
                .Setup(m => m.EnsureSuccessfulForwardingAsync(testScriptInvocationContext))
                .Returns(Task.CompletedTask)
                .Verifiable();

            _defaultHttpWorkerService = new DefaultHttpWorkerService(
                mockHttpClient.Object,
                new OptionsWrapper<HttpWorkerOptions>(testOptions),
                _testLogger,
                _testEnvironment,
                new OptionsWrapper<ScriptJobHostOptions>(_scriptJobHostOptions),
                _mockHttpProxyService.Object);

            await _defaultHttpWorkerService.InvokeAsync(testScriptInvocationContext);

            _mockHttpProxyService.Verify(m => m.StartForwarding(testScriptInvocationContext, It.IsAny<Uri>()), Times.Once);
            _mockHttpProxyService.Verify(m => m.EnsureSuccessfulForwardingAsync(testScriptInvocationContext), Times.Once);
            Assert.True(testScriptInvocationContext.ResultSource.Task.IsCompletedSuccessfully);
        }

        [Fact]
        public async Task ProxyInvocationRequest_SetsFunctionNameHeader()
        {
            var request = SetUpMockHttpRequestForProxying().Object;
            request.Headers["x-ms-function-name"] = "client-function-name";

            await InvokeWithProxyHeadersAsync(request, headers =>
                Assert.Equal(TestFunctionName, headers["x-ms-function-name"].ToString()));
        }

        [Fact]
        public async Task ProxyInvocationRequest_ForwardsHostTraceContext()
        {
            var request = SetUpMockHttpRequestForProxying().Object;
            request.Headers["traceparent"] = ClientTraceParent;
            request.Headers["tracestate"] = "client=value";
            request.Headers["Request-Id"] = "client-id";

            using var activity = new Activity("HostRequest").SetIdFormat(ActivityIdFormat.W3C).SetParentId(ClientTraceParent);
            activity.TraceStateString = "host=value";
            activity.Start();

            await InvokeWithProxyHeadersAsync(request, headers =>
            {
                Assert.Equal(activity.Id, headers["traceparent"].ToString());
                Assert.Equal(activity.TraceStateString, headers["tracestate"].ToString());
                Assert.False(headers.ContainsKey("Request-Id"));
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ProxyInvocationRequest_KeepsClientTraceContext_WithoutW3CActivity(bool hierarchicalActivity)
        {
            var request = SetUpMockHttpRequestForProxying().Object;
            request.Headers["traceparent"] = ClientTraceParent;
            request.Headers["tracestate"] = "client=value";
            request.Headers["Request-Id"] = "client-id";

            var previousActivity = Activity.Current;
            Activity.Current = null;
            using var activity = hierarchicalActivity ? new Activity("HostRequest").SetIdFormat(ActivityIdFormat.Hierarchical).Start() : null;
            try
            {
                await InvokeWithProxyHeadersAsync(request, headers =>
                {
                    Assert.Equal(ClientTraceParent, headers["traceparent"].ToString());
                    Assert.Equal("client=value", headers["tracestate"].ToString());
                    Assert.Equal("client-id", headers["Request-Id"].ToString());
                });
            }
            finally
            {
                activity?.Stop();
                Activity.Current = previousActivity;
            }
        }

        [Fact]
        public async Task ProxyInvocationRequest_ThrowsException_WhenHttpRequestIsMissing()
        {
            var mockHttpClient = new Mock<HttpClient>();
            var testInvocationId = Guid.NewGuid();
            var testFunctionName = "TestFunction";
            var testScriptInvocationContext = HttpWorkerTestUtilities.GetSimpleHttpTriggerScriptInvocationContext(testFunctionName, testInvocationId, _functionLogger);

            _defaultHttpWorkerService = new DefaultHttpWorkerService(
                mockHttpClient.Object,
                new OptionsWrapper<HttpWorkerOptions>(_httpWorkerOptions),
                _testLogger,
                _testEnvironment,
                new OptionsWrapper<ScriptJobHostOptions>(_scriptJobHostOptions),
                _mockHttpProxyService.Object);

            await _defaultHttpWorkerService.ProxyInvocationRequest(testScriptInvocationContext);

            Assert.True(testScriptInvocationContext.ResultSource.Task.IsFaulted);
            Assert.IsType<InvalidOperationException>(testScriptInvocationContext.ResultSource.Task.Exception.InnerException);
            Assert.Equal("Cannot proxy the HttpTrigger function TestFunction without an input of type HttpRequest.", testScriptInvocationContext.ResultSource.Task.Exception.InnerException.Message);
        }

        [Fact]
        public async Task ProxyInvocationRequest_HandlesForwardingError()
        {
            var mockHttpClient = new Mock<HttpClient>();
            var testUri = new Uri("http://localhost:7071/api/test");
            var testInvocationId = Guid.NewGuid();
            var testFunctionName = "TestFunction";
            var testScriptInvocationContext = HttpWorkerTestUtilities.GetSimpleHttpTriggerScriptInvocationContext(testFunctionName, testInvocationId, _functionLogger);

            var mockHttpRequest = SetUpMockHttpRequestForProxying();

            // Add the mocked HttpRequest to the ScriptInvocationContext
            testScriptInvocationContext.Inputs = new List<(string Name, DataType Type, object Val)>
            {
                ("req", DataType.Undefined, mockHttpRequest.Object)
            };

            testScriptInvocationContext.Inputs = new List<(string Name, DataType Type, object Val)> { ("req", DataType.Undefined, mockHttpRequest.Object) };

            _mockHttpProxyService
                .Setup(m => m.StartForwarding(testScriptInvocationContext, It.IsAny<Uri>()))
                .Verifiable();

            _mockHttpProxyService
                .Setup(m => m.EnsureSuccessfulForwardingAsync(testScriptInvocationContext))
                .ThrowsAsync(new HttpForwardingException("Forwarding failed"))
                .Verifiable();

            _defaultHttpWorkerService = new DefaultHttpWorkerService(
                mockHttpClient.Object,
                new OptionsWrapper<HttpWorkerOptions>(_httpWorkerOptions),
                _testLogger,
                _testEnvironment,
                new OptionsWrapper<ScriptJobHostOptions>(_scriptJobHostOptions),
                _mockHttpProxyService.Object);

            await _defaultHttpWorkerService.ProxyInvocationRequest(testScriptInvocationContext);

            _mockHttpProxyService.Verify(m => m.StartForwarding(testScriptInvocationContext, It.IsAny<Uri>()), Times.Once);
            _mockHttpProxyService.Verify(m => m.EnsureSuccessfulForwardingAsync(testScriptInvocationContext), Times.Once);
            Assert.True(testScriptInvocationContext.ResultSource.Task.IsFaulted);
            Assert.IsType<HttpForwardingException>(testScriptInvocationContext.ResultSource.Task.Exception.InnerException);
        }

        [Theory]
        [InlineData(false, 500, false)]
        [InlineData(true, 499, false)]
        [InlineData(true, 500, true)]
        [InlineData(true, 503, true)]
        public async Task ProxyInvocationRequest_FailInvocationOnServerError(bool failOnServerError, int statusCode, bool expectFaulted)
        {
            var testScriptInvocationContext = HttpWorkerTestUtilities.GetSimpleHttpTriggerScriptInvocationContext("TestFunction", Guid.NewGuid(), _functionLogger);
            var mockHttpRequest = SetUpMockHttpRequestForProxying();
            var mockResponse = new Mock<HttpResponse>();
            mockResponse.SetupGet(r => r.StatusCode).Returns(statusCode);
            Mock.Get(mockHttpRequest.Object.HttpContext).SetupGet(c => c.Response).Returns(mockResponse.Object);
            testScriptInvocationContext.Inputs = new List<(string Name, DataType Type, object Val)> { ("req", DataType.Undefined, mockHttpRequest.Object) };

            _mockHttpProxyService.Setup(m => m.StartForwarding(testScriptInvocationContext, It.IsAny<Uri>()));
            _mockHttpProxyService.Setup(m => m.EnsureSuccessfulForwardingAsync(testScriptInvocationContext)).Returns(Task.CompletedTask);

            var testOptions = new HttpWorkerOptions
            {
                EnableProxyingHttpRequest = true,
                Http = new CustomHandlerHttpOptions { FailInvocationOnServerError = failOnServerError }
            };

            _defaultHttpWorkerService = new DefaultHttpWorkerService(
                new Mock<HttpClient>().Object,
                new OptionsWrapper<HttpWorkerOptions>(testOptions),
                _testLogger,
                _testEnvironment,
                new OptionsWrapper<ScriptJobHostOptions>(_scriptJobHostOptions),
                _mockHttpProxyService.Object);

            await _defaultHttpWorkerService.InvokeAsync(testScriptInvocationContext);

            Assert.Equal(expectFaulted, testScriptInvocationContext.ResultSource.Task.IsFaulted);
            if (expectFaulted)
            {
                var exception = Assert.IsType<HttpWorkerServerErrorException>(testScriptInvocationContext.ResultSource.Task.Exception.InnerException);
                Assert.Equal(statusCode, exception.StatusCode);
            }
        }

        private async void ValidateDefaultInvocationRequest(HttpRequestMessage httpRequestMessage)
        {
            Assert.Contains($"{HttpWorkerConstants.UserAgentHeaderValue}/{ScriptHost.Version}", httpRequestMessage.Headers.UserAgent.ToString());
            Assert.Equal(_testInvocationId.ToString(), httpRequestMessage.Headers.GetValues(HttpWorkerConstants.InvocationIdHeaderName).Single());
            Assert.Equal(ScriptHost.Version, httpRequestMessage.Headers.GetValues(HttpWorkerConstants.HostVersionHeaderName).Single());
            Assert.Equal(httpRequestMessage.RequestUri.ToString(), $"http://127.0.0.1:{_defaultPort}/{TestFunctionName}");

            HttpScriptInvocationContext httpScriptInvocationContext = await httpRequestMessage.Content.ReadAsAsync<HttpScriptInvocationContext>();

            // Verify Metadata
            var expectedMetadata = HttpWorkerTestUtilities.GetScriptInvocationBindingData();
            Assert.Equal(expectedMetadata.Count(), httpScriptInvocationContext.Metadata.Count());
            foreach (var key in expectedMetadata.Keys)
            {
                if (expectedMetadata[key] is DateTime)
                {
                    Assert.Equal(DateTime.Parse(expectedMetadata[key].ToString()), httpScriptInvocationContext.Metadata[key]);
                }
                else if (expectedMetadata[key] is DateTimeOffset)
                {
                    Assert.Equal(DateTimeOffset.Parse(expectedMetadata[key].ToString()), httpScriptInvocationContext.Metadata[key]);
                }
                else
                {
                    Assert.Equal(JsonConvert.SerializeObject(expectedMetadata[key]), httpScriptInvocationContext.Metadata[key]);
                }
            }

            // Verify Data
            var expectedData = HttpWorkerTestUtilities.GetScriptInvocationInputs();
            Assert.Equal(expectedData.Count(), httpScriptInvocationContext.Data.Count());
            foreach (var item in expectedData)
            {
                Assert.True(httpScriptInvocationContext.Data.Keys.Contains(item.Name));
                Assert.Equal(JsonConvert.SerializeObject(item.Val), httpScriptInvocationContext.Data[item.Name]);
            }
        }

        private async void ValidateeSimpleHttpTriggerSentAsDefaultInvocationRequest(HttpRequestMessage httpRequestMessage)
        {
            Assert.Contains($"{HttpWorkerConstants.UserAgentHeaderValue}/{ScriptHost.Version}", httpRequestMessage.Headers.UserAgent.ToString());
            Assert.Equal(_testInvocationId.ToString(), httpRequestMessage.Headers.GetValues(HttpWorkerConstants.InvocationIdHeaderName).Single());
            Assert.Equal(ScriptHost.Version, httpRequestMessage.Headers.GetValues(HttpWorkerConstants.HostVersionHeaderName).Single());
            Assert.Equal(httpRequestMessage.RequestUri.ToString(), $"http://127.0.0.1:{_defaultPort}/{TestFunctionName}");

            HttpScriptInvocationContext httpScriptInvocationContext = await httpRequestMessage.Content.ReadAsAsync<HttpScriptInvocationContext>();

            // Verify Metadata
            var expectedMetadata = HttpWorkerTestUtilities.GetScriptInvocationBindingData();
            Assert.Equal(expectedMetadata.Count(), httpScriptInvocationContext.Metadata.Count());
            foreach (var key in expectedMetadata.Keys)
            {
                Assert.Equal(JsonConvert.SerializeObject(expectedMetadata[key]), httpScriptInvocationContext.Metadata[key]);
            }

            // Verify Data
            Assert.True(httpScriptInvocationContext.Data.Keys.Contains("testInputReq"));
            JObject resultHttpReq = JObject.FromObject(httpScriptInvocationContext.Data["testInputReq"]);
            JObject expectedHttpRequest = await HttpWorkerTestUtilities.GetTestHttpRequest().GetRequestAsJObject();
            Assert.True(JToken.DeepEquals(expectedHttpRequest, resultHttpReq));
        }

        private async void ValidateSimpleHttpTriggerInvocationRequest(HttpRequestMessage httpRequestMessage)
        {
            Assert.Contains($"{HttpWorkerConstants.UserAgentHeaderValue}/{ScriptHost.Version}", httpRequestMessage.Headers.UserAgent.ToString());
            Assert.Equal(_testInvocationId.ToString(), httpRequestMessage.Headers.GetValues(HttpWorkerConstants.InvocationIdHeaderName).Single());
            Assert.Equal(ScriptHost.Version, httpRequestMessage.Headers.GetValues(HttpWorkerConstants.HostVersionHeaderName).Single());
            Assert.Equal($"http://127.0.0.1:{_defaultPort}/{TestFunctionName}{HttpWorkerTestUtilities.QueryParamString}", httpRequestMessage.RequestUri.AbsoluteUri);
            Assert.Equal(HttpWorkerTestUtilities.AcceptHeaderValue, httpRequestMessage.Headers.GetValues(HeaderNames.Accept).FirstOrDefault());
            Assert.Equal(HttpWorkerTestUtilities.UTF8AcceptCharset, httpRequestMessage.Headers.GetValues(HeaderNames.AcceptCharset).FirstOrDefault());
            var content = await httpRequestMessage.Content.ReadAsStringAsync();
            Assert.Equal($"\"{HttpWorkerTestUtilities.HttpContentStringValue}\"", content);
        }

        private void RequestHandler(HttpRequestMessage httpRequestMessage)
        {
            //used for tests that do not need request validation
        }

        private async Task InvokeWithProxyHeadersAsync(HttpRequest request, Action<IHeaderDictionary> assertHeaders)
        {
            var invocation = HttpWorkerTestUtilities.GetSimpleHttpTriggerScriptInvocationContext(TestFunctionName, _testInvocationId, _functionLogger);
            invocation.Inputs = new List<(string Name, DataType Type, object Val)> { ("req", DataType.Undefined, request) };
            _mockHttpProxyService.Setup(m => m.StartForwarding(invocation, It.IsAny<Uri>()))
                .Callback(() => assertHeaders(request.Headers));
            _mockHttpProxyService.Setup(m => m.EnsureSuccessfulForwardingAsync(invocation)).Returns(Task.CompletedTask);

            _httpWorkerOptions.EnableProxyingHttpRequest = true;
            using var httpClient = new HttpClient();
            var service = new DefaultHttpWorkerService(
                httpClient, new OptionsWrapper<HttpWorkerOptions>(_httpWorkerOptions), _testLogger,
                _testEnvironment, new OptionsWrapper<ScriptJobHostOptions>(_scriptJobHostOptions), _mockHttpProxyService.Object);

            await service.InvokeAsync(invocation);
            await invocation.ResultSource.Task;
            _mockHttpProxyService.Verify(m => m.StartForwarding(invocation, It.IsAny<Uri>()), Times.Once);
        }

        private Mock<HttpRequest> SetUpMockHttpRequestForProxying()
        {
            var mockHttpRequest = new Mock<HttpRequest>();
            var mockHttpContext = new Mock<HttpContext>();
            var headers = new HeaderDictionary();
            mockHttpRequest.SetupGet(r => r.Headers).Returns(headers);
            mockHttpRequest.SetupGet(r => r.HttpContext).Returns(mockHttpContext.Object);
            mockHttpContext.Setup(mockHttpContext => mockHttpContext.Items.ContainsKey(ScriptConstants.AzureFunctionsHttpTriggerContext)).Returns(true);

            return mockHttpRequest;
        }
    }
}
