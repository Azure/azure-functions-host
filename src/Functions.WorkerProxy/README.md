# Management authentication

Every WorkerProxy management route on port 80 (`PUT /admin/worker/assignment`, `POST /admin/infra/instanceState`, `GET /admin/worker/state` and `GET /admin/worker/ready`) requires an `x-ms-site-token` header. Only the liveness route `GET /admin/instance/ready` is anonymous. Site tokens apply only to the management listener.

The token is the platform's existing container site token:

- An HS256 JWT signed with **this container's own** `CONTAINER_ENCRYPTION_KEY`: 64 hexadecimal characters, or base64, decoding to at least 32 bytes. WorkerProxy never falls back to an app or runtime key.
- Issuer `https://legion.core.azurewebsites.net`, and an audience equal to this pod's name (`WEBSITE_POD_NAME`, falling back to `CONTAINER_NAME`). Both comparisons are case-insensitive, as in the Host's site-token validation.
- `exp` is required and `nbf` is optional, with a five-minute clock tolerance. The platform backdates `nbf` by one minute and sets `exp` ten minutes ahead; `iat` is not required.

A missing or invalid token returns an empty `401` before the request is processed, so a rejected assignment does not change pod state. WorkerProxy fails to start when `CONTAINER_ENCRYPTION_KEY` is missing or invalid. Rejections are logged as warnings that name only a safe failure category (`MissingToken`, `MalformedToken`, `Signature`, `Issuer`, `Audience` or `Lifetime`), never the token or key. The token authenticates the caller; it does not encrypt or bind the request body.

# Token Service proxy configuration

The compute-separated `Functions.Host` and `Functions.WorkerProxy` can forward managed-identity HTTP requests over their existing Host-initiated gRPC stream. The Token Service runs only in the Host environment; no worker-pod Token Service or additional cross-pod Token Service listener is needed. The feature is **disabled by default** and must be enabled on both products. These settings supplement existing worker registration, listener, and Host-link configuration.

## Required environment

