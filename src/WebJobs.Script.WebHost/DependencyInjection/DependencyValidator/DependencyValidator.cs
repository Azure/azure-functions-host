// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System.Text;
using Microsoft.Azure.WebJobs.Host.Loggers;
using Microsoft.Azure.WebJobs.Host.Timers;
using Microsoft.Azure.WebJobs.Hosting;
using Microsoft.Azure.WebJobs.Script.DependencyInjection;
using Microsoft.Azure.WebJobs.Script.Diagnostics;
using Microsoft.Azure.WebJobs.Script.Eventing;
using Microsoft.Azure.WebJobs.Script.ExtensionBundle;
using Microsoft.Azure.WebJobs.Script.FileProvisioning;
using Microsoft.Azure.WebJobs.Script.Host;
using Microsoft.Azure.WebJobs.Script.WebHost.Diagnostics;
using Microsoft.Azure.WebJobs.Script.Workers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.Azure.WebJobs.Script.WebHost.DependencyInjection
{
    public class DependencyValidator : IDependencyValidator
    {
        private static readonly ExpectedDependencyBuilder _expectedDependencies = CreateExpectedDependencies();

        private static ExpectedDependencyBuilder CreateExpectedDependencies()
        {
            var expected = new ExpectedDependencyBuilder();

            expected.ExpectNone<IScriptEventManager>();
            expected.ExpectNone<IEventGenerator>();

            expected.Expect<ILoggerFactory, ScriptLoggerFactory>();
            expected.ExpectFactory<IMetricsLogger, NonDisposableMetricsLogger>();

            expected.Expect<IWebJobsExceptionHandler, WebScriptHostExceptionHandler>();

            expected.Expect<IEventCollectorFactory>("Microsoft.Azure.WebJobs.Logging.EventCollectorFactory");

            expected.ExpectCollection<IEventCollectorProvider>()
                .Expect<FunctionInstanceLogCollectorProvider>()
                .Expect("Microsoft.Azure.WebJobs.Logging.FunctionResultAggregatorProvider");

            expected.ExpectCollection<IHostedService>()
                .Expect<JobHostService>("Microsoft.Azure.WebJobs.Hosting.OptionsLoggingService")
                .ExpectFactory<ExternalConfigurationStartupValidatorService>()
                .ExpectFactory<IFileMonitoringService>()
                .Expect<WorkerConsoleLogService>()
                .Expect<DeferredLogForwardingService>()
                .OptionalExternal("Microsoft.Azure.WebJobs.Script.Workers.FunctionInvocationDispatcherShutdownManager", "Microsoft.Azure.WebJobs.Script.Grpc", null)
                .OptionalExternal("Microsoft.Azure.WebJobs.Script.Workers.WorkerConcurrencyManager", "Azure.Functions.Rpc.Server", null)
                .Optional<FunctionAppValidationService>() // Conditionally registered.
                .Optional<ExtensionBundleCleanupService>() // Conditionally registered.
                .Optional<FuncAppFileProvisioningService>() // Used by powershell.
                .Optional<JobHostService>() // Missing when host is offline.
                .Optional<FunctionsSyncService>() // Conditionally registered.
                .OptionalExternal("Microsoft.AspNetCore.DataProtection.Internal.DataProtectionHostedService", "Microsoft.AspNetCore.DataProtection", "adb9793829ddae60") // Popularly-registered by DataProtection.
                .OptionalExternal("Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckPublisherHostedService", "Microsoft.Extensions.Diagnostics.HealthChecks", "adb9793829ddae60") // Popularly-registered by Health Check Monitor.
                .OptionalExternal("Microsoft.Azure.WebJobs.Hosting.PrimaryHostCoordinator", "Microsoft.Azure.WebJobs.Host", "31bf3856ad364e35")
                .OptionalExternal("Microsoft.Azure.WebJobs.Host.Scale.ConcurrencyManagerService", "Microsoft.Azure.WebJobs.Host", "31bf3856ad364e35")
                .OptionalExternal("Microsoft.Azure.WebJobs.Host.Scale.ScaleMonitorService", "Microsoft.Azure.WebJobs.Host", "31bf3856ad364e35")
                .OptionalExternal("OpenTelemetry.Extensions.Hosting.Implementation.TelemetryHostedService", "OpenTelemetry.Extensions.Hosting", "7bd6737fe5b67e3c") // Enable OpenTelemetry.Net instrumentation library
                .OptionalExternal("Azure.Monitor.OpenTelemetry.Exporter.OpenTelemetryBuilderExtensions", "Azure.Monitor.OpenTelemetry.Exporter", "92742159e12e44c8"); // Enable live metrics

            expected.ExpectSubcollection<ILoggerProvider>()
                .Expect<FunctionFileLoggerProvider>()
                .Expect<HostFileLoggerProvider>()
                .Expect<SystemLoggerProvider>();

            return expected;
        }

        public virtual void Validate(IServiceCollection services)
        {
            StringBuilder sb = new StringBuilder();

            foreach (InvalidServiceDescriptor invalidDescriptor in _expectedDependencies.FindInvalidServices(services))
            {
                sb.AppendLine();
                sb.Append($"  [{invalidDescriptor.Reason}] {FormatServiceDescriptor(invalidDescriptor.Descriptor)}");
            }

            if (sb.Length > 0)
            {
                string msg = $"The following service registrations did not match the expected services:{sb.ToString()}";
                throw new InvalidHostServicesException(msg);
            }
        }

        private static string FormatServiceDescriptor(ServiceDescriptor descriptor)
        {
            string format = $"{nameof(descriptor.ServiceType)}: {descriptor.ServiceType}, {nameof(descriptor.Lifetime)}: {descriptor.Lifetime}";

            if (descriptor.ImplementationFactory != null)
            {
                format += $", {nameof(descriptor.ImplementationFactory)}: {descriptor.ImplementationFactory}";
            }

            if (descriptor.ImplementationInstance != null)
            {
                format += $", {nameof(descriptor.ImplementationInstance)}: {descriptor.ImplementationInstance.GetType().AssemblyQualifiedName}";
            }

            if (descriptor.ImplementationType != null)
            {
                format += $", {nameof(descriptor.ImplementationType)}: {descriptor.ImplementationType.AssemblyQualifiedName}";
            }

            return format;
        }
    }
}
