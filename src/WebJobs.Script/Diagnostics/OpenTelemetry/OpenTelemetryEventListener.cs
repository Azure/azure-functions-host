// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Timers;
using Lock = System.Threading.Lock;

namespace Microsoft.Azure.WebJobs.Script.Diagnostics.OpenTelemetry
{
    internal class OpenTelemetryEventListener : EventListener
    {
        private const int LogFlushIntervalMs = 30 * 1000;
        private const string EventSourceNamePrefix = "OpenTelemetry-";
        private const int MaxLogLinesPerFlushInterval = 35;
        private const string EventName = nameof(OpenTelemetryEventListener);
        private static readonly DiagnosticListener _source = new(ScriptConstants.HostDiagnosticSourcePrefix + "OpenTelemetry");
        private readonly EventLevel _eventLevel;
        private readonly ConcurrentQueue<string> _logBuffer = new();
        private readonly Lock _syncLock = new();
        private Timer _flushTimer;
        private Queue<EventSource> _preEventSources = new Queue<EventSource>();
        private bool _disposed = false;
        private bool _constructorCalled = false;

        public OpenTelemetryEventListener(EventLevel eventLevel)
        {
            this._eventLevel = eventLevel;
            _flushTimer = new Timer
            {
                AutoReset = true,
                Interval = LogFlushIntervalMs
            };
            _flushTimer.Elapsed += (sender, e) => Flush();
            _flushTimer.Start();
            _constructorCalled = true;

            // Enable any event sources that were created before the constructor was called
            EnablePreEvents();
        }

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name.StartsWith(EventSourceNamePrefix))
            {
                if (_constructorCalled)
                {
                    EnableEvents(eventSource, _eventLevel, EventKeywords.All);
                }
                else
                {
                    // Any thing that is created before the constructor is called, will be stored in a different queue
                    _preEventSources.Enqueue(eventSource);
                }
            }
            base.OnEventSourceCreated(eventSource);
        }

        private void EnablePreEvents()
        {
            while (_preEventSources.TryDequeue(out EventSource source))
            {
                if (source != null && !source.IsEnabled())
                {
                    EnableEvents(source, _eventLevel, EventKeywords.All);
                }
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (!string.IsNullOrWhiteSpace(eventData.Message) && !eventData.Message.Contains("will be ignored."))
            {
                _logBuffer.Enqueue(string.Format(CultureInfo.InvariantCulture, eventData.Message, eventData.Payload.ToArray()));
                if (_logBuffer.Count >= MaxLogLinesPerFlushInterval)
                {
                    Flush();
                }
            }
        }

        public void Flush()
        {
            if (_logBuffer.IsEmpty)
            {
                return;
            }

            StringBuilder sb = new StringBuilder();
            lock (_syncLock)
            {
                // Bound the drain so concurrent event producers cannot keep it running indefinitely.
                int count = _logBuffer.Count;
                if (count == 0)
                {
                    return;
                }

                sb.AppendLine(string.Empty);
                for (int i = 0; i < count && _logBuffer.TryDequeue(out string line); i++)
                {
                    sb.AppendLine(line);
                }
            }

            _source.Write(EventName, sb.ToString());
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                if (disposing)
                {
                    if (_flushTimer != null)
                    {
                        _flushTimer.Dispose();
                    }
                    base.Dispose();
                    // ensure any remaining logs are flushed
                    Flush();
                }
                _disposed = true;
            }
        }

        public override void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }
    }
}