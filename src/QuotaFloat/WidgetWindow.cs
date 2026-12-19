using QuotaFloat.Core;
using System.Windows.Input;
using System.Windows.Interop;

namespace QuotaFloat;

public sealed class WidgetWindow : Window
{
    private sealed record RowRefs(TextBlock Value, TextBlock Time, Border Fill, TextBlock Warning);
    private sealed record AntigravityRowRefs(RowRefs Five, RowRefs Week, TextBlock DisabledBadge);

    private readonly MonitorService service;
    private readonly App app;
    private TextBlock status = null!, fiveValue = null!, weekValue = null!, fiveTime = null!, weekTime = null!, resetValue = null!, resetExpiry = null!;
    private TextBlock fiveWarning = null!, weekWarning = null!, resetWarning = null!;
    private Border fiveFill = null!, weekFill = null!;
    private TextBlock? codexTabText, agTabText, autoToggleText;
    private TextBlock? localFive, localWeek;
    private Border? localRow;
    private Button? codexTabBtn, agTabBtn, autoToggleBtn;
    private MenuItem? autoMenuItem;
    private readonly Dictionary<string, AntigravityRowRefs> agRows = new(StringComparer.OrdinalIgnoreCase);
    private TextBlock? agPlanValue;
    private string renderedProvider = "";
    private string renderedGroupSignature = "";
    private bool renderedMini;

    public WidgetWindow(MonitorService service, App app)
    {
        this.service = service;
        this.app = app;
        Title = "额度浮窗";
        Width = 280;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        Topmost = service.Settings.Topmost;

        Build();
        service.Changed += OnServiceChanged;
        SourceInitialized += (_, _) => RestorePosition();
        SizeChanged += (_, _) => { if (IsLoaded) ClampPosition(); };
        LocationChanged += (_, _) => { if (IsLoaded) { service.Settings.Left = Left; service.Settings.Top = Top; } };
        MouseLeftButtonDown += (_, e) => { if (e.ChangedButton == MouseButton.Left) { try { DragMove(); service.Settings.Save(); } catch (InvalidOperationException) { } } };
        MouseDoubleClick += (_, _) => app.ShowDetails(IsAntigravity ? "Antigravity" : null);
        Closing += (_, e) => { if (!app.Exiting) { e.Cancel = true; ToTray(); } };
        Closed += (_, _) => service.Changed -= OnServiceChanged;
    }

    private bool IsAntigravity => string.Equals(service.Settings.ActiveProvider, "antigravity", StringComparison.OrdinalIgnoreCase);

    private void OnServiceChanged()
    {
        if (Dispatcher.CheckAccess()) Update();
        else Dispatcher.BeginInvoke(Update);
    }

