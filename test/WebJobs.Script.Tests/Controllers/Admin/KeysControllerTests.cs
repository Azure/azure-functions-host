// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.IO.Abstractions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Azure.WebJobs.Extensions.Http;
using Microsoft.Azure.WebJobs.Script.Config;
using Microsoft.Azure.WebJobs.Script.Description;
using Microsoft.Azure.WebJobs.Script.Eventing;
using Microsoft.Azure.WebJobs.Script.WebHost;
using Microsoft.Azure.WebJobs.Script.WebHost.Controllers;
using Microsoft.Azure.WebJobs.Script.WebHost.Management;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Newtonsoft.Json.Linq;
using WebJobs.Script.Tests;
using Xunit;

namespace Microsoft.Azure.WebJobs.Script.Tests
{
    public class KeysControllerTests : IDisposable
    {
        private readonly ScriptSettingsManager _settingsManager;
        private readonly TempDirectory _secretsDirectory = new TempDirectory();
        private Collection<FunctionDescriptor> _testFunctions;
        private Dictionary<string, Collection<string>> _testFunctionErrors;
        private KeysController _testController;
        private Mock<ISecretManager> _secretsManagerMock;
        private Mock<IFunctionsSyncManager> _functionsSyncManagerMock;

        public KeysControllerTests()
        {
            _settingsManager = ScriptSettingsManager.Instance;
            _testFunctions = new Collection<FunctionDescriptor>();
            _testFunctionErrors = new Dictionary<string, Collection<string>>();

            string rootScriptPath = @"c:\test\functions";
            var eventManager = new Mock<IScriptEventManager>();
            var mockRouter = new Mock<IWebJobsRouter>();

            var settings = new ScriptApplicationHostOptions()
            {
                ScriptPath = rootScriptPath,
                SecretsPath = _secretsDirectory.Path
            };
            _secretsManagerMock = new Mock<ISecretManager>(MockBehavior.Strict);

            var fileSystem = new Mock<IFileSystem>();
            var fileBase = new Mock<FileBase>();
            var dirBase = new Mock<DirectoryBase>();

            fileSystem.SetupGet(f => f.File).Returns(fileBase.Object);
            fileBase.Setup(f => f.ReadAllText(Path.Combine(rootScriptPath, "TestFunction1", ScriptConstants.FunctionMetadataFileName))).Returns("{}");
            fileBase.Setup(f => f.ReadAllText(Path.Combine(rootScriptPath, "TestFunction2", ScriptConstants.FunctionMetadataFileName))).Returns("{}");
            fileBase.Setup(f => f.ReadAllText(Path.Combine(rootScriptPath, "DNE", ScriptConstants.FunctionMetadataFileName))).Throws(new DirectoryNotFoundException());

            _functionsSyncManagerMock = new Mock<IFunctionsSyncManager>(MockBehavior.Strict);
            _functionsSyncManagerMock.Setup(p => p.TrySyncTriggersAsync(false)).ReturnsAsync(new TriggersOperationResult { Success = true });
            _functionsSyncManagerMock.Setup(p => p.TryNotifyPlatformTriggersStoreAsync()).ReturnsAsync(new TriggersOperationResult { Success = true });

            var hostManagerMock = new Mock<IScriptHostManager>(MockBehavior.Strict);
            hostManagerMock.SetupGet(p => p.State).Returns(ScriptHostState.Running);

            var metadataManagerMock = new Mock<IFunctionMetadataManager>(MockBehavior.Strict);
            FunctionMetadata metadata = null;
            metadataManagerMock.Setup(m => m.TryGetFunctionMetadata("FunctionWithoutFile", out metadata, false)).Returns(true);
            metadataManagerMock.Setup(m => m.TryGetFunctionMetadata("TestFunction1", out metadata, false)).Returns(true);
            // Function that has a physical file, but is loaded (safety net).
            metadataManagerMock.Setup(m => m.TryGetFunctionMetadata("TestFunction2", out metadata, false)).Returns(false);
            metadataManagerMock.Setup(m => m.TryGetFunctionMetadata("DNE", out metadata, false)).Returns(false);

            _testController = new KeysController(new OptionsWrapper<ScriptApplicationHostOptions>(settings), new TestSecretManagerProvider(_secretsManagerMock.Object), new LoggerFactory(), fileSystem.Object, _functionsSyncManagerMock.Object, metadataManagerMock.Object, hostManagerMock.Object);

            var keys = new Dictionary<string, string>
            {
                { "key1", "secret1" }
            };
            _secretsManagerMock.Setup(p => p.GetFunctionSecretsAsync("TestFunction1")).ReturnsAsync(keys);

            keys = new Dictionary<string, string>
            {
                { "key1", "secret1" }
            };
            _secretsManagerMock.Setup(p => p.GetFunctionSecretsAsync("TestFunction2")).ReturnsAsync(keys);

            keys = new Dictionary<string, string>
            {
                { "key1", "secret1" }
            };
            _secretsManagerMock.Setup(p => p.GetFunctionSecretsAsync("FunctionWithoutFile")).ReturnsAsync(keys);

            _secretsManagerMock.Setup(p => p.GetFunctionSecretsAsync("DNE")).ReturnsAsync((IDictionary<string, string>)null);

            SetHttpContext();
        }

