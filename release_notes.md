### Release notes

<!-- Please add your release notes in the following format:
- My change description (#PR)
-->
- Update PS 7.6 worker to [v4.0.5641](https://github.com/Azure/azure-functions-powershell-worker/releases/tag/v4.0.5641) (#12197)
- Replace NUL characters in system log details, summaries, and exception messages with `<NUL>` to prevent field-shifted rows in log ingestion (#12199)
- Update Python Worker Version to [4.47.2](https://github.com/Azure/azure-functions-python-worker/releases/tag/4.47.2) (#12227)
- Update Java Worker Version to [2.19.6](https://github.com/Azure/azure-functions-java-worker/releases/tag/2.19.6)
- Fix missing OpenTelemetry telemetry for functions invoked from the portal Test/Run with a live logs session (#11735)
- Fix missing OpenTelemetry telemetry for functions invoked from the portal Test/Run with a live logs session, and add `#AzFuncLiveLogsSessionId` to host OpenTelemetry spans and logs (#11735)
- Fix missing OpenTelemetry telemetry for functions invoked from the portal Test/Run with a live logs session, and add `#AzFuncLiveLogsSessionId` to host OpenTelemetry invocation/request spans and logs (#11735)
