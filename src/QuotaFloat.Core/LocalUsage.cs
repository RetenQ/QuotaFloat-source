using System.Text.Json;

namespace QuotaFloat.Core;

// Device-wide tokens are independent of the signed-in account. Percentage estimates
// are computed only for windows matching the current official quota snapshot.
public sealed record LocalUsage(DateOnly Day, long? Tokens, double? FiveHour, double? Week, bool Partial,
    bool Calibrated = false, bool Adjusted = false);

public sealed class LocalUsageReader
{
    private sealed record Request(string Id, DateTimeOffset At, long Tokens, Workload? Work, Window? Five = null, Window? Week = null);
    private sealed record Workload(string Model, int CacheBand, long UncachedAndOutput)
    {
        public static Workload? Parse(JsonElement payload, long total)
        {
            var model = payload.Get("model").Str();
            var usage = payload.Get("usage");
            if (string.IsNullOrWhiteSpace(model) || usage.Get("input_tokens").Num() is not long input ||
                usage.Get("cached_input_tokens").Num() is not long cached || usage.Get("output_tokens").Num() is not long output ||
                input <= 0 || cached < 0 || cached > input || output < 0 || total - output != input || total <= cached)
                return null;
            return new(model, Math.Min(9, (int)(10d * cached / input)), total - cached);
        }
    }

    // Quota readings are quantized. Accumulate work between increases, including
    // requests that did not move the displayed percentage. Never infer extra usage.
    private sealed class Calibration
    {
        private readonly Dictionary<(string Model, int Band), Queue<double>> history = new();
        private (string Model, int Band)? group;
        private double work;
        private bool mixed;
        public bool Applied { get; private set; }
        public bool Adjusted { get; private set; }

        public void ResetBatch() { group = null; work = 0; mixed = false; }
        public void MarkIncomplete() => mixed = true;

        public double Observe(Workload? current, double increase)
        {
            if (current == null) mixed = true;
            else
            {
                var key = (current.Model, current.CacheBand);
                group ??= key;
                if (group != key) mixed = true;
                work += current.UncachedAndOutput;
            }
            if (increase <= 0) return 0;
            try
            {
                if (mixed || group == null) return increase;
                if (!history.TryGetValue(group.Value, out var samples)) history[group.Value] = samples = new();
                if (samples.Count >= 5)
                {
                    Applied = true;
                    var sorted = samples.Order().ToArray();
                    var median = (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
                    var expected = work / median;
                    // Allow one point for rounding and factor-of-two variation.
                    // Suspect spikes do not become training data.
                    if (increase >= 3 && increase > 2 * expected + 1)
                    {
                        Adjusted = true;
                        return Math.Ceiling(expected);
                    }
                }
                samples.Enqueue(work / increase);
                if (samples.Count > 15) samples.Dequeue();
                return increase;
            }
            finally { ResetBatch(); }
        }
    }
    private sealed record Window(double Used, long Reset);
    private sealed record FileData(long Length, DateTime Modified, List<Request> Requests);
    private Dictionary<string, FileData> cache = new(StringComparer.OrdinalIgnoreCase);
    private DateOnly day;