        [Fact]
        public async Task GetKeys_ReturnsKeys()
        {
            ObjectResult result = (ObjectResult)await _testController.Get("TestFunction1");

            var content = (JObject)result.Value;
            var keys = content["keys"];
            Assert.Equal("key1", keys[0]["name"]);
            Assert.Equal("secret1", keys[0]["value"]);
        }

        [Fact]
        public async Task GetKeys_NoFileFunction_ReturnsKeys()
        {
            ObjectResult result = (ObjectResult)await _testController.Get("FunctionWithoutFile");

            var content = (JObject)result.Value;
            var keys = content["keys"];
            Assert.Equal("key1", keys[0]["name"]);
            Assert.Equal("secret1", keys[0]["value"]);
        }

        [Fact]
        public async Task GetKeys_NotAFunction_ReturnsNotFound()
        {
            var result = (StatusCodeResult)await _testController.Get("DNE");

            Assert.Equal(StatusCodes.Status404NotFound, result.StatusCode);
        }

        [Fact]
        public async Task GetKeys_NotAKey_ReturnsNotFound()
        {
            var result = (StatusCodeResult)await _testController.Get("TestFunction1", "dne");

            Assert.Equal(StatusCodes.Status404NotFound, result.StatusCode);
        }

        [Fact]
        public async Task PutKey_NotAFunction_ReturnsNotFound()
        {
            var key = new Key("key2", "secret2");

            var result = (StatusCodeResult)(await _testController.Put("DNE", key.Name, key));
            Assert.Equal(StatusCodes.Status404NotFound, result.StatusCode);

            _functionsSyncManagerMock.Verify(p => p.TrySyncTriggersAsync(false), Times.Never);
        }

        [Fact]
        public async Task PutKey_Succeeds()
        {
            var key = new Key("key2", "secret2");
            var keyOperationResult = new KeyOperationResult(key.Value, OperationResult.Updated);
            _secretsManagerMock.Setup(p => p.AddOrUpdateFunctionSecretAsync(key.Name, key.Value, "TestFunction1", ScriptSecretsType.Function)).ReturnsAsync(keyOperationResult);

            ObjectResult result = (ObjectResult)await _testController.Put("TestFunction1", key.Name, key);
            var content = (JObject)result.Value;
            Assert.Equal("key2", content["name"]);
            Assert.Equal("secret2", content["value"]);

            _functionsSyncManagerMock.Verify(p => p.TrySyncTriggersAsync(false), Times.Once);
        }

        [Theory]
        [InlineData("key1", false)]
        [InlineData("_key1", false)]
        [InlineData("_master", true)]
        [InlineData("_MASter", true)]
        public async Task DeleteKey_Tests(string keyName, bool invalidKey)
        {
            _secretsManagerMock.Setup(p => p.DeleteSecretAsync(keyName, "TestFunction1", ScriptSecretsType.Function)).ReturnsAsync(true);

            if (invalidKey)
            {
                var result = (BadRequestObjectResult)(await _testController.Delete("TestFunction1", keyName));
                Assert.Equal("Cannot delete System Key.", result.Value);

                _functionsSyncManagerMock.Verify(p => p.TrySyncTriggersAsync(false), Times.Never);
            }
            else
            {
                var result = (StatusCodeResult)(await _testController.Delete("TestFunction1", keyName));
                Assert.Equal(StatusCodes.Status204NoContent, result.StatusCode);

                _functionsSyncManagerMock.Verify(p => p.TrySyncTriggersAsync(false), Times.Once);
            }
        }

        [Fact]
        public async Task DeleteKey_NotAFunction_ReturnsNotFound()
        {
            var result = (StatusCodeResult)(await _testController.Delete("DNE", "key2"));
            Assert.Equal(StatusCodes.Status404NotFound, result.StatusCode);

            _functionsSyncManagerMock.Verify(p => p.TrySyncTriggersAsync(false), Times.Never);
        }

        [Fact]
        public async Task DeleteKey_NotAKey_ReturnsNotFound()
        {
            _secretsManagerMock.Setup(p => p.DeleteSecretAsync("dne", "TestFunction1", ScriptSecretsType.Function)).ReturnsAsync(false);

            var result = (StatusCodeResult)(await _testController.Delete("TestFunction1", "dne"));
            Assert.Equal(StatusCodes.Status404NotFound, result.StatusCode);

            _functionsSyncManagerMock.Verify(p => p.TrySyncTriggersAsync(false), Times.Never);
        }

        [Theory]
        [InlineData(OperationResult.Created)]
        [InlineData(OperationResult.Updated)]
        public async Task PutKey_PlatformStoreFailed_ReturnsInternalServerError(OperationResult operationResult)
        {
            var key = new Key("key2", "secret2");
            _secretsManagerMock.Setup(p => p.AddOrUpdateFunctionSecretAsync(key.Name, key.Value, "TestFunction1", ScriptSecretsType.Function))
                .ReturnsAsync(new KeyOperationResult(key.Value, operationResult));
            SetupPlatformStoreFailed();

            var result = (ObjectResult)await _testController.Put("TestFunction1", key.Name, key);

            Assert.Equal(StatusCodes.Status500InternalServerError, result.StatusCode);
            Assert.Equal("Platform triggers store failed.", result.Value);
        }

