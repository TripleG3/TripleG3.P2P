# Android synthetic P2P fixture

This separate Android test app references the platform-neutral `TripleG3.P2P` project. Its default checks use synthetic values and loopback networking; optional peer checks use a direct LAN connection. It does not access accounts, Alice QA storage or device contacts. It leaves its uniquely named synthetic recipient files in its own app storage. This is a native Android fixture, not a MAUI app: it does not exercise the `TripleG3.P2P.Maui` foreground service or window lifecycle.

The fixture displays packaged Alice artwork and a status panel; the spinner is visible only while a test is running, and the final result or permission denial remains visible. The artwork is reused from Project Alice. The fixture checks local state/receipt reopen, two independent same-device mutual-TLS control sessions, typed messages and cancellation of a pending read. It uses a synthetic in-process fence and exportable test certificate, not protected device keys. The optional `host`, `port` and `pin` intent extras run a direct LAN client against `TripleG3.P2P.Android.PeerFixture`; that desktop listener uses synthetic trust and must run only on a trusted test network. The fixture does not establish host migration, native app integration, crash/power-loss durability or production authorization.

On 2026-12-29 the Debug arm64 fixture passed `PASS-2` on the owner's Pixel 10 Pro XL, Android API 37, for same-device checks. Direct LAN TCP initially timed out in both directions: the API 37-targeted fixture had not requested `android.permission.ACCESS_LOCAL_NETWORK`, and Android recorded a rejected operation. After the owner granted the fixture's runtime permission, direct PC-to-Pixel and Pixel-to-PC mutual TLS, typed request/reply and reconnect each passed on both ends without ADB forwarding. The tested Android APK SHA-256 was `52D7C414D1B60929EE7C8B9357158FBC14148A78143CDB013F773F2ED584FEFC`. Windows test certificates required an imported temporary user-key PFX for Schannel. The owner-created firewall rule remains enabled. These are synthetic exportable certificates and an allow-all fixture authorizer; protected keys, durable cross-device receipts, host migration, other networks and production authorization remain unverified. No app data was cleared and the separate fixture remains installed.

On 2026-12-29 the artwork/status update built without warnings and was installed in place on the idle Pixel with matching signer and installed APK hash `ED845B0AB5E769B8EEA2289562088313F9D7C0AB3311288CA2EE87E2E69E35C6`; a fresh same-device run returned `PASS-2`. The updated screen's rendered layout and contrast were not inspected; this is not a new cross-device test.

Build from the repository root with the .NET 11 Android workload installed:

```powershell
dotnet build tests\TripleG3.P2P.Android.Fixture\TripleG3.P2P.Android.Fixture.csproj -c Debug -f net11.0-android -p:RuntimeIdentifier=android-arm64 -warnaserror -m:1
```

Use the app's actual target ABI when deploying; this command builds the fixture's configured arm64 APK.

Installation and launch require an explicitly authorized, idle target. Never uninstall or clear retained QA data; verify the separate application ID and signer before updating an existing fixture. On Android 17 when targeting API 37, the fixture requests local-network access at runtime; honor denial or revocation. `files/result.txt` contains `RUNNING-2`, `PASS-2`, `PASS-PEER`, a denial or a sanitized failure type; corroborate the result with the independently completed peer.
