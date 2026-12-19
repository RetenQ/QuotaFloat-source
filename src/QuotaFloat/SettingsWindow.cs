using QuotaFloat.Startup;

namespace QuotaFloat;

public sealed class SettingsWindow : Window
{
    private readonly MonitorService service;
    private readonly TextBlock agStatusText;
    private readonly Button agActionBtn;
    private readonly Button? agDisableBtn;

    public SettingsWindow(App app, MonitorService service)
    {
        this.service = service;
        Title = "额度浮窗 · 设置";
        Width = 440;
        Height = Math.Min(740, SystemParameters.WorkArea.Height);
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SetResourceReference(BackgroundProperty, "Surface");

        var body = new StackPanel { Margin = new Thickness(26) };
        body.Children.Add(Ui.Text("按你的习惯使用", 21, "Ink", true));

        Check("自动更新额度", service.Settings.AutoRefresh, v => service.SetAutoRefresh(v));
        Check("显示本机今日用量（读取 Codex 本地用量记录）", service.Settings.ShowLocalUsage, v =>
        {
            service.SetLocalUsage(v);
            app.Widget.Build();
        });
        Check("悬浮窗始终置顶", service.Settings.Topmost, v => { service.Settings.Topmost = v; app.Widget.Topmost = v; service.Settings.Save(); });
        Check("默认使用迷你条", service.Settings.Mini, v => { service.Settings.Mini = v; app.Widget.Build(); service.Settings.Save(); });
        Check("登录 Windows 或重新打开 Codex 时启动", Settings.AutoStart, v => Settings.AutoStart = v);
        Check("窗口可见时定时查询 Antigravity（每 5 分钟）", service.Settings.AntigravityAutoPoll, v => { service.Settings.AntigravityAutoPoll = v; service.Settings.Save(); service.Antigravity.Tick(); });

        var resetStatus = Ui.Text("", 11, "Muted");
        Check("自动使用即将到期的重置卡", service.Settings.AutoUseResetCredits, v =>
        {
            service.Settings.AutoUseResetCredits = v;
            service.Settings.Save();
            UpdateResetStatus();
            _ = service.RefreshAsync();
        });
        var resetRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        resetRow.Children.Add(Ui.Text("到期前", 12));
        var minutes = new TextBox
        {
            Text = service.Settings.AutoResetMinutes.ToString(), Width = 58,
            Margin = new Thickness(8, 0, 8, 0), VerticalContentAlignment = VerticalAlignment.Center
        };
        System.Windows.Automation.AutomationProperties.SetName(minutes, "自动使用提前分钟数");
        resetRow.Children.Add(minutes);
        resetRow.Children.Add(Ui.Text("分钟使用", 12));
        var apply = Ui.Btn("保存", () =>
        {
            if (!int.TryParse(minutes.Text, out var value) || value < 1 || value > 1440)
            {
                MessageBox.Show("请输入 1 到 1440 分钟。", "额度浮窗");
                return;
            }
            service.Settings.AutoResetMinutes = value;
            service.Settings.Save();
            _ = service.RefreshAsync();
        });
        apply.Margin = new Thickness(12, 0, 0, 0);
        resetRow.Children.Add(apply);
        body.Children.Add(resetRow);

        resetStatus.TextWrapping = TextWrapping.Wrap;
        resetStatus.Margin = new Thickness(0, 10, 0, 0);
        body.Children.Add(resetStatus);
        void UpdateResetStatus() => resetStatus.Text = service.AutoResetStatus;
        UpdateResetStatus();
        service.Changed += UpdateResetStatus;
        Closed += (_, _) => service.Changed -= UpdateResetStatus;
        var resetNote = Ui.Text("临期时每分钟检查，优先使用最早到期的一张。暂停自动更新时不会用卡。软件退出、休眠或断网时无法保证执行。", 11, "Muted");
        resetNote.TextWrapping = TextWrapping.Wrap;
        resetNote.Margin = new Thickness(0, 10, 0, 0);
        body.Children.Add(resetNote);

        var note = Ui.Text("外观跟随系统深浅色。\n\nCodex 可见时每 2 分钟刷新，托盘中每 10 分钟刷新；Antigravity 仅在窗口可见时定时查询，遇验证超时会自动暂停以避免拉起浏览器，并在终端使用 agy 时由 statusLine 秒级推送。", 12, "Muted");
        note.TextWrapping = TextWrapping.Wrap;
        note.Margin = new Thickness(0, 18, 0, 14);
        body.Children.Add(note);

        var agSection = new StackPanel { Margin = new Thickness(0, 4, 0, 16) };
        agSection.Children.Add(Ui.Text("Antigravity CLI (agy) 接入", 14, "Ink", true));
        agStatusText = Ui.Text("", 11, "Muted");
        agStatusText.TextWrapping = TextWrapping.Wrap;
        agStatusText.Margin = new Thickness(0, 6, 0, 10);
        agSection.Children.Add(agStatusText);

        var agButtons = new StackPanel { Orientation = Orientation.Horizontal };
        agActionBtn = Ui.Btn("接入 Antigravity CLI", ToggleOrUpdateBridge);
        agActionBtn.Margin = new Thickness(0, 0, 8, 0);
        agButtons.Children.Add(agActionBtn);

        agDisableBtn = Ui.Btn("取消接入", DisableBridge);
        agButtons.Children.Add(agDisableBtn);
        agSection.Children.Add(agButtons);
        body.Children.Add(agSection);

        var login = Ui.Btn("打开 Codex 登录入口", () => Ui.OpenUrl("codex://"));
        login.HorizontalAlignment = HorizontalAlignment.Left;
        body.Children.Add(login);
        Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        RefreshBridgeUi();

        void Check(string label, bool initial, Action<bool> change)
        {
            var c = new CheckBox { Content = label, IsChecked = initial, FontSize = 13, Margin = new Thickness(0, 12, 0, 0) };
            c.SetResourceReference(ForegroundProperty, "Ink");
            c.Click += (_, _) =>
            {
                try { change(c.IsChecked == true); }
                catch (Exception)
                {
                    c.IsChecked = !c.IsChecked;
                    MessageBox.Show("设置未能保存，请检查 Windows 权限。", "额度浮窗");
                }
            };
            body.Children.Add(c);
        }
    }

