using System.Text.Json;
using PeriscopIQ.Unity;
using AnalyticsClient = PeriscopIQ.Unity.PeriscopIQ;

var scenariosPath = Path.Combine(AppContext.BaseDirectory, "scenarios.json");
using var scenarios = JsonDocument.Parse(await File.ReadAllTextAsync(scenariosPath));
var ids = scenarios.RootElement.GetProperty("scenarios")
    .EnumerateArray()
    .Select(item => item.GetProperty("id").GetString())
    .ToArray();
Require(ids.SequenceEqual(new[]
{
    "batching", "retry-429", "retry-5xx", "retry-timeout", "retry-limit",
    "opt-out", "privacy-mode", "payload-validity"
}), "The shared conformance fixture changed without updating this driver.");

var batchScenario = FindScenario(scenarios.RootElement, "batching");
var batchRequests = new List<AnalyticsRequest>();
using (var batchClient = new AnalyticsClient(Options(
    batchSize: batchScenario.GetProperty("input").GetProperty("batchSize").GetInt32(),
    transport: request =>
    {
        batchRequests.Add(request);
        return Task.FromResult(new AnalyticsResponse { Status = 202 });
    })))
{
    var eventCount = batchScenario.GetProperty("input").GetProperty("events").GetInt32();
    for (var index = 0; index < eventCount; index++)
        batchClient.Event("fixture.event_" + index);
    await batchClient.FlushAsync();
}
var actualBatchSizes = batchRequests
    .Select(request => JsonDocument.Parse(request.Body).RootElement.GetProperty("events").GetArrayLength())
    .ToArray();
var expectedBatchSizes = batchScenario.GetProperty("expectedBatchSizes")
    .EnumerateArray()
    .Select(item => item.GetInt32())
    .ToArray();
Require(actualBatchSizes.SequenceEqual(expectedBatchSizes), "batching must match the shared fixture");

var sent = new List<AnalyticsRequest>();
var statuses = new Queue<int>(new[] { 429, 202 });
var waits = new List<int>();
using var client = new AnalyticsClient(Options(
    batchSize: 3,
    transport: request =>
    {
        sent.Add(request);
        return Task.FromResult(new AnalyticsResponse
        {
            Status = statuses.Count == 0 ? 202 : statuses.Dequeue(),
            RetryAfterMilliseconds = sent.Count == 1 ? 2000 : null
        });
    },
    delay: milliseconds =>
    {
        waits.Add(milliseconds);
        return Task.CompletedTask;
    }));

client.View("game.level.one", new Dictionary<string, object> { ["mode"] = "campaign" });
client.Progression("tutorial.completed");
client.Info("tutorial.enabled", true);
await client.FlushAsync();
Require(sent.Count == 2, "batching and 429 retry should make two attempts");
Require(sent[0].Body == sent[1].Body, "retry must reuse the exact body");
Require(sent[0].IdempotencyKey == sent[1].IdempotencyKey, "retry must reuse its key");
Require(waits.SequenceEqual(new[] { 2000 }), "429 must honor Retry-After");

using var json = JsonDocument.Parse(sent[0].Body);
var root = json.RootElement;
Require(root.GetProperty("privacyMode").GetString() == "zero_id", "mode must be Zero-ID");
Require(root.GetProperty("context").GetProperty("platform").GetString() == "linux", "platform context mismatch");
Require(root.GetProperty("events")[0].GetProperty("ts").GetInt64() % 60 == 0, "timestamp must be minute-coarse");
Require(root.GetProperty("events")[0].GetProperty("params").GetProperty("mode").GetString() == "campaign", "parameters must survive serialization");
Require(root.GetProperty("events")[2].GetProperty("type").GetString() == "info", "info event must be serialized");
Require(root.GetProperty("events")[2].GetProperty("value").GetBoolean(), "info boolean must be serialized");
Require(!sent[0].Body.Contains("cohortHash", StringComparison.Ordinal), "Zero-ID must omit cohort identifiers");
var currentLocale = System.Globalization.CultureInfo.CurrentCulture.Name;
Require(
    new AnalyticsOptions().Locale == (string.IsNullOrEmpty(currentLocale) ? "und" : currentLocale),
    "default locale must use the current culture or the invariant sentinel");