    public LocalUsage Read(string home, QuotaSnapshot quota, DateTimeOffset now, CancellationToken ct = default)
    {
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        if (today != day) { cache.Clear(); day = today; }
        var next = new Dictionary<string, FileData>(StringComparer.OrdinalIgnoreCase);
        var partial = false;
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var name in new[] { "sessions", "archived_sessions" })
        {
            var root = new DirectoryInfo(Path.Combine(home, name));
            if (!root.Exists) continue;
            try
            {
                foreach (var file in root.EnumerateFiles("rollout-*.jsonl", options))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (file.LastWriteTime < now.LocalDateTime.Date) continue;
                        if (!cache.TryGetValue(file.FullName, out var data) ||
                            data.Length != file.Length || data.Modified != file.LastWriteTimeUtc)
                            data = new(file.Length, file.LastWriteTimeUtc, Scan(file.FullName, today, ct));
                        next[file.FullName] = data;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { partial = true; }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { partial = true; }
        }
        cache = next;
        var requests = next.Values.SelectMany(f => f.Requests).Where(r => r.At <= now)
            .OrderBy(r => r.At).DistinctBy(r => r.Id).ToArray();
        var calibrated = false;
        var adjusted = false;
        var five = Estimate(quota.FiveHour, r => r.Five);
        var week = Estimate(quota.Week, r => r.Week);
        return new(today, requests.Length == 0 ? null : requests.Sum(r => r.Tokens), five, week, partial, calibrated, adjusted);

        double? Estimate(QuotaWindow? current, Func<Request, Window?> select)
        {
            if (current == null || current.Reset <= now.ToUnixTimeSeconds()) return null;
            DateTimeOffset? previous = null;
            double peak = 0, used = 0;
            var compared = false;
            var calibration = new Calibration();
            foreach (var request in requests)
            {
                var sample = select(request);
                // The same service reset timestamp can drift by a few seconds.
                if (sample == null || Math.Abs(sample.Reset - current.Reset) > 10)
                {
                    // Missing or differently attributed work makes the next
                    // increase unsuitable for training or spike correction.
                    calibration.MarkIncomplete();
                    continue;
                }
                if (previous.HasValue && request.At - previous.Value <= TimeSpan.FromMinutes(2))
                {
                    used += calibration.Observe(request.Work, Math.Max(0, sample.Used - peak));
                    compared = true;
                }
                else calibration.ResetBatch();
                // Establish a new baseline after idle periods. Ignore stale lower
                // readings from parallel turns so a rebound is not counted twice.
                peak = Math.Max(peak, sample.Used);
                previous = request.At;
            }
            calibrated |= calibration.Applied;
            adjusted |= calibration.Adjusted;
            return compared ? Math.Min(used, current.Used) : null;
        }
    }

    private static List<Request> Scan(string path, DateOnly today, CancellationToken ct)
    {
        var result = new List<Request>();
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
        // Bound memory even for multi-megabyte tool output. Only deserialize the
        // two metering record types, never conversation items.
        var buffer = new byte[65536];
        var pending = 0;
        var skipping = false;
        int read;
        while ((read = file.Read(buffer, pending, buffer.Length - pending)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            var remaining = buffer.AsSpan(0, pending + read);
            int end;
            while ((end = remaining.IndexOf((byte)'\n')) >= 0)
            {
                if (!skipping) Parse(remaining[..end], today, result);
                skipping = false;
                remaining = remaining[(end + 1)..];
            }
            if (remaining.Length == buffer.Length) skipping = true;
            pending = skipping ? 0 : remaining.Length;
            if (pending != 0) remaining.CopyTo(buffer);
        }
        if (pending != 0) Parse(buffer.AsSpan(0, pending), today, result);
        return result;
    }

    private static void Parse(ReadOnlySpan<byte> line, DateOnly today, List<Request> requests)
    {
        var prefix = line[..Math.Min(180, line.Length)];
        if (prefix.IndexOf("\"token_usage_record\""u8) < 0 && prefix.IndexOf("\"token_count\""u8) < 0) return;
        try
        {
            var root = JsonSerializer.Deserialize<JsonElement>(line);
            var stamp = root.Get("timestamp");
            if (stamp.ValueKind != JsonValueKind.String || !stamp.TryGetDateTimeOffset(out var at)
                || DateOnly.FromDateTime(at.LocalDateTime) != today) return;
            var payload = root.Get("payload");
            if (root.Get("type").Str() == "token_usage_record")
            {
                var id = payload.Get("response_id").Str();
                if (!string.IsNullOrWhiteSpace(id) && payload.Get("usage").Get("total_tokens").Num() is > 0 and long tokens)
                    requests.Add(new(id, at, tokens, Workload.Parse(payload, tokens)));
                return;
            }
            if (root.Get("type").Str() != "event_msg" || payload.Get("type").Str() != "token_count"
                || requests.Count == 0) return;
            var request = requests[^1];
            var limits = payload.Get("rate_limits");
            if (limits.Get("limit_id").Str() != "codex" || at < request.At || at - request.At > TimeSpan.FromSeconds(30)
                || payload.Get("info").Get("last_token_usage").Get("total_tokens").Num() != request.Tokens
                || request.Five != null || request.Week != null) return;
            var primary = limits.Get("primary");
            var secondary = limits.Get("secondary");
            requests[^1] = request with { Five = Find(300), Week = Find(10080) };
            Window? Find(int minutes)
            {
                var w = primary.Get("window_minutes").Num() == minutes ? primary : secondary;
                return w.Get("window_minutes").Num() == minutes && w.Get("used_percent").Double() is >= 0 and <= 100 and double used
                    && w.Get("resets_at").Num() is > 0 and long reset ? new(used, reset) : null;
            }
        }
        catch (JsonException) { /* A concurrent write can leave an incomplete line. */ }
    }
}
