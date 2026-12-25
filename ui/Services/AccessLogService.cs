using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace CaddyGateway.Ui.Services;

public sealed class AccessLogService
{
    private const int MaxCurrentEntries = 100_000;
    private const long MaxCurrentBytes = 32 * 1024 * 1024;
    private const int MaxArchiveEntries = 500_000;
    private const int MaxArchiveFiles = 200;

    private static readonly TimeSpan[] NiceSteps =
    [
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(10),
        TimeSpan.FromMinutes(15),
        TimeSpan.FromMinutes(30),
        TimeSpan.FromHours(1),
        TimeSpan.FromHours(2),
        TimeSpan.FromHours(3),
        TimeSpan.FromHours(6),
        TimeSpan.FromHours(12),
        TimeSpan.FromDays(1),
    ];

    private static readonly (string Label, double UpperBoundMs)[] LatencyBounds =
    [
        ("< 5 мс", 5),
        ("5–20 мс", 20),
        ("20–50 мс", 50),
        ("50–100 мс", 100),
        ("100–250 мс", 250),
        ("250–500 мс", 500),
        ("0.5–1 с", 1000),
        ("1–3 с", 3000),
        ("> 3 с", double.PositiveInfinity),
    ];

    private readonly UiSettings _settings;
    private readonly SemaphoreSlim _readLock = new(1, 1);
    private readonly List<RequestLogEntry> _cachedEntries = [];
    private readonly Dictionary<string, ArchiveCacheEntry> _archiveCache = new(StringComparer.Ordinal);
    private string _cachedPath = "";
    private string _cachedPending = "";
    private long _cachedOffset;
    private long _cachedLength;
    private DateTime _cachedCreationUtc;
    private DateTime _cachedLastWriteUtc;

    public AccessLogService(UiSettings settings)
    {
        _settings = settings;
    }

    public async Task<EntryQueryResult> QueryEntriesAsync(
        TimeSpan? window,
        DateTime? fromInclusive,
        DateTime? toExclusive,
        Func<RequestLogEntry, bool>? predicate,
        Comparison<RequestLogEntry>? comparison,
        int limit,
        CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var cutoff = fromInclusive ?? (window.HasValue ? now - window.Value : (DateTime?)null);
        var (allEntries, _, _) = await ReadEntriesAsync(cutoff, ct);
        IEnumerable<RequestLogEntry> entries = allEntries;
        if (fromInclusive.HasValue)
        {
            entries = entries.Where(e => e.Timestamp >= fromInclusive.Value);
        }
        if (toExclusive.HasValue)
        {
            entries = entries.Where(e => e.Timestamp < toExclusive.Value);
        }
        if (predicate is not null)
        {
            entries = entries.Where(predicate);
        }

        var list = entries.ToList();
        var total = list.Count;
        list.Sort(comparison ?? ((a, b) => b.Timestamp.CompareTo(a.Timestamp)));
        if (limit > 0 && list.Count > limit)
        {
            list = list.GetRange(0, limit);
        }
        return new EntryQueryResult(list, total);
    }

    public async Task<BreakdownSet> GetBreakdownsAsync(
        TimeSpan? window,
        Func<RequestLogEntry, bool>? predicate = null,
        CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var cutoff = window.HasValue ? now - window.Value : (DateTime?)null;
        var (allEntries, _, _) = await ReadEntriesAsync(cutoff, ct);
        IEnumerable<RequestLogEntry> entries = cutoff.HasValue
            ? allEntries.Where(e => e.Timestamp >= cutoff.Value)
            : allEntries;
        if (predicate is not null)
        {
            entries = entries.Where(predicate);
        }

        var list = entries.ToList();
        var total = list.Count;
        return new BreakdownSet(
            BuildBreakdowns(
                list,
                e => string.IsNullOrWhiteSpace(e.Host) ? "—" : e.Host,
                total,
                40),
            BuildBreakdowns(
                list,
                e => $"{e.Host}{StripQuery(e.Uri)}",
                total,
                120),
            BuildBreakdowns(
                list,
                e => string.IsNullOrWhiteSpace(e.RemoteIp) ? "—" : e.RemoteIp,
                total,
                80),
            BuildBreakdowns(
                list.Where(e => !string.IsNullOrWhiteSpace(e.UserAgent)),
                e => e.UserAgent,
                total,
                60),
            total);
    }

