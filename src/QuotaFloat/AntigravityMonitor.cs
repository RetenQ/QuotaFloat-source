using System.ComponentModel;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using QuotaFloat.Core;
using QuotaFloat.Startup;

namespace QuotaFloat;

public sealed class AntigravityMonitor : IDisposable
{
    private static readonly string DefaultAccountKey = Json.Hash("antigravity|default");

    private readonly Settings settings;
    private readonly UsageStore store;
    private readonly Action notifyChanged;
    private readonly Func<IAntigravitySession> sessionFactory;
    private readonly string? cliSettingsPath;
    private readonly object gate = new();
    private readonly CancellationTokenSource stop = new();
    private FileSystemWatcher? watcher;
    private DateTimeOffset? lastSavedCapturedAt;
    private string? lastSavedAccount;
    private DateTimeOffset lastAttempt = DateTimeOffset.MinValue;
    private Task? refreshTask;
    private bool expiredAttempted;
    private bool started;
    private bool disposed;

    public AntigravitySnapshot? Snapshot { get; private set; }
    public string? Account { get; private set; }
    public string Status { get; private set; } = "正在准备 Antigravity…";
    public bool Connected { get; private set; }
    public bool Busy { get; private set; }
    public bool AutoPollPaused { get; private set; }
    public string SourceLabel { get; private set; } = "agy /usage";
    public bool BridgeEnabled => BridgeStatus.Enabled;
    public AntigravityBridgeStatus BridgeStatus { get; private set; }

    public AntigravityMonitor(
        Settings settings,
        UsageStore store,
        Action notifyChanged,
        Func<IAntigravitySession>? sessionFactory = null,
        string? cliSettingsPath = null)
    {
        this.settings = settings;
        this.store = store;
        this.notifyChanged = notifyChanged;
        this.sessionFactory = sessionFactory ?? (() => new AntigravityClient());
        this.cliSettingsPath = cliSettingsPath ?? Settings.AntigravityCliSettingsPathOverride;

        if (!string.IsNullOrWhiteSpace(settings.LastAntigravityAccount))
        {
            Account = settings.LastAntigravityAccount;
            Snapshot = store.LastAntigravitySnapshot(Account);
            if (Snapshot != null)
            {
                lastSavedAccount = Snapshot.Account;
                lastSavedCapturedAt = Snapshot.CapturedAt;
            }
        }

        BridgeStatus = AntigravityBridge.Inspect(Settings.StatusLinePath, Settings.DataDirectory, this.cliSettingsPath);
        ReloadFromStatusFile(notify: false);
    }

    public void Start(bool pollNow = true)
    {
        lock (gate)
        {
            if (disposed || started) return;
            started = true;
            try
            {
                Directory.CreateDirectory(Settings.DataDirectory);
                watcher = new FileSystemWatcher(Settings.DataDirectory, "antigravity-status.json")
                {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.Size
                };
                watcher.Changed += OnStatusFileChanged;
                watcher.Created += OnStatusFileChanged;
                watcher.Renamed += OnStatusFileChanged;
                watcher.EnableRaisingEvents = true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Diagnostics.Record(e, "antigravity.watcher");
            }
        }
        if (pollNow && settings.AutoRefresh && settings.AntigravityAutoPoll && !AutoPollPaused)
        {
            _ = RefreshAsync(manual: false);
        }
    }

    public Task RefreshAsync(bool manual = false)
    {
        if (disposed) return Task.CompletedTask;
        if (manual) AutoPollPaused = false;
        else if (!settings.AutoRefresh || !settings.AntigravityAutoPoll || AutoPollPaused) return Task.CompletedTask;
        if (Busy) return refreshTask ?? Task.CompletedTask;
        refreshTask = RefreshCoreAsync();
        return refreshTask;
    }

    public void Refresh()
    {
        BridgeStatus = AntigravityBridge.Inspect(Settings.StatusLinePath, Settings.DataDirectory, cliSettingsPath);
        ReloadFromStatusFile(notify: true);
    }