    public void Build()
    {
        agRows.Clear();
        localRow = null;
        localFive = localWeek = null;
        codexTabText = null;
        agTabText = null;
        codexTabBtn = null;
        agTabBtn = null;
        autoToggleText = null;
        autoToggleBtn = null;
        autoMenuItem = null;
        agPlanValue = null;

        renderedMini = service.Settings.Mini;
        renderedProvider = IsAntigravity ? "antigravity" : "codex";
        renderedGroupSignature = CurrentAntigravitySignature();

        if (service.Settings.Mini)
        {
            SizeToContent = SizeToContent.Manual;
            Height = 48;
            Width = 340;
        }
        else
        {
            Width = 280;
            Height = double.NaN;
            SizeToContent = SizeToContent.Height;
        }

        ToolTip = null;
        var stack = new StackPanel();
        var outer = Ui.Card(stack, 12);
        Content = outer;

        var menu = new ContextMenu();
        var switchLabel = IsAntigravity ? "切换到 Codex" : "切换到 Antigravity";
        foreach (var (title, action) in new (string, Action)[]
        {
            ("详细信息", () => app.ShowDetails(IsAntigravity ? "Antigravity" : null)),
            (switchLabel, ToggleProvider),
            ("展开／收起", ToggleMini),
            ("设置", () => app.ShowSettings()),
            ("收进托盘", ToTray),
            ("退出", () => app.ExitAsync())
        })
        {
            var item = new MenuItem { Header = title };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        autoMenuItem = new MenuItem();
        autoMenuItem.Click += (_, _) => ToggleAutoRefresh();
        menu.Items.Insert(3, autoMenuItem);
        ContextMenu = menu;

        if (service.Settings.Mini)
        {
            var row = new Grid();
            for (var i = 0; i < 3; i++) row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var five = MiniCell(out fiveValue, out fiveWarning);
            row.Children.Add(five);
            var week = MiniCell(out weekValue, out weekWarning);
            Grid.SetColumn(week, 1);
            row.Children.Add(week);
            var resets = MiniCell(out resetValue, out resetWarning);
            Grid.SetColumn(resets, 2);
            row.Children.Add(resets);

            var expand = Ui.Btn("↗", ToggleMini, "展开卡片");
            expand.Padding = new Thickness(4, 0, 4, 0);
            Grid.SetColumn(expand, 3);
            row.Children.Add(expand);
            stack.Children.Add(row);
        }
        else
        {
            var header = new DockPanel { Margin = new Thickness(0, 0, 0, 9) };
            var hide = Ui.Btn("−", ToTray, "收进系统托盘");
            hide.Padding = new Thickness(6, 0, 6, 0);
            DockPanel.SetDock(hide, Dock.Right);
            header.Children.Add(hide);

            var mini = Ui.Btn("⋯", () => ContextMenu.IsOpen = true, "更多选项");
            mini.Padding = new Thickness(6, 0, 6, 0);
            mini.Margin = new Thickness(0, 0, 4, 0);
            DockPanel.SetDock(mini, Dock.Right);
            header.Children.Add(mini);

            var tabs = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            codexTabBtn = MakeProviderTab("Codex", !IsAntigravity, () => SwitchProvider("codex"), out codexTabText);
            codexTabBtn.Margin = new Thickness(0, 0, 4, 0);
            agTabBtn = MakeProviderTab("Antigravity", IsAntigravity, () => SwitchProvider("antigravity"), out agTabText);
            tabs.Children.Add(codexTabBtn);
            tabs.Children.Add(agTabBtn);
            header.Children.Add(tabs);
            stack.Children.Add(header);

            if (!IsAntigravity)
            {
                stack.Children.Add(QuotaRow("五小时", out fiveValue, out fiveTime, out fiveFill, out fiveWarning, "Accent"));
                stack.Children.Add(QuotaRow("一周", out weekValue, out weekTime, out weekFill, out weekWarning, "Blue"));

                if (service.Settings.ShowLocalUsage)
                {
                    var row = new DockPanel();
                    row.Children.Add(Ui.Text("本机今日已用", 11));
                    var readings = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
                    localFive = Ui.Text("", 12, "Accent", true);
                    localWeek = Ui.Text("", 12, "Blue", true);
                    readings.Children.Add(localFive);
                    readings.Children.Add(localWeek);
                    row.Children.Add(readings);
                    localRow = new Border { Child = row, CornerRadius = new CornerRadius(6),
                        Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 0, 5) };
                    localRow.SetResourceReference(Border.BackgroundProperty, "Panel");
                    stack.Children.Add(localRow);
                }

                var resets = new StackPanel { Margin = new Thickness(0, 1, 0, 3) };
                var resetRow = new DockPanel();
                var resetGroup = new StackPanel { Orientation = Orientation.Horizontal };
                resetValue = Ui.Text("—", 12, "Accent", true);
                resetWarning = WarningMark();
                resetGroup.Children.Add(resetValue);
                resetGroup.Children.Add(resetWarning);
                DockPanel.SetDock(resetGroup, Dock.Right);
                resetRow.Children.Add(resetGroup);
                resetRow.Children.Add(Ui.Text("可用重置次数", 11));
                resets.Children.Add(resetRow);

                resetExpiry = Ui.Text("最近到期：—", 9, "Muted");
                resetExpiry.Margin = new Thickness(0, 3, 0, 0);
                resetExpiry.TextTrimming = TextTrimming.CharacterEllipsis;
                resets.Children.Add(resetExpiry);
                stack.Children.Add(resets);

                stack.Children.Add(BuildFooter(
                    () => { _ = service.RefreshAsync(manual: true); },
                    "手动刷新",
                    () => app.ShowDetails(),
                    "连接中…"));
            }
            else
            {
                var groups = service.Antigravity.Snapshot?.Groups;
                if (groups == null || groups.Count == 0)
                {
                    var empty = new StackPanel { Margin = new Thickness(0, 4, 0, 6) };
                    empty.Children.Add(Ui.Text("暂未获取 Antigravity 额度", 12, "Ink", true));
                    var hintText = AntigravityClient.FindExecutable() != null
                        ? "支持通过 agy -p \"/usage\" 后台自动查询；首次使用请确保已在终端运行 agy 登录 Google 账号。"
                        : "请先安装并登录 agy CLI，即可自动定时获取官方额度（即使仅在桌面端或 IDE 对话也会自动更新）。";
                    var hint = Ui.Text(hintText, 10, "Muted");
                    hint.TextWrapping = TextWrapping.Wrap;
                    hint.Margin = new Thickness(0, 5, 0, 8);
                    empty.Children.Add(hint);
                    var actionBtn = Ui.Btn("立即查询", () => { _ = service.Antigravity.RefreshAsync(manual: true); });
                    actionBtn.FontSize = 10;
                    actionBtn.Padding = new Thickness(8, 3, 8, 3);
                    actionBtn.HorizontalAlignment = HorizontalAlignment.Left;
                    empty.Children.Add(actionBtn);
                    stack.Children.Add(empty);
                }
                else
                {
                    for (var i = 0; i < groups.Count; i++)
                    {
                        var group = groups[i];
                        var groupPanel = new StackPanel { Margin = new Thickness(0, i == 0 ? 0 : 4, 0, 2) };
                        var titleRow = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
                        var disabledBadge = Ui.Text("已停用", 9, "Warning");
                        disabledBadge.Visibility = group.Disabled ? Visibility.Visible : Visibility.Collapsed;
                        DockPanel.SetDock(disabledBadge, Dock.Right);
                        titleRow.Children.Add(disabledBadge);
                        titleRow.Children.Add(Ui.Text(group.Label, 11, "Ink", true));
                        groupPanel.Children.Add(titleRow);

                        groupPanel.Children.Add(QuotaRow("五小时", out var fVal, out var fTime, out var fFill, out var fWarn, "Accent"));
                        groupPanel.Children.Add(QuotaRow("一周", out var wVal, out var wTime, out var wFill, out var wWarn, "Blue"));

                        agRows[group.Key] = new AntigravityRowRefs(
                            new RowRefs(fVal, fTime, fFill, fWarn),
                            new RowRefs(wVal, wTime, wFill, wWarn),
                            disabledBadge);
                        stack.Children.Add(groupPanel);
                    }

                    var planRow = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                    agPlanValue = Ui.Text("—", 11, "Accent", true);
                    DockPanel.SetDock(agPlanValue, Dock.Right);
                    planRow.Children.Add(agPlanValue);
                    planRow.Children.Add(Ui.Text("订阅档位", 10, "Muted"));
                    stack.Children.Add(planRow);
                }

                stack.Children.Add(BuildFooter(
                    () => { _ = service.Antigravity.RefreshAsync(manual: true); },
                    "立即查询 Antigravity 官方额度",
                    () => app.ShowDetails("Antigravity"),
                    "等待同步…"));
            }
        }

        Update();
    }

