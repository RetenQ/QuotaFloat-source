using System.Globalization;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;

namespace QuotaFloat.Core;

public static class Json
{
    public static JsonElement Get(this JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) ? p : default;
    public static string? Str(this JsonElement e) => e.ValueKind == JsonValueKind.String ? e.GetString() : null;
    public static long? Num(this JsonElement e) => e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var n) ? n : null;
    public static double? Double(this JsonElement e) => e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out var n) ? n : null;
    public static bool? Bool(this JsonElement e) => e.ValueKind == JsonValueKind.True ? true : e.ValueKind == JsonValueKind.False ? false : null;
    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
public record QuotaWindow(double Used, int Minutes, long Reset)
{
    public double Remaining => Math.Clamp(100 - Used, 0, 100);
    public static QuotaWindow? Parse(JsonElement e)
    {
        var used = e.Get("usedPercent").Double(); var mins = e.Get("windowDurationMins").Num(); var reset = e.Get("resetsAt").Num();
        return used is >= 0 && mins is > 0 && reset is > 0 ? new(used.Value, (int)mins.Value, reset.Value) : null;
    }
}
public record ResetCredits(int AvailableCount, int? NearestExpiryCount, long? NearestExpiryAt, bool DetailsComplete)
{
    public static ResetCredits? Parse(JsonElement result)
    {
        var data = result.Get("rateLimitResetCredits");
        var count = data.Get("availableCount").Num();
        if (count is null or < 0 or > int.MaxValue) return null;
        var details = data.Get("credits");
        if (count == 0) return new(0, 0, null, true);
        if (details.ValueKind != JsonValueKind.Array) return new((int)count.Value, null, null, false);
        var available = details.EnumerateArray().Where(c => c.Get("status").Str() == "available").ToArray();
        var expirations = available.Select(c => c.Get("expiresAt").Num()).Where(t => t is > 0).Select(t => t!.Value).ToArray();
        var complete = available.Length >= count;
        if (expirations.Length == 0) return new((int)count.Value, null, null, complete);
        var nearest = expirations.Min();
        return new((int)count.Value, expirations.Count(t => t == nearest), nearest, complete);
    }
}
public static class QuotaAlerts
{
    public const double LowRemainingPercent = 20;
    public const int ResetExpiryDays = 3;

    public static bool IsLow(QuotaWindow? window, DateTimeOffset now) =>
        window != null && window.Reset > now.ToUnixTimeSeconds() && window.Remaining <= LowRemainingPercent;

    public static bool IsResetExpiring(ResetCredits? resets, DateTimeOffset now) =>
        resets is { AvailableCount: > 0, NearestExpiryCount: > 0, NearestExpiryAt: long expiry }
        && expiry > now.ToUnixTimeSeconds()
        && expiry <= now.AddDays(ResetExpiryDays).ToUnixTimeSeconds();
}
public record QuotaSnapshot(string Account, string Plan, DateTimeOffset CapturedAt, QuotaWindow? FiveHour, QuotaWindow? Week, ResetCredits? Resets = null)
{
    public static QuotaSnapshot Parse(string account, string plan, JsonElement result)
    {
        var bucket = result.Get("rateLimitsByLimitId").Get("codex");
        if (bucket.ValueKind != JsonValueKind.Object) bucket = result.Get("rateLimits");
        var windows = new[] { QuotaWindow.Parse(bucket.Get("primary")), QuotaWindow.Parse(bucket.Get("secondary")) };
        return new(account, plan, DateTimeOffset.UtcNow, windows.FirstOrDefault(w => w?.Minutes == 300), windows.FirstOrDefault(w => w?.Minutes == 10080), ResetCredits.Parse(result));
    }
}
public record DayUsage(string Day, long Tokens);
public record QuotaPoint(long Time, double? Five, double? Week, long? FiveReset, long? WeekReset);
public record DashboardData(List<DayUsage> OfficialDays, List<QuotaPoint> Quotas);
public record AntigravityQuotaGroup(string Key, string Label, QuotaWindow? FiveHour, QuotaWindow? Week, bool Disabled = false);
public record AntigravityGroupHistory(string Key, string Label, List<QuotaPoint> Quotas);
public record AntigravitySnapshot(string Account, string Plan, DateTimeOffset CapturedAt, List<AntigravityQuotaGroup> Groups)
{
    private static readonly string[] WindowSuffixes =
    [
        "-five-hour", "_five_hour", "-five_hour", "_five-hour", "-five", "_five",
        "-weekly", "_weekly", "-week", "_week", "-5h", "_5h", "-7d", "_7d",
        "-session", "_session", "-hourly", "_hourly", "-quota", "_quota", "-limit", "_limit"
    ];

