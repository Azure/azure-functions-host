// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Google.Protobuf;
using Microsoft.Azure.WebJobs.Script.Grpc;
using Microsoft.Azure.WebJobs.Script.Grpc.Messages;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Azure.Functions.Rpc.Client.Tests;

public sealed partial class WorkerChannelRegistryTests
{
    [Fact]
    public async Task ExtensionPayload_CreatesPrivateRootAndDeletesItOnDisposal()
    {
        await using WorkerExtensionPayloadManager payloads = new(NullLogger<WorkerExtensionPayloadManager>.Instance);
        RegistryHarness harness = new(null, payloads);
        await using WorkerChannelRegistry registry = harness.Registry;
        ChannelControl worker = new("worker") { ExtensionPayloadCapability = "1" };
        harness.Enqueue(worker);

        await registry.LinkAsync(worker.Id, CreateEndpoint(worker.Id)).WaitAsync(TestTimeout);
        await SupplyPayloadAsync(worker, "assembly");
        await registry.WaitForFirstInitializedAsync().WaitAsync(TestTimeout);

        string root = Path.GetDirectoryName(payloads.DirectoryPath);
        Assert.StartsWith("azure-functions-extension-payload-", Path.GetFileName(root), StringComparison.Ordinal);
        if (!OperatingSystem.IsWindows())
        {
            UnixFileMode permissions = File.GetUnixFileMode(root);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, permissions);
        }

        await registry.DisposeAsync();
        await payloads.DisposeAsync();
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task ExtensionPayload_LockedFileDoesNotFailShutdown()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Mock<ILogger<WorkerExtensionPayloadManager>> logger = new();
        logger.Setup(value => value.IsEnabled(LogLevel.Warning)).Returns(true);
        await using WorkerExtensionPayloadManager payloads = new(logger.Object);
        RegistryHarness harness = new(null, payloads);
        await using WorkerChannelRegistry registry = harness.Registry;
        ChannelControl worker = new("worker") { ExtensionPayloadCapability = "1" };
        harness.Enqueue(worker);

        await registry.LinkAsync(worker.Id, CreateEndpoint(worker.Id)).WaitAsync(TestTimeout);
        await SupplyPayloadAsync(worker, "assembly");
        await registry.WaitForFirstInitializedAsync().WaitAsync(TestTimeout);
        string root = Path.GetDirectoryName(payloads.DirectoryPath);