    public async Task<TrafficSnapshot> GetSnapshotAsync(TimeSpan? window = null, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var cutoff = window.HasValue ? now - window.Value : (DateTime?)null;
        // Тренды сравнивают текущее окно с предыдущим той же длины, поэтому
        // архивы читаем на два окна назад, а выборку KPI ограничиваем cutoff.
        var archiveCutoff = window.HasValue ? now - window.Value * 2 : (DateTime?)null;
        var (allEntries, partial, archiveFiles) = await ReadEntriesAsync(archiveCutoff, ct);
        var entries = (cutoff.HasValue
                ? allEntries.Where(e => e.Timestamp >= cutoff.Value)
                : allEntries)
            .ToList();

        var count2xx = entries.Count(e => e.Status is >= 200 and < 300);
        var count3xx = entries.Count(e => e.Status is >= 300 and < 400);
        var count4xx = entries.Count(e => e.Status is >= 400 and < 500);
        var count5xx = entries.Count(e => e.Status >= 500);
        var countOther = entries.Count - count2xx - count3xx - count4xx - count5xx;

        var durations = entries
            .Select(e => e.DurationMs)
            .Where(d => double.IsFinite(d) && d >= 0)
            .OrderBy(d => d)
            .ToList();
        var avgDuration = durations.Count > 0 ? durations.Average() : 0;
        var variance = durations.Count > 1
            ? durations.Average(d => (d - avgDuration) * (d - avgDuration))
            : 0;
        var totalBytes = entries.Sum(e => e.Size);
        var totalRequestBytes = entries.Sum(e => e.RequestBytes);

        var lastMinute = allEntries.Count(e => e.Timestamp >= now.AddMinutes(-1));
        var peakPerMinute = allEntries
            .GroupBy(e => FloorToStep(e.Timestamp, TimeSpan.FromMinutes(1)))
            .Select(g => g.Count())
            .DefaultIfEmpty(0)
            .Max();

        var statusCodes = entries
            .GroupBy(e => e.Status)
            .Select(g => new StatusItem(g.Key, g.Count(), Share(g.Count(), entries.Count)))
            .OrderByDescending(x => x.Count)
            .ThenBy(x => x.Code)
            .ToList();

        var methods = entries
            .GroupBy(e => NormalizeMethod(e.Method))
            .Select(g => new CountItem(g.Key, g.Count(), Share(g.Count(), entries.Count)))
            .OrderByDescending(x => x.Count)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var protocols = entries
            .GroupBy(e => NormalizeProtocol(e.Protocol))
            .Select(g => new CountItem(g.Key, g.Count(), Share(g.Count(), entries.Count)))
            .OrderByDescending(x => x.Count)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var topHosts = BuildBreakdowns(
            entries,
            e => string.IsNullOrWhiteSpace(e.Host) ? "—" : e.Host,
            entries.Count,
            40);
        var topPaths = BuildBreakdowns(
            entries,
            e => $"{e.Host}{StripQuery(e.Uri)}",
            entries.Count,
            120);
        var topIps = BuildBreakdowns(
            entries,
            e => string.IsNullOrWhiteSpace(e.RemoteIp) ? "—" : e.RemoteIp,
            entries.Count,
            80);
        var topUserAgents = BuildBreakdowns(
            entries.Where(e => !string.IsNullOrWhiteSpace(e.UserAgent)),
            e => e.UserAgent,
            entries.Count,
            60);

        var (timeline, timelineStep) = BuildTimeline(entries, allEntries, now, window);
        var latencyHistogram = BuildLatencyHistogram(durations);
        var trends = ComputeTrends(allEntries, window, now, entries.Count, count2xx, count3xx, count4xx, count5xx, avgDuration, totalBytes);

        var recent = entries
            .OrderByDescending(e => e.Timestamp)
            .Take(100)
            .ToList();

        return new TrafficSnapshot
        {
            Recent = recent,
            TotalRequests = entries.Count,
            SampleRequests = allEntries.Count,
            Count2xx = count2xx,
            Count3xx = count3xx,
            Count4xx = count4xx,
            Count5xx = count5xx,
            CountOther = countOther,
            AvgDurationMs = avgDuration,
            P50DurationMs = Percentile(durations, 50),
            P90DurationMs = Percentile(durations, 90),
            P95DurationMs = Percentile(durations, 95),
            P99DurationMs = Percentile(durations, 99),
            MaxDurationMs = durations.Count > 0 ? durations[^1] : 0,
            StdDevDurationMs = Math.Sqrt(variance),
            TotalBytes = totalBytes,
            TotalRequestBytes = totalRequestBytes,
            RequestsLastMinute = lastMinute,
            PeakRequestsPerMinute = peakPerMinute,
            UniqueHosts = entries.Select(e => e.Host).Where(h => h.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            UniquePaths = entries.Select(e => $"{e.Host}{StripQuery(e.Uri)}").Distinct(StringComparer.Ordinal).Count(),
            UniqueIps = entries.Select(e => e.RemoteIp).Where(ip => ip.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            TopHosts = topHosts,
            TopPaths = topPaths,
            TopIps = topIps,
            TopUserAgents = topUserAgents,
            Methods = methods,
            Protocols = protocols,
            StatusCodes = statusCodes,
            Timeline = timeline,
            TimelineStep = timelineStep,
            LatencyHistogram = latencyHistogram,
            RequestsChangePercent = trends.RequestsChangePercent,
            ErrorRateChangePp = trends.ErrorRateChangePp,
            AvgDurationChangePercent = trends.AvgDurationChangePercent,
            BytesChangePercent = trends.BytesChangePercent,
            EarliestEntry = entries.Count > 0 ? entries[0].Timestamp : null,
            LatestEntry = entries.Count > 0 ? entries[^1].Timestamp : null,
            IsPartial = partial,
            ArchiveFiles = archiveFiles,
        };
    }

    private static IReadOnlyList<BreakdownItem> BuildBreakdowns(
        IEnumerable<RequestLogEntry> entries,
        Func<RequestLogEntry, string> keySelector,
        int total,
        int maxItems)
    {
        var groups = entries
            .GroupBy(keySelector)
            .Select(g => BuildBreakdown(g.Key, g.ToList(), total))
            .OrderByDescending(x => x.Count)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (groups.Count <= maxItems)
        {
            return groups;
        }

        // Для необычных сортировок сохраняем не только самые частые элементы,
        // но и тяжёлые, медленные, аварийные и шумные выбросы.
        var selected = new Dictionary<string, BreakdownItem>(StringComparer.Ordinal);
        void Add(IEnumerable<BreakdownItem> items)
        {
            foreach (var item in items)
            {
                selected[item.Name] = item;
            }
        }

        Add(groups.Take(Math.Max(10, maxItems * 55 / 100)));
        Add(groups.OrderByDescending(x => x.Bytes).Take(maxItems / 5));
        Add(groups.OrderByDescending(x => x.AvgDurationMs).ThenByDescending(x => x.Count).Take(maxItems / 5));
        Add(groups.OrderByDescending(x => x.P95DurationMs).Take(maxItems / 5));
        Add(groups.OrderByDescending(x => x.TotalDurationMs).Take(maxItems / 5));
        Add(groups.Where(x => x.ErrorCount > 0)
            .OrderByDescending(x => x.ErrorRate)
            .ThenByDescending(x => x.ErrorCount)
            .Take(maxItems / 5));
        Add(groups.OrderByDescending(x => x.UniqueClients).Take(maxItems / 5));
        Add(groups.OrderByDescending(x => x.BytesPerRequest).Take(maxItems / 5));
        Add(groups.OrderByDescending(x => x.JitterMs).Take(maxItems / 10));

        return selected.Values
            .OrderByDescending(x => x.Count)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Take(maxItems + 40)
            .ToList();
    }

    private static BreakdownItem BuildBreakdown(string name, List<RequestLogEntry> items, int total)
    {
        var count = items.Count;
        var durations = items
            .Select(e => e.DurationMs)
            .Where(d => double.IsFinite(d) && d >= 0)
            .OrderBy(d => d)
            .ToList();
        var avg = durations.Count > 0 ? durations.Average() : 0;
        var variance = durations.Count > 1
            ? durations.Average(d => (d - avg) * (d - avg))
            : 0;

        return new BreakdownItem(
            name,
            count,
            Share(count, total),
            items.Sum(e => e.Size),
            avg,
            Percentile(durations, 95),
            durations.Count > 0 ? durations[^1] : 0,
            items.Count(e => e.Status >= 400),
            durations.Sum(),
            items
                .Select(e => e.RemoteIp)
                .Where(ip => !string.IsNullOrWhiteSpace(ip))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count(),
            Math.Sqrt(variance));
    }

    private static (IReadOnlyList<TimeBucket> Buckets, TimeSpan Step) BuildTimeline(
        List<RequestLogEntry> entries,
        List<RequestLogEntry> allEntries,
        DateTime now,
        TimeSpan? window)
    {
        var (step, start, end) = ResolveTimelineRange(window, allEntries, now);
        var slotCount = Math.Max(1, (int)Math.Ceiling((end - start) / step));
        var buckets = new Dictionary<DateTime, List<RequestLogEntry>>();
        foreach (var entry in entries)
        {
            if (entry.Timestamp < start || entry.Timestamp >= end)
            {
                continue;
            }

            var slot = FloorToStep(entry.Timestamp, step);
            if (!buckets.TryGetValue(slot, out var list))
            {
                list = [];
                buckets[slot] = list;
            }
            list.Add(entry);
        }

        var format = step < TimeSpan.FromMinutes(1)
            ? "HH:mm:ss"
            : step < TimeSpan.FromDays(1) ? "HH:mm" : "dd.MM HH:mm";
        var result = new List<TimeBucket>(slotCount);
        for (var i = 0; i < slotCount; i++)
        {
            var slot = start.AddTicks(step.Ticks * i);
            var label = DisplayFormat.MoscowTime(slot, format);
            if (!buckets.TryGetValue(slot, out var list) || list.Count == 0)
            {
                result.Add(new TimeBucket(slot, label, 0, 0, 0, 0, 0, 0, 0, 0, 0));
                continue;
            }

            result.Add(new TimeBucket(
                slot,
                label,
                list.Count,
                list.Count(e => e.Status >= 400),
                list.Sum(e => e.Size),
                list.Average(e => e.DurationMs),
                list.Count(e => e.Status is >= 200 and < 300),
                list.Count(e => e.Status is >= 300 and < 400),
                list.Count(e => e.Status is >= 400 and < 500),
                list.Count(e => e.Status >= 500),
                list.Select(e => e.RemoteIp).Where(ip => !string.IsNullOrWhiteSpace(ip)).Distinct(StringComparer.OrdinalIgnoreCase).Count()));
        }

        return (result, step);
    }

    private static (TimeSpan Step, DateTime Start, DateTime End) ResolveTimelineRange(
        TimeSpan? window,
        List<RequestLogEntry> allEntries,
        DateTime now)
    {
        TimeSpan step;
        DateTime rangeStart;

        if (window.HasValue)
        {
            var w = window.Value;
            step = ChooseStepForSpan(w);
            rangeStart = now - w;
        }
        else if (allEntries.Count == 0)
        {
            step = TimeSpan.FromSeconds(30);
            rangeStart = now - TimeSpan.FromMinutes(15);
        }
        else
        {
            var earliest = allEntries.Min(e => e.Timestamp);
            var span = now - earliest;
            if (span < TimeSpan.FromMinutes(1))
            {
                span = TimeSpan.FromMinutes(1);
            }
            step = ChooseStepForSpan(span);
            rangeStart = earliest;
        }

        while ((now - rangeStart) / step > 120)
        {
            step = IncreaseStep(step);
        }

        var start = FloorToStep(rangeStart, step);
        var end = FloorToStep(now, step) + step;
        if (end <= start)
        {
            end = start + step;
        }

        return (step, start, end);
    }

    private static TimeSpan ChooseStepForSpan(TimeSpan span)
    {
        if (span <= TimeSpan.FromMinutes(5))
        {
            return TimeSpan.FromSeconds(10);
        }
        if (span <= TimeSpan.FromMinutes(15))
        {
            return TimeSpan.FromSeconds(30);
        }
        if (span <= TimeSpan.FromHours(1))
        {
            return TimeSpan.FromMinutes(2);
        }
        if (span <= TimeSpan.FromHours(6))
        {
            return TimeSpan.FromMinutes(10);
        }
        if (span <= TimeSpan.FromHours(24))
        {
            return TimeSpan.FromMinutes(30);
        }
        if (span <= TimeSpan.FromHours(72))
        {
            return TimeSpan.FromHours(2);
        }
        return ChooseStep(span / 40);
    }

    private static TimeSpan ChooseStep(TimeSpan desired)
    {
        foreach (var candidate in NiceSteps)
        {
            if (candidate >= desired)
            {
                return candidate;
            }
        }

        var hours = Math.Max(24, Math.Ceiling(desired.TotalHours));
        return TimeSpan.FromHours(hours);
    }

    private static TimeSpan IncreaseStep(TimeSpan step)
    {
        foreach (var candidate in NiceSteps)
        {
            if (candidate > step)
            {
                return candidate;
            }
        }

        return TimeSpan.FromTicks(step.Ticks * 2);
    }

    private static DateTime FloorToStep(DateTime timestamp, TimeSpan step)
    {
        var ticks = timestamp.Ticks - (timestamp.Ticks % step.Ticks);
        return new DateTime(ticks, DateTimeKind.Utc);
    }

    private static IReadOnlyList<HistogramBucket> BuildLatencyHistogram(IReadOnlyList<double> sortedDurations)
    {
        var counts = new int[LatencyBounds.Length];
        foreach (var duration in sortedDurations)
        {
            var index = 0;
            while (index < LatencyBounds.Length - 1 && duration >= LatencyBounds[index].UpperBoundMs)
            {
                index++;
            }
            counts[index]++;
        }

        var total = sortedDurations.Count;
        return LatencyBounds
            .Select((bound, index) => new HistogramBucket(
                bound.Label,
                counts[index],
                Share(counts[index], total),
                index == 0 ? 0 : LatencyBounds[index - 1].UpperBoundMs,
                bound.UpperBoundMs))
            .ToList();
    }

    private static (
        double? RequestsChangePercent,
        double? ErrorRateChangePp,
        double? AvgDurationChangePercent,
        double? BytesChangePercent) ComputeTrends(
        List<RequestLogEntry> allEntries,
        TimeSpan? window,
        DateTime now,
        int currentCount,
        int count2xx,
        int count3xx,
        int count4xx,
        int count5xx,
        double currentAvgDuration,
        long currentBytes)
    {
        if (!window.HasValue)
        {
            return (null, null, null, null);
        }

        var currentStart = now - window.Value;
        var previousStart = currentStart - window.Value;
        var previous = allEntries
            .Where(e => e.Timestamp >= previousStart && e.Timestamp < currentStart)
            .ToList();
        if (previous.Count == 0)
        {
            return (null, null, null, null);
        }

        var prev2xx = previous.Count(e => e.Status is >= 200 and < 300);
        var prev3xx = previous.Count(e => e.Status is >= 300 and < 400);
        var prev4xx = previous.Count(e => e.Status is >= 400 and < 500);
        var prev5xx = previous.Count(e => e.Status >= 500);
        var prevAvg = previous.Average(e => e.DurationMs);
        var prevBytes = previous.Sum(e => e.Size);
        var prevErrorRate = 100.0 * (prev4xx + prev5xx) / previous.Count;
        var currentErrorRate = 100.0 * (count4xx + count5xx) / Math.Max(1, currentCount);

        return (
            previous.Count > 0 ? 100.0 * (currentCount - previous.Count) / previous.Count : null,
            currentCount > 0 ? currentErrorRate - prevErrorRate : null,
            prevAvg > 0 && currentCount > 0 ? 100.0 * (currentAvgDuration - prevAvg) / prevAvg : null,
            prevBytes > 0 ? 100.0 * (currentBytes - prevBytes) / prevBytes : null);
    }

    private static double Percentile(IReadOnlyList<double> sorted, double percentile)
    {
        if (sorted.Count == 0)
        {
            return 0;
        }

        var rank = (int)Math.Ceiling(percentile / 100.0 * sorted.Count) - 1;
        return sorted[Math.Clamp(rank, 0, sorted.Count - 1)];
    }

    private static double Share(int count, int total) => total > 0 ? 100.0 * count / total : 0;

    public static string NormalizeMethod(string method) =>
        string.IsNullOrWhiteSpace(method) ? "—" : method.ToUpperInvariant();

    public static string NormalizeProtocol(string protocol)
    {
        if (string.IsNullOrWhiteSpace(protocol))
        {
            return "—";
        }

        return protocol.ToUpperInvariant() switch
        {
            "HTTP/2.0" => "HTTP/2",
            "HTTP/3.0" => "HTTP/3",
            var other => other,
        };
    }

    private async Task<(List<RequestLogEntry> Entries, bool Partial, int ArchiveFiles)> ReadEntriesAsync(
        DateTime? cutoff,
        CancellationToken ct)
    {
        var path = _settings.AccessLogPath;
        await _readLock.WaitAsync(ct);
        try
        {
            var current = await ReadCurrentEntriesAsync(path, ct);
            var archives = await ReadArchiveEntriesAsync(path, cutoff, ct);
            var result = new List<RequestLogEntry>(archives.Entries.Count + current.Count);
            result.AddRange(archives.Entries);
            result.AddRange(current);
            result.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));
            return (result, archives.Partial, archives.FilesRead);
        }
        finally
        {
            _readLock.Release();
        }
    }