    public static AntigravitySnapshot? Parse(
        JsonElement payload,
        DateTimeOffset? capturedAtOverride = null,
        string? accountOverride = null,
        string? planOverride = null)
    {
        if (payload.ValueKind != JsonValueKind.Object) return null;

        var commandGroups = payload.Get("command").Get("data").Get("groups");
        if (commandGroups.ValueKind == JsonValueKind.Array)
        {
            return ParseUsageCommand(payload, commandGroups, capturedAtOverride, accountOverride, planOverride);
        }

        var quotaObj = payload.Get("quota");
        if (quotaObj.ValueKind != JsonValueKind.Object) return null;

        var capturedAt = capturedAtOverride ?? ParseCapturedAt(payload) ?? DateTimeOffset.UtcNow;
        var account = string.IsNullOrWhiteSpace(accountOverride) ? ResolveAccountKey(payload) : accountOverride;
        var plan = payload.Get("plan_tier").Str();
        if (string.IsNullOrWhiteSpace(plan)) plan = string.IsNullOrWhiteSpace(planOverride) ? "Antigravity" : planOverride;

        var groups = new Dictionary<string, AntigravityQuotaGroup>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in quotaObj.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.Object) continue;
            var frac = entry.Value.Get("remaining_fraction").Double();
            if (frac is not double fraction || !double.IsFinite(fraction)) continue;

            var reset = ParseResetTime(entry.Value, capturedAt);
            if (reset is not > 0) continue;

            var disabled = entry.Value.Get("disabled").Bool() == true;
            var used = Math.Clamp((1.0 - Math.Clamp(fraction, 0.0, 1.0)) * 100.0, 0.0, 100.0);
            var isFiveHour = IsFiveHourBucket(entry.Name, reset.Value, capturedAt);
            var window = new QuotaWindow(used, isFiveHour ? 300 : 10080, reset.Value);
            var (groupKey, groupLabel) = ClassifyGroup(entry.Name);