    public async Task TickAsync(bool visible, bool suspended)
    {
        BridgeStatus = AntigravityBridge.Inspect(Settings.StatusLinePath, Settings.DataDirectory, cliSettingsPath);
        UpdateStatus(DateTimeOffset.UtcNow);
        notifyChanged();

        // Only poll agy CLI automatically when auto-refresh is enabled, UI is visible, and not circuit-broken.
        if (suspended || !started || disposed || !visible || !settings.AutoRefresh || !settings.AntigravityAutoPoll || AutoPollPaused) return;

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var expired = Snapshot?.Groups.Any(g =>
            (g.FiveHour != null && g.FiveHour.Reset <= now) ||
            (g.Week != null && g.Week.Reset <= now)) == true;

        if (DateTimeOffset.UtcNow - lastAttempt > TimeSpan.FromMinutes(5) || (expired && !expiredAttempted))
        {
            expiredAttempted = expired;
            await RefreshAsync(manual: false);
        }
    }

    public void Tick()
    {
        BridgeStatus = AntigravityBridge.Inspect(Settings.StatusLinePath, Settings.DataDirectory, cliSettingsPath);
        UpdateStatus(DateTimeOffset.UtcNow);
        notifyChanged();
    }

    public bool HasWarning(DateTimeOffset now)
    {
        if (Snapshot == null) return false;
        return Snapshot.Groups.Any(g => QuotaAlerts.IsLow(g.FiveHour, now) || QuotaAlerts.IsLow(g.Week, now));
    }

    private async Task RefreshCoreAsync()
    {
        Busy = true;
        lastAttempt = DateTimeOffset.UtcNow;
        Status = Snapshot == null ? "正在查询 Antigravity…" : "正在更新…";
        notifyChanged();

        try
        {
            var session = sessionFactory();
            var payload = await session.ReadUsageAsync(stop.Token);
            var parsed = AntigravitySnapshot.Parse(
                payload,
                capturedAtOverride: DateTimeOffset.UtcNow,
                accountOverride: Account,
                planOverride: Snapshot?.Plan);

            if (parsed == null)
            {
                throw new JsonException("Antigravity 返回的配额为空。");
            }

            lock (gate)
            {
                if (disposed) return;
                AutoPollPaused = false;
                ApplySnapshot(parsed, "agy /usage");
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var hasExpired = parsed.Groups.Any(g =>
                    (g.FiveHour != null && g.FiveHour.Reset <= now) ||
                    (g.Week != null && g.Week.Reset <= now));
                if (!hasExpired) expiredAttempted = false;
                UpdateStatus(DateTimeOffset.UtcNow);
            }
        }
        catch (OperationCanceledException)
        {
            Status = "已停止";
        }
        catch (AntigravityLoginRequiredException)
        {
            Connected = false;
            AutoPollPaused = true;
            Status = Snapshot == null
                ? "需先在终端运行 agy 登录 · 已暂停自动查询"
                : "agy 需登录 · 已暂停自动查询，点 ↻ 重试";
        }
        catch (AntigravityNotInstalledException)
        {
            Connected = false;
            AutoPollPaused = true;
            ReloadFromStatusFile(notify: false);
            if (Snapshot == null)
            {
                Status = "未安装 agy CLI · 请先安装";
            }
        }
        catch (TimeoutException e)
        {
            Diagnostics.Record(e, "antigravity.refresh");
            Connected = false;
            AutoPollPaused = true;
            Status = Snapshot == null
                ? "agy 查询超时 · 已暂停自动查询，点 ↻ 重试"
                : "查询超时已暂停自动刷新 · 点 ↻ 重试";
        }
        catch (SqliteException e)
        {
            Diagnostics.Record(e, "antigravity.storage");
            Connected = false;
            Status = "历史缓存暂不可用 · 稍后自动重试";
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException or JsonException or Win32Exception)
        {
            Diagnostics.Record(e, "antigravity.refresh");
            Connected = false;
            Status = Snapshot == null ? "查询失败 · 请检查 agy 登录或网络" : "连接失败 · 显示上次缓存";
        }
        finally
        {
            Busy = false;
            notifyChanged();
        }
    }

