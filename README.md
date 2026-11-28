# Unity SDK

Import this folder as a Unity package (`com.periscopiq.unity`). Configure `PeriscopIQ.Unity.AnalyticsOptions`
with app-provided app ID/key, semantic version, coarse platform/OS major/device class and locale.
The SDK is Zero-ID only, keeps event batches in process memory, periodically flushes at the
configured interval, and uses an injectable transport for tests; it never accesses Unity
preferences, files, identifiers or raw system metadata.

Gameplay helpers are `View`/`LevelView`, `Feature`/`Progression`, and `FunnelStep`. Pass static
event-name values only. `FlushAsync` is useful on app background; the sample scene sends
`game.level.one`, `tutorial.completed` and `funnel.onboarding.complete` in `debug` environment.
Replace the inspector placeholders with owner-provided staging credentials only in the local
Unity editor. Do not commit credentials.

Portable tests: `dotnet run --project sdks/unity/tests/PeriscopIQ.Conformance.csproj --configuration Release`.
The end-to-end sample scene requires Unity and a configured staging app; no engine or staging
account is available in this checkout.
