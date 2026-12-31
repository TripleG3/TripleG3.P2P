# MAUI P2P lifecycle integration plan

## Goal and boundaries

Add an optional `TripleG3.P2P.Maui` integration project referencing the existing platform-neutral P2P library. Keep Android APIs out of the core. An application explicitly opts into a user-visible ongoing connection; no listener, connection, background service, notification or battery exemption is started merely by registration. The host remains responsible for discovery, user consent, identity, certificate validation, authorization, application-level delivery and persistent state.

A foreground service does not guarantee a persistent socket: Android can interrupt networking in Doze, change networks, kill processes, or obey user stop. No platform adapter should claim otherwise. Existing experimental transport guarantees and limitations remain unchanged.

## Design and implementation

1. Create a separately packaged MAUI integration project and add it to the solution. Keep its lifecycle/retry coordinator platform-independent and testable without Android; include Android-specific code conditionally. Allow other platforms to use the coordinator without advertising an Android-equivalent background guarantee.
2. Define a host-provided session runner: each invocation creates/authenticates and owns a P2P session, processes it until disconnection or cancellation, and disposes it before returning. The coordinator serializes attempts, exposes observable state and uses cancellation-aware bounded exponential retry. Explicit stop and disposal cancel and await work; stopping must not race with a later retry. Avoid indiscriminately retrying authorization failures: provide an explicit non-retryable outcome. No component competes with application reads or weakens certificate authorization.
3. Provide explicit lifecycle integration for MAUI windows, handling first activation, focus loss, stopped/resumed and destruction without equating deactivation to background or disposing app-scoped connections on one window's destruction. Make background continuation an explicit policy; disconnect on background when it is not enabled. Support multiple windows and detach subscriptions. Window callbacks must stay fast and report errors instead of silently losing asynchronous failures.
4. On Android implement an opt-in foreground service for an active user-visible session, with a notification and declared `connectedDevice` foreground-service type/permissions where applicable. Start while the application is visible and surface start/permission failures. The service must remain the owner of active work rather than an Activity; user stop must end work, service teardown must cancel it, and process recreation must not silently reconnect with stale credentials. Avoid wake locks, battery-exemption prompts and unconditional restart. Document notification permission behavior and requirements; honor newer Android restrictions and host manifest configuration.
5. Document registration, MAUI Window wiring, Android host setup and a secure session-runner contract, plus unsupported platforms, background/Doze limits, user stop, process death and reconnection semantics. Do not promise delivery or production-grade experimental protocols.
6. Add focused automated tests for transitions, retry/cancellation, multi-window behavior, teardown and races. Build the integration project, including Android; run targeted existing and new tests. Where an authorized device is unavailable, state clearly that device-level foreground notification, service stop, Doze and background networking are not yet proven. Do not alter retained device data.

## Acceptance

- Existing core remains platform-neutral and behavior-compatible.
- Registration alone causes no network, foreground service, or notification activity.
- An explicit user-started session can survive window backgrounding under the Android foreground-service policy, subject to platform limitations; explicit stop ends retry/work.
- Cleanup and asynchronous errors are observable, start/stop races are covered, and test claims distinguish simulation from real-device validation.