        try
        {
            using (FileStream locked = new(Path.Combine(payloads.DirectoryPath, ".azurefunctions", "binding.dll"),
                FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                await registry.DisposeAsync();
                await payloads.DisposeAsync();
                await payloads.DisposeAsync();
                Assert.True(Directory.Exists(root));
                logger.Verify(value => value.Log(
                    LogLevel.Warning,
                    It.Is<EventId>(eventId => eventId.Id == 1),
                    It.IsAny<It.IsAnyType>(),
                    It.IsAny<Exception>(),
                    It.IsAny<Func<It.IsAnyType, Exception, string>>()), Times.Once);
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ExtensionPayload_LockedAttemptDoesNotRejectSelectedSource()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Mock<ILogger<WorkerExtensionPayloadManager>> logger = new();
        logger.Setup(value => value.IsEnabled(LogLevel.Information)).Returns(true);
        logger.Setup(value => value.IsEnabled(LogLevel.Warning)).Returns(true);
        await using WorkerExtensionPayloadManager payloads = new(logger.Object);
        RegistryHarness harness = new(null, payloads);
        await using WorkerChannelRegistry registry = harness.Registry;
        ChannelControl worker = new("worker") { ExtensionPayloadCapability = "1" };
        harness.Enqueue(worker);
        string root = null;
        string attempt = null;
        FileStream locked = null;
        // The success log runs after source selection but before attempt cleanup.
        logger.Setup(value => value.Log(
            LogLevel.Information,
            It.Is<EventId>(eventId => eventId.Id == 0),
            It.IsAny<It.IsAnyType>(),
            It.IsAny<Exception>(),
            It.IsAny<Func<It.IsAnyType, Exception, string>>()))
            .Callback(new InvocationAction(_ =>
            {
                root = Path.GetDirectoryName(payloads.DirectoryPath);
                attempt = Assert.Single(Directory.GetDirectories(root),
                    path => !string.Equals(path, payloads.DirectoryPath, StringComparison.OrdinalIgnoreCase));
                locked = new(Path.Combine(attempt, "payload.zip"), FileMode.Open, FileAccess.Read, FileShare.Read);
            }));

        try
        {
            await registry.LinkAsync(worker.Id, CreateEndpoint(worker.Id)).WaitAsync(TestTimeout);
            await SupplyPayloadAsync(worker, "assembly");

            Assert.Same(worker.Channel, await registry.WaitForFirstInitializedAsync().WaitAsync(TestTimeout));
            Assert.True(registry.TryGetInitializedChannel(worker.Id, out _));
            Assert.Equal("assembly", await File.ReadAllTextAsync(Path.Combine(payloads.DirectoryPath, ".azurefunctions", "binding.dll")));
            Assert.NotNull(locked);
            Assert.True(Directory.Exists(attempt));
            logger.Verify(value => value.Log(
                LogLevel.Warning,
                It.Is<EventId>(eventId => eventId.Id == 2),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception, string>>()), Times.Once);
        }
        finally
        {
            locked?.Dispose();
        }

        await registry.DisposeAsync();
        await payloads.DisposeAsync();
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task ExtensionPayload_LinkReturnsBeforeTransferAndAnotherValidWorkerCanUnblockStartup()
    {
        await using WorkerExtensionPayloadManager payloads = new(NullLogger<WorkerExtensionPayloadManager>.Instance);
        RegistryHarness harness = new(null, payloads);
        await using WorkerChannelRegistry registry = harness.Registry;
        Task<WorkerChannel> initialized = registry.WaitForFirstInitializedAsync();
        Task<WorkerChannel> secondWaiter = registry.WaitForFirstInitializedAsync();
        using CancellationTokenSource cancellation = new();
        Task<WorkerChannel> canceledWaiter = registry.WaitForFirstInitializedAsync(cancellation.Token);
        ChannelControl invalid = new("invalid") { ExtensionPayloadCapability = "1" };
        harness.Enqueue(invalid);
        await registry.LinkAsync(invalid.Id, CreateEndpoint(invalid.Id)).WaitAsync(TestTimeout);
        StreamingMessage rejectedRequest = await invalid.Transport.Requests.ReadAsync().AsTask().WaitAsync(TestTimeout);
        Assert.False(initialized.IsCompleted);
        Assert.False(secondWaiter.IsCompleted);
        Assert.False(registry.TryGetInitializedChannel(invalid.Id, out _));
        Assert.Empty(registry.GetInitializedChannels());
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledWaiter.WaitAsync(TestTimeout));
        await invalid.Transport.SendResponseAsync(new()
        {
            RequestId = rejectedRequest.RequestId,
            ExtensionPayloadResponse = new() { Result = new() { Status = StatusResult.Types.Status.Failure } },
        });
        await invalid.DisposeStarted.WaitAsync(TestTimeout);
        Assert.False(initialized.IsCompleted);
        Assert.False(secondWaiter.IsCompleted);

        ChannelControl valid = new("valid") { ExtensionPayloadCapability = "1" };
        harness.Enqueue(valid);
        await registry.LinkAsync(valid.Id, CreateEndpoint(valid.Id)).WaitAsync(TestTimeout);
        await SupplyPayloadAsync(valid, "assembly");
        Assert.Same(valid.Channel, await initialized.WaitAsync(TestTimeout));
        Assert.Same(valid.Channel, await secondWaiter.WaitAsync(TestTimeout));
        Assert.True(registry.TryGetInitializedChannel(valid.Id, out WorkerChannel channel));
        Assert.Same(valid.Channel, channel);
        Assert.Same(valid.Channel, Assert.Single(registry.GetInitializedChannels()));
        Assert.True(File.Exists(Path.Combine(payloads.DirectoryPath, "extensions.json")));
        Assert.True(File.Exists(Path.Combine(payloads.DirectoryPath, ".azurefunctions", "binding.dll")));
        RpcClientExtensionPathProvider paths = new(payloads);
        Assert.False(paths.UseExtensionBundles);
        Assert.True(paths.TryResolveExtensionsMetadataPath("unused", out string metadata, out string probing));
        Assert.Equal(payloads.DirectoryPath, metadata);
        Assert.Equal(Path.Combine(payloads.DirectoryPath, ".azurefunctions"), probing);
    }

    [Fact]
    public async Task ExtensionPayload_UnsafeManifestDoesNotSelectSourceAndAnotherWorkerCanInitialize()
    {
        await using WorkerExtensionPayloadManager payloads = new(NullLogger<WorkerExtensionPayloadManager>.Instance);
        RegistryHarness harness = new(null, payloads);
        await using WorkerChannelRegistry registry = harness.Registry;
        Task<WorkerChannel> initialized = registry.WaitForFirstInitializedAsync();
        ChannelControl invalid = new("invalid") { ExtensionPayloadCapability = "1" };
        harness.Enqueue(invalid);
        await registry.LinkAsync(invalid.Id, CreateEndpoint(invalid.Id)).WaitAsync(TestTimeout);
        StreamingMessage request = await invalid.Transport.Requests.ReadAsync().AsTask().WaitAsync(TestTimeout);
        await SendPayloadAsync(invalid, request, "assembly",
            """{"extensions":[{"typeName":"Binding.Startup, binding","hintPath":"../outside.dll"}]}""");
        await invalid.DisposeStarted.WaitAsync(TestTimeout);

        Assert.Null(payloads.DirectoryPath);
        Assert.False(initialized.IsCompleted);

        ChannelControl valid = new("valid") { ExtensionPayloadCapability = "1" };
        harness.Enqueue(valid);
        await registry.LinkAsync(valid.Id, CreateEndpoint(valid.Id)).WaitAsync(TestTimeout);
        await SupplyPayloadAsync(valid, "assembly");

        Assert.Same(valid.Channel, await initialized.WaitAsync(TestTimeout));
        Assert.True(File.Exists(Path.Combine(payloads.DirectoryPath, "extensions.json")));
    }

    [Fact]
    public async Task ExtensionPayload_RejectedArchiveDoesNotLogWorkerFileNames()
    {
        await using WorkerExtensionPayloadManager payloads = new(NullLogger<WorkerExtensionPayloadManager>.Instance);
        RegistryHarness harness = new(null, payloads);
        await using WorkerChannelRegistry registry = harness.Registry;
        ChannelControl worker = new("worker") { ExtensionPayloadCapability = "1" };
        harness.Enqueue(worker);
        await registry.LinkAsync(worker.Id, CreateEndpoint(worker.Id)).WaitAsync(TestTimeout);
        StreamingMessage request = await worker.Transport.Requests.ReadAsync().AsTask().WaitAsync(TestTimeout);

        using MemoryStream bytes = new();
        using (ZipArchive archive = new(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            archive.CreateEntry(".azurefunctions/customer-private-name.dll");
            archive.CreateEntry(".azurefunctions/customer-private-name.dll");
        }

        byte[] payload = bytes.ToArray();
        await worker.Transport.SendResponseAsync(new()
        {
            RequestId = request.RequestId,
            ExtensionPayloadResponse = new() { Chunk = ByteString.CopyFrom(payload) },
        });
        await worker.Transport.SendResponseAsync(new()
        {
            RequestId = request.RequestId,
            ExtensionPayloadResponse = new() { Offset = (ulong)payload.Length, Result = new() { Status = StatusResult.Types.Status.Success } },
        });
        await worker.DisposeStarted.WaitAsync(TestTimeout);

        var log = Assert.Single(harness.Logger.Invocations.Where(call =>
            call.Method.Name == nameof(ILogger.Log) && call.Arguments[1] is EventId { Id: 14 }));
        Assert.Null(log.Arguments[3]);
        Assert.DoesNotContain("customer-private-name", log.Arguments[2].ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ExtensionPayload_ConcurrentCandidatesSelectConfigurationFromSuccessfulSource(int firstOutcome)
    {
        await using WorkerExtensionPayloadManager payloads = new(NullLogger<WorkerExtensionPayloadManager>.Instance);
        RegistryHarness harness = new(null, payloads);
        await using WorkerChannelRegistry registry = harness.Registry;
        ChannelControl first = new("first") { ExtensionPayloadCapability = "1", HostConfiguration = CreateHostConfiguration("first") };
        ChannelControl second = new("second") { ExtensionPayloadCapability = "1", HostConfiguration = CreateHostConfiguration("second") };
        harness.Enqueue(first);
        harness.Enqueue(second);

        await registry.LinkAsync(first.Id, CreateEndpoint(first.Id)).WaitAsync(TestTimeout);
        StreamingMessage firstRequest = await first.Transport.Requests.ReadAsync().AsTask().WaitAsync(TestTimeout);
        await registry.LinkAsync(second.Id, CreateEndpoint(second.Id)).WaitAsync(TestTimeout);
        Assert.Throws<InvalidOperationException>(() => registry.GetConfigurationSource());
        Assert.Empty(registry.GetInitializedChannels());
        Assert.False(second.Transport.Requests.TryRead(out _));
        Assert.DoesNotContain(harness.ConfigurationTelemetry, entry =>
            string.Equals(entry.EventName, "HostConfigurationSourceEvaluated", StringComparison.Ordinal));

        if (firstOutcome != 0)
        {
            if (firstOutcome == 1)
            {
                await first.Transport.SendResponseAsync(new()
                {
                    RequestId = firstRequest.RequestId,
                    ExtensionPayloadResponse = new() { Result = new() { Status = StatusResult.Types.Status.Failure } },
                });
            }
            else
            {
                first.Complete();
            }

            await first.DisposeStarted.WaitAsync(TestTimeout);
            Assert.Throws<InvalidOperationException>(() => registry.GetConfigurationSource());
            await SupplyPayloadAsync(second, "second");
        }
        else
        {
            await SendPayloadAsync(first, firstRequest, "first");
        }

        await WaitUntilAsync(() => registry.TryGetInitializedChannel(second.Id, out _));
        string winner = firstOutcome == 0 ? "first" : "second";
        var selected = Assert.Single(harness.ConfigurationTelemetry, entry =>
            string.Equals(entry.EventName, "HostConfigurationSourceEvaluated", StringComparison.Ordinal)
            && string.Equals((string)entry.Fields["Outcome"], "Selected", StringComparison.Ordinal));
        Assert.Equal(winner, selected.Fields["WorkerId"]);
        Assert.Equal(winner, ReadHostConfiguration(registry)["AzureFunctionsJobHost:marker"]);
        Assert.Equal(winner, await File.ReadAllTextAsync(Path.Combine(payloads.DirectoryPath, ".azurefunctions", "binding.dll")));
        Assert.False(second.Transport.Requests.TryRead(out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExtensionPayload_NonAdvertisingCandidateSelectsItsOwnConfiguration(bool suppliesConfiguration)
    {
        await using WorkerExtensionPayloadManager payloads = new(NullLogger<WorkerExtensionPayloadManager>.Instance);
        RegistryHarness harness = new(null, payloads);
        await using WorkerChannelRegistry registry = harness.Registry;
        ChannelControl worker = new("worker") { HostConfiguration = suppliesConfiguration ? CreateHostConfiguration("worker") : null };
        harness.Enqueue(worker);

        await registry.LinkAsync(worker.Id, CreateEndpoint(worker.Id)).WaitAsync(TestTimeout);
        await registry.WaitForFirstInitializedAsync().WaitAsync(TestTimeout);

        if (suppliesConfiguration)
        {
            Assert.Equal("worker", ReadHostConfiguration(registry)["AzureFunctionsJobHost:marker"]);
        }
        else
        {
            Assert.Null(registry.GetConfigurationSource());
        }
        Assert.Null(payloads.DirectoryPath);
        Assert.False(worker.Transport.Requests.TryRead(out _));
    }

    [Fact]
    public async Task WaitForFirstInitializedAsync_RequiresTheCompletePayloadBeforePublishingTheChannel()
    {
        await using WorkerExtensionPayloadManager payloads = new(NullLogger<WorkerExtensionPayloadManager>.Instance);
        RegistryHarness harness = new(null, payloads);
        await using WorkerChannelRegistry registry = harness.Registry;
        Task<WorkerChannel> initialized = registry.WaitForFirstInitializedAsync();
        ChannelControl worker = new("worker") { ExtensionPayloadCapability = "1" };
        harness.Enqueue(worker);

        WorkerLinkResult link = await registry.LinkAsync(worker.Id, CreateEndpoint(worker.Id)).WaitAsync(TestTimeout);
        StreamingMessage request = await worker.Transport.Requests.ReadAsync().AsTask().WaitAsync(TestTimeout);
        Assert.Same(worker.Channel, link.Channel);
        byte[] payload = CreatePayload("assembly");
        await worker.Transport.SendResponseAsync(new()
        {
            RequestId = request.RequestId,
            ExtensionPayloadResponse = new() { Chunk = ByteString.CopyFrom(payload) },
        });

        Assert.False(initialized.IsCompleted);
        Assert.False(registry.TryGetInitializedChannel(worker.Id, out _));
        Assert.Empty(registry.GetInitializedChannels());
        Assert.Null(payloads.DirectoryPath);
        await worker.Transport.SendResponseAsync(new()
        {
            RequestId = request.RequestId,
            ExtensionPayloadResponse = new() { Offset = (ulong)payload.Length, Result = new() { Status = StatusResult.Types.Status.Success } },
        });

        Assert.Same(worker.Channel, await initialized.WaitAsync(TestTimeout));
        Assert.True(registry.TryGetInitializedChannel(worker.Id, out WorkerChannel channel));
        Assert.Same(worker.Channel, channel);
        Assert.Same(worker.Channel, Assert.Single(registry.GetInitializedChannels()));
        Assert.Equal("assembly", await File.ReadAllTextAsync(Path.Combine(payloads.DirectoryPath, ".azurefunctions", "binding.dll")));
    }

    [Fact]
    public async Task WaitForFirstInitializedAsync_NonAdvertisingWorkerUsesTheExistingSourceWithoutATransfer()
    {
        PayloadClock clock = new();
        await using WorkerExtensionPayloadManager payloads = new(NullLogger<WorkerExtensionPayloadManager>.Instance, clock.Provider);
        RegistryHarness harness = new(null, payloads);
        await using WorkerChannelRegistry registry = harness.Registry;
        Task<WorkerChannel> initialized = registry.WaitForFirstInitializedAsync();
        ChannelControl worker = new("worker");
        harness.Enqueue(worker);

        await registry.LinkAsync(worker.Id, CreateEndpoint(worker.Id)).WaitAsync(TestTimeout);

        Assert.Same(worker.Channel, await initialized.WaitAsync(TestTimeout));
        Assert.True(registry.TryGetInitializedChannel(worker.Id, out _));
        Assert.Same(worker.Channel, Assert.Single(registry.GetInitializedChannels()));
        Assert.Null(payloads.DirectoryPath);
        Assert.False(worker.Transport.Requests.TryRead(out _));
        Assert.False(clock.Deadlines.Reader.TryRead(out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExtensionPayload_TimeoutRejectsTheSupplierAndAnotherCandidateUnblocksStartup(bool sendChunk)
    {
        PayloadClock clock = new();
        await using WorkerExtensionPayloadManager payloads = new(NullLogger<WorkerExtensionPayloadManager>.Instance, clock.Provider);
        RegistryHarness harness = new(null, payloads);
        await using WorkerChannelRegistry registry = harness.Registry;
        Task<WorkerChannel> initialized = registry.WaitForFirstInitializedAsync();
        ChannelControl stalled = new("stalled") { ExtensionPayloadCapability = "1" };
        ChannelControl replacement = new("replacement") { ExtensionPayloadCapability = "1" };
        harness.Enqueue(stalled);
        harness.Enqueue(replacement);
        await registry.LinkAsync(stalled.Id, CreateEndpoint(stalled.Id)).WaitAsync(TestTimeout);
        StreamingMessage request = await stalled.Transport.Requests.ReadAsync().AsTask().WaitAsync(TestTimeout);
        (Action expire, Mock<ITimer> timer) = await clock.Deadlines.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout);
        if (sendChunk)
        {
            await stalled.Transport.SendResponseAsync(new()
            {
                RequestId = request.RequestId,
                ExtensionPayloadResponse = new() { Chunk = ByteString.CopyFrom(CreatePayload("incomplete")) },
            });
        }

        await registry.LinkAsync(replacement.Id, CreateEndpoint(replacement.Id)).WaitAsync(TestTimeout);
        Assert.False(initialized.IsCompleted);
        Assert.False(replacement.Transport.Requests.TryRead(out _));

        expire();
        await stalled.DisposeStarted.WaitAsync(TestTimeout);
        await SupplyPayloadAsync(replacement, "replacement");

        Assert.Same(replacement.Channel, await initialized.WaitAsync(TestTimeout));
        Assert.False(registry.TryGetInitializedChannel(stalled.Id, out _));
        Assert.Equal(1, stalled.DisposeCount);
        Assert.Equal("replacement", await File.ReadAllTextAsync(Path.Combine(payloads.DirectoryPath, ".azurefunctions", "binding.dll")));
        Assert.Equal(payloads.DirectoryPath, Assert.Single(Directory.GetFileSystemEntries(Path.GetDirectoryName(payloads.DirectoryPath))));
        Assert.False(stalled.Transport.Requests.TryRead(out _));
        timer.Verify(value => value.Dispose(), Times.AtLeastOnce());
    }

    [Fact]
    public async Task ExtensionPayload_DeadlineStartsAfterAcquisitionAndReportsTimeout()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), WorkerExtensionPayloadManager.AcquisitionTimeout);
        PayloadClock clock = new();
        await using WorkerExtensionPayloadManager payloads = new(NullLogger<WorkerExtensionPayloadManager>.Instance, clock.Provider);
        RegistryHarness harness = new();
        await using WorkerChannelRegistry registry = harness.Registry;
        ChannelControl first = new("first") { ExtensionPayloadCapability = "1" };
        ChannelControl second = new("second") { ExtensionPayloadCapability = "1" };
        harness.Enqueue(first);
        harness.Enqueue(second);
        await registry.LinkAsync(first.Id, CreateEndpoint(first.Id)).WaitAsync(TestTimeout);
        await registry.LinkAsync(second.Id, CreateEndpoint(second.Id)).WaitAsync(TestTimeout);

        Task firstPreparation = payloads.PrepareAsync(first.Channel, CancellationToken.None);
        await first.Transport.Requests.ReadAsync().AsTask().WaitAsync(TestTimeout);
        (Action expire, Mock<ITimer> firstTimer) = await clock.Deadlines.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout);
        Task secondPreparation = payloads.PrepareAsync(second.Channel, CancellationToken.None);
        Assert.False(clock.Deadlines.Reader.TryRead(out _));
        Assert.False(secondPreparation.IsCompleted);

        expire();
        TimeoutException exception = await Assert.ThrowsAsync<TimeoutException>(() => firstPreparation.WaitAsync(TestTimeout));
        Assert.IsAssignableFrom<OperationCanceledException>(exception.InnerException);
        Assert.Contains(first.Id, exception.Message, StringComparison.Ordinal);
        Assert.Null(payloads.DirectoryPath);
        var (_, secondTimer) = await clock.Deadlines.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout);
        await SupplyPayloadAsync(second, "replacement");
        await secondPreparation.WaitAsync(TestTimeout);

        Assert.Equal("replacement", await File.ReadAllTextAsync(Path.Combine(payloads.DirectoryPath, ".azurefunctions", "binding.dll")));
        firstTimer.Verify(value => value.Dispose(), Times.AtLeastOnce());
        secondTimer.Verify(value => value.Dispose(), Times.AtLeastOnce());
    }

    [Fact]
    public async Task ExtensionPayload_DisposalWaitsForPreparationAndRejectsQueuedCandidates()
    {
        await using WorkerExtensionPayloadManager payloads = new(NullLogger<WorkerExtensionPayloadManager>.Instance);
        RegistryHarness harness = new();
        await using WorkerChannelRegistry registry = harness.Registry;
        ChannelControl first = new("first") { ExtensionPayloadCapability = "1" };
        ChannelControl second = new("second") { ExtensionPayloadCapability = "1" };
        harness.Enqueue(first);
        harness.Enqueue(second);
        await registry.LinkAsync(first.Id, CreateEndpoint(first.Id)).WaitAsync(TestTimeout);
        await registry.LinkAsync(second.Id, CreateEndpoint(second.Id)).WaitAsync(TestTimeout);

        using CancellationTokenSource cancellation = new();
        Task firstPreparation = payloads.PrepareAsync(first.Channel, cancellation.Token);
        await first.Transport.Requests.ReadAsync().AsTask().WaitAsync(TestTimeout);
        Task disposal = payloads.DisposeAsync().AsTask();
        Task secondPreparation = payloads.PrepareAsync(second.Channel, CancellationToken.None);
        Assert.False(disposal.IsCompleted);

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstPreparation.WaitAsync(TestTimeout));
        await disposal.WaitAsync(TestTimeout);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => secondPreparation.WaitAsync(TestTimeout));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => payloads.PrepareAsync(second.Channel, CancellationToken.None));
        Assert.False(second.Transport.Requests.TryRead(out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExtensionPayload_CallerCancellationIsNotReportedAsTimeout(bool deadlineAlsoExpires)
    {
        PayloadClock clock = new();
        await using WorkerExtensionPayloadManager payloads = new(NullLogger<WorkerExtensionPayloadManager>.Instance, clock.Provider);
        RegistryHarness harness = new();
        await using WorkerChannelRegistry registry = harness.Registry;
        ChannelControl worker = new("worker") { ExtensionPayloadCapability = "1" };
        harness.Enqueue(worker);
        await registry.LinkAsync(worker.Id, CreateEndpoint(worker.Id)).WaitAsync(TestTimeout);
        using CancellationTokenSource cancellation = new();
        Task preparation = payloads.PrepareAsync(worker.Channel, cancellation.Token);
        await worker.Transport.Requests.ReadAsync().AsTask().WaitAsync(TestTimeout);
        (Action expire, Mock<ITimer> timer) = await clock.Deadlines.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout);
        using CancellationTokenRegistration registration = deadlineAlsoExpires ? cancellation.Token.Register(expire) : default;

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preparation.WaitAsync(TestTimeout));

        Assert.Null(payloads.DirectoryPath);
        timer.Verify(value => value.Dispose(), Times.AtLeastOnce());
    }

    [Fact]
    public async Task ExtensionPathsWithoutASelectedDirectoryPreserveLegacyBehavior()
    {
        await using WorkerExtensionPayloadManager payloads = new(NullLogger<WorkerExtensionPayloadManager>.Instance);
        RpcClientExtensionPathProvider paths = new(payloads);

        Assert.True(paths.UseExtensionBundles);
        Assert.False(paths.TryResolveExtensionsMetadataPath(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), out _, out _));
    }

    [Fact]
    public async Task ExtensionPayload_UnlinkCancelsPendingTransferAndAllowsShutdown()
    {
        await using WorkerExtensionPayloadManager payloads = new(NullLogger<WorkerExtensionPayloadManager>.Instance);
        RegistryHarness harness = new(null, payloads);
        await using WorkerChannelRegistry registry = harness.Registry;
        ChannelControl worker = new("worker") { ExtensionPayloadCapability = "1" };
        harness.Enqueue(worker);
        await registry.LinkAsync(worker.Id, CreateEndpoint(worker.Id)).WaitAsync(TestTimeout);
        StreamingMessage request = await worker.Transport.Requests.ReadAsync().AsTask().WaitAsync(TestTimeout);
        Assert.Equal(StreamingMessage.ContentOneofCase.ExtensionPayloadRequest, request.ContentCase);

        Assert.True(await registry.UnlinkAsync(worker.Id).WaitAsync(TestTimeout));
        await registry.DisposeAsync().AsTask().WaitAsync(TestTimeout);
        await payloads.DisposeAsync().AsTask().WaitAsync(TestTimeout);
        Assert.False(registry.TryGetInitializedChannel(worker.Id, out _));
        Assert.Null(payloads.DirectoryPath);
    }

    [Fact]
    public async Task ExtensionPayload_ShutdownCancelsActiveAndWaitingCandidates()
    {
        await using WorkerExtensionPayloadManager payloads = new(NullLogger<WorkerExtensionPayloadManager>.Instance);
        RegistryHarness harness = new(null, payloads);
        await using WorkerChannelRegistry registry = harness.Registry;
        Task<WorkerChannel> initialized = registry.WaitForFirstInitializedAsync();
        ChannelControl first = new("first") { ExtensionPayloadCapability = "1" };
        ChannelControl second = new("second") { ExtensionPayloadCapability = "1" };
        harness.Enqueue(first);
        harness.Enqueue(second);
        await registry.LinkAsync(first.Id, CreateEndpoint(first.Id)).WaitAsync(TestTimeout);
        StreamingMessage request = await first.Transport.Requests.ReadAsync().AsTask().WaitAsync(TestTimeout);
        Assert.Equal(StreamingMessage.ContentOneofCase.ExtensionPayloadRequest, request.ContentCase);
        await registry.LinkAsync(second.Id, CreateEndpoint(second.Id)).WaitAsync(TestTimeout);

        await registry.DisposeAsync().AsTask().WaitAsync(TestTimeout);
        await payloads.DisposeAsync().AsTask().WaitAsync(TestTimeout);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => initialized.WaitAsync(TestTimeout));
        Assert.Null(payloads.DirectoryPath);
        Assert.Equal(1, first.DisposeCount);
        Assert.Equal(1, second.DisposeCount);
        Assert.False(first.Transport.Requests.TryRead(out _));
        Assert.False(second.Transport.Requests.TryRead(out _));
    }

    [Fact]
    public async Task ExtensionPayload_CancellationDoesNotSendAnotherProtocolMessage()
    {
        RegistryHarness harness = new();
        await using WorkerChannelRegistry registry = harness.Registry;
        ChannelControl worker = new("worker");
        harness.Enqueue(worker);
        await registry.LinkAsync(worker.Id, CreateEndpoint(worker.Id)).WaitAsync(TestTimeout);
        using MemoryStream destination = new();
        using CancellationTokenSource cancellation = new();
        RpcClientWorkerChannel channel = Assert.IsType<RpcClientWorkerChannel>(worker.Channel);
        Task transfer = channel.ReceiveExtensionPayloadAsync(destination, cancellation.Token);
        StreamingMessage request = await worker.Transport.Requests.ReadAsync().AsTask().WaitAsync(TestTimeout);
        Assert.Equal(StreamingMessage.ContentOneofCase.ExtensionPayloadRequest, request.ContentCase);

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transfer.WaitAsync(TestTimeout));
        Assert.True(await registry.UnlinkAsync(worker.Id).WaitAsync(TestTimeout));
        Assert.False(worker.Transport.Requests.TryRead(out _));
    }

