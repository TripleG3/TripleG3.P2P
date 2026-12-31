# MAUI lifecycle integration (experimental)

`TripleG3.P2P.Maui` is an optional .NET 11 companion to the platform-neutral `TripleG3.P2P` library. It targets `net11.0`, `net11.0-android`, and `net11.0-windows10.0.19041.0`; the neutral target can be used by other MAUI platforms but does not implement their native background services. Registration or construction does not open a socket, start a service, or post a notification. The core library has no MAUI dependency.

## Installation

Add the published package to a .NET 11 MAUI application with `dotnet add package TripleG3.P2P.Maui`. NuGet also resolves its declared `TripleG3.P2P` core dependency. If the desired version is not yet available on NuGet.org, reference the project directly or use a locally packed package feed.

## Application-owned sessions

`P2PSessionSupervisor` runs one host-supplied asynchronous attempt at a time. The runner must discover the peer, establish a new transport, authenticate and authorize it, run its own read/write logic, and dispose the P2P session and owned resources **before returning**. It must promptly honor cancellation, including in authentication and disposal callbacks. Return `Retry` only for transient failures the application has decided are safe to retry; return `Complete` when finished. Unhandled exceptions stop retries and are exposed in `Snapshot.Error`. Retry starts at one second and doubles up to 30 seconds by default; configure the delays in the constructor. Stop and disposal cancel and wait for the runner, so a runner that ignores cancellation can prevent teardown. If the runner fails during cancellation or cleanup, the `Failed` snapshot and its error are retained rather than overwritten by `Stopped`. A new connection requires fresh authorization; no message replay, delivery guarantee, discovery, trust, or certificate validation is supplied by this adapter.

```csharp
using TripleG3.P2P.Maui;

// Supply your own implementation; each attempt must dispose its P2P session.
P2PSessionSupervisor supervisor = new(RunAuthenticatedSessionAsync);
await supervisor.StartAsync(); // only after explicit user action
// Later: await supervisor.StopAsync(); await supervisor.DisposeAsync();

// Signature: Task<P2PSessionResult> RunAuthenticatedSessionAsync(CancellationToken token)
```

Use `StateChanged` or `Snapshot` to project status. Events are delivered on the thread pool, can arrive out of order, and carry a monotonically increasing `Sequence`; marshal to the UI and ignore older snapshots. `Connecting` means the runner is executing, not that authentication succeeded. The runner can expose connected state through the application's own state model. Error and state events do not replace observing application session errors.

The optional `P2PSupervisorOptions` overload accepts a retry-delay callback, `TimeProvider`, and a stop deadline. Only the runner's explicit `Retry` outcome invokes the delay policy. In this strict mode an unhandled runner failure or timeout permanently fences replacement; timeout does not mean work stopped. The supervisor keeps tracking actual drainage, preserves the failure, and subsequent stop/disposal calls cannot report successful cleanup. The host must also retain its own exclusive owner. If cleanup throws an `OperationCanceledException`, wrap it in `P2PCleanupException` so it cannot be mistaken for ordinary cooperative cancellation. The original constructor retains its previous explicit-restart behavior after ordinary runner failures. `Diagnostic` events report only generated attempt IDs, stages and durations; `Snapshot.Error` remains a raw exception and hosts must sanitize it before logging or presenting it.

`P2PMultiPeerSupervisor<TKey>` provides explicitly registered, isolated supervisors with separate limits for registered peers and concurrent attempts. A runner must call `MarkCleanupComplete` only after actual cleanup; an unconfirmed attempt retains its key and capacity. This is a host attestation, not proof of cleanup, authentication or permission. Its disposal can wait indefinitely for a non-cooperative runner. The optional `AddP2PLifecycle` DI helper registers a host-supplied supervisor and window tracker without starting work. Hosts can instead use their existing DI and state systems.

`MauiNetworkChangeHints` provides data-free MAUI connectivity change notifications. Subscribe explicitly and dispose it; a hint may be coalesced or omitted and is not proof of peer reachability. Hosts own network permissions, rediscovery and authorization. The platform-neutral core's `OwnedDuplexStream` provides exclusive ownership, abort and actual I/O drainage for host-supplied streams; it does not authenticate or attest a connection, and requires a prompt abort that interrupts pending I/O. Canceling a close wait never proves cleanup.

## MAUI window lifetime

For foreground-only sessions (the default), attach **every** application window on the UI thread when it is created. The tracker treats a newly attached window as visible; `Stopped` marks it hidden, `Resumed` visible, and `Destroying` detaches it. A loss of focus (`Deactivated`) does not suspend networking. The supervisor is suspended only when all tracked windows are stopped or destroyed, and resumes a previously requested operation when any becomes visible. `Created`, `Activated`, and `Backgrounding` do not start connections or grant background execution. If an app uses windows that are not attached, the tracker cannot infer their visibility. Disposing the tracker unsubscribes events but does not dispose the supervisor. Attach and detach only on the UI thread, dispose the tracker before the supervisor, and inspect `LastError` or subscribe to `Error` for asynchronous transition failures.