            MergeGroup(groups, groupKey, groupLabel, window, isFiveHour, disabled);
        }

        if (groups.Count == 0) return null;
        return new AntigravitySnapshot(account, plan.Trim(), capturedAt, OrderGroups(groups));
    }

    private static AntigravitySnapshot? ParseUsageCommand(
        JsonElement payload,
        JsonElement groupsArray,
        DateTimeOffset? capturedAtOverride,
        string? accountOverride,
        string? planOverride)
    {
        var capturedAt = capturedAtOverride ?? ParseCapturedAt(payload) ?? DateTimeOffset.UtcNow;
        var account = string.IsNullOrWhiteSpace(accountOverride) ? ResolveAccountKey(payload) : accountOverride;
        var plan = payload.Get("plan_tier").Str();
        if (string.IsNullOrWhiteSpace(plan)) plan = string.IsNullOrWhiteSpace(planOverride) ? "Antigravity" : planOverride;

        var groups = new Dictionary<string, AntigravityQuotaGroup>(StringComparer.OrdinalIgnoreCase);
        foreach (var groupElem in groupsArray.EnumerateArray())
        {
            if (groupElem.ValueKind != JsonValueKind.Object) continue;
            var rawName = groupElem.Get("name").Str() ?? string.Empty;
            var buckets = groupElem.Get("buckets");
            if (buckets.ValueKind != JsonValueKind.Array) continue;

            foreach (var bucket in buckets.EnumerateArray())
            {
                if (bucket.ValueKind != JsonValueKind.Object) continue;
                var frac = bucket.Get("remaining_fraction").Double();
                if (frac is not double fraction || !double.IsFinite(fraction)) continue;

                var reset = ParseResetTime(bucket, capturedAt);
                if (reset is not > 0) continue;

                var bucketId = bucket.Get("id").Str() ?? string.Empty;
                var windowTag = bucket.Get("window").Str() ?? string.Empty;
                var isFiveHour = ClassifyWindowFromUsage(windowTag, bucketId, reset.Value, capturedAt);
                var used = Math.Clamp((1.0 - Math.Clamp(fraction, 0.0, 1.0)) * 100.0, 0.0, 100.0);
                var window = new QuotaWindow(used, isFiveHour ? 300 : 10080, reset.Value);
                var disabled = bucket.Get("disabled").Bool() == true;

                var (groupKey, groupLabel) = !string.IsNullOrWhiteSpace(bucketId)
                    ? ClassifyGroup(bucketId)
                    : ClassifyGroup(rawName);
                if (!string.IsNullOrWhiteSpace(rawName) && groupKey is not ("gemini" or "3p"))
                {
                    groupLabel = FormatUsageGroupLabel(rawName);
                }

                MergeGroup(groups, groupKey, groupLabel, window, isFiveHour, disabled);
            }
        }

        if (groups.Count == 0) return null;
        return new AntigravitySnapshot(account, plan.Trim(), capturedAt, OrderGroups(groups));
    }

    private static void MergeGroup(
        Dictionary<string, AntigravityQuotaGroup> groups,
        string groupKey,
        string groupLabel,
        QuotaWindow window,
        bool isFiveHour,
        bool disabled)
    {
        if (groups.TryGetValue(groupKey, out var existing))
        {
            var five = isFiveHour ? PickStricter(existing.FiveHour, window) : existing.FiveHour;
            var week = !isFiveHour ? PickStricter(existing.Week, window) : existing.Week;
            groups[groupKey] = existing with { FiveHour = five, Week = week, Disabled = existing.Disabled && disabled };
        }
        else
        {
            groups[groupKey] = new AntigravityQuotaGroup(groupKey, groupLabel, isFiveHour ? window : null, isFiveHour ? null : window, disabled);
        }
    }

    private static List<AntigravityQuotaGroup> OrderGroups(Dictionary<string, AntigravityQuotaGroup> groups) =>
        groups.Values
            .OrderBy(g => GroupPriority(g.Key))
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static bool ClassifyWindowFromUsage(string windowTag, string bucketId, long resetUnix, DateTimeOffset capturedAt)
    {
        var tag = windowTag.Trim().ToLowerInvariant();
        if (tag is "weekly" or "week" or "7d") return false;
        if (tag is "5h" or "five" or "session" or "hourly") return true;
        return IsFiveHourBucket(bucketId, resetUnix, capturedAt);
    }

    private static string FormatUsageGroupLabel(string name) => name.Trim() switch
    {
        "Gemini Models" => "Gemini",
        "Claude and GPT models" => "Claude / GPT (3P)",
        var other => other
    };

    public static string ResolveAccountKey(JsonElement payload)
    {
        var hashed = payload.Get("accountHash").Str();
        if (!string.IsNullOrWhiteSpace(hashed)) return hashed.Trim();
        var email = payload.Get("email").Str();
        var normalized = string.IsNullOrWhiteSpace(email) ? "default" : email.Trim().ToLowerInvariant();
        return Json.Hash("antigravity|" + normalized);
    }

    private static DateTimeOffset? ParseCapturedAt(JsonElement payload)
    {
        var str = payload.Get("capturedAt").Str() ?? payload.Get("captured_at").Str();
        if (!string.IsNullOrWhiteSpace(str) && DateTimeOffset.TryParse(str, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            return parsed;
        var unix = payload.Get("capturedAtUnix").Num();
        return unix is > 0 ? DateTimeOffset.FromUnixTimeSeconds(unix.Value) : null;
    }

    private static long? ParseResetTime(JsonElement bucket, DateTimeOffset capturedAt)
    {
        var resetStr = bucket.Get("reset_time").Str();
        if (!string.IsNullOrWhiteSpace(resetStr) && DateTimeOffset.TryParse(resetStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
            return dt.ToUnixTimeSeconds();
        var secs = bucket.Get("reset_in_seconds").Num();
        return secs is >= 0 ? capturedAt.ToUnixTimeSeconds() + secs.Value : null;
    }

    private static bool IsFiveHourBucket(string bucketId, long resetUnix, DateTimeOffset capturedAt)
    {
        var lower = bucketId.ToLowerInvariant();
        if (lower.Contains("weekly") || lower.Contains("week") || lower.Contains("7d") || lower.Contains("10080")) return false;
        if (lower.Contains("5h") || lower.Contains("five") || lower.Contains("session") || lower.Contains("hourly") || lower.Contains("300")) return true;
        var delta = resetUnix - capturedAt.ToUnixTimeSeconds();
        return delta > 0 && delta <= 6 * 3600;
    }

    private static (string Key, string Label) ClassifyGroup(string bucketId)
    {
        var stem = bucketId.Trim().ToLowerInvariant();
        bool trimmed;
        do
        {
            trimmed = false;
            foreach (var suffix in WindowSuffixes)
            {
                if (stem.EndsWith(suffix, StringComparison.Ordinal) && stem.Length > suffix.Length)
                {
                    stem = stem[..^suffix.Length];
                    trimmed = true;
                    break;
                }
            }
        } while (trimmed);

        stem = stem.Trim('-', '_', ' ');
        if (string.IsNullOrEmpty(stem)) stem = "antigravity";

        return stem switch
        {
            "gemini" or "google" or "gemini models" => ("gemini", "Gemini"),
            "gemini-pro" or "gemini_pro" => ("gemini-pro", "Gemini Pro"),
            "gemini-flash" or "gemini_flash" => ("gemini-flash", "Gemini Flash"),
            "3p" or "claude and gpt models" => ("3p", "Claude / GPT (3P)"),
            "claude" or "anthropic" => ("claude", "Claude"),
            "gpt" or "openai" or "gpt-oss" or "gpt_oss" => ("gpt", "GPT"),
            "partner" or "third-party" or "third_party" => ("partner", "第三方模型"),
            _ => (stem, FormatDisplayLabel(stem))
        };
    }

    private static string FormatDisplayLabel(string stem)
    {
        var parts = stem.Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', parts.Select(p => p.Length == 0 ? p : char.ToUpperInvariant(p[0]) + p[1..]));
    }

    private static QuotaWindow PickStricter(QuotaWindow? current, QuotaWindow candidate)
    {
        if (current == null) return candidate;
        if (candidate.Remaining < current.Remaining) return candidate;
        if (Math.Abs(candidate.Remaining - current.Remaining) < 1e-6 && candidate.Reset < current.Reset) return candidate;
        return current;
    }

    private static int GroupPriority(string key) => key switch
    {
        "gemini" => 0,
        "gemini-pro" => 1,
        "gemini-flash" => 2,
        "3p" => 3,
        "claude" => 4,
        "gpt" => 5,
        "partner" => 6,
        _ => 10
    };
}
