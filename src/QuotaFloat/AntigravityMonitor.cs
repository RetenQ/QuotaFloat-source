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

    public void Start()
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
        _ = RefreshAsync();
    }

    public Task RefreshAsync()
    {
        if (disposed) return Task.CompletedTask;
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
        if (suspended || !started || disposed) return;

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var expired = Snapshot?.Groups.Any(g =>
            (g.FiveHour != null && g.FiveHour.Reset <= now) ||
            (g.Week != null && g.Week.Reset <= now)) == true;

        if (DateTimeOffset.UtcNow - lastAttempt > TimeSpan.FromMinutes(visible ? 2 : 10) || (expired && !expiredAttempted))
        {
            expiredAttempted = expired;
            await RefreshAsync();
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
            Status = Snapshot == null ? "需在终端运行 agy 登录 Google 账号" : "agy 未登录 · 显示上次缓存";
        }
        catch (AntigravityNotInstalledException)
        {
            Connected = false;
            ReloadFromStatusFile(notify: false);
            if (Snapshot == null)
            {
                Status = BridgeEnabled ? "未找到 agy CLI · 请先安装" : "未安装 agy CLI · 请先安装";
            }
        }
        catch (SqliteException e)
        {
            Diagnostics.Record(e, "antigravity.storage");
            Connected = false;
            Status = "历史缓存暂不可用 · 稍后自动重试";
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException or JsonException or Win32Exception)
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
                            // Upgrade cached anonymous account metadata if statusLine later provides real account/plan.
                            var target = isNewer
                                ? parsed
                                : Snapshot! with { Account = parsed.Account, Plan = parsed.Plan };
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
        if (Snapshot == null)
        {
            if (BridgeStatus.SettingsCorrupted) Status = "agy CLI 配置格式异常";
            else if (AntigravityClient.FindExecutable() == null) Status = "未安装 agy CLI · 请先安装";
            else Status = "点击 ↻ 或等待自动查询 Antigravity";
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
