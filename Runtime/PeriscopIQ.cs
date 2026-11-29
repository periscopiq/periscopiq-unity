using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PeriscopIQ.Unity
{
    public sealed class AnalyticsOptions
    {
        public string AppId { get; set; }
        public string IngestKey { get; set; }
        public string AppVersion { get; set; }
        public string Platform { get; set; }
        public int OsMajor { get; set; }
        public string DeviceClass { get; set; }
        public string Locale { get; set; } = GetDefaultLocale();
        public string Endpoint { get; set; } = "https://ingest.periscopiq.com/v1/ingest";
        public string Environment { get; set; } = "production";
        public int BatchSize { get; set; } = 25;
        public int FlushIntervalSeconds { get; set; } = 30;
        public bool Debug { get; set; }
        public Action<string> Diagnostic { get; set; }
        public Func<AnalyticsRequest, Task<AnalyticsResponse>> Transport { get; set; }
        public Func<int, Task> Delay { get; set; }
        public Func<double> Random { get; set; }

        private static string GetDefaultLocale()
        {
            var locale = CultureInfo.CurrentCulture.Name;
            return string.IsNullOrEmpty(locale) ? "und" : locale;
        }
    }

    public sealed class AnalyticsRequest
    {
        public string Url { get; set; }
        public string Method { get; set; } = "POST";
        public string IdempotencyKey { get; set; }
        public string Body { get; set; }
    }

    public sealed class AnalyticsResponse
    {
        public int Status { get; set; }
        public int? RetryAfterMilliseconds { get; set; }
    }

    public sealed class PeriscopIQ : IDisposable
    {
        public const string Version = "0.1.0";
        private const int MaxEvents = 100;
        private const int MaxBatchBytes = 64 * 1024;
        private const int MaxAttempts = 5;
        private static readonly HttpClient Http = new HttpClient();
        private static readonly HashSet<string> Platforms = new HashSet<string>
        {
            "ios", "android", "web", "macos", "windows", "linux", "server", "other"
        };
        private static readonly HashSet<string> DeviceClasses = new HashSet<string>
        {
            "phone", "tablet", "desktop", "tv", "watch", "headset", "other"
        };
        private readonly AnalyticsOptions options;
        private readonly List<Dictionary<string, object>> events = new List<Dictionary<string, object>>();
        private bool optedOut;
        private bool stopped;
        private bool disposed;
        private Task flushTask;
        private readonly CancellationTokenSource periodicCancellation = new CancellationTokenSource();
        private Task periodicFlush;

        public PeriscopIQ(AnalyticsOptions options)
        {
            this.options = Validate(options);
            periodicFlush = RunPeriodicFlush();
        }

        public void View(string name, IDictionary<string, object> parameters = null) => Record("view", name, parameters);
        public void Feature(string name, IDictionary<string, object> parameters = null) => Record("feature", name, parameters);
        public void Event(string name, IDictionary<string, object> parameters = null) => Record("event", name, parameters);

        public void Info(string name, object value)
        {
            if (!(value is bool) &&
                (!(value is string text) || !System.Text.RegularExpressions.Regex.IsMatch(text, "^[a-z0-9][a-z0-9_.-]{0,31}$")))
            {
                Report("bad info value");
                return;
            }
            var item = CreateEvent("info", name, null);
            if (item == null) return;
            item["value"] = value;
            Enqueue(item);
        }

        public void Value(string name, double value, string unit = null, IDictionary<string, object> parameters = null)
        {
            if (!ValidNumber(value) || (unit != null && !System.Text.RegularExpressions.Regex.IsMatch(unit, "^[a-z][a-z0-9_]{0,15}$")))
            {
                Report("bad value");
                return;
            }
            var item = CreateEvent("value", name, parameters);
            if (item == null) return;
            item["value"] = value;
            if (unit != null) item["unit"] = unit;
            Enqueue(item);
        }

        public void LevelView(string levelName) => View(levelName);
        public void Progression(string featureName) => Feature(featureName);

        public void FunnelStep(string funnelName, string stepName)
        {
            var name = "funnel." + funnelName + "." + stepName;
            if (!ValidName(name)) return;
            Event(name);
        }

        public Task FlushAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            if (flushTask != null && !flushTask.IsCompleted) return flushTask;
            if (disposed || optedOut || stopped || options.Debug) return Task.CompletedTask;
            flushTask = FlushBatches(cancellationToken);
            return flushTask;
        }

        private async Task FlushBatches(CancellationToken cancellationToken)
        {
            while (events.Count > 0 && !optedOut && !stopped && !disposed)
            {
                var count = Math.Min(Math.Min(events.Count, options.BatchSize), MaxEvents);
                var payload = CreatePayload(events.GetRange(0, count));
                while (count > 1 && Encoding.UTF8.GetByteCount(payload) > MaxBatchBytes)
                {
                    count--;
                    payload = CreatePayload(events.GetRange(0, count));
                }
                if (Encoding.UTF8.GetByteCount(payload) > MaxBatchBytes)
                {
                    events.RemoveAt(0);
                    Report("event too large");
                    continue;
                }

                var key = Guid.NewGuid().ToString();
                var batch = new AnalyticsRequest { Url = options.Endpoint, Method = "POST", IdempotencyKey = key, Body = payload };
                events.RemoveRange(0, count);
                for (var attempt = 1; attempt <= MaxAttempts; attempt++)
                {
                    if (optedOut || stopped || disposed) break;
                    cancellationToken.ThrowIfCancellationRequested();
                    AnalyticsResponse response;
                    try
                    {
                        response = await Send(batch).ConfigureAwait(false);
                    }
                    catch
                    {
                        if (attempt == MaxAttempts) break;
                        await Wait(RetryDelay(attempt)).ConfigureAwait(false);
                        continue;
                    }

                    if (response.Status == 202) break;
                    if (response.Status == 401)
                    {
                        stopped = true;
                        events.Clear();
                        Report("bad key");
                        break;
                    }
                    if (attempt == MaxAttempts || (response.Status != 429 && response.Status < 500))
                    {
                        Report("batch dropped");
                        break;
                    }
                    await Wait(response.Status == 429 && response.RetryAfterMilliseconds.HasValue
                        ? Math.Max(0, response.RetryAfterMilliseconds.Value)
                        : RetryDelay(attempt)).ConfigureAwait(false);
                }
            }
        }

        public void OptOut()
        {
            optedOut = true;
            events.Clear();
        }

        public void OptIn()
        {
            if (!stopped) optedOut = false;
        }

        public void Dispose()
        {
            disposed = true;
            periodicCancellation.Cancel();
            events.Clear();
        }

        private void Record(string type, string name, IDictionary<string, object> parameters)
        {
            var item = CreateEvent(type, name, parameters);
            if (item != null) Enqueue(item);
        }

        private Dictionary<string, object> CreateEvent(string type, string name, IDictionary<string, object> parameters)
        {
            if (disposed || optedOut || stopped || !ValidName(name) || name.StartsWith("app.", StringComparison.Ordinal) || !ValidParams(parameters))
            {
                Report("bad event");
                return null;
            }
            return new Dictionary<string, object>
            {
                ["type"] = type,
                ["name"] = name,
                ["ts"] = (long)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60 * 60),
                ["params"] = parameters == null ? null : new Dictionary<string, object>(parameters)
            };
        }

        private void Enqueue(Dictionary<string, object> item)
        {
            if (item == null || disposed || optedOut || stopped) return;
            events.Add(item);
            var queueLimit = options.BatchSize * 10;
            if (events.Count > queueLimit) events.RemoveRange(0, events.Count - queueLimit);
            if (events.Count >= options.BatchSize) _ = FlushAsync();
        }

        private string CreatePayload(List<Dictionary<string, object>> batch)
        {
            var fields = new List<string>
            {
                "\"v\":1",
                "\"appId\":" + Quote(options.AppId),
                "\"env\":" + Quote(options.Environment),
                "\"sdk\":{\"name\":\"com.periscopiq.unity\",\"version\":\"" + Version + "\"}",
                "\"privacyMode\":\"zero_id\"",
                "\"context\":{\"platform\":" + Quote(options.Platform) +
                    ",\"osMajor\":" + options.OsMajor.ToString(CultureInfo.InvariantCulture) +
                    ",\"deviceClass\":" + Quote(options.DeviceClass) +
                    ",\"appVersion\":" + Quote(options.AppVersion) +
                    ",\"locale\":" + Quote(options.Locale) + "}",
                "\"events\":[" + string.Join(",", batch.ConvertAll(SerializeEvent)) + "]"
            };
            return "{" + string.Join(",", fields) + "}";
        }

        private static string SerializeEvent(Dictionary<string, object> item)
        {
            var parts = new List<string>
            {
                "\"type\":" + Quote((string)item["type"]),
                "\"name\":" + Quote((string)item["name"]),
                "\"ts\":" + ((long)item["ts"]).ToString(CultureInfo.InvariantCulture)
            };
            if (item.TryGetValue("value", out var value))
            {
                var jsonValue = item["type"].Equals("info")
                    ? (value is bool boolean ? (boolean ? "true" : "false") : Quote((string)value))
                    : Convert.ToString(value, CultureInfo.InvariantCulture);
                parts.Add("\"value\":" + jsonValue);
            }
            if (item.TryGetValue("unit", out var unit)) parts.Add("\"unit\":" + Quote((string)unit));
            if (item.TryGetValue("params", out var parameters) && parameters is IDictionary<string, object> values && values.Count > 0)
                parts.Add("\"params\":" + SerializeParams(values));
            return "{" + string.Join(",", parts) + "}";
        }

        private static string SerializeParams(IDictionary<string, object> parameters)
        {
            var parts = new List<string>();
            foreach (var pair in parameters)
            {
                var value = pair.Value;
                string jsonValue;
                if (value is string text) jsonValue = Quote(text);
                else if (value is bool boolean) jsonValue = boolean ? "true" : "false";
                else if (TryNumber(value, out var number)) jsonValue = number.ToString("R", CultureInfo.InvariantCulture);
                else continue;
                parts.Add(Quote(pair.Key) + ":" + jsonValue);
            }
            return "{" + string.Join(",", parts) + "}";
        }

        private async Task<AnalyticsResponse> Send(AnalyticsRequest request)
        {
            if (options.Transport != null) return await options.Transport(request).ConfigureAwait(false);
            using (var message = new HttpRequestMessage(HttpMethod.Post, request.Url))
            {
                message.Headers.TryAddWithoutValidation("Authorization", "Bearer " + options.IngestKey);
                message.Headers.TryAddWithoutValidation("Idempotency-Key", request.IdempotencyKey);
                message.Content = new StringContent(request.Body, Encoding.UTF8, "application/json");
                using (var response = await Http.SendAsync(message).ConfigureAwait(false))
                {
                    int? retry = null;
                    if (response.Headers.RetryAfter != null)
                    {
                        if (response.Headers.RetryAfter.Delta.HasValue)
                            retry = (int)response.Headers.RetryAfter.Delta.Value.TotalMilliseconds;
                        else if (response.Headers.RetryAfter.Date.HasValue)
                            retry = (int)Math.Max(0, (response.Headers.RetryAfter.Date.Value - DateTimeOffset.UtcNow).TotalMilliseconds);
                    }
                    return new AnalyticsResponse { Status = (int)response.StatusCode, RetryAfterMilliseconds = retry };
                }
            }
        }

        private async Task Wait(int milliseconds)
        {
            if (options.Delay != null) await options.Delay(milliseconds).ConfigureAwait(false);
            else await Task.Delay(milliseconds).ConfigureAwait(false);
        }

        private async Task RunPeriodicFlush()
        {
            try
            {
                while (!disposed)
                {
                    await Task.Delay(TimeSpan.FromSeconds(options.FlushIntervalSeconds), periodicCancellation.Token)
                        .ConfigureAwait(false);
                    await FlushAsync(periodicCancellation.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (periodicCancellation.IsCancellationRequested)
            {
            }
        }

        private int RetryDelay(int attempt)
        {
            var max = Math.Min(500 * (1 << (attempt - 1)), 30000);
            return (int)(Math.Max(0, Math.Min(1, options.Random == null ? new Random().NextDouble() : options.Random())) * max);
        }

        private void Report(string message)
        {
            if (options.Debug && options.Diagnostic != null) options.Diagnostic(message);
        }

        private static AnalyticsOptions Validate(AnalyticsOptions value)
        {
            if (value == null || !System.Text.RegularExpressions.Regex.IsMatch(value.AppId ?? "", "^app_[A-Za-z0-9_-]{8,64}$"))
                throw new ArgumentException("invalid appId");
            if (string.IsNullOrEmpty(value.IngestKey)) throw new ArgumentException("ingestKey required");
            if (!System.Text.RegularExpressions.Regex.IsMatch(value.AppVersion ?? "", "^(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)(-[0-9A-Za-z.-]+)?(\\+[0-9A-Za-z.-]+)?$"))
                throw new ArgumentException("invalid appVersion");
            if (!Platforms.Contains(value.Platform) || !DeviceClasses.Contains(value.DeviceClass))
                throw new ArgumentException("invalid context");
            if (value.OsMajor < 0 || value.OsMajor > 999 || string.IsNullOrEmpty(value.Locale))
                throw new ArgumentException("invalid context");
            value.Locale = NormalizeLocale(value.Locale);
            if (value.Endpoint == null || !value.Endpoint.StartsWith("https://", StringComparison.Ordinal) ||
                value.Endpoint.Contains("@") || value.BatchSize < 1 || value.BatchSize > MaxEvents ||
                value.FlushIntervalSeconds < 1 || value.FlushIntervalSeconds > 600 ||
                (value.Environment != "production" && value.Environment != "testflight" && value.Environment != "debug"))
                throw new ArgumentException("invalid configure options");
            return value;
        }

        private static string NormalizeLocale(string locale)
        {
            var parts = locale.Split('-');
            var language = parts[0].ToLowerInvariant();
            if (!System.Text.RegularExpressions.Regex.IsMatch(language, "^[a-z]{2,3}$"))
                return "und";
            if (parts.Length > 1 &&
                System.Text.RegularExpressions.Regex.IsMatch(parts[1], "^[A-Za-z]{2}$"))
                return language + "-" + parts[1].ToUpperInvariant();
            if (parts.Length > 2 &&
                System.Text.RegularExpressions.Regex.IsMatch(parts[1], "^[A-Za-z]{4}$") &&
                System.Text.RegularExpressions.Regex.IsMatch(parts[2], "^[A-Za-z]{2}$"))
                return language + "-" + parts[2].ToUpperInvariant();
            return language;
        }

        private static bool ValidName(string name) =>
            name != null && System.Text.RegularExpressions.Regex.IsMatch(name, "^[a-z][a-z0-9_.]{0,63}$");

        private static bool ValidParams(IDictionary<string, object> parameters)
        {
            if (parameters == null) return true;
            if (parameters.Count > 10) return false;
            foreach (var pair in parameters)
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(pair.Key, "^[A-Za-z][A-Za-z0-9_.-]{0,31}$")) return false;
                if (pair.Value is string text && text.Length <= 100) continue;
                if (pair.Value is bool) continue;
                if (TryNumber(pair.Value, out var number) && ValidNumber(number)) continue;
                return false;
            }
            return true;
        }

        private static bool TryNumber(object value, out double number)
        {
            if (value is byte || value is sbyte || value is short || value is ushort ||
                value is int || value is uint || value is long || value is ulong ||
                value is float || value is double || value is decimal)
            {
                number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                return true;
            }
            number = 0;
            return false;
        }

        private static bool ValidNumber(double value) =>
            !double.IsNaN(value) && !double.IsInfinity(value) &&
            !(value == Math.Truncate(value) && Math.Abs(value) >= 16777216) && Math.Abs(value) <= 1e12;

        private static string Quote(string value)
        {
            var output = new StringBuilder("\"");
            foreach (var character in value)
            {
                switch (character)
                {
                    case '"': output.Append("\\\""); break;
                    case '\\': output.Append("\\\\"); break;
                    case '\b': output.Append("\\b"); break;
                    case '\f': output.Append("\\f"); break;
                    case '\n': output.Append("\\n"); break;
                    case '\r': output.Append("\\r"); break;
                    case '\t': output.Append("\\t"); break;
                    default:
                        if (character < 32) output.Append("\\u").Append(((int)character).ToString("x4"));
                        else output.Append(character);
                        break;
                }
            }
            return output.Append('"').ToString();
        }
    }
}
