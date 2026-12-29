# Android synthetic P2P fixture

This separate Android test app references the platform-neutral `TripleG3.P2P` project. It uses only synthetic values and loopback networking; it does not access accounts, Alice QA storage or device contacts. It leaves its uniquely named synthetic recipient files in its own app storage.

The fixture checks local state/receipt reopen, two independent same-device mutual-TLS control sessions, typed messages and cancellation of a pending read. It uses a synthetic in-process fence and exportable test certificate, not protected device keys. It does not establish direct cross-device communication, host migration, native app integration, crash/power-loss durability or production authorization.

On 2026-12-29 the Debug arm64 APK produced `PASS-2` on the owner's Pixel 10 Pro XL, Android API 37. The tested APK SHA-256 was `ACF7579DA4BA03B6DA26C72458F1C2EB37098A5953F550D1715ACC2EB7FE68A1`. The initial standalone Debug launch exited without a result; embedding assemblies and disabling the shared runtime resolved that launch. No app data was cleared and the separate fixture remains installed.

Build from the repository root using the workspace's bounded-command wrapper:

```powershell
& D:\TripleG3\Alice\TripleG3.Alice.Core\scripts\testing\Invoke-BoundedCommand.ps1 -FilePath dotnet -Arguments @('build','tests\TripleG3.P2P.Android.Fixture\TripleG3.P2P.Android.Fixture.csproj','-c','Debug','-f','net11.0-android','-p:RuntimeIdentifier=android-arm64','-warnaserror','-m:1') -TimeoutSeconds 540
```

Installation and launch require an explicitly authorized, idle target. Never uninstall or clear retained QA data; verify the separate application ID and signer before updating an existing fixture. `files/result.txt` contains `RUNNING-2`, `PASS-2` or a sanitized failure type, and must be checked against the current build marker rather than an old result.
