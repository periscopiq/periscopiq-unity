<!-- Generated from agent-guide.json and the PeriscopIQ SDK spec by a script in the PeriscopIQ monorepo. spec-digest: 86fd41b37dc1341a -->

# PeriscopIQ Unity SDK (com.periscopiq.unity) — agent guide

You are a coding agent integrating PeriscopIQ into an app. Follow this guide exactly. Zero-ID Unity analytics client with bounded volatile batching and static game progression helpers.
Platform: Unity / C#. Supported privacy modes: Zero-ID only.

## 1. Before you start

Ask the developer for the app's platform, goals and (when instrumentation is for an existing
dashboard app) the app ID. Propose an event plan and get it confirmed before editing code. Never
invent an app ID or ingest key, never commit a real key, and never print credentials.

## 2. Install

```sh
Unity Package Manager: add package from git URL https://github.com/periscopiq/periscopiq-unity.git
```

- Use an owner-provided app ID and write-only key; never put real credentials in source control.
- The portable .NET tests require no Unity editor or network access.
- The SDK has no durable event, session, identifier or opt-out storage.

## 3. Configure

```csharp
using PeriscopIQ.Unity;

var analytics = new PeriscopIQ(new AnalyticsOptions {
    AppId = "app_YOUR_APP_ID",
    IngestKey = "YOUR_PUBLIC_INGEST_KEY",
    AppVersion = "1.0.0",
    Platform = "other",
    OsMajor = 0,
    DeviceClass = "desktop",
    Locale = "en-US",
    Environment = "debug"
});
```

Options:

| Option                 | Meaning                                                         |
| ---------------------- | --------------------------------------------------------------- |
| `AppId`                | Required. App ID supplied by the app owner.                     |
| `IngestKey`            | Required. Write-only key supplied by the app owner.             |
| `AppVersion`           | Required. Semantic app version.                                 |
| `Platform`             | Required coarse wire-schema platform value supplied by the app. |
| `OsMajor`              | Coarse OS major version only; use 0 when unavailable.           |
| `DeviceClass`          | Required coarse schema device class.                            |
| `Locale`               | Optional BCP 47 locale; defaults to the current culture. The SDK retains a valid ISO 3166-1 alpha-2 region (including after a script subtag) and omits the field when no region is available. |
| `FlushIntervalSeconds` | Optional flush interval from 1 to 600 seconds; defaults to 30.  |
| `Environment`          | `production` (default), `testflight` or `debug`.                |

- Call FlushAsync on application background and dispose the client at teardown.
- Set Debug to suppress network sends and enable diagnostics; use environment debug for staging traffic.

## 4. Public methods

The method surface below is the cross-SDK contract from `docs/sdk/spec.md` §1.1.

| Method                         | Description                                                                        |
| ------------------------------ | ---------------------------------------------------------------------------------- |
| `view(name, options?)`         | Send a `view` event.                                                               |
| `feature(name, options?)`      | Send a `feature` event.                                                            |
| `event(name, options?)`        | Send a generic `event`.                                                            |
| `value(name, value, options?)` | Send a `value` event carrying a numeric `value` (and optional `unit`).             |
| `info(name, value, options?)`  | Send an `info` event (configuration-state count).                                  |
| `flush()`                      | Flush any buffered events immediately (idempotent).                                |
| `optOut()`                     | Permanently stop sending events (app-level opt-out — the app persists the choice). |
| `optIn()`                      | Re-enable sending after an opt-out.                                                |

- LevelView emits a static view name, Progression emits a feature, and FunnelStep emits a static funnel event.
- Do not derive event names from player IDs, level instance IDs or runtime-generated text.

## 5. Naming rules and limits