    private async Task<List<RequestLogEntry>> ReadCurrentEntriesAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            ResetCache(path);
            return [];
        }

        FileInfo info;
        try
        {
            info = new FileInfo(path);
            info.Refresh();
        }
        catch (IOException)
        {
            return _cachedEntries.ToList();
        }

        var length = info.Length;
        var creation = info.CreationTimeUtc;
        var lastWrite = info.LastWriteTimeUtc;
        var mustReset = _cachedPath != path
            || creation != _cachedCreationUtc
            || length < _cachedOffset
            || (length == _cachedOffset && lastWrite != _cachedLastWriteUtc && _cachedOffset > 0)
            || length - _cachedOffset > MaxCurrentBytes;

        try
        {
            if (mustReset)
            {
                ResetCache(path);
                _cachedCreationUtc = creation;
                await ReadRangeAsync(path, 0, Math.Min(length, MaxCurrentBytes), MaxCurrentEntries, ct);
                _cachedOffset = Math.Min(length, MaxCurrentBytes);
                _cachedLength = length;
                _cachedLastWriteUtc = lastWrite;
            }
            else if (length > _cachedOffset)
            {
                var toRead = Math.Min(length - _cachedOffset, MaxCurrentBytes);
                await ReadRangeAsync(path, _cachedOffset, toRead, MaxCurrentEntries, ct);
                _cachedOffset += toRead;
                _cachedLength = length;
                _cachedLastWriteUtc = lastWrite;
            }
            else
            {
                _cachedLastWriteUtc = lastWrite;
                _cachedLength = length;
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return _cachedEntries.ToList();
    }

    private async Task<(List<RequestLogEntry> Entries, bool Partial, int FilesRead)> ReadArchiveEntriesAsync(
        string currentPath,
        DateTime? cutoff,
        CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(currentPath);
        var baseName = Path.GetFileNameWithoutExtension(currentPath);
        if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(baseName) || !Directory.Exists(directory))
        {
            return ([], false, 0);
        }

        List<FileInfo> allFiles;
        try
        {
            allFiles = new DirectoryInfo(directory)
                .EnumerateFiles(baseName + "-*.log.gz", SearchOption.TopDirectoryOnly)
                .Where(f => !string.Equals(Path.GetFullPath(f.FullName), Path.GetFullPath(currentPath), StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        catch (IOException)
        {
            return ([], false, 0);
        }
        catch (UnauthorizedAccessException)
        {
            return ([], false, 0);
        }

        var existing = allFiles.Select(f => f.FullName).ToHashSet(StringComparer.Ordinal);
        foreach (var key in _archiveCache.Keys.Where(k => !existing.Contains(k)).ToList())
        {
            _archiveCache.Remove(key);
        }

        var files = allFiles
            .Where(f => !cutoff.HasValue || f.LastWriteTimeUtc >= cutoff.Value)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ThenByDescending(f => f.Name, StringComparer.Ordinal)
            .Take(MaxArchiveFiles)
            .ToList();

        var partial = false;
        var total = 0;
        var selected = new List<List<RequestLogEntry>>();
        foreach (var info in files)
        {
            ct.ThrowIfCancellationRequested();
            List<RequestLogEntry> entries;
            try
            {
                if (_archiveCache.TryGetValue(info.FullName, out var cached)
                    && cached.Length == info.Length
                    && cached.LastWriteTimeUtc == info.LastWriteTimeUtc)
                {
                    entries = cached.Entries;
                }
                else
                {
                    entries = await Task.Run(() => ParseArchiveFile(info.FullName, MaxArchiveEntries), ct);
                    _archiveCache[info.FullName] = new ArchiveCacheEntry(info.Length, info.LastWriteTimeUtc, entries);
                }
            }
            catch (IOException)
            {
                continue;
            }
            catch (InvalidDataException)
            {
                // Caddy ещё дописывает или сжимает свежую ротацию — попробуем на следующем обновлении.
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            if (total + entries.Count > MaxArchiveEntries)
            {
                partial = true;
                break;
            }

            selected.Add(entries);
            total += entries.Count;
        }

        selected.Reverse();
        var result = new List<RequestLogEntry>(total);
        foreach (var entries in selected)
        {
            result.AddRange(entries);
        }

        return (result, partial, selected.Count);
    }

    private static List<RequestLogEntry> ParseArchiveFile(string path, int maxEntries)
    {
        var result = new List<RequestLogEntry>();
        using var stream = OpenShared(path);
        using var gzip = new GZipStream(stream, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0)
            {
                continue;
            }

            var entry = ParseLine(line);
            if (entry is null)
            {
                continue;
            }

            result.Add(entry);
            if (result.Count > maxEntries)
            {
                result.RemoveAt(0);
            }
        }

        return result;
    }

    private void ResetCache(string path)
    {
        _cachedPath = path;
        _cachedPending = "";
        _cachedOffset = 0;
        _cachedLength = 0;
        _cachedCreationUtc = default;
        _cachedLastWriteUtc = default;
        _cachedEntries.Clear();
    }

    private async Task ReadRangeAsync(string path, long offset, long count, int maxEntries, CancellationToken ct)
    {
        await using var stream = OpenShared(path);
        var toRead = (int)Math.Min(count, int.MaxValue);
        if (toRead <= 0)
        {
            return;
        }

        stream.Seek(offset, SeekOrigin.Begin);
        var buffer = new byte[toRead];
        var read = await ReadFullyAsync(stream, buffer, ct);
        if (read <= 0)
        {
            return;
        }

        var combined = _cachedPending + Encoding.UTF8.GetString(buffer, 0, read);
        _cachedPending = "";
        SplitPending(combined, out var complete);
        ParseLinesInto(complete, maxEntries);
    }

    private void SplitPending(string text, out string complete)
    {
        if (text.Length > 0 && !text.EndsWith('\n'))
        {
            var lastNewline = text.LastIndexOf('\n');
            if (lastNewline >= 0)
            {
                _cachedPending = text[(lastNewline + 1)..];
                complete = text[..(lastNewline + 1)];
            }
            else
            {
                _cachedPending = text;
                complete = "";
            }
        }
        else
        {
            complete = text;
        }
    }

    private void ParseLinesInto(string text, int maxEntries)
    {
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var entry = ParseLine(line);
            if (entry is null)
            {
                continue;
            }

            _cachedEntries.Add(entry);
            if (_cachedEntries.Count > maxEntries)
            {
                _cachedEntries.RemoveAt(0);
            }
        }
    }

    private static FileStream OpenShared(string path)
    {
        return new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 16384,
            useAsync: true);
    }

    private static async Task<int> ReadFullyAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read, buffer.Length - read), ct);
            if (n == 0)
            {
                break;
            }
            read += n;
        }
        return read;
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
            var requestBytes = root.TryGetProperty("bytes_read", out var br) && br.TryGetInt64(out var b) ? b : 0;

            var remoteIp = GetString(request, "client_ip");
            if (remoteIp.Length == 0)
            {
                remoteIp = GetString(request, "remote_ip");
            }

            var method = GetString(request, "method");
            var host = GetString(request, "host");
            var uri = GetString(request, "uri");
            var protocol = GetString(request, "proto");
            var userAgent = "";
            if (request.TryGetProperty("headers", out var headers) && headers.ValueKind == JsonValueKind.Object
                && headers.TryGetProperty("User-Agent", out var ua) && ua.ValueKind == JsonValueKind.Array
                && ua.GetArrayLength() > 0)
            {
                userAgent = ua[0].GetString() ?? "";
            }

            var tlsVersion = "";
            if (request.TryGetProperty("tls", out var tls) && tls.ValueKind == JsonValueKind.Object
                && tls.TryGetProperty("version", out var versionEl) && versionEl.TryGetInt32(out var version))
            {
                tlsVersion = version switch
                {
                    772 => "TLS 1.3",
                    771 => "TLS 1.2",
                    770 => "TLS 1.1",
                    769 => "TLS 1.0",
                    _ => $"0x{version:X}",
                };
            }

            return new RequestLogEntry(
                ts,
                remoteIp,
                method,
                host,
                uri,
                status,
                durationMs,
                size,
                userAgent,
                protocol,
                requestBytes,
                tlsVersion);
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

    private sealed record ArchiveCacheEntry(long Length, DateTime LastWriteTimeUtc, List<RequestLogEntry> Entries);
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
    string UserAgent,
    string Protocol = "",
    long RequestBytes = 0,
    string TlsVersion = "");

