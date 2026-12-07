// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.WebJobs.Hosting;
using Microsoft.Azure.WebJobs.Script.WebHost.Management;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.Azure.WebJobs.Script.WebHost
{
    /// <summary>
    /// This hosted service is responsible for performing a background SyncTriggers
    /// operation after a successful host startup.
    /// </summary>
    public class FunctionsSyncService : IHostedLifecycleService, IDisposable
    {
        private readonly ILogger _logger;
        private readonly IScriptHostManager _scriptHostManager;
        private readonly IPrimaryHostStateProvider _primaryHostStateProvider;
        private readonly IFunctionsSyncManager _functionsSyncManager;
        private readonly IEnvironment _environment;
        private Timer _syncTimer;
        private bool _disposed = false;

        public FunctionsSyncService(ILoggerFactory loggerFactory, IScriptHostManager scriptHostManager, IPrimaryHostStateProvider primaryHostStateProvider, IFunctionsSyncManager functionsSyncManager, IEnvironment environment)
        {
            ArgumentNullException.ThrowIfNull(loggerFactory);

            DueTime = 30 * 1000;
            _scriptHostManager = scriptHostManager;
            _primaryHostStateProvider = primaryHostStateProvider;
            _functionsSyncManager = functionsSyncManager;
            _environment = environment;
            _logger = loggerFactory.CreateLogger(ScriptConstants.LogCategoryHostGeneral);
        }

        // exposed for testing
        internal int DueTime { get; set; }

        internal bool ShouldSyncTriggers
        {
            get
            {
                return _primaryHostStateProvider.IsPrimary &&
                       (_scriptHostManager.State == ScriptHostState.Running) &&
                       !_environment.IsInValidationMode();
            }
        }

        Task IHostedLifecycleService.StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        Task IHostedLifecycleService.StartedAsync(CancellationToken cancellationToken)
        {
            // Wait for JobHostService.StartAsync before arming the one-shot timer.
            _syncTimer = new Timer(OnSyncTimerTick, cancellationToken, DueTime, Timeout.Infinite);

            return Task.CompletedTask;
        }

        Task IHostedLifecycleService.StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken)
        {
            // cancel the timer if it has been started
            _syncTimer?.Change(Timeout.Infinite, Timeout.Infinite);

            return Task.CompletedTask;
        }

        Task IHostedLifecycleService.StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        private async void OnSyncTimerTick(object state)
        {
            try
            {
                var cancellationToken = (CancellationToken)state;

                if (!cancellationToken.IsCancellationRequested && ShouldSyncTriggers)
                {
                    _logger.LogDebug("Initiating background SyncTriggers operation");
                    await _functionsSyncManager.TrySyncTriggersAsync(isBackgroundSync: true);
                }
            }
            catch (Exception exc) when (!exc.IsFatal())
            {
                // failures are already logged in the sync triggers call
                // we need to suppress background exceptions from the timer thread
            }
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _syncTimer?.Dispose();
                _disposed = true;
            }
        }
    }
}
