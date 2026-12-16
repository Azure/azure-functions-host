### Release notes

<!-- Please add your release notes in the following format:
- My change description (#PR)
-->
- Add hosting configuration `FunctionRuntimeV4MaxWorkflowsBundleV1Version` to cap the workflows (Logic Apps) extension bundle version, so the platform can roll a stamp back to an earlier bundle that is still on disk
- Update PS 7.6 worker to [v4.0.5641](https://github.com/Azure/azure-functions-powershell-worker/releases/tag/v4.0.5641) (#12197)
- Replace NUL characters in system log details, summaries, and exception messages with `<NUL>` to prevent field-shifted rows in log ingestion (#12199)
- Update Python Worker Version to [4.47.2](https://github.com/Azure/azure-functions-python-worker/releases/tag/4.47.2) (#12227)
- Update Java Worker Version to [2.19.6](https://github.com/Azure/azure-functions-java-worker/releases/tag/2.19.6)
- Update `Microsoft.AspNetCore.Mvc.NewtonsoftJson` and `Microsoft.AspNetCore.JsonPatch` from `10.0.0` to `10.0.16` (#12270)