foreach (var (sourceLocale, expectedLocale) in new[]
{
    ("en-US-u-mu-celsius", "en-US"),
    ("es-419", "es"),
    ("zh-Hans-CN", "zh-CN")
})
{
    string localeBody = null;
    using var localeClient = new AnalyticsClient(WithLocale(Options(transport: request =>
    {
        localeBody = request.Body;
        return Task.FromResult(new AnalyticsResponse { Status = 202 });
    }), sourceLocale));
    localeClient.Event("locale_test");
    await localeClient.FlushAsync();
    using var localePayload = JsonDocument.Parse(localeBody);
    Require(
        localePayload.RootElement.GetProperty("context").GetProperty("locale").GetString() == expectedLocale,
        "device locale must be reduced to a supported language/region");
}

foreach (var scenarioId in new[] { "retry-5xx", "retry-timeout", "retry-limit" })
{
    var scenario = FindScenario(scenarios.RootElement, scenarioId);
    var responses = scenario.GetProperty("responses").EnumerateArray().ToArray();
    var requests = new List<AnalyticsRequest>();
    var delays = new List<int>();
    var responseIndex = 0;
    using var retryClient = new AnalyticsClient(Options(
        transport: request =>
        {
            requests.Add(request);
            var scripted = responses[responseIndex++];
            if (scripted.TryGetProperty("timeout", out var timeout) && timeout.GetBoolean())
                return Task.FromException<AnalyticsResponse>(new TimeoutException());
            int? retryAfter = null;
            if (scripted.TryGetProperty("headers", out var headers) &&
                headers.TryGetProperty("retry-after", out var retryHeader))
                retryAfter = (int)(double.Parse(retryHeader.GetString()!, System.Globalization.CultureInfo.InvariantCulture) * 1000);
            return Task.FromResult(new AnalyticsResponse
            {
                Status = scripted.GetProperty("status").GetInt32(),
                RetryAfterMilliseconds = retryAfter
            });
        },
        delay: milliseconds =>
        {
            delays.Add(milliseconds);
            return Task.CompletedTask;
        }));
    retryClient.Event("fixture.retry");
    await retryClient.FlushAsync();
    Require(requests.Count == scenario.GetProperty("expectedAttempts").GetInt32(), scenarioId + " attempt count mismatch");
    Require(requests.All(request => request.Body == requests[0].Body), scenarioId + " must retry the same body");
    Require(requests.All(request => request.IdempotencyKey == requests[0].IdempotencyKey), scenarioId + " must reuse the idempotency key");
}

var beforeOptOut = sent.Count;
client.View("not.sent");
client.OptOut();
await client.FlushAsync();
Require(sent.Count == beforeOptOut, "opt-out must discard events without sending");
Require(!typeof(AnalyticsClient).GetMethods().Any(method => method.Name.Contains("Storage", StringComparison.Ordinal)), "SDK must not expose durable storage");
var sdkSource = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "runtime-source.txt"));
foreach (var forbidden in new[] { "PlayerPrefs", "persistentDataPath", "File.WriteAll", "System.IO.File" })
    Require(!sdkSource.Contains(forbidden, StringComparison.Ordinal), "SDK must not access durable storage: " + forbidden);
Console.WriteLine("Unity SDK conformance passed");

static AnalyticsOptions Options(
    int batchSize = 25,
    Func<AnalyticsRequest, Task<AnalyticsResponse>> transport = null,
    Func<int, Task> delay = null) =>
    new()
    {
        AppId = "app_test000000000000000000000000",
        IngestKey = "pq_ing_production_123456789012345678901234",
        AppVersion = "1.2.3",
        Platform = "linux",
        OsMajor = 0,
        DeviceClass = "desktop",
        Locale = "en-US",
        BatchSize = batchSize,
        Transport = transport,
        Delay = delay,
        Random = () => 0
    };

static AnalyticsOptions WithLocale(AnalyticsOptions options, string locale)
{
    options.Locale = locale;
    return options;
}

static JsonElement FindScenario(JsonElement fixture, string id) =>
    fixture.GetProperty("scenarios").EnumerateArray()
        .Single(item => item.GetProperty("id").GetString() == id);

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
