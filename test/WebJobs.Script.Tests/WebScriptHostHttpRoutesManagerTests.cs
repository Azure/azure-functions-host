// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System.Collections.ObjectModel;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Azure.WebJobs.Extensions.Http;
using Microsoft.Azure.WebJobs.Script.Description;
using Microsoft.Azure.WebJobs.Script.WebHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Microsoft.Azure.WebJobs.Script.Tests
{
    public class WebScriptHostHttpRoutesManagerTests
    {
        [Theory]
        [InlineData("GET", "/health", "health")]
        [InlineData("GET", "/api/items/42", "get-item")]
        [InlineData("POST", "/health", "app")]
        [InlineData("GET", "/other", "app")]
        public async Task InitializeHttpFunctionRoutes_MapsSpecificRoutesBeforeCatchAll(string method, string path, string expectedFunction)
        {
            var router = new WebJobsRouter(Mock.Of<IInlineConstraintResolver>());
            var host = new Mock<IScriptJobHost>();
            host.Setup(h => h.Functions).Returns(new Collection<FunctionDescriptor>
            {
                CreateHttpFunction("app", "{*path}"),
                CreateHttpFunction("get-item", "api/items/{id}", "get"),
                CreateHttpFunction("health", "health", "get"),
            });
            var manager = new WebScriptHostHttpRoutesManager(Options.Create(new HttpOptions { RoutePrefix = string.Empty }), router, NullLoggerFactory.Instance, new TestEnvironment());

            manager.InitializeHttpFunctionRoutes(host.Object);

            var routeContext = await RouteAsync(router, method, path);

            Assert.Equal(expectedFunction, routeContext.RouteData.DataTokens[HttpExtensionConstants.FunctionNameRouteTokenKey]);
        }

        [Fact]
        public async Task InitializeHttpFunctionRoutes_MapsRouteThatCannotBeRanked()
        {
            var router = new WebJobsRouter(Mock.Of<IInlineConstraintResolver>());
            var host = new Mock<IScriptJobHost>();
            host.Setup(h => h.Functions).Returns(new Collection<FunctionDescriptor> { CreateHttpFunction("tilde", "~foo") });
            var manager = new WebScriptHostHttpRoutesManager(Options.Create(new HttpOptions { RoutePrefix = "api" }), router, NullLoggerFactory.Instance, new TestEnvironment());

            manager.InitializeHttpFunctionRoutes(host.Object);

            var routeContext = await RouteAsync(router, "GET", "/api/~foo");
            Assert.Equal("tilde", routeContext.RouteData.DataTokens[HttpExtensionConstants.FunctionNameRouteTokenKey]);
        }

        private static async Task<RouteContext> RouteAsync(WebJobsRouter router, string method, string path)
        {
            var httpContext = new DefaultHttpContext
            {
                RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider()
            };
            httpContext.Request.Method = method;
            httpContext.Request.Path = path;
            var routeContext = new RouteContext(httpContext);
            await router.RouteAsync(routeContext);
            return routeContext;
        }

        private static FunctionDescriptor CreateHttpFunction(string name, string route, params string[] methods)
        {
            var function = new Mock<FunctionDescriptor>(name, null, new FunctionMetadata { Name = name }, new Collection<ParameterDescriptor>(), null, null, null) { CallBase = true };
            function.Setup(f => f.HttpTriggerAttribute).Returns(new HttpTriggerAttribute(methods.Length == 0 ? null : methods) { Route = route });
            return function.Object;
        }
    }
}
