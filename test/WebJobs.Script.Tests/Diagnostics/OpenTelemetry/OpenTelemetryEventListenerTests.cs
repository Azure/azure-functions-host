// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.WebJobs.Script.Diagnostics.OpenTelemetry;
using Xunit;

namespace Microsoft.Azure.WebJobs.Script.Tests.Diagnostics.OpenTelemetry
{
    public class OpenTelemetryEventListenerTests : IDisposable
    {
        private readonly OpenTelemetryEventListener listener = new OpenTelemetryEventListener(EventLevel.Informational);
        private CoreEventSource log = new CoreEventSource();

        public void Dispose()
        {
            listener.Dispose();
            log.Dispose();
        }

        [Fact]
        public async Task TestEventHandling()
        {
            DiagnosticListener.AllListeners.Subscribe(new TestDiagnosticObserver());
            for (int i = 0; i < 40; i++)
            {
                log.WarningEvent("Logging warning event");
                log.VerboseEvent("Logging verbose event");
            }
            await Task.Delay(600);
            Assert.Equal(true, ValidateEvent.Assert);
        }

        [Fact]
        public async Task Flush_ConcurrentEvents_PreservesEveryEventExactlyOnce()
        {
            const int producerCount = 4;
            const int eventsPerProducer = 50;
            const int flusherCount = 2;
            using var observer = new CapturingObserver();
            using var start = new Barrier(producerCount + flusherCount);
            using var producersFinished = new CountdownEvent(producerCount);
            var source = ConcurrentEventSource.Log;

            var producers = Enumerable.Range(0, producerCount).Select(producer => Task.Factory.StartNew(() =>
            {
                try
                {
                    start.SignalAndWait();
                    for (int i = 0; i < eventsPerProducer; i++)
                    {
                        source.LogEvent($"ConcurrentEvent-{producer}-{i}");
                    }
                }
                finally
                {
                    producersFinished.Signal();
                }
            }, TaskCreationOptions.LongRunning)).ToArray();

            var flushers = Enumerable.Range(0, flusherCount).Select(_ => Task.Factory.StartNew(() =>
            {
                start.SignalAndWait();
                do
                {
                    listener.Flush();
                }
                while (!producersFinished.IsSet);
            }, TaskCreationOptions.LongRunning)).ToArray();

            await Task.WhenAll(producers.Concat(flushers));
            listener.Flush();

            string[] expected = Enumerable.Range(0, producerCount)
                .SelectMany(producer => Enumerable.Range(0, eventsPerProducer).Select(i => $"ConcurrentEvent-{producer}-{i}"))
                .OrderBy(line => line, StringComparer.Ordinal).ToArray();
            string[] actual = observer.Lines.OrderBy(line => line, StringComparer.Ordinal).ToArray();
            Assert.Equal(expected, actual);
        }

        private sealed class CapturingObserver : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object>>, IDisposable
        {
            private readonly IDisposable _allListenersSubscription;
            private IDisposable _subscription;

            public CapturingObserver()
            {
                _allListenersSubscription = DiagnosticListener.AllListeners.Subscribe(this);
            }

            public ConcurrentQueue<string> Lines { get; } = new();

            public void OnNext(DiagnosticListener value)
            {
                if (string.Equals(value.Name, "Microsoft.Azure.Functions.Host.OpenTelemetry", StringComparison.Ordinal))
                {
                    _subscription = value.Subscribe(this);
                }
            }

            public void OnNext(KeyValuePair<string, object> value)
            {
                if (string.Equals(value.Key, nameof(OpenTelemetryEventListener), StringComparison.Ordinal) && value.Value is string text)
                {
                    foreach (string line in text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (line.StartsWith("ConcurrentEvent-", StringComparison.Ordinal))
                        {
                            Lines.Enqueue(line);
                        }
                    }
                }
            }

            public void OnCompleted() { }

            public void OnError(Exception error) { }

            public void Dispose()
            {
                _subscription?.Dispose();
                _allListenersSubscription.Dispose();
            }
        }

        [EventSource(Name = "OpenTelemetry-ConcurrentTest")]
        private sealed class ConcurrentEventSource : EventSource
        {
            public static readonly ConcurrentEventSource Log = new();

            [Event(1, Message = "{0}", Level = EventLevel.Informational)]
            public void LogEvent(string message) => WriteEvent(1, message);
        }
    }

    [EventSource(Name = "OpenTelemetry-CoreTest")]
    internal sealed class CoreEventSource : EventSource
    {
        public static readonly CoreEventSource Log = new CoreEventSource();

        [Event(1, Message = "WarningMessage", Level = EventLevel.Warning)]
        public void WarningEvent(string message)
        {
            this.WriteEvent(1, message);
        }

        [Event(2, Message = "VerboseMessage", Level = EventLevel.Verbose)]
        public void VerboseEvent(string message)
        {
            this.WriteEvent(2, message);
        }
    }

    public class TestDiagnosticObserver : IObserver<DiagnosticListener>
    {
        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "Microsoft.Azure.Functions.Host.OpenTelemetry")
            {
                value.Subscribe(new TestKeyValueObserver());
            }
        }

        public void OnCompleted() { }

        public void OnError(Exception error) { }
    }

    public class TestKeyValueObserver : IObserver<KeyValuePair<string, object>>
    {
        public void OnNext(KeyValuePair<string, object> value)
        {
            ValidateEvent.Assert = ValidateEvent.Validate(value);
        }

        public void OnCompleted() { }

        public void OnError(Exception error) { }
    }

    public static class ValidateEvent
    {
        [System.Diagnostics.CodeAnalysis.SuppressMessage("StyleCop.CSharp.MaintainabilityRules", "SA1401:Fields should be private", Justification = "<Pending>")]
        public static bool Assert = false;

        public static bool Validate(KeyValuePair<string, object> value)
        {
            // Validate event listener
            if (value.Key != "OpenTelemetryEventListener")
            {
                return false;
            }

            // message is not null
            if (value.Value == null)
            {
                return false;
            }

            // verbose messages are filtered out
            if (value.Value.ToString().Contains("VerboseMessage"))
            {
                return false;
            }

            int count = value.Value.ToString().Count(c => c == '\n');
            // 35 messages and 1 empty line
            if (count != 36)
            {
                return false;
            }
            return true;
        }
    }
}