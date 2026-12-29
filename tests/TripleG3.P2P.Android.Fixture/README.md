# Android synthetic P2P fixture

This separate Android test app references the platform-neutral `TripleG3.P2P` project. It uses only synthetic values and loopback networking; it does not access accounts, Alice QA storage or device contacts. It leaves its uniquely named synthetic recipient files in its own app storage.

The fixture checks local state/receipt reopen, two independent same-device mutual-TLS control sessions, typed messages and cancellation of a pending read. It uses a synthetic in-process fence and exportable test certificate, not protected device keys. The optional `host`, `port` and `pin` intent extras run a direct LAN client against `TripleG3.P2P.Android.PeerFixture`; that desktop listener uses synthetic trust and must run only on a trusted test network. The fixture does not establish host migration, native app integration, crash/power-loss durability or production authorization.

On 2026-12-29 the Debug arm64 APK produced `PASS-2` on the owner's Pixel 10 Pro XL, Android API 37. The tested APK SHA-256 was `ACF7579DA4BA03B6DA26C72458F1C2EB37098A5953F550D1715ACC2EB7FE68A1`. The initial standalone Debug launch exited without a result; embedding assemblies and disabling the shared runtime resolved that launch. Multiple subsequent direct LAN attempts reached the PC by ICMP but timed out before the TCP listener accepted a connection. An owner-created Public-profile rule scoped to the phone and synthetic PC port did not resolve this. Wireless ADB was reconnected to the confirmed Pixel; a reverse-direction test confirmed the phone was listening on TCP 48174, but the PC's direct connection timed out. Wireless ADB's own port remained reachable. The network cause remains unproven; no ADB forwarding or firewall bypass was used. No app data was cleared and the separate fixture remains installed.

Build from the repository root using the workspace's bounded-command wrapper:

```powershell
& D:\TripleG3\Alice\TripleG3.Alice.Core\scripts\testing\Invoke-BoundedCommand.ps1 -FilePath dotnet -Arguments @('build','tests\TripleG3.P2P.Android.Fixture\TripleG3.P2P.Android.Fixture.csproj','-c','Debug','-f','net11.0-android','-p:RuntimeIdentifier=android-arm64','-warnaserror','-m:1') -TimeoutSeconds 540
```

Installation and launch require an explicitly authorized, idle target. Never uninstall or clear retained QA data; verify the separate application ID and signer before updating an existing fixture. `files/result.txt` contains `RUNNING-2`, `PASS-2`, `PASS-PEER` or a sanitized failure type; use a fresh marker or independent peer completion before accepting a result.
