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
        private static readonly HttpClient Http = new HttpClient(
            new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(30) };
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
        private readonly object sync = new object();
        private bool optedOut;
        private bool stopped;
        private bool disposed;
        private Task flushTask;
        private InFlightBatch inFlight;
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
            var diagnostic = name == "app.launch_time" || name == "app.hang";
            if (diagnostic && (parameters != null || value < 0 || (unit != "ns" && unit != "us" && unit != "ms" &&
                unit != "s" && unit != "min" && unit != "h")))
            {
                Report("bad value");
                return;
            }
            var item = CreateEvent("value", name, parameters, diagnostic);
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
            if (!ValidName(name))
            {
                Report("bad event");
                return;
            }
            Event(name);
        }

        public Task FlushAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            lock (sync)
            {
                if (flushTask != null && !flushTask.IsCompleted) return flushTask;
                if (disposed || optedOut || stopped || options.Debug) return Task.CompletedTask;
                var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken, periodicCancellation.Token);
                flushTask = FlushWithCancellation(linkedCancellation);
                return flushTask;
            }
        }

        private async Task FlushWithCancellation(CancellationTokenSource cancellation)
        {
            try
            {
                await FlushBatches(cancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (periodicCancellation.IsCancellationRequested)
            {
            }
            finally
            {
                cancellation.Dispose();
            }
        }

        private sealed class InFlightBatch
        {
            public int Count;
            public string Payload;
            public string Key;
        }

        private async Task FlushBatches(CancellationToken cancellationToken)
        {
            while (true)
            {
                List<Dictionary<string, object>> batchEvents = null;
                string payload = null;
                string key = null;
                lock (sync)
                {
                    if (events.Count == 0 || optedOut || stopped || disposed) return;
                    if (inFlight != null && inFlight.Count <= events.Count)
                    {
                        batchEvents = events.GetRange(0, inFlight.Count);
                        payload = inFlight.Payload;
                        key = inFlight.Key;
                    }
                    else
                    {
                        inFlight = null;
                        var batchCount = Math.Min(Math.Min(events.Count, options.BatchSize), MaxEvents);
                        batchEvents = events.GetRange(0, batchCount);
                        payload = CreatePayload(batchEvents);
                    }
                }

                if (key == null)
                {
                    var count = batchEvents.Count;
                    while (count > 1 && Encoding.UTF8.GetByteCount(payload) > MaxBatchBytes)
                    {
                        count--;
                        batchEvents = batchEvents.GetRange(0, count);
                        payload = CreatePayload(batchEvents);
                    }
                    if (Encoding.UTF8.GetByteCount(payload) > MaxBatchBytes)
                    {
                        lock (sync)
                        {
                            RemoveBatch(batchEvents);
                        }
                        Report("event too large");
                        continue;
                    }

                    key = Guid.NewGuid().ToString();
                    lock (sync)
                    {
                        if (optedOut || stopped || disposed) return;
                        inFlight = new InFlightBatch { Count = batchEvents.Count, Payload = payload, Key = key };
                    }
                }

                var batch = new AnalyticsRequest { Url = options.Endpoint, Method = "POST", IdempotencyKey = key, Body = payload };
                var completed = false;
                for (var attempt = 1; attempt <= MaxAttempts; attempt++)
                {
                    lock (sync)
                    {
                        if (optedOut || stopped || disposed) return;
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    AnalyticsResponse response;
                    try
                    {
                        response = await Send(batch, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        if (attempt == MaxAttempts)
                        {
                            Report("batch dropped");
                            completed = true;
                            break;
                        }
                        await Wait(RetryDelay(attempt), cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    if (response.Status == 202)
                    {
                        completed = true;
                        break;
                    }
                    if (response.Status == 401)
                    {
                        lock (sync)
                        {
                            stopped = true;
                            events.Clear();
                            inFlight = null;
                        }
                        Report("bad key");
                        completed = true;
                        break;
                    }
                    if (attempt == MaxAttempts ||
                        (response.Status != 429 && (response.Status < 500 || response.Status > 599)))
                    {
                        Report("batch dropped");
                        completed = true;
                        break;
                    }
                    await Wait(response.Status == 429 && response.RetryAfterMilliseconds.HasValue
                        ? Math.Max(0, response.RetryAfterMilliseconds.Value)
                        : RetryDelay(attempt), cancellationToken).ConfigureAwait(false);
                }

                if (completed)
                {
                    lock (sync)
                    {
                        RemoveBatch(batchEvents);
                        inFlight = null;
                    }
                }
                else
                {
                    return;
                }
            }
        }

        public void OptOut()
        {
            lock (sync)
            {
                optedOut = true;
                events.Clear();
                inFlight = null;
            }
        }

        public void OptIn()
        {
            lock (sync)
            {
                if (!stopped) optedOut = false;
            }
        }

        public void Dispose()
        {
            lock (sync)
            {
                if (disposed) return;
                disposed = true;
                events.Clear();
                inFlight = null;
            }
            periodicCancellation.Cancel();
            if (periodicFlush.IsCompleted)
            {
                periodicCancellation.Dispose();
            }
            else
            {
                _ = periodicFlush.ContinueWith(
                    _ => periodicCancellation.Dispose(),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }

        private void Record(string type, string name, IDictionary<string, object> parameters)
        {
            var item = CreateEvent(type, name, parameters);
            if (item != null) Enqueue(item);
        }

        private Dictionary<string, object> CreateEvent(
            string type,
            string name,
            IDictionary<string, object> parameters,
            bool allowDiagnosticName = false)
        {
            bool inactive;
            lock (sync)
            {
                inactive = disposed || optedOut || stopped;
            }
            if (inactive || !ValidName(name) ||
                (name.StartsWith("app.", StringComparison.Ordinal) && !allowDiagnosticName))
            {
                Report("bad event");
                return null;
            }
            Dictionary<string, object> parameterCopy = null;
            if (parameters != null)
            {
                try
                {
                    parameterCopy = new Dictionary<string, object>(parameters);
                }
                catch
                {
                    Report("bad event");
                    return null;
                }
                if (!ValidParams(parameterCopy))
                {
                    Report("bad event");
                    return null;
                }
            }
            return new Dictionary<string, object>
            {
                ["type"] = type,
                ["name"] = name,
                ["ts"] = (long)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60 * 60),
                ["params"] = parameterCopy
            };
        }

        private void Enqueue(Dictionary<string, object> item)
        {
            if (item == null) return;
            bool shouldFlush;
            bool queueFull = false;
            lock (sync)
            {
                if (disposed || optedOut || stopped) return;
                var queueLimit = options.BatchSize * 10;
                if (events.Count >= queueLimit)
                {
                    queueFull = true;
                }
                else
                {
                    events.Add(item);
                }
                shouldFlush = events.Count >= options.BatchSize;
            }
            if (queueFull) Report("queue full");
            if (shouldFlush) _ = FlushAsync();
        }

        private string CreatePayload(List<Dictionary<string, object>> batch)
        {
            var contextFields = new List<string>
            {
                "\"platform\":" + Quote(options.Platform),
                "\"osMajor\":" + options.OsMajor.ToString(CultureInfo.InvariantCulture),
                "\"deviceClass\":" + Quote(options.DeviceClass),
                "\"appVersion\":" + Quote(options.AppVersion)
            };
            if (options.Locale != null) contextFields.Add("\"locale\":" + Quote(options.Locale));
            var fields = new List<string>
            {
                "\"v\":1",
                "\"appId\":" + Quote(options.AppId),
                "\"env\":" + Quote(options.Environment),
                "\"sdk\":{\"name\":\"com.periscopiq.unity\",\"version\":\"" + Version + "\"}",
                "\"privacyMode\":\"zero_id\"",
                "\"context\":{" + string.Join(",", contextFields) + "}",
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

        private async Task<AnalyticsResponse> Send(AnalyticsRequest request, CancellationToken cancellationToken)
        {
            if (options.Transport != null)
            {
                var response = await options.Transport(request).ConfigureAwait(false);
                if (response == null) throw new InvalidOperationException("transport returned no response");
                return response;
            }
            using (var message = new HttpRequestMessage(HttpMethod.Post, request.Url))
            {
                message.Headers.TryAddWithoutValidation("Authorization", "Bearer " + options.IngestKey);
                message.Headers.TryAddWithoutValidation("Idempotency-Key", request.IdempotencyKey);
                message.Content = new StringContent(request.Body, Encoding.UTF8, "application/json");
                using (var response = await Http.SendAsync(message, cancellationToken).ConfigureAwait(false))
                {
                    int? retry = null;
                    if (response.Headers.RetryAfter != null)
                    {
                        if (response.Headers.RetryAfter.Delta.HasValue)
                            retry = ToRetryAfterMilliseconds(response.Headers.RetryAfter.Delta.Value.TotalMilliseconds);
                        else if (response.Headers.RetryAfter.Date.HasValue)
                            retry = ToRetryAfterMilliseconds(
                                (response.Headers.RetryAfter.Date.Value - DateTimeOffset.UtcNow).TotalMilliseconds);
                    }
                    return new AnalyticsResponse { Status = (int)response.StatusCode, RetryAfterMilliseconds = retry };
                }
            }
        }

        private async Task Wait(int milliseconds, CancellationToken cancellationToken)
        {
            milliseconds = Math.Max(0, Math.Min(int.MaxValue - 1, milliseconds));
            cancellationToken.ThrowIfCancellationRequested();
            if (options.Delay != null)
            {
                try
                {
                    await options.Delay(milliseconds).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    return;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    Report("delay failed");
                }
            }
            await Task.Delay(milliseconds, cancellationToken).ConfigureAwait(false);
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
            double random;
            try
            {
                random = options.Random == null ? new Random().NextDouble() : options.Random();
            }
            catch
            {
                Report("random source failed");
                random = 0.5;
            }
            return (int)(Math.Max(0, Math.Min(1, random)) * max);
        }

        private void Report(string message)
        {
            if (!options.Debug || options.Diagnostic == null) return;
            try
            {
                options.Diagnostic(message);
            }
            catch
            {
            }
        }

        private static AnalyticsOptions Validate(AnalyticsOptions value)
        {
            value = CopyOptions(value);
            if (value == null || !System.Text.RegularExpressions.Regex.IsMatch(value.AppId ?? "", "^app_[A-Za-z0-9_-]{8,64}$"))
                throw new ArgumentException("invalid appId");
            if (string.IsNullOrWhiteSpace(value.IngestKey)) throw new ArgumentException("ingestKey required");
            if (!System.Text.RegularExpressions.Regex.IsMatch(value.AppVersion ?? "", "^(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)(-[0-9A-Za-z.-]+)?(\\+[0-9A-Za-z.-]+)?$"))
                throw new ArgumentException("invalid appVersion");
            if (!Platforms.Contains(value.Platform) || !DeviceClasses.Contains(value.DeviceClass))
                throw new ArgumentException("invalid context");
            if (value.OsMajor < 0 || value.OsMajor > 999)
                throw new ArgumentException("invalid context");
            value.Locale = NormalizeLocale(value.Locale);
            if (!Uri.TryCreate(value.Endpoint, UriKind.Absolute, out var endpoint) ||
                endpoint.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(endpoint.Host) ||
                !string.IsNullOrEmpty(endpoint.UserInfo) ||
                !string.IsNullOrEmpty(endpoint.Query) || !string.IsNullOrEmpty(endpoint.Fragment) ||
                value.BatchSize < 1 || value.BatchSize > MaxEvents ||
                value.FlushIntervalSeconds < 1 || value.FlushIntervalSeconds > 600 ||
                (value.Environment != "production" && value.Environment != "testflight" && value.Environment != "debug"))
                throw new ArgumentException("invalid configure options");
            value.Endpoint = endpoint.AbsoluteUri;
            return value;
        }

        private static string NormalizeLocale(string locale)
        {
            if (string.IsNullOrWhiteSpace(locale)) return null;
            var parts = locale.Trim().Replace('_', '-').Split('-');
            var language = parts[0].ToLowerInvariant();
            if (!System.Text.RegularExpressions.Regex.IsMatch(language, "^[a-z]{2,3}$"))
                return null;

            var regionIndex = 1;
            if (parts.Length > 1 && System.Text.RegularExpressions.Regex.IsMatch(parts[1], "^[A-Za-z]{4}$"))
                regionIndex++;
            if (parts.Length <= regionIndex ||
                !System.Text.RegularExpressions.Regex.IsMatch(parts[regionIndex], "^[A-Za-z]{2}$"))
                return null;

            try
            {
                var region = new RegionInfo(parts[regionIndex]).TwoLetterISORegionName;
                return language + "-" + region.ToUpperInvariant();
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        private static AnalyticsOptions CopyOptions(AnalyticsOptions value)
        {
            if (value == null) return null;
            return new AnalyticsOptions
            {
                AppId = value.AppId,
                IngestKey = value.IngestKey,
                AppVersion = value.AppVersion,
                Platform = value.Platform,
                OsMajor = value.OsMajor,
                DeviceClass = value.DeviceClass,
                Locale = value.Locale,
                Endpoint = value.Endpoint,
                Environment = value.Environment,
                BatchSize = value.BatchSize,
                FlushIntervalSeconds = value.FlushIntervalSeconds,
                Debug = value.Debug,
                Diagnostic = value.Diagnostic,
                Transport = value.Transport,
                Delay = value.Delay,
                Random = value.Random
            };
        }

        private static int ToRetryAfterMilliseconds(double milliseconds)
        {
            if (double.IsNaN(milliseconds) || milliseconds <= 0) return 0;
            return milliseconds >= int.MaxValue - 1 ? int.MaxValue - 1 : (int)milliseconds;
        }

        private void RemoveBatch(List<Dictionary<string, object>> batch)
        {
            if (events.Count < batch.Count) return;
            for (var index = 0; index < batch.Count; index++)
                if (!ReferenceEquals(events[index], batch[index])) return;
            events.RemoveRange(0, batch.Count);
        }

        private static bool ValidName(string name) =>
            name != null && System.Text.RegularExpressions.Regex.IsMatch(name, "^[a-z][a-z0-9_.]{0,63}$");

        private static bool ValidParams(IDictionary<string, object> parameters)
        {
            if (parameters == null) return true;
            if (parameters.Count > 10) return false;
            foreach (var pair in parameters)
            {
                if (pair.Key == null) return false;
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
