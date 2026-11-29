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
Require(batchRequests.All(request =>
    request.Method == "POST" && request.Url.StartsWith("https://", StringComparison.Ordinal) &&
    !string.IsNullOrEmpty(request.IdempotencyKey) &&
    System.Text.Encoding.UTF8.GetByteCount(request.Body) <= 64 * 1024),
    "requests must use HTTPS POST, an idempotency key and stay within the byte limit");
foreach (var request in batchRequests)
{
    using var payload = JsonDocument.Parse(request.Body);
    Require(payload.RootElement.GetProperty("events").GetArrayLength() <= 100,
        "request event count must stay within the wire limit");
}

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

var cancelSent = new List<AnalyticsRequest>();
var cancelGate = new TaskCompletionSource<AnalyticsResponse>();
using var cancelSource = new CancellationTokenSource();
using (var cancelClient = new AnalyticsClient(Options(
    transport: async request =>
    {
        cancelSent.Add(request);
        if (cancelSent.Count == 1) return await cancelGate.Task;
        return new AnalyticsResponse { Status = 202 };
    })))
{
    cancelClient.Event("game.cancelled");
    var cancelled = cancelClient.FlushAsync(cancelSource.Token);
    cancelSource.Cancel();
    cancelGate.SetException(new OperationCanceledException(cancelSource.Token));
    var cancelFlushed = false;
    try { await cancelled; } catch (OperationCanceledException) { cancelFlushed = true; }
    Require(cancelFlushed, "caller cancellation must propagate");
    await cancelClient.FlushAsync();
}
Require(cancelSent.Count == 2, "flush after cancellation must resend the batch");
Require(cancelSent[0].IdempotencyKey == cancelSent[1].IdempotencyKey, "cancelled send must reuse its key");
Require(cancelSent[0].Body == cancelSent[1].Body, "cancelled send must reuse the exact body");

using var json = JsonDocument.Parse(sent[0].Body);
var root = json.RootElement;
Require(root.GetProperty("privacyMode").GetString() == "zero_id", "mode must be Zero-ID");
Require(root.GetProperty("context").GetProperty("platform").GetString() == "linux", "platform context mismatch");
Require(root.GetProperty("events")[0].GetProperty("ts").GetInt64() % 60 == 0, "timestamp must be minute-coarse");
Require(root.GetProperty("events")[0].GetProperty("params").GetProperty("mode").GetString() == "campaign", "parameters must survive serialization");
Require(root.GetProperty("events")[2].GetProperty("type").GetString() == "info", "info event must be serialized");
Require(root.GetProperty("events")[2].GetProperty("value").GetBoolean(), "info boolean must be serialized");
Require(!sent[0].Body.Contains("cohortHash", StringComparison.Ordinal), "Zero-ID must omit cohort identifiers");

