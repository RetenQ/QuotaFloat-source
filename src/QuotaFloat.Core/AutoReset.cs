using System.Text.Json;

namespace QuotaFloat.Core;

public sealed record ResetAttempt(string Key, string Outcome);
public sealed record ExpiringReset(string Id, long ExpiresAt);

public static class AutoReset
{
    public static IEnumerable<ExpiringReset> Due(JsonElement response, DateTimeOffset now, int minutes)
    {
        var summary=response.Get("rateLimitResetCredits");
        var rows=summary.Get("credits");
        if(summary.Get("availableCount").Num() is not >0 || rows.ValueKind!=JsonValueKind.Array)return [];
        var time=now.ToUnixTimeSeconds();var deadline=now.AddMinutes(Math.Clamp(minutes,1,1440)).ToUnixTimeSeconds();
        return rows.EnumerateArray()
            .Where(c=>c.Get("status").Str()=="available" && c.Get("resetType").Str()=="codexRateLimits"
                && !string.IsNullOrWhiteSpace(c.Get("id").Str()) && c.Get("expiresAt").Num() is long expiry && expiry>time && expiry<=deadline)
            .Select(c=>new ExpiringReset(c.Get("id").Str()!,c.Get("expiresAt").Num()!.Value))
            .DistinctBy(c=>c.Id).OrderBy(c=>c.ExpiresAt);
    }

    public static async Task<string?> UseNextAsync(ICodexSession client, UsageStore store, string account,
        JsonElement freshLimits, DateTimeOffset now, int minutes, CancellationToken ct=default)
    {
        foreach(var credit in Due(freshLimits,now,minutes))
        {
            var attempt=store.BeginResetAttempt(account,credit.Id,credit.ExpiresAt);
            if(attempt.Outcome is "reset" or "alreadyRedeemed")continue;
            var result=await client.CallAsync("account/rateLimitResetCredit/consume",
                new {idempotencyKey=attempt.Key,creditId=credit.Id},ct);
            var outcome=result.Get("outcome").Str();
            if(outcome is not ("reset" or "alreadyRedeemed" or "nothingToReset" or "noCredit"))
                throw new InvalidOperationException("Unknown reset response.");
            store.CompleteResetAttempt(account,credit.Id,outcome);
            return outcome;
        }
        return null;
    }
}
