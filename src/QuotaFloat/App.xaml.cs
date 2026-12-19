using System.Diagnostics;
using System.Text.Json;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace QuotaFloat;
public partial class App : Application
{
    public WidgetWindow Widget {get;private set;}=null!;
    public bool Exiting {get;private set;}
    private MonitorService service=null!;
    private DetailsWindow? details;
    private SettingsWindow? settingsWindow;
    private System.Windows.Forms.NotifyIcon? tray;
    private Mutex? mutex;
    private EventWaitHandle? showEvent;
    private RegisteredWaitHandle? showRegistration;
    private bool ownsMutex;
    private bool errorDialogVisible;
    private DateTimeOffset lastErrorDialog=DateTimeOffset.MinValue;
    public bool DetailsVisible=>details?.IsVisible==true;
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Static, small native views need no GPU device or its resident driver allocations.
        System.Windows.Media.RenderOptions.ProcessRenderMode=System.Windows.Interop.RenderMode.SoftwareOnly;
        var verifyUi=e.Args.Length==2 && e.Args[0]=="--verify-ui";
        var verify=verifyUi || e.Args.Length==2 && e.Args[0]=="--verify";
        try
        {
            if(verify)
            {
                Settings.DataDirectory=Path.Combine(Path.GetFullPath(e.Args[1]),"data");
                Settings.AntigravityCliSettingsPathOverride=Path.Combine(Settings.DataDirectory,"antigravity-cli-settings.json");
            }
            mutex=new Mutex(true,verify?"Local\\QuotaFloat.Verification":"Local\\QuotaFloat.Main",out ownsMutex);
            if(!ownsMutex){try{using var signal=EventWaitHandle.OpenExisting("Local\\QuotaFloat.Show");signal.Set();}catch(WaitHandleCannotBeOpenedException){}Shutdown();return;}
            if(!verify){showEvent=new EventWaitHandle(false,EventResetMode.AutoReset,"Local\\QuotaFloat.Show");showRegistration=ThreadPool.RegisterWaitForSingleObject(showEvent,(_,_)=>Dispatcher.BeginInvoke(()=>{if(!Exiting && Widget!=null)Widget.Restore();}),null,Timeout.Infinite,false);}
            Ui.ApplyTheme();
            var settings=Settings.Load();
            if(verify)settings.AutoUseResetCredits=false;
            service=new MonitorService(settings,null,verify?()=>new OfflineAntigravitySession():null);
            Widget=new WidgetWindow(service,this);MainWindow=Widget;Widget.Show();CreateTray();
            SystemEvents.UserPreferenceChanged+=ThemeChanged;SystemEvents.PowerModeChanged+=PowerChanged;SystemEvents.DisplaySettingsChanged+=DisplayChanged;
            DispatcherUnhandledException+=(_,args)=>
            {
                Diagnostics.Record(args.Exception,"ui.dispatcher");args.Handled=true;
                if(verify){File.WriteAllText(Path.Combine(e.Args[1],"failure.txt"),args.Exception.GetType().FullName);return;}
                if(Exiting)return;
                if(errorDialogVisible || DateTimeOffset.UtcNow-lastErrorDialog<TimeSpan.FromMinutes(5))return;
                errorDialogVisible=true;lastErrorDialog=DateTimeOffset.UtcNow;
                try{MessageBox.Show("这次操作未能完成。可重试或重新打开额度浮窗。\n\n错误类型："+args.Exception.GetType().Name+"\n诊断已保存到："+Diagnostics.FilePath,"额度浮窗");}
                finally{errorDialogVisible=false;}
            };
            if(verify){await VerifyAsync(Path.GetFullPath(e.Args[1]),!verifyUi);await ExitCoreAsync();}
            else
            {
                service.Start();
                if(Settings.AutoStart)
                {
                    try { QuotaFloat.Startup.StartupRegistration.StartMonitor(Path.Combine(AppContext.BaseDirectory,"QuotaFloat.Launcher.exe")); }
                    catch(Exception error) when(error is System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
                    { MessageBox.Show("启动联动未能注册，请在设置中重新启用启动开关。","额度浮窗"); }
                }
            }
        }
        catch(Exception ex)
        {
            if(verify){Directory.CreateDirectory(e.Args[1]);File.WriteAllText(Path.Combine(e.Args[1],"failure.txt"),ex.ToString());}
            else MessageBox.Show("额度浮窗启动失败："+ex.Message,"额度浮窗");
            await ExitCoreAsync();
        }
    }
    private void CreateTray()
    {
        using var iconStream=GetResourceStream(new Uri("pack://application:,,,/app.ico")).Stream;
        tray=new System.Windows.Forms.NotifyIcon{Icon=new System.Drawing.Icon(iconStream),Text="额度浮窗 · Codex / Antigravity",Visible=true};
        tray.DoubleClick+=(_,_)=>Widget.Restore();var menu=new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("显示悬浮窗",null,(_,_)=>Widget.Restore());menu.Items.Add("详细信息",null,(_,_)=>ShowDetails(service.Settings.ActiveProvider=="antigravity"?"Antigravity":null));menu.Items.Add("立即刷新",null,(_,_)=>{_ = service.RefreshAllAsync(manual:true);});
        var autoItem=new System.Windows.Forms.ToolStripMenuItem("暂停自动更新",null,(_,_)=>service.SetAutoRefresh(!service.Settings.AutoRefresh));
        menu.Opening+=(_,_)=>{autoItem.Text=service.Settings.AutoRefresh?"暂停自动更新":"开启自动更新";};
        menu.Items.Add(autoItem);menu.Items.Add("设置",null,(_,_)=>ShowSettings());menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());menu.Items.Add("退出",null,(_,_)=>ExitAsync());tray.ContextMenuStrip=menu;
    }
    public void ShowDetails(string? initialTab=null)
    {if(Exiting)return;if(details==null){details=new DetailsWindow(service,this,initialTab);details.Closed+=(_,_)=>{details=null;service.Visible=Widget.IsVisible;};details.Show();}else{if(initialTab!=null)details.SelectTab(initialTab);details.WindowState=WindowState.Normal;details.Activate();}service.Visible=true;_ = service.RefreshAllAsync(true);}
    public void ShowSettings()
    {if(Exiting)return;if(settingsWindow==null){settingsWindow=new SettingsWindow(this,service);settingsWindow.Closed+=(_,_)=>settingsWindow=null;settingsWindow.Show();}else settingsWindow.Activate();}
    private void ThemeChanged(object sender,UserPreferenceChangedEventArgs e)=>Dispatcher.BeginInvoke(()=>{if(Exiting)return;Ui.ApplyTheme();Widget.Build();details?.Render();});
    private void DisplayChanged(object? sender,EventArgs e)=>Dispatcher.BeginInvoke(()=>{if(!Exiting)Widget.ClampPosition();});
    private void PowerChanged(object sender,PowerModeChangedEventArgs e)=>Dispatcher.BeginInvoke(()=>{if(Exiting)return;if(e.Mode==PowerModes.Suspend)service.Suspended=true;else if(e.Mode==PowerModes.Resume){service.Suspended=false;_ = service.RefreshAllAsync();}});
    public async void ExitAsync()=>await ExitCoreAsync();
    private async Task ExitCoreAsync()
    {
        if(Exiting)return;Exiting=true;
        SystemEvents.UserPreferenceChanged-=ThemeChanged;SystemEvents.PowerModeChanged-=PowerChanged;SystemEvents.DisplaySettingsChanged-=DisplayChanged;
        showRegistration?.Unregister(null);
        if(service!=null)
        {
            try{service.Settings.Save();}
            catch(Exception error) when(error is IOException or UnauthorizedAccessException){Diagnostics.Record(error,"exit.settings");}
            try{await service.DisposeAsync();}
            catch(Exception error) when(error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or Microsoft.Data.Sqlite.SqliteException){Diagnostics.Record(error,"exit.refresh");}
        }
        var icon=tray?.Icon;tray?.Dispose();icon?.Dispose();details?.Close();settingsWindow?.Close();Widget?.Close();showRegistration?.Unregister(null);showEvent?.Dispose();if(ownsMutex)mutex?.ReleaseMutex();mutex?.Dispose();Shutdown();
    }
    private async Task VerifyAsync(string directory,bool measure=true)
    {
        Directory.CreateDirectory(directory);var measurements=new List<object>();
        await service.RefreshAsync(true);
        Ui.ApplyTheme(false);Widget.Build();await Task.Delay(400);Capture(Widget,Path.Combine(directory,"widget-light.png"));
        Ui.ApplyTheme(true);Widget.Build();await Task.Delay(400);Capture(Widget,Path.Combine(directory,"widget-dark.png"));
        if(measure)measurements.Add(await MeasureAsync("widget"));
        Widget.ToggleMini();await Task.Delay(200);Capture(Widget,Path.Combine(directory,"widget-mini.png"));Widget.ToggleMini();
        // Simulated previews exercise warning layouts without changing saved account data.
        var previewNow=DateTimeOffset.UtcNow;
        var preview=new QuotaFloat.Core.QuotaSnapshot("preview","preview",previewNow,new(85,300,previewNow.AddHours(2).ToUnixTimeSeconds()),new(92,10080,previewNow.AddDays(6).ToUnixTimeSeconds()),new(3,2,previewNow.AddDays(2).ToUnixTimeSeconds(),true));
        Ui.ApplyTheme(false);Widget.Build();Widget.PreviewSnapshot(preview);await Task.Delay(200);Capture(Widget,Path.Combine(directory,"widget-alerts-light.png"));
        Ui.ApplyTheme(true);Widget.Build();Widget.PreviewSnapshot(preview);await Task.Delay(200);Capture(Widget,Path.Combine(directory,"widget-alerts-dark.png"));
        Widget.ToggleMini();Widget.PreviewSnapshot(preview);await Task.Delay(200);Capture(Widget,Path.Combine(directory,"widget-mini-alerts-dark.png"));
        Ui.ApplyTheme(false);Widget.Build();Widget.PreviewSnapshot(preview);await Task.Delay(200);Capture(Widget,Path.Combine(directory,"widget-mini-alerts-light.png"));
        Widget.PreviewSnapshot(preview with{FiveHour=new(0,300,previewNow.AddHours(2).ToUnixTimeSeconds()),Week=new(0,10080,previewNow.AddDays(6).ToUnixTimeSeconds()),Resets=new(12,null,null,false)});await Task.Delay(200);Capture(Widget,Path.Combine(directory,"widget-mini-full.png"));
        Widget.ToggleMini();Ui.ApplyTheme(true);Widget.Build();
        service.Settings.ActiveProvider="antigravity";Widget.Build();await Task.Delay(250);Capture(Widget,Path.Combine(directory,"widget-antigravity-dark.png"));
        service.Settings.ActiveProvider="codex";Widget.Build();
        details=new DetailsWindow(service,this);details.Show();await Task.Delay(400);Capture(details,Path.Combine(directory,"details-dark.png"));
        Ui.ApplyTheme(false);details.Render();await Task.Delay(400);Capture(details,Path.Combine(directory,"details-light.png"));
        details.ScrollToBottom();await Task.Delay(250);Capture(details,Path.Combine(directory,"details-official-history.png"));
        if(measure)measurements.Add(await MeasureAsync("details"));
        details.SetTabForVerification("普通聊天");await Task.Delay(200);Capture(details,Path.Combine(directory,"chatgpt-unavailable.png"));
        details.SetTabForVerification("Antigravity");await Task.Delay(200);Capture(details,Path.Combine(directory,"details-antigravity.png"));details.Close();details=null;
        ShowSettings();await Task.Delay(200);Capture(settingsWindow!,Path.Combine(directory,"settings.png"));settingsWindow!.Close();
        Widget.ToTray();Widget.Restore();await service.RefreshAsync();await Task.Delay(200);
        Widget.ToTray();if(measure)measurements.Add(await MeasureAsync("tray"));
        var data=service.Store.ReadDashboard(service.Account,30);
        var childExited=service.DataProcessIds.All(id=>{try{using var p=Process.GetProcessById(id);return p.HasExited;}catch(ArgumentException){return true;}});
        var report=new { verifiedAt=DateTimeOffset.Now, officialOnly=!service.Settings.ShowLocalUsage, localRecordsFound=service.TodayUsage?.Tokens != null, localEstimateAvailable=service.TodayUsage?.FiveHour != null || service.TodayUsage?.Week != null, liveQuotaConnected=service.Verified, fiveHourRemaining=service.Snapshot?.FiveHour?.Remaining, weeklyRemaining=service.Snapshot?.Week?.Remaining, availableResets=service.Snapshot?.Resets?.AvailableCount, alertPreviewIsSimulated=true, historyStatus=service.HistoryStatus, officialDays=data.OfficialDays.Count, dataProcessesExited=childExited, sampledRefreshPeakMB=service.PeakRefreshWorkingSetMB, measurements, notes=new[]{"账号额度与历史来自官方接口。本机统计单独读取用量记录，不向模型发起推理请求。","UI 截图覆盖浅色、深色、迷你条、详情及普通聊天无数据状态。","文件名包含 alerts 的截图及 widget-mini-full.png 使用模拟数据检查提醒和迷你布局，未写入账号数据库。","多显示器、实际锁屏/休眠、登录过期与关闭主 Codex 窗口需人工实机复核。","额度接入进程按查询创建并关闭；空闲状态仅保留本工具。"} };
        File.WriteAllText(Path.Combine(directory,"verification.json"),JsonSerializer.Serialize(report,new JsonSerializerOptions{WriteIndented=true}));
    }
    private static async Task<object> MeasureAsync(string state)
    {
        using var p=Process.GetCurrentProcess();GC.Collect();GC.WaitForPendingFinalizers();await Task.Delay(1500);p.Refresh();var start=p.TotalProcessorTime;var clock=Stopwatch.StartNew();await Task.Delay(12000);p.Refresh();
        return new{state,seconds=clock.Elapsed.TotalSeconds,logicalProcessors=Environment.ProcessorCount,cpuPercent=(p.TotalProcessorTime-start).TotalMilliseconds/clock.Elapsed.TotalMilliseconds/Environment.ProcessorCount*100,workingSetMB=p.WorkingSet64/1048576d,privateMB=p.PrivateMemorySize64/1048576d};
    }
    private static void Capture(FrameworkElement element,string path)
    {
        element.UpdateLayout();var dpi=VisualTreeHelper.GetDpi(element);var bmp=new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth*dpi.DpiScaleX),(int)Math.Ceiling(element.ActualHeight*dpi.DpiScaleY),96*dpi.DpiScaleX,96*dpi.DpiScaleY,PixelFormats.Pbgra32);bmp.Render(element);var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bmp));using var file=File.Create(path);encoder.Save(file);
    }
    private sealed class OfflineAntigravitySession : QuotaFloat.Core.IAntigravitySession
    {
        public Task<JsonElement> ReadUsageAsync(CancellationToken ct=default)=>Task.FromException<JsonElement>(new QuotaFloat.Core.AntigravityNotInstalledException());
    }
}
