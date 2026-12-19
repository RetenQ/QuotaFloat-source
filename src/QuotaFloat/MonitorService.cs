using QuotaFloat.Core;
using System.Windows.Threading;
using System.Text.Json;
using System.ComponentModel;
using Microsoft.Data.Sqlite;

namespace QuotaFloat;
public sealed class MonitorService : IAsyncDisposable
{
    public Settings Settings {get;}
    public UsageStore Store {get;}
    public AntigravityMonitor Antigravity {get;}
    public QuotaSnapshot? Snapshot {get;private set;}
    public LocalUsage? TodayUsage {get;private set;}
    private LocalUsageReader localReader = new();
    public string? Account {get;private set;}
    public string Status {get;private set;}="正在连接 Codex…";
    public string HistoryStatus {get;private set;}="尚未同步官方历史";
    private string resetStatus="等待检查临期重置卡";
    public string AutoResetStatus => !Settings.AutoUseResetCredits ? "自动使用已关闭"
        : !Settings.AutoRefresh ? "自动更新已暂停 · 暂不使用重置卡" : resetStatus;
    public bool Verified {get;private set;}
    public bool Busy {get;private set;}
    public double PeakRefreshWorkingSetMB {get;private set;}
    public List<int> DataProcessIds {get;}=[];
    public bool Visible {get;set;}=true;
    public bool Suspended {get;set;}
    public event Action? Changed;
    private readonly CancellationTokenSource stop=new();
    private readonly DispatcherTimer timer=new(){Interval=TimeSpan.FromMinutes(1)};
    private DateTimeOffset lastAttempt=DateTimeOffset.MinValue,lastHistory=DateTimeOffset.MinValue;
    private Task? refreshTask;
    private bool expiredAttempted;
    private readonly Func<ICodexSession> sessionFactory;
    public MonitorService(
        Settings settings,
        Func<ICodexSession>? sessionFactory=null,
        Func<IAntigravitySession>? antigravityFactory=null)
    {
        this.sessionFactory=sessionFactory ?? (()=>new CodexClient());
        Settings=settings;Store=new UsageStore(Path.Combine(Settings.DataDirectory,"usage.db"));
        Antigravity=new AntigravityMonitor(Settings,Store,NotifyChanged,antigravityFactory);
        if(settings.LastAccount!=null){Snapshot=Store.LastSnapshot(settings.LastAccount);if(Snapshot!=null)Status="上次账号缓存 · 正在确认登录";}
        if(!Settings.AutoRefresh)Status=Snapshot==null?"自动更新已暂停 · 点 ↻ 可手动查询":"缓存 "+Snapshot.CapturedAt.ToLocalTime().ToString("HH:mm")+" · 已暂停自动更新";
        timer.Tick+=async(_,_)=>await TickAsync();
    }
    public bool CodexHasWarning(DateTimeOffset now)=>
        QuotaAlerts.IsLow(Snapshot?.FiveHour,now)
        || QuotaAlerts.IsLow(Snapshot?.Week,now)
        || QuotaAlerts.IsResetExpiring(Snapshot?.Resets,now);
    public async Task TickAsync()
    {
        try
        {
            await Antigravity.TickAsync(Visible,Suspended);
            if(Suspended || !Settings.AutoRefresh)return;
            var expired=Snapshot?.FiveHour is { } f && f.Reset<=DateTimeOffset.UtcNow.ToUnixTimeSeconds() || Snapshot?.Week is { } w && w.Reset<=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var resetSoon=Settings.AutoUseResetCredits && Snapshot?.Resets?.NearestExpiryAt is long expiry
                && expiry>DateTimeOffset.UtcNow.ToUnixTimeSeconds() && expiry<=DateTimeOffset.UtcNow.AddMinutes(Settings.AutoResetMinutes+10).ToUnixTimeSeconds();
            if(DateTimeOffset.UtcNow-lastAttempt>TimeSpan.FromMinutes(resetSoon?1:Visible?2:10) || expired && !expiredAttempted)
            {expiredAttempted=expired;await RefreshAsync();}
        }
        catch(Exception error) when(error is not OutOfMemoryException and not AccessViolationException)
        {
            Diagnostics.Record(error,"refresh.timer");
            Status="自动刷新未完成 · 已保留数据，稍后重试";
            NotifyChanged();
        }
    }
    public void Start(){Antigravity.Start(Visible);timer.Start();if(Settings.AutoRefresh)_ = RefreshAsync();}
    public Task RefreshAllAsync(bool history=false,bool manual=false)=>Task.WhenAll(RefreshAsync(history,manual),Antigravity.RefreshAsync(manual));
    public Task RefreshAsync(bool history=false,bool manual=false)
    {
        if(!manual && !Settings.AutoRefresh)return Task.CompletedTask;
        if(Busy)return refreshTask ?? Task.CompletedTask;
        refreshTask=RefreshCoreAsync(history);return refreshTask;
    }
    public void SetAutoRefresh(bool enabled)
    {
        Settings.AutoRefresh=enabled;
        Settings.Save();
        if(!enabled)
        {
            if(!Busy)Status=Snapshot==null?"自动更新已暂停 · 点 ↻ 可手动查询":"缓存 "+Snapshot.CapturedAt.ToLocalTime().ToString("HH:mm")+" · 已暂停自动更新";
            Antigravity.Tick();
            NotifyChanged();
            return;
        }
        if(!Busy)Status=Snapshot==null?"正在连接 Codex…":"正在恢复更新…";
        Antigravity.Tick();
        NotifyChanged();
        _ = RefreshAllAsync(manual:true);
    }
    public void SetLocalUsage(bool enabled)
    {
        Settings.ShowLocalUsage = enabled;
        Settings.Save();
        TodayUsage = null;
        localReader = new();
        if (enabled) _ = RefreshAsync(manual:true);
    }
    private async Task UpdateLocalUsageAsync(ICodexSession client, QuotaSnapshot snapshot)
    {
        if (!Settings.ShowLocalUsage) return;
        var reader = localReader;
        try
        {
            var home = client.CodexHome;
            var usage = await Task.Run(() => reader.Read(home, snapshot, DateTimeOffset.Now, stop.Token), stop.Token);
            if (reader == localReader) TodayUsage = usage;
        }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException and not AccessViolationException)
        {
            TodayUsage = null;
            Diagnostics.Record(e, "usage.local");
        }
    }
    private async Task RefreshCoreAsync(bool forceHistory)
    {
        Busy=true;lastAttempt=DateTimeOffset.UtcNow;Status="正在更新…";
        try
        {
            NotifyChanged();
            await using var client=sessionFactory();await client.StartAsync(stop.Token);
            SampleMemory(client);
            var account=await client.AccountAsync(stop.Token);
            if(Account!=account.Key)
            {Account=account.Key;Snapshot=Store.LastSnapshot(Account);TodayUsage=null;lastHistory=DateTimeOffset.MinValue;Settings.LastAccount=Account;Settings.Save();HistoryStatus="尚未同步官方历史";resetStatus="等待检查临期重置卡";NotifyChanged();}
            Verified=true;
            var result=await client.CallAsync("account/rateLimits/read",ct:stop.Token);
            SampleMemory(client);
            Snapshot=QuotaSnapshot.Parse(Account,account.Plan,result);Store.SaveSnapshot(Snapshot);
            Status="已更新 "+Snapshot.CapturedAt.ToLocalTime().ToString("HH:mm");
            if(Settings.AutoUseResetCredits && Settings.AutoRefresh)
            {
                try
                {
                    var outcome=await AutoReset.UseNextAsync(client,Store,Account,result,DateTimeOffset.UtcNow,Settings.AutoResetMinutes,stop.Token);
                    resetStatus=outcome switch
                    {
                        "reset" or "alreadyRedeemed"=>"已自动使用到期重置卡 · "+DateTimeOffset.Now.ToString("MM-dd HH:mm"),
                        "nothingToReset"=>"官方暂不允许重置 · 临期期间继续检查",
                        "noCredit"=>"官方返回无可用重置卡",
                        _=>resetStatus
                    };
                    if(outcome==null && result.Get("rateLimitResetCredits").Get("availableCount").Num() is >0
                        && result.Get("rateLimitResetCredits").Get("credits").ValueKind!=JsonValueKind.Array)
                        resetStatus="官方未提供卡片明细 · 暂不自动使用";
                    if(outcome!=null)
                    {
                        // Only the next official read can establish the new quota and credit balance.
                        var updated=await client.CallAsync("account/rateLimits/read",ct:stop.Token);
                        Snapshot=QuotaSnapshot.Parse(Account,account.Plan,updated);Store.SaveSnapshot(Snapshot);
                    }
                }
                catch(Exception error) when(error is IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException or JsonException or Win32Exception or SqliteException)
                {Diagnostics.Record(error,"reset.auto");resetStatus="自动使用未确认 · 稍后以同一请求重试";}
            }
            await UpdateLocalUsageAsync(client, Snapshot);
            if(Snapshot.FiveHour?.Reset>DateTimeOffset.UtcNow.ToUnixTimeSeconds() && Snapshot.Week?.Reset>DateTimeOffset.UtcNow.ToUnixTimeSeconds())expiredAttempted=false;
            NotifyChanged();
            if(forceHistory || DateTimeOffset.UtcNow-lastHistory>TimeSpan.FromMinutes(30))
            {
                try
                {
                    var usage=await client.CallAsync("account/usage/read",ct:stop.Token);var buckets=usage.Get("dailyUsageBuckets");var days=new List<DayUsage>();
                    SampleMemory(client);
                    if(buckets.ValueKind==JsonValueKind.Array)foreach(var day in buckets.EnumerateArray())
                        if(DateOnly.TryParse(day.Get("startDate").Str(),out var date) && day.Get("tokens").Num() is >=0 and var tokens) days.Add(new(date.ToString("yyyy-MM-dd"),tokens));
                    Store.SaveDays(Account,days);lastHistory=DateTimeOffset.UtcNow;HistoryStatus=days.Count==0?"官方接口暂无每日用量记录，不代表零消耗":"官方历史已同步 · 日期以服务返回为准";
                }
                catch(Exception e) when(e is not OperationCanceledException){HistoryStatus="官方历史暂不可用 · 保留已有记录";}
            }
            Store.Prune();
        }
        catch(OperationCanceledException){Status="已停止";}
        catch(CodexLoginRequiredException)
        {Verified=false;Status=Snapshot==null?"需在 Codex 登录 ChatGPT 账号":"Codex 当前为 API Key 登录 · 显示上次缓存";}
        catch(SqliteException e)
        {Diagnostics.Record(e,"refresh.storage");Verified=false;Status="历史缓存暂不可用 · 稍后自动重试";}
        catch(Exception e) when(e is IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException or JsonException or Win32Exception)
        {Diagnostics.Record(e,"refresh.connection");Verified=false;Status=Snapshot==null?"连接失败 · 请检查 Codex 登录或网络":"连接失败 · 显示上次缓存";}
        finally{Busy=false;NotifyChanged();}
    }
    private void NotifyChanged()
    {
        if(Changed is not {} observers)return;
        foreach(Action observer in observers.GetInvocationList())
        {
            try{observer();}
            catch(Exception error) when(error is not OutOfMemoryException and not AccessViolationException)
            {Diagnostics.Record(error,"view.changed");}
        }
    }
    private void SampleMemory(ICodexSession client)
    {
        try
        {
            using var own=System.Diagnostics.Process.GetCurrentProcess();long memory=own.WorkingSet64;
            try{if(client.ProcessId is int pid){if(!DataProcessIds.Contains(pid))DataProcessIds.Add(pid);using var child=System.Diagnostics.Process.GetProcessById(pid);memory+=child.WorkingSet64;}}
            catch(Exception e) when(e is ArgumentException or InvalidOperationException or Win32Exception) { }
            PeakRefreshWorkingSetMB=Math.Max(PeakRefreshWorkingSetMB,memory/1048576d);
        }
        catch(Exception e) when(e is InvalidOperationException or Win32Exception) { }
    }
    public async ValueTask DisposeAsync(){Antigravity.Dispose();timer.Stop();stop.Cancel();if(refreshTask!=null)await refreshTask;stop.Dispose();}
}