**Host process** (use the platform's existing app-scoped HTTP(S) Token Service endpoint and credential; no URL credentials or fragment):

```text
Functions__TokenServiceProxy__Enabled=true
MSI_ENDPOINT=http://127.0.0.1:8082/MSI/token
MSI_SECRET=<host-only-token-service-secret>
```

**WorkerProxy container**:

```text
WorkerProxy__TokenServiceProxy__Enabled=true
WorkerProxy__TokenServiceProxy__Port=8081
WorkerProxy__TokenServiceProxy__TokenPath=/msi/token
```

The platform supplies `IDENTITY_HEADER=<random-per-pod-secret>` in `PUT /admin/worker/assignment`.
WorkerProxy binds the loopback listener at startup, waits for assignment within the request deadline,
and then authenticates requests against the assigned secret.

**Customer/language-worker container**, sharing WorkerProxy's pod network:

Modern clients:

```text
IDENTITY_ENDPOINT=http://127.0.0.1:8081/msi/token
IDENTITY_HEADER=<same-random-per-pod-secret>
```

Legacy clients:

```text
MSI_ENDPOINT=http://127.0.0.1:8081/msi/token
MSI_SECRET=<same-random-per-pod-secret>
```

Generate one per-pod secret. Send it to WorkerProxy as `IDENTITY_HEADER` in the worker assignment environment (not as a WorkerProxy startup variable), and inject it into the customer using the credential variable for its SDK contract. The customer's legacy `MSI_SECRET` is the local pod credential; it is **not** the Host's separate upstream `MSI_SECRET`. Do not set `IDENTITY_ENDPOINT` or customer credential variables on WorkerProxy. WorkerProxy binds only to loopback; reserve a port distinct from its management/gRPC listeners and do not publish it outside the pod. `Port` and `TokenPath` above show their defaults.

WorkerProxy accepts exactly one local credential header: modern `X-IDENTITY-HEADER` or legacy `Secret`. It validates either against the same injected per-pod secret, then removes it; Host adds its separate upstream credential. The local token path is matched case-insensitively and need not match `MSI_ENDPOINT`. Host always uses the configured upstream authority/path, retains any configured query, and appends the incoming raw query without decoding or interpreting it. Other local routes, including Token Service management routes, are not exposed. Neither component parses token bodies or caches tokens.

Routine Host credential rotation affects new sends; already-sent requests may finish. Explicit revocation must cancel affected work through the approved transport integration.

## Limits and timeouts

Use the keys below under `Functions:TokenServiceProxy` on Host and `WorkerProxy:TokenServiceProxy` on WorkerProxy. For environment variables, replace `:` with `__`, for example `WorkerProxy__TokenServiceProxy__RequestTimeout=00:00:45`. Message limits negotiate down to the smaller peer value; aggregate byte budgets stay local and are enforced independently.

| Key | Default | Scope |
| --- | --- | --- |
| `MaxRequestBodyBytes` | `1048576` (1 MiB) | Both |
| `MaxResponseBodyBytes` | `1048576` (1 MiB) | Both |
| `MaxHeaderBytes` | `32768` | Both |
| `MaxHeaderCount` | `100` | Both |
| `MaxTargetBytes` | `8192` | Both |
| `MaxPendingRequests` | `32` | Host per transport; WorkerProxy locally |
| `MaxBufferedBytes` | `67108864` (64 MiB) | Host per transport; WorkerProxy locally |
| `MaxHostRequests` | `256` | Host-wide across transports |
| `MaxHostBufferedBytes` | `268435456` (256 MiB) | Host-wide across transports |
| `RequestTimeout` | `00:00:30` | Total local request deadline; Host also caps the forwarded budget |
| `LinkTimeout` | `00:02:00` | Host registry-owned early-link attempt |

Equivalent Host JSON configuration, with an example smaller per-transport budget:

```json
{
  "Functions": {
    "TokenServiceProxy": {
      "Enabled": true,
      "MaxPendingRequests": 16,
      "MaxBufferedBytes": 33554432,
      "RequestTimeout": "00:00:30",
      "LinkTimeout": "00:02:00"
    }
  }
}
```

Body limits are **provisional, configurable engineering defaults**, not Token Service or SDK maxima. Admission reserves anticipated body/serialization copies and metadata, not just actual payload size. With default bounds, each request reserves `6430720` bytes, allowing at most 10 per transport and 41 Host-wide despite the higher count limits. These reservations are not a cap on total process/deserialization memory. Each byte budget must accommodate at least one full reservation.

## Startup and failure behavior

Infrastructure instance-state checkpoints preserve requested `configLastModifiedTime` and `contentLastModifiedTime` assignment timestamps for platform version attribution, defaulting to zero when unspecified. These timestamps do not independently confirm that the worker loaded those versions; zero does not establish a matched application version. Accepted timestamps remain in checkpoints across worker termination and sticky removal so terminal health stays attributed to the assigned version. Unspecified timestamps remain distinct from explicit zero for assignment retry identity, even though both publish as zero.

Identity calls can precede customer `StartStream`/`WorkerInit`. Waiting for a transport, Host preparation, HTTP forwarding, and local response delivery share one request deadline. Canceling an administrative link HTTP caller ends only that caller's wait; the registry retains its bounded link attempt. Proxy Hello/Ready is not worker initialization or upstream health.

Once WorkerProxy admits a Runtime EventStream, unexpected EOF, call cancellation, read failure, or write failure requests sticky pod removal, even before the Runtime sends its first protocol message or the customer Worker attaches. Removal clears live session and assignment identity, publishes `RemovalRequested` through instance-state polling, and closes new gRPC, assignment, and HTTP admission. Replacement Runtime connections are not supported. Rejected or duplicate streams, Worker-first termination, and planned application shutdown do not select this Runtime-loss transition.

Loss of a customer Worker stream after an accepted nonempty `StartStream` also requests sticky removal, even before assignment. Worker-loss removal retains assignment identity and HTTP capacity for terminal retries without exposing the terminated session's HTTP destination. Failures before an accepted `StartStream` and planned application shutdown do not request Worker-loss removal.

`RemovalRequested` controls admission and does not by itself set `isUnhealthy`. Runtime-owned removal, the never-linked deadline, and normal Worker EOF or cancellation after `WorkerDraining` are health-neutral. Recorded Worker failures remain unhealthy, including unexpected Worker loss, protocol faults, and a correlated initialization failure written to the Runtime. Failure evidence observed after removal can update health without changing the terminal owner or reopening admission.

Sticky `RemovalRequested` checkpoints always return 200 immediately, including unchanged polls, until the platform removes the pod. A non-sticky terminal state can also project as `RemovalRequested`; unchanged checkpoints in that state continue polling and may return 204.

Token Service bootstrap controls are consumed by the infrastructure bridge and can run before `StartStream`, but they do not exempt an admitted Runtime connection from the removal policy. Outstanding bootstrap requests fail during transport cleanup rather than being replayed onto a replacement connection.

Saturation returns `429` with `Retry-After: 1`, without a capacity wait queue. Local oversized bodies/headers return `413`/`431`; upstream transport/response-limit failures return `502`; unavailable transport or prepared-but-invalid Host configuration returns `503`; deadline expiry returns `504`. Upstream HTTP statuses and retry headers otherwise pass through. Cancellation retains capacity until terminal acknowledgment or transport cleanup; queued terminal responses retain Host reservations until physical write/discard.

Automatic upstream HTTP-client URI logging is disabled. With the proxy enabled, WorkerProxy suppresses request-URI logs below Warning in `Microsoft.AspNetCore.Hosting.Diagnostics`, including provider-specific overrides, on all its listeners. Stricter filters and feature-off logging are unchanged. Do not log credentials, customer queries, or token bodies elsewhere.

For a local mock-backed run:

```powershell
dotnet run --project tools\ComputeSeparation\AppHost\ComputeSeparation.AppHost.csproj --launch-profile project-identity
```

See the [compute-separation harness guide](../../tools/ComputeSeparation/README.md#debug-the-complete-first-start-flow) for mock controls and debugging. Management routes on `:80` authenticate the platform with `x-ms-site-token` (see [Management authentication](#management-authentication)), and Host/WorkerProxy communication on `:50053` (gRPC) and `:28080` (HTTP forwarding) uses Regional-CA TLS 1.3 mTLS configured via `workerMtls` (Host specialization) and `mtls` (`PUT /admin/worker/assignment`). Production still requires platform settings and revocation integration. Real Token Service interoperability, all-language qualification, and persistent transport across customer-only restarts remain separate qualification/lifecycle work; this feature does not redesign registration, assignment, or restart ownership.