    private void OnStatusFileChanged(object sender, FileSystemEventArgs e)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(80);
            if (!disposed) Refresh();
        });
    }

    private void ReloadFromStatusFile(bool notify)
    {
        lock (gate)
        {
            if (disposed) return;
            var statusPath = AntigravityBridge.GetStatusFilePath(Settings.DataDirectory);
            if (File.Exists(statusPath))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(statusPath));
                    var parsed = AntigravitySnapshot.Parse(doc.RootElement);
                    if (parsed != null)
                    {
                        var hasBetterIdentity = (Account == null || Account == DefaultAccountKey) && parsed.Account != DefaultAccountKey;
                        var isNewer = Snapshot == null || parsed.CapturedAt >= Snapshot.CapturedAt;
                        if (isNewer || hasBetterIdentity)
                        {
                            var target = isNewer
                                ? parsed
                                : Snapshot! with { Account = parsed.Account, Plan = parsed.Plan };
                            AutoPollPaused = false;
                            ApplySnapshot(target, isNewer ? "agy statusLine" : SourceLabel);
                        }
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
                {
                    Diagnostics.Record(e, "antigravity.read");
                    if (Snapshot == null) Connected = false;
                }
            }

            UpdateStatus(DateTimeOffset.UtcNow);
        }

        if (notify) notifyChanged();
    }

    private void ApplySnapshot(AntigravitySnapshot parsed, string source)
    {
        if (Account != parsed.Account)
        {
            Account = parsed.Account;
            settings.LastAntigravityAccount = Account;
            try { settings.Save(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Diagnostics.Record(e, "antigravity.settings"); }
        }

        Snapshot = parsed;
        Connected = true;
        SourceLabel = source;

        if (lastSavedAccount != parsed.Account || lastSavedCapturedAt != parsed.CapturedAt)
        {
            store.SaveAntigravitySnapshot(parsed);
            lastSavedAccount = parsed.Account;
            lastSavedCapturedAt = parsed.CapturedAt;
        }
    }

    private void UpdateStatus(DateTimeOffset now)
    {
        if (Busy) return;
        if (!settings.AutoRefresh)
        {
            Status = Snapshot == null
                ? "自动更新已暂停 · 点 ↻ 可手动查询"
                : "缓存 " + Snapshot.CapturedAt.ToLocalTime().ToString("HH:mm") + " · 已暂停自动更新";
            return;
        }
        if (AutoPollPaused)
        {
            Status = Snapshot == null
                ? "agy 验证超时或需登录 · 已暂停自动查询"
                : "缓存 " + Snapshot.CapturedAt.ToLocalTime().ToString("HH:mm") + " · 已暂停自动查询，点 ↻ 重试";
            return;
        }
        if (Snapshot == null)
        {
            if (BridgeStatus.SettingsCorrupted) Status = "agy CLI 配置格式异常";
            else if (AntigravityClient.FindExecutable() == null) Status = "未安装 agy CLI · 请先安装";
            else Status = settings.AntigravityAutoPoll ? "点击 ↻ 或等待自动查询 Antigravity" : "自动查询已关闭 · 点击 ↻ 或用 agy 同步";
            return;
        }

        var hasExpired = Snapshot.Groups.Any(g =>
            (g.FiveHour != null && g.FiveHour.Reset <= now.ToUnixTimeSeconds()) ||
            (g.Week != null && g.Week.Reset <= now.ToUnixTimeSeconds()));

        var prefix = (Connected ? "已更新 " : "缓存 ") + Snapshot.CapturedAt.ToLocalTime().ToString("HH:mm");
        if (hasExpired) Status = prefix + " · 部分窗口已过刷新时间";
        else Status = prefix + " · 来源 " + SourceLabel;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            if (watcher != null)
            {
                watcher.EnableRaisingEvents = false;
                watcher.Changed -= OnStatusFileChanged;
                watcher.Created -= OnStatusFileChanged;
                watcher.Renamed -= OnStatusFileChanged;
                watcher.Dispose();
                watcher = null;
            }
        }
        stop.Cancel();
        stop.Dispose();
    }
}