    [Fact]
    public async Task ExtensionPayload_SubsequentWorkerUsesSelectedSourceWithoutATransfer()
    {
        PayloadClock clock = new();
        await using WorkerExtensionPayloadManager payloads = new(NullLogger<WorkerExtensionPayloadManager>.Instance, clock.Provider);
        RegistryHarness harness = new(null, payloads);
        await using WorkerChannelRegistry registry = harness.Registry;
        ChannelControl first = new("first") { ExtensionPayloadCapability = "1" };
        harness.Enqueue(first);
        await registry.LinkAsync(first.Id, CreateEndpoint(first.Id)).WaitAsync(TestTimeout);
        await SupplyPayloadAsync(first, "assembly");
        await registry.WaitForFirstInitializedAsync().WaitAsync(TestTimeout);
        var (_, timer) = await clock.Deadlines.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout);
        string source = payloads.DirectoryPath;

        ChannelControl second = new("second") { ExtensionPayloadCapability = "1" };
        harness.Enqueue(second);
        await registry.LinkAsync(second.Id, CreateEndpoint(second.Id)).WaitAsync(TestTimeout);
        await registry.ActivateAsync([], new(), functionTimeout: null);
        await WaitUntilAsync(() => registry.GetReadyChannelsAsync().IsCompletedSuccessfully &&
            registry.GetReadyChannelsAsync().Result.Any(channel => ReferenceEquals(channel, second.Channel)));

