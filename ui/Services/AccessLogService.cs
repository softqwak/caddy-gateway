using System.Text;
using System.Text.Json;

namespace CaddyGateway.Ui.Services;

public sealed class AccessLogService
{
    private const int MaxTailBytes = 2 * 1024 * 1024;
    private readonly UiSettings _settings;

    public AccessLogService(UiSettings settings)
    {
        _settings = settings;
    }

    public async Task<TrafficSnapshot> GetSnapshotAsync(CancellationToken ct = default)
    {
        var entries = await ReadRecentEntriesAsync(5000, ct);
        var now = DateTime.UtcNow;
        var lastMinute = entries.Count(e => e.Timestamp >= now.AddMinutes(-1));
        var count2xx = entries.Count(e => e.Status is >= 200 and < 300);
        var count3xx = entries.Count(e => e.Status is >= 300 and < 400);
        var count4xx = entries.Count(e => e.Status is >= 400 and < 500);
        var count5xx = entries.Count(e => e.Status >= 500);
        var avgDuration = entries.Count > 0 ? entries.Average(e => e.DurationMs) : 0;
        var totalBytes = entries.Sum(e => e.Size);

        var topHosts = entries
            .GroupBy(e => e.Host)
            .Select(g => new CountItem(g.Key, g.Count()))
            .OrderByDescending(x => x.Count)
            .Take(8)
            .ToList();

        var topPaths = entries
            .GroupBy(e => $"{e.Host}{StripQuery(e.Uri)}")
            .Select(g => new CountItem(g.Key, g.Count()))
            .OrderByDescending(x => x.Count)
            .Take(8)
            .ToList();

        var timeline = new List<TimeBucket>();
        var bucketStart = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc).AddMinutes(-9);
        var counts = entries
            .Where(e => e.Timestamp >= bucketStart)
            .GroupBy(e => new DateTime(e.Timestamp.Year, e.Timestamp.Month, e.Timestamp.Day, e.Timestamp.Hour, e.Timestamp.Minute, 0, DateTimeKind.Utc))
            .ToDictionary(g => g.Key, g => g.Count());
        for (var i = 0; i < 10; i++)
        {
            var slot = bucketStart.AddMinutes(i);
            timeline.Add(new TimeBucket(slot.ToLocalTime().ToString("HH:mm"), counts.GetValueOrDefault(slot)));
        }

        var recent = entries.OrderByDescending(e => e.Timestamp).Take(100).ToList();
        return new TrafficSnapshot(
            recent,
            entries.Count,
            count2xx,
            count3xx,
            count4xx,
            count5xx,
            avgDuration,
            totalBytes,
            lastMinute,
            topHosts,
            topPaths,
            timeline);
    }

    private async Task<List<RequestLogEntry>> ReadRecentEntriesAsync(int maxEntries, CancellationToken ct)
    {
        var result = new List<RequestLogEntry>();
        if (!File.Exists(_settings.AccessLogPath))
        {
            return result;
        }

        try
        {
            await using var stream = new FileStream(
                _settings.AccessLogPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 16384,
                useAsync: true);
            var length = stream.Length;
            var toRead = (int)Math.Min(length, MaxTailBytes);
            stream.Seek(length - toRead, SeekOrigin.Begin);
            var buffer = new byte[toRead];
            var read = 0;
            while (read < toRead)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(read, toRead - read), ct);
                if (n == 0)
                {
                    break;
                }
                read += n;
            }

            var text = Encoding.UTF8.GetString(buffer, 0, read);
            var lines = text.Split('\n');
            var start = length > MaxTailBytes ? 1 : 0; // первая строка обрезана
            for (var i = start; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                if (line.Length == 0)
                {
                    continue;
                }
                var entry = ParseLine(line);
                if (entry is not null)
                {
                    result.Add(entry);
                    if (result.Count > maxEntries)
                    {
                        result.RemoveAt(0);
                    }
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return result;
    }

    private static RequestLogEntry? ParseLine(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("request", out var request) || request.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var ts = root.TryGetProperty("ts", out var tsEl) && tsEl.TryGetDouble(out var seconds)
                ? DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000)).UtcDateTime
                : DateTime.UtcNow;
            var status = root.TryGetProperty("status", out var st) && st.TryGetInt32(out var code) ? code : 0;
            var durationMs = root.TryGetProperty("duration", out var du) && du.TryGetDouble(out var d) ? d * 1000 : 0;
            var size = root.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var s) ? s : 0;

            var remoteIp = GetString(request, "remote_ip");
            var method = GetString(request, "method");
            var host = GetString(request, "host");
            var uri = GetString(request, "uri");
            var userAgent = "";
            if (request.TryGetProperty("headers", out var headers) && headers.ValueKind == JsonValueKind.Object
                && headers.TryGetProperty("User-Agent", out var ua) && ua.ValueKind == JsonValueKind.Array
                && ua.GetArrayLength() > 0)
            {
                userAgent = ua[0].GetString() ?? "";
            }

            return new RequestLogEntry(ts, remoteIp, method, host, uri, status, durationMs, size, userAgent);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string GetString(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? ""
            : "";
    }

    private static string StripQuery(string uri)
    {
        var q = uri.IndexOf('?');
        return q >= 0 ? uri[..q] : uri;
    }
}

public sealed record RequestLogEntry(
    DateTime Timestamp,
    string RemoteIp,
    string Method,
    string Host,
    string Uri,
    int Status,
    double DurationMs,
    long Size,
    string UserAgent);

public sealed record CountItem(string Name, int Count);
public sealed record TimeBucket(string Label, int Count);

public sealed record TrafficSnapshot(
    IReadOnlyList<RequestLogEntry> Recent,
    int TotalRequests,
    int Count2xx,
    int Count3xx,
    int Count4xx,
    int Count5xx,
    double AvgDurationMs,
    long TotalBytes,
    int RequestsLastMinute,
    IReadOnlyList<CountItem> TopHosts,
    IReadOnlyList<CountItem> TopPaths,
    IReadOnlyList<TimeBucket> Timeline);