    private DockPanel BuildFooter(Action onRefresh, string refreshTooltip, Action onDetails, string initialStatus)
    {
        var footer = new DockPanel { Margin = new Thickness(0, 5, 0, 0) };
        var details = Ui.Btn("详细信息  ↗", onDetails);
        details.FontSize = 10;
        details.Padding = new Thickness(5, 2, 5, 2);
        DockPanel.SetDock(details, Dock.Right);
        footer.Children.Add(details);

        var refresh = Ui.Btn("↻", onRefresh, refreshTooltip);
        refresh.Padding = new Thickness(4, 0, 4, 0);
        refresh.Margin = new Thickness(0, 0, 3, 0);
        DockPanel.SetDock(refresh, Dock.Left);
        footer.Children.Add(refresh);

        autoToggleText = Ui.Text("自动", 9, "Accent", true);
        autoToggleBtn = new Button
        {
            Content = autoToggleText,
            Padding = new Thickness(5, 1, 5, 1),
            Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        autoToggleBtn.Click += (_, _) => ToggleAutoRefresh();
        DockPanel.SetDock(autoToggleBtn, Dock.Left);
        footer.Children.Add(autoToggleBtn);

        status = Ui.Text(initialStatus, 9, "Muted");
        status.TextTrimming = TextTrimming.CharacterEllipsis;
        footer.Children.Add(status);
        return footer;
    }

    private void ToggleAutoRefresh() => service.SetAutoRefresh(!service.Settings.AutoRefresh);

    private Button MakeProviderTab(string label, bool active, Action onClick, out TextBlock textBlock)
    {
        var tb = Ui.Text(label, 11, active ? "Ink" : "Muted", active);
        textBlock = tb;
        var btn = new Button
        {
            Content = tb,
            Padding = new Thickness(7, 2, 7, 2),
            ToolTip = $"切换到 {label}"
        };
        btn.SetResourceReference(Control.BackgroundProperty, active ? "Panel" : "Surface");
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private string CurrentAntigravitySignature()
    {
        var groups = service.Antigravity.Snapshot?.Groups;
        return groups == null || groups.Count == 0
            ? ""
            : string.Join(",", groups.Select(g => g.Key));
    }

    private void SwitchProvider(string provider)
    {
        if (string.Equals(service.Settings.ActiveProvider, provider, StringComparison.OrdinalIgnoreCase)) return;
        service.Settings.ActiveProvider = provider;
        Build();
        ClampPosition();
        service.Settings.Save();
    }

    private void ToggleProvider() => SwitchProvider(IsAntigravity ? "codex" : "antigravity");

    private static TextBlock WarningMark() => new TextBlock
    {
        Text = "⚠",
        FontSize = 12,
        FontFamily = new FontFamily("Segoe UI Symbol"),
        Margin = new Thickness(4, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center,
        Visibility = Visibility.Collapsed
    };

    private static StackPanel MiniCell(out TextBlock value, out TextBlock warning)
    {
        var cell = new StackPanel { Orientation = Orientation.Horizontal };
        value = Ui.Text("—", 11, "Ink", true);
        warning = WarningMark();
        cell.Children.Add(value);
        cell.Children.Add(warning);
        return cell;
    }

    private static StackPanel QuotaRow(string label, out TextBlock value, out TextBlock time, out Border fill, out TextBlock warning, string color)
    {
        var s = new StackPanel { Margin = new Thickness(0, 0, 0, 7) };
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        time = Ui.Text("等待连接", 9, "Muted");
        DockPanel.SetDock(time, Dock.Right);
        row.Children.Add(time);
        var name = Ui.Text(label, 11);
        name.Width = 45;
        row.Children.Add(name);
        value = Ui.Text("—", 12, color, true);
        row.Children.Add(value);
        warning = WarningMark();
        row.Children.Add(warning);
        s.Children.Add(row);
        fill = new Border { Height = 3, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
        fill.SetResourceReference(Border.BackgroundProperty, color);
        var track = new Border { Height = 3, CornerRadius = new CornerRadius(2), Child = fill };
        track.SetResourceReference(Border.BackgroundProperty, "Track");
        s.Children.Add(track);
        return s;
    }

    public void Update()
    {
        var currentProvider = IsAntigravity ? "antigravity" : "codex";
        if (renderedMini != service.Settings.Mini ||
            renderedProvider != currentProvider ||
            (IsAntigravity && renderedGroupSignature != CurrentAntigravitySignature()))
        {
            Build();
            return;
        }

        UpdateTabBadges();
        UpdateAutoRefreshControls();
        if (IsAntigravity) UpdateAntigravity(service.Antigravity.Snapshot);
        else UpdateSnapshot(service.Snapshot, service.TodayUsage);
    }

    private void UpdateAutoRefreshControls()
    {
        var enabled = service.Settings.AutoRefresh;
        if (autoToggleText != null)
        {
            autoToggleText.Text = enabled ? "自动" : "暂停";
            autoToggleText.SetResourceReference(TextBlock.ForegroundProperty, enabled ? "Accent" : "Warning");
        }
        if (autoToggleBtn != null)
        {
            autoToggleBtn.ToolTip = enabled
                ? "自动更新已开启（点击暂停后台定时更新）"
                : "自动更新已暂停（点击恢复，或点 ↻ 手动刷新）";
        }
        if (autoMenuItem != null)
        {
            autoMenuItem.Header = enabled ? "暂停自动更新" : "开启自动更新";
        }
    }

    internal void PreviewSnapshot(QuotaSnapshot snapshot)
    {
        if (IsAntigravity)
        {
            service.Settings.ActiveProvider = "codex";
            Build();
        }
        UpdateSnapshot(snapshot, new LocalUsage(DateOnly.FromDateTime(DateTime.Today), 12345678, 53, 12, false));
    }

    private void UpdateTabBadges()
    {
        var now = DateTimeOffset.UtcNow;
        if (codexTabText != null)
        {
            var codexWarn = service.CodexHasWarning(now);
            codexTabText.Text = (!IsAntigravity ? "●  Codex" : "Codex") + (IsAntigravity && codexWarn ? " ⚠" : "");
        }
        if (agTabText != null)
        {
            var agWarn = service.Antigravity.HasWarning(now);
            agTabText.Text = (IsAntigravity ? "●  Antigravity" : "Antigravity") + (!IsAntigravity && agWarn ? " ⚠" : "");
        }
    }

    private void UpdateSnapshot(QuotaSnapshot? q, LocalUsage? usage)
    {
        var now = DateTimeOffset.UtcNow;
        var fiveLow = QuotaAlerts.IsLow(q?.FiveHour, now);
        var weekLow = QuotaAlerts.IsLow(q?.Week, now);
        var expiring = QuotaAlerts.IsResetExpiring(q?.Resets, now);
        var cache = service.Verified ? "" : "\n依据缓存数据；刷新后确认当前状态。";

        SetWarning(fiveWarning, fiveLow, $"五小时剩余 {Percent(q?.FiveHour)}，低于或等于 {QuotaAlerts.LowRemainingPercent}%" + cache);
        SetWarning(weekWarning, weekLow, $"每周剩余 {Percent(q?.Week)}，低于或等于 {QuotaAlerts.LowRemainingPercent}%" + cache);
        SetWarning(resetWarning, expiring, $"重置将在 {QuotaAlerts.ResetExpiryDays} 天内到期\n" + Ui.NearestResetExpiry(q?.Resets, "yyyy-MM-dd HH:mm") + (q?.Resets is { DetailsComplete: false } ? "\n服务只返回部分明细。" : "") + cache);
        resetValue.SetResourceReference(TextBlock.ForegroundProperty, expiring ? "Warning" : "Accent");

        if (usage?.Day != DateOnly.FromDateTime(now.LocalDateTime)) usage = null;
        var fiveEstimate = q?.FiveHour?.Reset > now.ToUnixTimeSeconds() && usage?.FiveHour is double five
            ? $"五小时 ≈{five:0.#}%" : null;
        var weekEstimate = q?.Week?.Reset > now.ToUnixTimeSeconds() && usage?.Week is double week
            ? $"每周 ≈{week:0.#}%" : null;
        var both = fiveEstimate != null && weekEstimate != null;
        var percent = both ? $"{fiveEstimate}  {weekEstimate}" : fiveEstimate ?? weekEstimate ?? "额度待估";
        var localTip = $"本机今日已用 · {percent}\n" +
            (usage?.Tokens is long count ? $"本机全部账号共 {count:N0} Token（含缓存输入）" : "暂无本机请求记录") +
            "\n从本地零点起，只估算当前周期内相隔不超过 2 分钟的\n本机请求之间，账号已用比例的增量。" +
            (usage?.Adjusted == true ? "\n已按同模型和相近缓存命中率的历史用量调低异常增量。" :
                usage?.Calibrated == true ? "\n已用同模型和相近缓存命中率的历史用量核对增量。" :
                "\n同类样本不足，暂按账号额度变化估算。") +
            "\n多台设备同时使用可能高估，首笔及长间隔可能漏计。" +
            (usage?.Partial == true ? "\n部分文件无法读取。" : "") +
            (service.Verified ? "" : cache);
        if (localRow != null)
        {
            localFive!.Text = fiveEstimate ?? "";
            localWeek!.Text = weekEstimate ?? (fiveEstimate == null ? percent : "");
            localWeek.Margin = new Thickness(both ? 12 : 0, 0, 0, 0);
            localWeek.SetResourceReference(TextBlock.ForegroundProperty, weekEstimate == null ? "Muted" : "Blue");
            localRow.ToolTip = localTip;
        }

        if (service.Settings.Mini)
        {
            fiveValue.Text = "5h  " + Percent(q?.FiveHour);
            weekValue.Text = "7d  " + Percent(q?.Week);
            resetValue.Text = "重置 " + Ui.ResetCount(q?.Resets);
            fiveValue.SetResourceReference(TextBlock.ForegroundProperty, fiveLow ? "Warning" : "Ink");
            weekValue.SetResourceReference(TextBlock.ForegroundProperty, weekLow ? "Warning" : "Ink");
            ToolTip = (service.Settings.AutoRefresh ? "" : "自动更新已暂停\n") + service.Status + "\n五小时：" + FullTime(q?.FiveHour) + "\n一周：" + FullTime(q?.Week) + "\n可用重置次数：" + Ui.ResetCount(q?.Resets) + "\n" + Ui.NearestResetExpiry(q?.Resets, "yyyy-MM-dd HH:mm")
                + (service.Settings.ShowLocalUsage ? "\n\n" + localTip : "");
            return;
        }

        UpdateRow(q?.FiveHour, fiveValue, fiveTime, fiveFill, fiveLow ? "Warning" : "Accent");
        UpdateRow(q?.Week, weekValue, weekTime, weekFill, weekLow ? "Warning" : "Blue");
        resetValue.Text = Ui.ResetCount(q?.Resets);
        resetExpiry.Text = Ui.NearestResetExpiry(q?.Resets);
        resetExpiry.ToolTip = Ui.NearestResetExpiry(q?.Resets, "yyyy-MM-dd HH:mm") + (q?.Resets is { DetailsComplete: false, NearestExpiryAt: not null } ? "\n服务只返回部分明细，实际最早到期时间和次数可能不同。" : "");
        resetExpiry.SetResourceReference(TextBlock.ForegroundProperty, expiring ? "Warning" : "Muted");
        status.Text = service.Status;
        status.ToolTip = service.Status + "\n" + (q == null ? "" : $"数据时间：{q.CapturedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}\n") + "ChatGPT Work 与 Codex 共享额度\n" + service.AutoResetStatus;
    }

    private void UpdateAntigravity(AntigravitySnapshot? ag)
    {
        var now = DateTimeOffset.UtcNow;
        var primary = ag?.Groups.FirstOrDefault();

        if (service.Settings.Mini)
        {
            var fiveLow = ag?.Groups.Any(g => QuotaAlerts.IsLow(g.FiveHour, now)) == true;
            var weekLow = ag?.Groups.Any(g => QuotaAlerts.IsLow(g.Week, now)) == true;
            var lowestFive = ag?.Groups.Where(g => g.FiveHour != null).MinBy(g => g.FiveHour!.Remaining)?.FiveHour;
            var lowestWeek = ag?.Groups.Where(g => g.Week != null).MinBy(g => g.Week!.Remaining)?.Week;

            fiveValue.Text = "5h  " + Percent(lowestFive);
            weekValue.Text = "7d  " + Percent(lowestWeek);
            resetValue.Text = ag == null ? "AGY 未同步" : $"AGY · {ag.Groups.Count}类";
            fiveValue.SetResourceReference(TextBlock.ForegroundProperty, fiveLow ? "Warning" : "Ink");
            weekValue.SetResourceReference(TextBlock.ForegroundProperty, weekLow ? "Warning" : "Ink");
            resetValue.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            SetWarning(fiveWarning, fiveLow, "Antigravity 有类型五小时剩余额度 ≤ 20%");
            SetWarning(weekWarning, weekLow, "Antigravity 有类型每周剩余额度 ≤ 20%");
            SetWarning(resetWarning, false, "");

            if (ag == null || ag.Groups.Count == 0)
            {
                ToolTip = service.Antigravity.Status;
            }
            else
            {
                var lines = new List<string> { $"{service.Antigravity.Status}（订阅：{ag.Plan}）" };
                foreach (var g in ag.Groups)
                {
                    lines.Add($"[{g.Label}] 5h {Percent(g.FiveHour)} ({FullTime(g.FiveHour)}) | 7d {Percent(g.Week)} ({FullTime(g.Week)})");
                }
                ToolTip = string.Join("\n", lines);
            }
            return;
        }

        if (ag != null)
        {
            foreach (var g in ag.Groups)
            {
                if (!agRows.TryGetValue(g.Key, out var row)) continue;
                var fiveLow = QuotaAlerts.IsLow(g.FiveHour, now);
                var weekLow = QuotaAlerts.IsLow(g.Week, now);

                UpdateRow(g.FiveHour, row.Five.Value, row.Five.Time, row.Five.Fill, fiveLow ? "Warning" : "Accent");
                UpdateRow(g.Week, row.Week.Value, row.Week.Time, row.Week.Fill, weekLow ? "Warning" : "Blue");
                SetWarning(row.Five.Warning, fiveLow, $"{g.Label} 五小时剩余 {Percent(g.FiveHour)}，低于或等于 {QuotaAlerts.LowRemainingPercent}%");
                SetWarning(row.Week.Warning, weekLow, $"{g.Label} 每周剩余 {Percent(g.Week)}，低于或等于 {QuotaAlerts.LowRemainingPercent}%");
                row.DisabledBadge.Visibility = g.Disabled ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        if (agPlanValue != null) agPlanValue.Text = ag?.Plan ?? "—";
        status.Text = service.Antigravity.Status;
        status.ToolTip = service.Antigravity.Status + "\n" + (ag == null ? "" : $"同步时间：{ag.CapturedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}\n") + "数据来源：agy -p \"/usage\" 与 statusLine 官方输出";
    }

    private static void SetWarning(TextBlock mark, bool visible, string tooltip)
    {
        mark.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        mark.SetResourceReference(TextBlock.ForegroundProperty, "Warning");
        mark.ToolTip = tooltip;
        System.Windows.Automation.AutomationProperties.SetName(mark, tooltip);
    }

    private static string Percent(QuotaWindow? w) => w == null ? "—" : $"{w.Remaining:0.#}%";

    private static string FullTime(QuotaWindow? w) => w == null ? "暂无数据" : DateTimeOffset.FromUnixTimeSeconds(w.Reset).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

    private static void UpdateRow(QuotaWindow? window, TextBlock value, TextBlock time, Border fill, string color)
    {
        value.Text = Percent(window);
        time.Text = window == null ? "暂无数据" : Ui.Countdown(window.Reset);
        time.ToolTip = "刷新时间：" + FullTime(window);
        fill.Width = window == null ? 0 : 254 * window.Remaining / 100;
        value.ToolTip = "剩余额度";
        value.SetResourceReference(TextBlock.ForegroundProperty, color);
        fill.SetResourceReference(Border.BackgroundProperty, color);
    }

    public void ToggleMini() { service.Settings.Mini = !service.Settings.Mini; Build(); ClampPosition(); service.Settings.Save(); }
    public void ToTray() { service.Visible = app.DetailsVisible; Hide(); service.Settings.Save(); }
    public void Restore() { if (app.Exiting) return; Show(); service.Visible = true; ClampPosition(); Activate(); if (!service.Busy) _ = service.RefreshAsync(); if (!service.Antigravity.Busy) _ = service.Antigravity.RefreshAsync(manual: false); }

    private void RestorePosition()
    {
        Left = service.Settings.Left ?? SystemParameters.WorkArea.Right - Width - 24;
        Top = service.Settings.Top ?? SystemParameters.WorkArea.Top + 32;
        ClampPosition();
    }

    public void ClampPosition()
    {
        if (!double.IsFinite(Left) || !double.IsFinite(Top)) { Left = 20; Top = 20; }
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var screen = System.Windows.Forms.Screen.FromHandle(hwnd);
        var dpi = VisualTreeHelper.GetDpi(this);
        var r = screen.WorkingArea;
        var currentHeight = ActualHeight > 0 ? ActualHeight : (double.IsFinite(Height) ? Height : 187);
        Left = Math.Clamp(Left, r.Left / dpi.DpiScaleX, Math.Max(r.Left / dpi.DpiScaleX, r.Right / dpi.DpiScaleX - Width));
        Top = Math.Clamp(Top, r.Top / dpi.DpiScaleY, Math.Max(r.Top / dpi.DpiScaleY, r.Bottom / dpi.DpiScaleY - currentHeight));
    }
}