    private void RefreshBridgeUi()
    {
        var st = AntigravityBridge.Inspect(Settings.StatusLinePath, Settings.DataDirectory, Settings.AntigravityCliSettingsPathOverride);
        if (st.SettingsCorrupted)
        {
            agStatusText.Text = "检测到 ~/.gemini/antigravity-cli/settings.json 格式异常，请修复后再接入。";
            agActionBtn.Content = "重试检查";
            if (agDisableBtn != null) agDisableBtn.Visibility = Visibility.Collapsed;
            return;
        }

        if (st.Enabled)
        {
            var upstream = st.HasUpstreamCommand ? "（已自动兼容转发原有 statusLine 命令）" : "（保留 CLI 默认状态栏）";
            agStatusText.Text = (st.NeedsPathUpdate
                ? "已接入 agy CLI，但程序路径已变化，建议点击更新。"
                : "已接入 ~/.gemini/antigravity-cli/settings.json") + upstream;
            agActionBtn.Content = st.NeedsPathUpdate ? "更新接入路径" : "重新写入配置";
            if (agDisableBtn != null) agDisableBtn.Visibility = Visibility.Visible;
        }
        else
        {
            var prefix = st.CliDirectoryExists
                ? "未接入 agy CLI statusLine。"
                : "本机尚未初始化 ~/.gemini/antigravity-cli，点击接入将预先写入配置。";
            var suffix = st.HasUpstreamCommand ? "检测到已有自定义 statusLine，接入时将保留并自动转发。" : "";
            agStatusText.Text = prefix + suffix;
            agActionBtn.Content = "接入 Antigravity CLI";
            if (agDisableBtn != null) agDisableBtn.Visibility = Visibility.Collapsed;
        }
    }

    private void ToggleOrUpdateBridge()
    {
        try
        {
            var st = AntigravityBridge.Inspect(Settings.StatusLinePath, Settings.DataDirectory, Settings.AntigravityCliSettingsPathOverride);
            if (st.SettingsCorrupted)
            {
                RefreshBridgeUi();
                return;
            }
            AntigravityBridge.Enable(Settings.StatusLinePath, Settings.DataDirectory, Settings.AntigravityCliSettingsPathOverride);
            service.Antigravity.Refresh();
            RefreshBridgeUi();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            MessageBox.Show("未能写入 Antigravity CLI 配置：" + e.Message, "额度浮窗");
        }
    }

    private void DisableBridge()
    {
        try
        {
            AntigravityBridge.Disable(Settings.DataDirectory, Settings.AntigravityCliSettingsPathOverride);
            service.Antigravity.Refresh();
            RefreshBridgeUi();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            MessageBox.Show("未能恢复 Antigravity CLI 配置：" + e.Message, "额度浮窗");
        }
    }
}