Copied from the PeriscopIQ SDK spec (`docs/sdk/spec.md` §1.3, see https://docs.periscopiq.com), which is binding. An event that
breaks these rules is dropped by the SDK or rejected by ingest.

Everything the SDK accepts at the API boundary MUST conform to the wire-schema limits. The
PeriscopIQ wire-schema constants are authoritative:

- Event name: `^[a-z][a-z0-9_.]{0,63}$` — lowercase Latin letters, digits, underscores and
  periods, at most 64 characters (`NAME_REGEX`).
- Event count: at most 100 events per batch (`MAX_EVENTS_PER_BATCH`). The per-key quota
  bucket admits exactly one maximal batch per burst window (100 events). Test batches are also
  subject to the per-app test quota; if that stricter quota rejects, the per-key charge is refunded
  and the batch receives `429` without draining normal quota.
- Batch size: at most 64 KiB of UTF-8 JSON per batch (`MAX_BATCH_BYTES`).
- Params: at most 10 per event (`MAX_PARAMS_PER_EVENT`); key ≤ 32 characters
  (`MAX_PARAM_KEY_LENGTH`); string value ≤ 100 UTF-16 code units (`MAX_PARAM_VALUE_LENGTH`);
  number/boolean values (finite numbers only). Numbers follow the ingest field policy
  (`E_PARAM_VALUE` in the ingest API docs): integers below 2^24 (16,777,216) and
  non-integer floats with |v| ≤ 1e12. Larger integers look like identifiers (phone numbers,
  IPv4-as-integer) and are rejected.
- **Number conventions:** send durations in **seconds** (unit `s`; integers cover up to
  ~194 days, fractions such as `0.25` give sub-second precision), not milliseconds, which pass
  2^24 after ~4.6 h. Send sizes in `kb` or `mb`, and money in minor units only when it stays
  below 2^24 (otherwise major units with fractions). The SDK SHOULD apply the same check and
  drop the param or event with a debug diagnostic rather than send it.
- `value` events: numeric `value` required except for a pre-bucketed duration diagnostic; optional `unit` token
  `^[a-z][a-z0-9_]{0,15}$` (≤ 16 characters, e.g. `s`, `kb`, `usd`, `item`).
- **Diagnostics (opt-in per app):** duration values use `value` events with `unit` `ns`, `us`,
  `ms`, `s`, `min` or `h`, and a finite non-negative sample. The server maps samples to fixed
  millisecond log-linear buckets (<1ms through ≥32768ms); SDKs may instead send a recognized
  `durationBucket` with no raw `value` or `unit`. Error events use only `type: "error"`,
  `domain`, `name`, `code` and `ts`. These fields must be bounded tokens, never free text.
  Messages, stack traces, arbitrary context, params and `cohortHash` MUST NOT be sent. The
  server accepts either diagnostic only when the app's `diagnostics_enabled` setting is enabled;
  SDK configuration cannot opt the app in. To populate the Performance view, instrument app
  lifecycle/operation durations and use the conventional names `app.launch_time` and `app.hang`;
  these are application-reported values, not automatic SDK events. Prefer seconds for the numeric
  value (for example `value("app.launch_time", durationSeconds, { unit: "s" })`). The dashboard
  displays bucketed milliseconds, and does not receive or retain the raw duration.
- `ts`: unix seconds (integer ≥ 0); a multiple of 60 in `zero_id` mode.
- Context (`platform`, `osMajor`, `deviceClass`, `appVersion`) MUST be supplied by the integrator;
  the SDK MUST NOT fabricate or guess these. Locale defaults to the current culture and is
  normalized to language plus a valid ISO 3166-1 alpha-2 region, including when a script subtag
  precedes the region. If no region is available, omit `locale` so the server can use Cloudflare
  `cf.country`. The server platform uses `osMajor: 0` and `deviceClass: "other"` as explicit
  unavailable-value sentinels unless the integrator supplies coarse, non-identifying context.
- Any object or field not listed in the field table MUST be rejected at `configure` / API-call
  time (no silently-dropped unknown keys).

The app's reporting timezone is configured separately in dashboard settings and is not an SDK
option or event field. Ingest continues to write UTC-hour aggregates; the server uses the saved
IANA timezone for daily compaction and query bucketing.

If a caller passes an event that does **not** satisfy these rules, the SDK MUST drop it and
surface a diagnostic in debug mode. It MUST NOT send the malformed event.

## 6. Forbidden data

Never put the following into event names, parameter keys or parameter values:

- personal data: emails, names, phone numbers, addresses, user or account IDs, session IDs, device
  IDs, advertising IDs, IP addresses, tokens, JWTs, UUIDs and other hex or base64 identifiers
- free text: search queries, form input, messages, error messages, stack traces
- raw URLs, query strings and fragments, and route paths containing resource IDs
- long digit runs, card-like numbers and anything resembling an identifier

Event names must be static. Parameters must be small bounded enums, booleans or small numbers; do
not interpolate runtime values into names. The ingest PII scrubber rejects or drops anything that
looks like personal data, and a rejected event is lost, so avoid triggering it instead of trying to
disguise values. Never read or store identifiers to build your own user linkage.

The SDK itself, per `docs/sdk/spec.md` §10, MUST NEVER:

- persist events to disk, localStorage, IndexedDB, files, or any other durable store
- read advertising identifiers (IDFA / GAID) or any other identifier of any kind — neither to send nor to store
- set cookies
- read device identifiers (UDID, IMEI, MAC, Android ID, etc.)
- use fingerprinting — including device-class or OS-level fingerprinting to disambiguate users
- send IP-derived data (region, location, network details) — a valid locale region may be sent; when absent the server may use Cloudflare `cf.country`
- switch privacy modes on its own (Cohort mode is server-approved per app)
- retry a batch past the maximum attempt count or silently rewrite a rejected event

## 7. Zero-ID versus Cohort

|                 | Zero-ID (`zero_id`, default)                                                | Anonymous Cohort (`cohort`)                                                   |
| --------------- | --------------------------------------------------------------------------- | ----------------------------------------------------------------------------- |
| Identifier      | None is read, stored or derived                                             | A hash derived on the device; the identifier source never leaves it           |
| Timestamps      | Quantized to the minute                                                     | Minute-coarse                                                                 |
| Funnels         | Independent aggregate step totals (`ordered: false`); no unique-user counts | Minute-coarse ordering, small-count suppression                               |
| Extra SDK calls | None                                                                        | `setUserIdentifier` is available only in this mode                            |
| How enabled     | Default for every app                                                       | Granted and recorded server-side per app; the SDK never switches modes itself |

This SDK supports Zero-ID only. Do not configure Cohort mode. Never add parameters that
re-identify people in either mode. Binding rules: the PeriscopIQ privacy spec (https://docs.periscopiq.com).

## 8. Instrumentation plan

Prefer a few meaningful events: views for screens or pages, `feature` for feature usage,
`event` for completed actions, and `value` only for a numeric measure with a unit. Check the
plan against the app's existing events with the MCP `describe_schema` tool or the
`instrument_app` MCP prompt. When the app uses a closed schema (`schemaMode: "closed"`), only
declared event names, parameter keys, types and enum values are accepted, so add new names to the
registry first or they will be rejected.

Example plan — A Unity game with static level and progression events.

```csharp
analytics.LevelView("game.level.one");
analytics.Progression("tutorial.completed");
analytics.FunnelStep("onboarding", "complete");
await analytics.FlushAsync();
```

## 9. Verify with Live Tail

1. Configure with `environment: "debug"` (test traffic) and run the app. Do not set `debug: true`
   for this step: it captures events locally and sends nothing.
2. Open **Live Tail** for the app in the PeriscopIQ dashboard and trigger each planned event.
3. Accepted events appear with normalized dimensions and scrubbed params. Rejected events show
   reason codes only, never values. Live Tail forwards at most five events and stores nothing.
4. Fix every rejection (naming, limits, forbidden data) and re-run until none remain.
5. Switch `environment` back to the real value for release builds.

Reference: ingest API and SDK spec at https://docs.periscopiq.com.
