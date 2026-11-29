# PeriscopIQ Unity SDK

`com.periscopiq.unity` is the Unity / C# client for [PeriscopIQ](https://docs.periscopiq.com),
privacy-first app analytics. PeriscopIQ's default privacy mode is **Zero-ID**: no identifier is
read, stored or derived, and event timestamps are quantized to the minute. PeriscopIQ also offers
an optional, server-approved Anonymous Cohort mode; **this Unity SDK implements Zero-ID only**.

What the SDK does:

- Keeps event batches in process memory only, flushes periodically (default every 30 s) and on
  `FlushAsync`, and retries 429/5xx/timeouts a bounded number of times with the same body and
  idempotency key.
- Validates event names and parameters against the wire-schema limits and drops invalid events.
- Never accesses Unity preferences, files, device/advertising identifiers or IP/network metadata.
  Platform, OS major and device class are supplied by your app. Locale defaults to the current
  culture; the SDK retains only a valid language and ISO 3166-1 alpha-2 region (including regions
  after a script subtag). If no region is available, it omits locale so the server can use the
  Cloudflare `cf.country` value.
- Provides gameplay helpers: `LevelView`, `Progression` and `FunnelStep`.

## Install

The package is **not yet published to the Unity Asset Store or any UPM registry**. Install it from
git or from a local checkout (Unity 2022.3 or newer):

- **Git URL:** Package Manager → *+* → *Add package from git URL…* →
  `https://github.com/periscopiq/periscopiq-unity.git` (append `#<tag-or-commit>` to pin a version).
- **From disk:** clone this repository, then Package Manager → *+* → *Add package from disk…* and
  select its `package.json`.

## Usage

```csharp
using PeriscopIQ.Unity;

var analytics = new PeriscopIQ.Unity.PeriscopIQ(new AnalyticsOptions
{
    AppId = "app_YOUR_APP_ID",          // supplied by the app owner
    IngestKey = "YOUR_PUBLIC_INGEST_KEY", // write-only key; never commit a real key
    AppVersion = "1.0.0",
    Platform = "other",
    OsMajor = 0,
    DeviceClass = "desktop",
    Locale = "en-US",                    // device locale; omit when no ISO region is available
    Environment = "debug"                // "production" (default), "testflight" or "debug"
});

analytics.LevelView("game.level.one");
analytics.Progression("tutorial.completed");
analytics.FunnelStep("onboarding", "complete");
analytics.Value("level.duration", 42.5, unit: "s");
await analytics.FlushAsync();            // e.g. in OnApplicationPause
analytics.Dispose();                     // at teardown
```

Use static event names only (`^[a-z][a-z0-9_.]{0,63}$`) and never put personal data, identifiers,
free text or URLs into names or parameters. `OptOut()` / `OptIn()` stop and resume sending; the SDK
does not persist the choice, so your app must. See [AGENTS.md](AGENTS.md) for the full naming
rules, limits and forbidden data.

A sample scene is available under *Samples* in the Package Manager (`Samples~/Basic`). Replace the
inspector placeholders with your own staging credentials locally; do not commit them.

## Draft store disclosures

Draft wording for this SDK's contribution only; pending legal review. Apps must assess and disclose
their complete data practices.

- **Apple:** Product Interaction; Diagnostics when enabled; **Not Linked to You**; **Not used for
  tracking**; no App Tracking Transparency (ATT) prompt.
- **Google Play:** App interactions; Diagnostics when enabled; not shared; no identifiers.

The client uses no cookies, device storage, device or advertising identifiers, fingerprinting, or
IP-derived values. A region is sent only when present in the locale; otherwise the server may use
Cloudflare `cf.country`. The SDK does not claim that the app collects no data.

See [Apple privacy labels](https://docs.periscopiq.com/privacy/privacy-labels/) and
[Google Play data safety](https://docs.periscopiq.com/privacy/google-play-data-safety/).

## Development

The portable conformance tests run on plain .NET (SDK 11) without the Unity editor or network:

```sh
dotnet run --project "Tests~/PeriscopIQ.Conformance.csproj" --configuration Release
```

`Tests~/conformance/scenarios.json` is the shared cross-SDK conformance fixture, vendored from the
PeriscopIQ monorepo (`packages/conformance/scenarios.json`). The `~` suffix keeps the tests out of
Unity's asset import. The end-to-end sample scene requires a Unity editor and a configured app and
is not run in CI.

The storage-free source guard and its self-test run in CI; run them locally with:

```sh
python3 "Tests~/storage_free_guard.py"
python3 "Tests~/storage_free_guard.py" --self-test
```

## Documentation

Documentation: https://docs.periscopiq.com

## Licence

MIT — see [LICENSE](LICENSE). Copyright (c) 2026 PeriscopIQ.
