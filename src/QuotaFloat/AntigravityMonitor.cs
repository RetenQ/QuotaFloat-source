using System.Text.Json;
using QuotaFloat.Core;
using QuotaFloat.Startup;

namespace QuotaFloat;

public sealed class AntigravityMonitor : IDisposable
{
    private readonly Settings settings;
    private readonly UsageStore store;
    private readonly Action notifyChanged;
    private readonly string? cliSettingsPath;
    private readonly object gate = new();
    private FileSystemWatcher? watcher;
    private DateTimeOffset? lastSavedCapturedAt;
    private string? lastSavedAccount;
    private bool disposed;

    public AntigravitySnapshot? Snapshot { get; private set; }
    public string? Account { get; private set; }
    public string Status { get; private set; } = "未接入 agy CLI";
    public bool Connected { get; private set; }
    public bool BridgeEnabled => BridgeStatus.Enabled;
    public AntigravityBridgeStatus BridgeStatus { get; private set; }

    public AntigravityMonitor(Settings settings, UsageStore store, Action notifyChanged, string? cliSettingsPath = null)
    {
        this.settings = settings;
        this.store = store;
        this.notifyChanged = notifyChanged;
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
            if (disposed || watcher != null) return;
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
    }

    public void Refresh()
    {
        BridgeStatus = AntigravityBridge.Inspect(Settings.StatusLinePath, Settings.DataDirectory, cliSettingsPath);
        ReloadFromStatusFile(notify: true);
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
                        if (Account != parsed.Account)
                        {
                            Account = parsed.Account;
                            settings.LastAntigravityAccount = Account;
                            try { settings.Save(); }
                            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Diagnostics.Record(e, "antigravity.settings"); }
                        }

                        Snapshot = parsed;
                        Connected = true;

                        if (lastSavedAccount != parsed.Account || lastSavedCapturedAt != parsed.CapturedAt)
                        {
                            store.SaveAntigravitySnapshot(parsed);
                            lastSavedAccount = parsed.Account;
                            lastSavedCapturedAt = parsed.CapturedAt;
                        }
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
                {
                    Diagnostics.Record(e, "antigravity.read");
                    Connected = false;
                }
            }

            UpdateStatus(DateTimeOffset.UtcNow);
        }

        if (notify) notifyChanged();
    }

    private void UpdateStatus(DateTimeOffset now)
    {
        if (Snapshot == null)
        {
            if (BridgeStatus.SettingsCorrupted) Status = "agy CLI 配置格式异常";
            else if (!BridgeStatus.Enabled) Status = "未接入 agy CLI · 请在设置中启用";
            else if (BridgeStatus.NeedsPathUpdate) Status = "需更新 agy CLI 接入路径";
            else Status = "已接入 agy CLI · 等待终端运行同步";
            return;
        }

        var hasExpired = Snapshot.Groups.Any(g =>
            (g.FiveHour != null && g.FiveHour.Reset <= now.ToUnixTimeSeconds()) ||
            (g.Week != null && g.Week.Reset <= now.ToUnixTimeSeconds()));

        var prefix = (Connected ? "已同步 " : "缓存 ") + Snapshot.CapturedAt.ToLocalTime().ToString("HH:mm");
        if (hasExpired) Status = prefix + " · 已过刷新时间，等待 agy 活动";
        else if (!BridgeStatus.Enabled) Status = prefix + " · agy CLI 未接入";
        else Status = prefix + " · 来源 agy CLI";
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
    }
}