public sealed record CountItem(string Name, int Count, double Share = 0);

public sealed record StatusItem(int Code, int Count, double Share);

public sealed record HistogramBucket(
    string Label,
    int Count,
    double Share,
    double LowerBoundMs = 0,
    double UpperBoundMs = double.PositiveInfinity);

public sealed record EntryQueryResult(IReadOnlyList<RequestLogEntry> Entries, int Total);

public sealed record BreakdownSet(
    IReadOnlyList<BreakdownItem> TopHosts,
    IReadOnlyList<BreakdownItem> TopPaths,
    IReadOnlyList<BreakdownItem> TopIps,
    IReadOnlyList<BreakdownItem> TopUserAgents,
    int TotalRequests);

public sealed record TimeBucket(
    DateTime Start,
    string Label,
    int Count,
    int Errors,
    long Bytes,
    double AvgDurationMs,
    int Count2xx,
    int Count3xx,
    int Count4xx,
    int Count5xx,
    int UniqueClients);

public sealed record BreakdownItem(
    string Name,
    int Count,
    double Share,
    long Bytes,
    double AvgDurationMs,
    double P95DurationMs,
    double MaxDurationMs,
    int ErrorCount,
    double TotalDurationMs,
    int UniqueClients,
    double JitterMs)
{
    public double ErrorRate => Count > 0 ? 100.0 * ErrorCount / Count : 0;
    public double BytesPerRequest => Count > 0 ? (double)Bytes / Count : 0;
}