foreach (var (sourceLocale, expectedLocale) in new[]
{
    ("en-US-u-mu-celsius", "en-US"),
    ("es-419", null),
    ("en", null),
    ("zh-Hans-CN", "zh-CN"),
    ("zh-Hant-TW", "zh-TW"),
    ("fr-XX", null),
    ("und", null)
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
    var context = localePayload.RootElement.GetProperty("context");
    if (expectedLocale == null)
        Require(!context.TryGetProperty("locale", out _), "locale without an ISO region must be omitted");
    else
        Require(context.GetProperty("locale").GetString() == expectedLocale,
            "device locale must retain an ISO region after script-aware normalization");
}

var previousCulture = System.Globalization.CultureInfo.CurrentCulture;
string defaultCultureLocale;
try
{
    System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("zh-Hans-CN");
    defaultCultureLocale = new AnalyticsOptions().Locale;
}
finally
{
    System.Globalization.CultureInfo.CurrentCulture = previousCulture;
}
Require(defaultCultureLocale == "zh-Hans-CN", "default locale must come from the current culture");
string defaultLocaleBody = null;
using (var defaultLocaleClient = new AnalyticsClient(WithLocale(Options(transport: request =>
{
    defaultLocaleBody = request.Body;
    return Task.FromResult(new AnalyticsResponse { Status = 202 });
}), defaultCultureLocale)))
{
    defaultLocaleClient.Event("default_locale_test");
    await defaultLocaleClient.FlushAsync();
}
using (var defaultLocalePayload = JsonDocument.Parse(defaultLocaleBody))
{
    Require(defaultLocalePayload.RootElement.GetProperty("context").GetProperty("locale").GetString() == "zh-CN",
        "default culture locale must use script-aware region normalization");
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

var diagnosticRequests = new List<AnalyticsRequest>();
using (var diagnosticClient = new AnalyticsClient(Options(transport: request =>
{
    diagnosticRequests.Add(request);
    return Task.FromResult(new AnalyticsResponse { Status = 202 });
})))
{
    diagnosticClient.Value("app.launch_time", 1.25, "s");
    await diagnosticClient.FlushAsync();
}
using (var diagnosticPayload = JsonDocument.Parse(diagnosticRequests.Single().Body))
{
    var diagnostic = diagnosticPayload.RootElement.GetProperty("events")[0];
    Require(diagnostic.GetProperty("name").GetString() == "app.launch_time", "recognized duration diagnostics should be accepted");
    Require(diagnostic.GetProperty("unit").GetString() == "s", "duration unit must be preserved");
}

var invalidDiagnostic = new List<AnalyticsRequest>();
using (var diagnosticClient = new AnalyticsClient(Options(transport: request =>
{
    invalidDiagnostic.Add(request);
    return Task.FromResult(new AnalyticsResponse { Status = 202 });
})))
{
    diagnosticClient.Value("app.launch_time", -1, "s");
    diagnosticClient.Value("app.hang", 1, "seconds");
    diagnosticClient.Value("app.launch_time", 1, "s", new Dictionary<string, object> { ["state"] = true });
    await diagnosticClient.FlushAsync();
}
Require(invalidDiagnostic.Count == 0, "invalid diagnostic samples and params must be dropped");

var concurrentRequests = new List<AnalyticsRequest>();
using (var concurrentClient = new AnalyticsClient(Options(
    batchSize: 100,
    transport: request =>
    {
        lock (concurrentRequests) concurrentRequests.Add(request);
        return Task.FromResult(new AnalyticsResponse { Status = 202 });
    })))
{
    Parallel.For(0, 250, index => concurrentClient.Event("concurrent.event_" + index));
    await concurrentClient.FlushAsync();
}
var concurrentNames = concurrentRequests
    .SelectMany(request => JsonDocument.Parse(request.Body).RootElement.GetProperty("events")
        .EnumerateArray().Select(item => item.GetProperty("name").GetString()))
    .ToArray();
Require(concurrentNames.Length == 250 && concurrentNames.Distinct().Count() == 250,
    "concurrent recording and flushing must not lose or duplicate events");

var cancelRequests = new List<AnalyticsRequest>();
using (var cancelClient = new AnalyticsClient(Options(transport: request =>
{
    cancelRequests.Add(request);
    return Task.FromResult(new AnalyticsResponse { Status = 202 });
})))
{
    cancelClient.Event("cancel.retained");
    using var cancellation = new CancellationTokenSource();
    cancellation.Cancel();
    try
    {
        await cancelClient.FlushAsync(cancellation.Token);
        throw new InvalidOperationException("cancelled flush should honor cancellation");
    }
    catch (OperationCanceledException)
    {
    }
    await cancelClient.FlushAsync();
}
Require(cancelRequests.Count == 1, "cancelling before send must retain the queued event for a later flush");

var authRequests = new List<AnalyticsRequest>();
using (var authClient = new AnalyticsClient(Options(transport: request =>
{
    authRequests.Add(request);
    return Task.FromResult(new AnalyticsResponse { Status = 401 });
})))
{
    authClient.Event("auth.rejected");
    await authClient.FlushAsync();
    authClient.Event("auth.stopped");
    await authClient.FlushAsync();
}
Require(authRequests.Count == 1, "401 must stop future sends and clear buffered events");

var permanentFailureStatuses = new Queue<int>(new[] { 400, 202 });
var permanentFailureRequests = new List<AnalyticsRequest>();
using (var failureClient = new AnalyticsClient(Options(transport: request =>
{
    permanentFailureRequests.Add(request);
    return Task.FromResult(new AnalyticsResponse { Status = permanentFailureStatuses.Dequeue() });
})))
{
    failureClient.Event("request.invalid");
    await failureClient.FlushAsync();
    failureClient.Event("request.valid");
    await failureClient.FlushAsync();
}
Require(permanentFailureRequests.Count == 2,
    "permanent client errors must drop only that batch without retrying or stopping the client");

var queueRelease = new TaskCompletionSource<AnalyticsResponse>(
    TaskCreationOptions.RunContinuationsAsynchronously);
var queueStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var queueSent = new List<string>();
using (var queueClient = new AnalyticsClient(new AnalyticsOptions
{
    AppId = "app_test000000000000000000000000",
    IngestKey = "pq_ing_production_123456789012345678901234",
    AppVersion = "1.2.3",
    Platform = "linux",
    DeviceClass = "desktop",
    Locale = "en-US",
    BatchSize = 1,
    Transport = request =>
    {
        queueStarted.TrySetResult(true);
        queueSent.Add(JsonDocument.Parse(request.Body).RootElement.GetProperty("events")[0]
            .GetProperty("name").GetString()!);
        return queueRelease.Task;
    }
}))
{
    queueClient.Event("queue.first");
    await queueStarted.Task;
    for (var index = 0; index < 10; index++)
        queueClient.Event("queue.event_" + index);
    queueRelease.SetResult(new AnalyticsResponse { Status = 202 });
    await queueClient.FlushAsync();
}
Require(queueSent.Count == 10 && !queueSent.Contains("queue.event_9"),
    "a full queue must drop only new events and not duplicate an in-flight batch");

var queueDiagnostics = new List<string>();
using (var debugQueueClient = new AnalyticsClient(new AnalyticsOptions
{
    AppId = "app_test000000000000000000000000",
    IngestKey = "pq_ing_production_123456789012345678901234",
    AppVersion = "1.2.3",
    Platform = "linux",
    DeviceClass = "desktop",
    Locale = "en-US",
    BatchSize = 1,
    Debug = true,
    Diagnostic = queueDiagnostics.Add
}))
{
    for (var index = 0; index < 11; index++)
        debugQueueClient.Event("queue.debug_" + index);
    Require(queueDiagnostics.Contains("queue full"), "a bounded queue drop must be diagnosed in debug mode");
}

using (var callbackClient = new AnalyticsClient(new AnalyticsOptions
{
    AppId = "app_test000000000000000000000000",
    IngestKey = "pq_ing_production_123456789012345678901234",
    AppVersion = "1.2.3",
    Platform = "linux",
    DeviceClass = "desktop",
    Debug = true,
    Diagnostic = _ => throw new InvalidOperationException("diagnostic callback")
}))
{
    callbackClient.Event("Invalid uppercase");
}

foreach (var invalidEndpoint in new[]
{
    "http://ingest.periscopiq.com/v1/ingest",
    "https://user:password@ingest.periscopiq.com/v1/ingest",
    "https://ingest.periscopiq.com/v1/ingest?token=secret",
    "https://ingest.periscopiq.com/v1/ingest#fragment"
})
{
    try
    {
        _ = new AnalyticsClient(WithEndpoint(Options(), invalidEndpoint));
        throw new InvalidOperationException("invalid endpoint should be rejected");
    }
    catch (ArgumentException)
    {
    }
}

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

static AnalyticsOptions WithEndpoint(AnalyticsOptions options, string endpoint)
{
    options.Endpoint = endpoint;
    return options;
}

static JsonElement FindScenario(JsonElement fixture, string id) =>
    fixture.GetProperty("scenarios").EnumerateArray()
        .Single(item => item.GetProperty("id").GetString() == id);

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