        Assert.False(second.Transport.Requests.TryRead(out _));
        Assert.Equal(source, payloads.DirectoryPath);
        Assert.Equal("assembly", await File.ReadAllTextAsync(Path.Combine(source, ".azurefunctions", "binding.dll")));
        Assert.True(registry.TryGetInitializedChannel(first.Id, out _));
        Assert.True(registry.TryGetInitializedChannel(second.Id, out _));
        Assert.Equal(0, second.DisposeCount);

        Assert.True(await registry.UnlinkAsync(first.Id).WaitAsync(TestTimeout));
        Assert.Equal(source, payloads.DirectoryPath);
        Assert.Same(second.Channel, await registry.WaitForFirstInitializedAsync().WaitAsync(TestTimeout));
        Assert.False(second.Transport.Requests.TryRead(out _));
        Assert.False(clock.Deadlines.Reader.TryRead(out _));
        timer.Verify(value => value.Dispose(), Times.AtLeastOnce());
    }

    [Fact]
    public async Task ExtensionPayload_ConcurrentCandidatesShareTheFirstAcceptedSource()
    {
        await using WorkerExtensionPayloadManager payloads = new(NullLogger<WorkerExtensionPayloadManager>.Instance);
        RegistryHarness harness = new();
        await using WorkerChannelRegistry registry = harness.Registry;
        ChannelControl first = new("first") { ExtensionPayloadCapability = "1" };
        ChannelControl second = new("second") { ExtensionPayloadCapability = "1" };
        harness.Enqueue(first);
        harness.Enqueue(second);
        await registry.LinkAsync(first.Id, CreateEndpoint(first.Id)).WaitAsync(TestTimeout);
        await registry.LinkAsync(second.Id, CreateEndpoint(second.Id)).WaitAsync(TestTimeout);
        Task firstPreparation = payloads.PrepareAsync(first.Channel, CancellationToken.None);
        StreamingMessage request = await first.Transport.Requests.ReadAsync().AsTask().WaitAsync(TestTimeout);
        Task secondPreparation = payloads.PrepareAsync(second.Channel, CancellationToken.None);

        Assert.False(secondPreparation.IsCompleted);
        Assert.False(second.Transport.Requests.TryRead(out _));
        await SendPayloadAsync(first, request, "assembly");
        await Task.WhenAll(firstPreparation, secondPreparation).WaitAsync(TestTimeout);

        Assert.False(second.Transport.Requests.TryRead(out _));
        Assert.Equal("assembly", await File.ReadAllTextAsync(Path.Combine(payloads.DirectoryPath, ".azurefunctions", "binding.dll")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExtensionPayload_ConcurrentCandidateRetriesAfterFirstFailure(bool disconnect)
    {
        await using WorkerExtensionPayloadManager payloads = new(NullLogger<WorkerExtensionPayloadManager>.Instance);
        RegistryHarness harness = new();
        await using WorkerChannelRegistry registry = harness.Registry;
        ChannelControl first = new("first") { ExtensionPayloadCapability = "1" };
        ChannelControl second = new("second") { ExtensionPayloadCapability = "1" };
        harness.Enqueue(first);
        harness.Enqueue(second);
        await registry.LinkAsync(first.Id, CreateEndpoint(first.Id)).WaitAsync(TestTimeout);
        await registry.LinkAsync(second.Id, CreateEndpoint(second.Id)).WaitAsync(TestTimeout);
        Task firstPreparation = payloads.PrepareAsync(first.Channel, CancellationToken.None);
        StreamingMessage request = await first.Transport.Requests.ReadAsync().AsTask().WaitAsync(TestTimeout);
        Task secondPreparation = payloads.PrepareAsync(second.Channel, CancellationToken.None);
        if (disconnect)
        {
            first.Complete();
            await Assert.ThrowsAsync<IOException>(() => firstPreparation.WaitAsync(TestTimeout));
        }
        else
        {
            await first.Transport.SendResponseAsync(new()
            {
                RequestId = request.RequestId,
                ExtensionPayloadResponse = new() { Result = new() { Status = StatusResult.Types.Status.Failure } },
            });
            await Assert.ThrowsAsync<InvalidDataException>(() => firstPreparation.WaitAsync(TestTimeout));
        }

        await SupplyPayloadAsync(second, "replacement");
        await secondPreparation.WaitAsync(TestTimeout);

        Assert.Equal("replacement", await File.ReadAllTextAsync(Path.Combine(payloads.DirectoryPath, ".azurefunctions", "binding.dll")));
    }

    [Fact]
    public async Task ExtensionPayload_CanceledCandidateWaitingForSourceDoesNotCancelItsOwner()
    {
        await using WorkerExtensionPayloadManager payloads = new(NullLogger<WorkerExtensionPayloadManager>.Instance);
        RegistryHarness harness = new();
        await using WorkerChannelRegistry registry = harness.Registry;
        ChannelControl first = new("first") { ExtensionPayloadCapability = "1" };
        ChannelControl second = new("second") { ExtensionPayloadCapability = "1" };
        harness.Enqueue(first);
        harness.Enqueue(second);
        await registry.LinkAsync(first.Id, CreateEndpoint(first.Id)).WaitAsync(TestTimeout);
        await registry.LinkAsync(second.Id, CreateEndpoint(second.Id)).WaitAsync(TestTimeout);
        Task firstPreparation = payloads.PrepareAsync(first.Channel, CancellationToken.None);
        StreamingMessage request = await first.Transport.Requests.ReadAsync().AsTask().WaitAsync(TestTimeout);
        using CancellationTokenSource cancellation = new();
        Task secondPreparation = payloads.PrepareAsync(second.Channel, cancellation.Token);

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => secondPreparation.WaitAsync(TestTimeout));
        Assert.False(firstPreparation.IsCompleted);
        Assert.False(second.Transport.Requests.TryRead(out _));
        await SendPayloadAsync(first, request, "assembly");
        await firstPreparation.WaitAsync(TestTimeout);
        await payloads.PrepareAsync(second.Channel, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.False(second.Transport.Requests.TryRead(out _));
        Assert.Equal("assembly", await File.ReadAllTextAsync(Path.Combine(payloads.DirectoryPath, ".azurefunctions", "binding.dll")));
    }

    [Fact]
    public async Task ExtensionPayload_FirstNonAdvertisingWorkerKeepsTheExistingSource()
    {
        await using WorkerExtensionPayloadManager payloads = new(NullLogger<WorkerExtensionPayloadManager>.Instance);
        RegistryHarness harness = new();
        await using WorkerChannelRegistry registry = harness.Registry;
        ChannelControl first = new("first");
        ChannelControl second = new("second") { ExtensionPayloadCapability = "1" };
        harness.Enqueue(first);
        harness.Enqueue(second);
        await registry.LinkAsync(first.Id, CreateEndpoint(first.Id)).WaitAsync(TestTimeout);
        await registry.LinkAsync(second.Id, CreateEndpoint(second.Id)).WaitAsync(TestTimeout);

        await payloads.PrepareAsync(first.Channel, CancellationToken.None).WaitAsync(TestTimeout);
        await payloads.PrepareAsync(second.Channel, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Null(payloads.DirectoryPath);
        Assert.False(first.Transport.Requests.TryRead(out _));
        Assert.False(second.Transport.Requests.TryRead(out _));
    }

    private static async Task SupplyPayloadAsync(ChannelControl control, string assembly)
    {
        StreamingMessage request = await control.Transport.Requests.ReadAsync().AsTask().WaitAsync(TestTimeout);
        await SendPayloadAsync(control, request, assembly);
    }

    private static async Task SendPayloadAsync(ChannelControl control, StreamingMessage request, string assembly, string manifest = null)
    {
        Assert.Equal(StreamingMessage.ContentOneofCase.ExtensionPayloadRequest, request.ContentCase);
        byte[] payload = CreatePayload(assembly, manifest);
        await control.Transport.SendResponseAsync(new()
        {
            RequestId = request.RequestId,
            ExtensionPayloadResponse = new() { Chunk = ByteString.CopyFrom(payload) },
        });
        await control.Transport.SendResponseAsync(new()
        {
            RequestId = request.RequestId,
            ExtensionPayloadResponse = new() { Offset = (ulong)payload.Length, Result = new() { Status = StatusResult.Types.Status.Success } },
        });
    }

    private static byte[] CreatePayload(string assembly, string manifest = null)
    {
        using MemoryStream bytes = new();
        using (ZipArchive archive = new(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (StreamWriter writer = new(archive.CreateEntry("extensions.json").Open(), new UTF8Encoding(false)))
            {
                writer.Write(manifest ?? """{"extensions":[{"typeName":"Binding.Startup, binding","hintPath":"./.azurefunctions/binding.dll"}]}""");
            }

            using StreamWriter content = new(archive.CreateEntry(".azurefunctions/binding.dll").Open(), new UTF8Encoding(false));
            content.Write(assembly);
        }

        return bytes.ToArray();
    }

    private sealed class PayloadClock
    {
        public PayloadClock()
        {
            Mock<TimeProvider> provider = new(MockBehavior.Strict);
            provider.Setup(clock => clock.CreateTimer(
                It.IsAny<TimerCallback>(), It.IsAny<object>(), WorkerExtensionPayloadManager.AcquisitionTimeout, Timeout.InfiniteTimeSpan))
                .Returns((TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period) =>
                {
                    Mock<ITimer> timer = new();
                    Deadlines.Writer.TryWrite((() => callback(state), timer));
                    return timer.Object;
                });
            Provider = provider.Object;
        }

        public TimeProvider Provider { get; }

        public Channel<(Action Expire, Mock<ITimer> Timer)> Deadlines { get; } = Channel.CreateUnbounded<(Action, Mock<ITimer>)>();
    }
}