public sealed record TrafficSnapshot
{
    public IReadOnlyList<RequestLogEntry> Recent { get; init; } = [];
    public int TotalRequests { get; init; }
    public int SampleRequests { get; init; }
    public int Count2xx { get; init; }
    public int Count3xx { get; init; }
    public int Count4xx { get; init; }
    public int Count5xx { get; init; }
    public int CountOther { get; init; }
    public double AvgDurationMs { get; init; }
    public double P50DurationMs { get; init; }
    public double P90DurationMs { get; init; }
    public double P95DurationMs { get; init; }
    public double P99DurationMs { get; init; }
    public double MaxDurationMs { get; init; }
    public double StdDevDurationMs { get; init; }
    public long TotalBytes { get; init; }
    public long TotalRequestBytes { get; init; }
    public int RequestsLastMinute { get; init; }
    public int PeakRequestsPerMinute { get; init; }
    public int UniqueHosts { get; init; }
    public int UniquePaths { get; init; }
    public int UniqueIps { get; init; }
    public IReadOnlyList<BreakdownItem> TopHosts { get; init; } = [];
    public IReadOnlyList<BreakdownItem> TopPaths { get; init; } = [];
    public IReadOnlyList<BreakdownItem> TopIps { get; init; } = [];
    public IReadOnlyList<BreakdownItem> TopUserAgents { get; init; } = [];
    public IReadOnlyList<CountItem> Methods { get; init; } = [];
    public IReadOnlyList<CountItem> Protocols { get; init; } = [];
    public IReadOnlyList<StatusItem> StatusCodes { get; init; } = [];
    public IReadOnlyList<TimeBucket> Timeline { get; init; } = [];
    public TimeSpan TimelineStep { get; init; }
    public IReadOnlyList<HistogramBucket> LatencyHistogram { get; init; } = [];
    public double? RequestsChangePercent { get; init; }
    public double? ErrorRateChangePp { get; init; }
    public double? AvgDurationChangePercent { get; init; }
    public double? BytesChangePercent { get; init; }
    public DateTime? EarliestEntry { get; init; }
    public DateTime? LatestEntry { get; init; }
    public bool IsPartial { get; init; }
    public int ArchiveFiles { get; init; }

    public int Errors => Count4xx + Count5xx;
    public double ErrorRate => TotalRequests > 0 ? 100.0 * Errors / TotalRequests : 0;
    public double SuccessRate => TotalRequests > 0 ? 100.0 * Count2xx / TotalRequests : 0;
    public double BytesPerRequest => TotalRequests > 0 ? (double)TotalBytes / TotalRequests : 0;
}
