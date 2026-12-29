// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Azure.Functions.WorkerProxy.Rpc;
using Azure.Functions.WorkerProxy.State;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Azure.WebJobs.Script.Grpc.Messages;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;
using GrpcRpcException = Grpc.Core.RpcException;

namespace Azure.Functions.WorkerProxy.Tests;

public partial class FunctionRpcRelayTests
{
    private static readonly PodIdentity InProcessRuntimeIdentity = new("runtime-ns", "runtime-pod", new("test-app", 42, "test-stamp"));

    /// <summary>
    /// Attaches the Runtime side directly to the relay, for tests where it is present before assignment. A Runtime cannot
    /// connect to the mTLS listener that early.
    /// </summary>
    private static RelayClient AttachRuntimeInProcess(
        WorkerProxyWebApplicationFactory factory, CancellationToken cancellationToken, PodIdentity? identity = null)
    {
        FunctionRpcRelay relay = factory.Services.GetRequiredService<FunctionRpcRelay>();
        Channel<StreamingMessage> toRelay = Channel.CreateUnbounded<StreamingMessage>();
        Channel<StreamingMessage> fromRelay = Channel.CreateUnbounded<StreamingMessage>();
        Mock<IClientStreamWriter<StreamingMessage>> requests = new();
        requests.Setup(writer => writer.WriteAsync(It.IsAny<StreamingMessage>(), It.IsAny<CancellationToken>()))
            .Returns((StreamingMessage message, CancellationToken token) => toRelay.Writer.WriteAsync(message, token).AsTask());
        requests.Setup(writer => writer.CompleteAsync()).Returns(Task.CompletedTask).Callback(() => toRelay.Writer.Complete());
        _ = AttachAsync();

        return new RelayClient(channel: null, new(requests.Object, CreateMessageReader(fromRelay.Reader), Task.FromResult(new Metadata()),
            () => Status.DefaultSuccess, () => [], () => toRelay.Writer.TryComplete()));

        async Task AttachAsync()
        {
            // Like FunctionRpcRelayService, end terminated and rejected streams with Unavailable.
            string detail = "The relay ended the stream.";
            try
            {
                await relay.AttachAsync(FunctionRpcRelaySide.Runtime, CreateMessageReader(toRelay.Reader),
                    CreateMessageWriter(fromRelay.Writer), cancellationToken, identity);
            }
            catch (FunctionRpcRelayAttachmentException exception)
            {
                detail = exception.Message;
            }

            fromRelay.Writer.Complete(new GrpcRpcException(new Status(StatusCode.Unavailable, detail)));
        }
    }

    private sealed class RelayClient : IAsyncDisposable
    {
        private readonly GrpcChannel? _channel;
        private readonly AsyncDuplexStreamingCall<StreamingMessage, StreamingMessage> _call;
        private int _disposed;

        public RelayClient(GrpcChannel? channel, AsyncDuplexStreamingCall<StreamingMessage, StreamingMessage> call)
        {
            _channel = channel;
            _call = call;
        }

        public async Task WriteAsync(StreamingMessage message, CancellationToken cancellationToken)
        {
            await _call.RequestStream.WriteAsync(message, cancellationToken);
        }

        public async Task WriteAllAsync(IEnumerable<StreamingMessage> messages, CancellationToken cancellationToken)
        {
            foreach (StreamingMessage message in messages)
            {
                await WriteAsync(message, cancellationToken);
            }
        }

        public async Task<StreamingMessage> ReadAsync(CancellationToken cancellationToken)
        {
            bool hasMessage = await _call.ResponseStream.MoveNext(cancellationToken);
            Assert.True(hasMessage);

            return _call.ResponseStream.Current;
        }

        public async Task<IReadOnlyList<StreamingMessage>> ReadAsync(int count, CancellationToken cancellationToken)
        {
            List<StreamingMessage> messages = new(count);
            for (int i = 0; i < count; i++)
            {
                messages.Add(await ReadAsync(cancellationToken));
            }

            return messages;
        }

        public async Task CompleteRequestAsync(CancellationToken cancellationToken)
        {
            await _call.RequestStream.CompleteAsync().WaitAsync(cancellationToken);
        }

        public async Task<StatusCode> WaitForTerminationAsync(CancellationToken cancellationToken)
        {
            try
            {
                while (await _call.ResponseStream.MoveNext(cancellationToken))
                {
                }

                return StatusCode.OK;
            }
            catch (GrpcRpcException exception)
            {
                return exception.StatusCode;
            }
        }

        public async Task<GrpcRpcException> WriteAndReadRejectionAsync(StreamingMessage message, CancellationToken cancellationToken)
        {
            GrpcRpcException? writeFailure = null;
            try
            {
                await WriteAsync(message, cancellationToken);
            }
            catch (GrpcRpcException exception)
            {
                // The write can be canceled before gRPC observes the server's rejection.
                writeFailure = exception;
            }

            try
            {
                while (await _call.ResponseStream.MoveNext(cancellationToken))
                {
                }
            }
            catch (GrpcRpcException exception)
            {
                return exception;
            }

            throw new InvalidOperationException("The FunctionRpc stream was not rejected.", writeFailure);
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _call.Dispose();
                _channel?.Dispose();
            }

            return ValueTask.CompletedTask;
        }
    }
}
