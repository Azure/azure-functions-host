### Release notes

<!-- Please add your release notes in the following format:
- My change description (#PR)
-->
- Update PS 7.6 worker to [v4.0.5641](https://github.com/Azure/azure-functions-powershell-worker/releases/tag/v4.0.5641) (#12197)
- Flex Consumption: on foreground syncs (ARM operations and explicit `synctriggers`), workers in the `http` function group, and workers with no function group (serving split runtime pods), notify the platform (`update-triggers`) in parallel with the SQL publish, so it can store the sync triggers payload. The platform decides whether that store must succeed: when it answers 502 or 504, the sync, key and function writes return 500 so the caller retries, and a retried delete that finds nothing notifies the platform again. Any other notification failure is logged only. Background syncs don't notify. When the platform sets `FUNCTIONS_DISABLE_SETTRIGGERS=1`, the host skips the SetTriggers call, the hash and payload reads, and background syncs, and the sync fails unless the platform confirms it stored the payload (a 200 with `"status":"stored"`). Removes the unused `FUNCTIONS_NOTIFY_PLATFORM_ON_SYNC` setting. (#12201)
- Replace NUL characters in system log details, summaries, and exception messages with `<NUL>` to prevent field-shifted rows in log ingestion (#12199)
- Replace NUL characters in system log details, summaries, and exception messages with `<NUL>` to prevent field-shifted rows in log ingestion (#12199)
- Update Python Worker Version to [4.47.2](https://github.com/Azure/azure-functions-python-worker/releases/tag/4.47.2) (#12227)
- Update Java Worker Version to [2.19.6](https://github.com/Azure/azure-functions-java-worker/releases/tag/2.19.6)
- Install extension bundles atomically with a completion marker and repair incomplete downloaded bundles (#11326)
- Update `Microsoft.AspNetCore.Mvc.NewtonsoftJson` and `Microsoft.AspNetCore.JsonPatch` from `10.0.0` to `10.0.16` (#12270)
- Update Python Worker Version to [4.47.5](https://github.com/Azure/azure-functions-python-worker/releases/tag/4.47.5)
