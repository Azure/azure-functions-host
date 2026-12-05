### Release notes

<!-- Please add your release notes in the following format:
- My change description (#PR)
-->
- The host no longer ships the PowerShell 7.0 and 7.2 workers. Apps requesting `7`, `7.0`, or `7.2` (including `~7`, `~7.0`, and `~7.2`) use the PowerShell 7.4 worker without changing their app settings. The default remains 7.4. See [upgrade guidance](https://aka.ms/FunctionsStackUpgrade).
- Update PS 7.6 worker to [v4.0.5641](https://github.com/Azure/azure-functions-powershell-worker/releases/tag/v4.0.5641) (#12197)
- Replace NUL characters in system log details, summaries, and exception messages with `<NUL>` to prevent field-shifted rows in log ingestion (#12199)
- Update Python Worker Version to [4.47.2](https://github.com/Azure/azure-functions-python-worker/releases/tag/4.47.2) (#12227)