```csharp
// Store as application-scoped services. In Application.CreateWindow:
var window = base.CreateWindow(activationState);
lifecycle.Attach(window);
return window;
```

`continueInBackground: true` only prevents the supervisor from suspending on window changes. It does **not** acquire platform background execution privileges. On Android use the explicit foreground-service wrapper below instead of setting this flag alone.

## Android foreground operation

`AndroidP2PSession.StartAsync` starts a `connectedDevice` foreground service **before** starting the runner and returns an application-scoped owner; retain it until the user stops the operation and then dispose it. Start in response to a user action while a MAUI activity is visible and focused. The service shows an ongoing notification and uses `START_NOT_STICKY`; it does not restore credentials, reconnect after process recreation, or open network connections itself. If the service stops in the current process the wrapper cancels and drains its runner. It also stops the service when the runner completes or fails. Android Task Manager can terminate the entire process without callbacks, so no in-process task can guarantee cleanup in that case. The host must persist any required application state separately.

```csharp
#if ANDROID
using TripleG3.P2P.Maui.Platforms.Android;

// After consent and required permissions, while the activity is focused:
AndroidP2PSession operation = await AndroidP2PSession.StartAsync(
    RunAuthenticatedSessionAsync, "Peer connection", "Connection active");
// Keep operation in an application-scoped owner, not an Activity or window.
// Later, on explicit user stop: await operation.DisposeAsync();
#endif
```

The host Android manifest must declare `android.permission.INTERNET`, `android.permission.FOREGROUND_SERVICE` and `android.permission.FOREGROUND_SERVICE_CONNECTED_DEVICE`, as well as any [connected-device prerequisite](https://developer.android.com/develop/background-work/services/fgs/service-types#connected-device) actually justified by its feature. The library declares a non-exported service with the `connectedDevice` type; inspect the **merged application manifest** to confirm it is present. The host is responsible for local-network and other applicable runtime permissions. Android 13+ notification permission (`POST_NOTIFICATIONS`) affects notification-drawer visibility; the service can start when it is denied, but the user may see its notice only in Active apps. Request it in context, never assume permission has been granted. Follow current Android and store policy for foreground-service types; use another type where the actual operation requires it. This implementation is not a camera, microphone, media-projection, or generic always-on background service.

Only one Android foreground lease is supported in a process. Startup, notification, service type, permission and lifecycle failures can throw; handle and show those failures. A failure to promote a service after Android accepts a foreground start can also cause Android to terminate the process when its promotion deadline expires. `ServiceError` reports later service-teardown failures. If Android never delivers an issued start, the adapter fails closed against overlapping starts until process restart. Do not request battery-optimization exemptions or wake locks merely to keep the connection alive. Android Doze can suspend network access even with a foreground service; network changes, OS process death and user stop can also interrupt the session. Retry cannot guarantee background recovery or uninterrupted sockets.

## Windows background operation

`WindowsP2PSession` owns one explicitly requested operation while the application process is running. It continues when windows lose focus or become hidden, without registering a Windows background task or installing a service. Store the owner at application scope, not on a page or window; it cannot keep the process alive after the application exits. The host owns any user-visible indication, exit policy, identity, consent, and authenticated session runner.

```csharp
#if WINDOWS
using TripleG3.P2P.Maui.Platforms.Windows;

// Start only after the user requests an ongoing session.
WindowsP2PSession operation = await WindowsP2PSession.StartAsync(RunAuthenticatedSessionAsync);
// Retain operation while needed; on user stop or orderly shutdown:
await operation.DisposeAsync();
#endif
```

Windows power notifications request cancellation and drain the runner on suspend; on resume, an operation still desired is started as a fresh attempt. Power notifications are best effort: the OS can sleep or terminate the process before asynchronous cleanup completes. Runners and authorization callbacks must honor cancellation promptly. Notifications cannot preserve sockets across sleep, network changes, process exit, or crashes; use application-level recovery and fresh authentication. The adapter does not acquire wake locks, request unrestricted background access, install a service, or restart after process death. `LastError` and `Error` report power-transition failures; `Snapshot` and `StateChanged` report session state. Dispose the owner to unsubscribe the static Windows event and stop work. Running while hidden is not a guarantee of Windows background execution in every packaged or power-managed environment.

## Verification status

Tests exercise simulated window transitions, retry including injected manual time, cancellation and stop, plus two mutually authenticated loopback P2P sessions with fresh identities. Android code is compiled but has not been validated on a device for merged manifest/service creation, permission denial, notification visibility, backgrounding, Doze, Task Manager stop, process death or recovery. Do not treat this as a production guarantee until those cases are exercised on authorized devices and relevant Android versions. Windows power handling is compiled and tested with simulated supervisor transitions, but native sleep/resume, packaged/unpackaged lifecycle, and network recovery have not been verified. iOS, Mac Catalyst, and other native background execution mechanisms are not implemented or validated.