        [Fact]
        public async Task DeleteKey_PlatformStoreFailed_ReturnsInternalServerError()
        {
            _secretsManagerMock.Setup(p => p.DeleteSecretAsync("key1", "TestFunction1", ScriptSecretsType.Function)).ReturnsAsync(true);
            SetupPlatformStoreFailed();

            var result = (ObjectResult)await _testController.Delete("TestFunction1", "key1");

            Assert.Equal(StatusCodes.Status500InternalServerError, result.StatusCode);
        }

        [Theory]
        [InlineData(false, StatusCodes.Status404NotFound)]
        [InlineData(true, StatusCodes.Status500InternalServerError)]
        public async Task DeleteKey_NotFound_RepeatsPlatformStore(bool storeFailed, int expectedStatus)
        {
            _secretsManagerMock.Setup(p => p.DeleteSecretAsync("key1", "TestFunction1", ScriptSecretsType.Function)).ReturnsAsync(false);
            _functionsSyncManagerMock.Setup(p => p.TryNotifyPlatformTriggersStoreAsync())
                .ReturnsAsync(new TriggersOperationResult { Success = !storeFailed, PlatformStoreFailed = storeFailed, Error = storeFailed ? "Platform didn't store the triggers payload." : null });

            var result = (IStatusCodeActionResult)await _testController.Delete("TestFunction1", "key1");

            // Only the platform store is repeated; nothing is published to Antares.
            Assert.Equal(expectedStatus, result.StatusCode);
            _functionsSyncManagerMock.Verify(p => p.TryNotifyPlatformTriggersStoreAsync(), Times.Once);
            _functionsSyncManagerMock.Verify(p => p.TrySyncTriggersAsync(false), Times.Never);
        }

        private void SetupPlatformStoreFailed()
        {
            _functionsSyncManagerMock.Setup(p => p.TrySyncTriggersAsync(false))
                .ReturnsAsync(new TriggersOperationResult { Success = false, PlatformStoreFailed = true, Error = "Platform triggers store failed." });
        }

        [Theory]
        [InlineData("../etc/passwd")]
        [InlineData("..\\windows\\system32")]
        [InlineData("func/../../secret")]
        [InlineData("host")]
        [InlineData("")]
        [InlineData("123startsWithDigit")]
        [InlineData("-startsWithDash")]
        [InlineData("has spaces")]
        [InlineData("has!special@chars")]
        public async Task GetKeys_InvalidFunctionName_ReturnsNotFound(string functionName)
        {
            var result = (StatusCodeResult)await _testController.Get(functionName);

            Assert.Equal(StatusCodes.Status404NotFound, result.StatusCode);
        }

        [Theory]
        [InlineData("../etc/passwd")]
        [InlineData("..\\windows\\system32")]
        [InlineData("func/../../secret")]
        [InlineData("host")]
        [InlineData("")]
        [InlineData("123startsWithDigit")]
        [InlineData("-startsWithDash")]
        [InlineData("has spaces")]
        [InlineData("has!special@chars")]
        public async Task PutKey_InvalidFunctionName_ReturnsNotFound(string functionName)
        {
            var key = new Key("key1", "secret1");

            var result = (StatusCodeResult)(await _testController.Put(functionName, key.Name, key));
            Assert.Equal(StatusCodes.Status404NotFound, result.StatusCode);

            _functionsSyncManagerMock.Verify(p => p.TrySyncTriggersAsync(false), Times.Never);
        }

        [Theory]
        [InlineData("../etc/passwd")]
        [InlineData("..\\windows\\system32")]
        [InlineData("func/../../secret")]
        [InlineData("host")]
        [InlineData("")]
        [InlineData("123startsWithDigit")]
        [InlineData("-startsWithDash")]
        [InlineData("has spaces")]
        [InlineData("has!special@chars")]
        public async Task DeleteKey_InvalidFunctionName_ReturnsNotFound(string functionName)
        {
            var result = (StatusCodeResult)(await _testController.Delete(functionName, "key1"));
            Assert.Equal(StatusCodes.Status404NotFound, result.StatusCode);

            _functionsSyncManagerMock.Verify(p => p.TrySyncTriggersAsync(false), Times.Never);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                _secretsDirectory.Dispose();
            }
        }

        public void Dispose()
        {
            // Do not change this code. Put cleanup code in Dispose(bool disposing) above.
            Dispose(true);
        }

        private void SetHttpContext()
        {
            var httpContext = new DefaultHttpContext();
            httpContext.Request.Host = new HostString("local");
            httpContext.Request.Path = "/admin/functions/keys/key2";
            httpContext.Request.Method = "Get";
            httpContext.Request.IsHttps = true;
            _testController.ControllerContext.HttpContext = httpContext;
        }
    }
}