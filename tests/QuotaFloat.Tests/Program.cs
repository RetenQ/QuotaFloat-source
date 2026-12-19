using QuotaFloat.Core;
using Microsoft.Data.Sqlite;
using System.Text.Json;

var passed=0;
void Check(bool condition,string name){if(!condition)throw new Exception("FAIL "+name);Console.WriteLine("PASS "+name);passed++;}
var reopen=new QuotaFloat.Startup.ReopenTracker();
var original=new QuotaFloat.Startup.DesktopWindow(10,100,50);
var time=DateTimeOffset.UtcNow;
Check(reopen.Observe([original],time) && !reopen.Observe([original],time),"visible Codex session starts once");
Check(!reopen.Observe([original with{Handle=51}],time),"recreated HWND does not reopen dismissed widget");
Check(!reopen.Observe([original,new(20,200,60)],time),"additional process window does not reopen dismissed widget");
Check(!reopen.Observe([original],time),"closing auxiliary window does not reopen dismissed widget");
Check(!reopen.Observe([],time) && !reopen.Observe([original],time.AddSeconds(2)),"brief empty observation does not restore widget");
Check(!reopen.Observe([],time.AddSeconds(4)) && reopen.Observe([original],time.AddSeconds(10)),"sustained close and reopen restores widget");
Check(reopen.Observe([new(11,200,51)],time.AddSeconds(11)),"rapid process replacement is detected without empty polling interval");
Check(reopen.Observe([new(11,300,51)],time.AddSeconds(12)),"process id reuse starts a new session");
Check(!reopen.Observe([],time.AddSeconds(13)) && !reopen.Observe([],time.AddSeconds(20)),"no desktop windows never launches widget");
var stateDir=Path.Combine(Path.GetTempPath(),"QuotaFloatStartupTests-"+Guid.NewGuid().ToString("N"));
var statePath=Path.Combine(stateDir,"state.json");
var stateStore=new QuotaFloat.Startup.MonitorStateStore(statePath,"login-1");
var restored=stateStore.Restore([original],time,out var firstLogon);
Check(firstLogon && !restored.Observe([original],time),"first login requests startup and establishes baseline");
stateStore.Save(restored);
stateStore=new(statePath,"login-1");
restored=stateStore.Restore([original],time,out firstLogon);
Check(!firstLogon && !restored.Observe([original],time),"monitor recovery preserves dismissed widget");
restored.Observe([],time);stateStore.Save(restored);
restored=new QuotaFloat.Startup.MonitorStateStore(statePath,"login-1").Restore([original],time.AddSeconds(8),out firstLogon);
Check(!firstLogon && restored.Observe([original],time.AddSeconds(8)),"close observation survives monitor recovery");
restored=new QuotaFloat.Startup.MonitorStateStore(statePath,"login-2").Restore([original],time,out firstLogon);
Check(firstLogon,"new Windows login still requests startup");
File.WriteAllText(statePath,"invalid");
restored=stateStore.Restore([original],time,out firstLogon);
Check(!firstLogon && !restored.Observe([original],time),"corrupt state does not unexpectedly show widget");
Check(QuotaFloat.Startup.MonitorStateStore.CurrentLogonId()==QuotaFloat.Startup.MonitorStateStore.CurrentLogonId(),"Windows logon identity is stable");
JsonElement J(string text)=>JsonDocument.Parse(text).RootElement.Clone();
var s=QuotaSnapshot.Parse("account","plus",J("""{"rateLimits":{"primary":{"usedPercent":99,"windowDurationMins":300,"resetsAt":2000000000}},"rateLimitsByLimitId":{"codex":{"primary":{"usedPercent":20,"windowDurationMins":10080,"resetsAt":2000000000},"secondary":{"usedPercent":35,"windowDurationMins":300,"resetsAt":1900000000}},"reserve":{"primary":{"usedPercent":90,"windowDurationMins":300,"resetsAt":1900000000}}}}"""));
Check(s.FiveHour?.Remaining==65 && s.Week?.Remaining==80,"official bucket and duration mapping");
Check(QuotaSnapshot.Parse("a","p",J("{}")).FiveHour==null,"missing quota is unknown");
Check(QuotaWindow.Parse(J("""{"usedPercent":120,"windowDurationMins":300,"resetsAt":1}"""))?.Remaining==0,"remaining clamped");
Check(QuotaWindow.Parse(J("""{"usedPercent":0,"windowDurationMins":300}"""))==null,"missing reset is unknown");
var credits=QuotaSnapshot.Parse("a","p",J("""{"rateLimitResetCredits":{"availableCount":3,"credits":[{"status":"available","expiresAt":2000000000},{"status":"available","expiresAt":2000000000},{"status":"available","expiresAt":2100000000}]}}""")).Resets;
Check(credits is {AvailableCount:3,NearestExpiryCount:2,NearestExpiryAt:2000000000,DetailsComplete:true},"nearest expiring reset credits are counted");
Check(QuotaSnapshot.Parse("a","p",J("""{"rateLimitResetCredits":{"availableCount":3,"credits":null}}""")).Resets is {AvailableCount:3,NearestExpiryCount:null},"count only does not invent expiry details");
Check(QuotaSnapshot.Parse("a","p",J("""{"rateLimitResetCredits":{"availableCount":3,"credits":[{"status":"available","expiresAt":2000000000}]}}""")).Resets is {NearestExpiryCount:1,DetailsComplete:false},"capped reset details are marked incomplete");
Check(QuotaSnapshot.Parse("a","p",J("""{"rateLimitResetCredits":{"availableCount":0,"credits":[]}}""")).Resets is {AvailableCount:0,NearestExpiryCount:0,NearestExpiryAt:null},"zero resets are distinct from unavailable data");
Check(QuotaSnapshot.Parse("a","p",J("{} ")).Resets==null,"missing reset credits are unknown");
var alertNow=DateTimeOffset.FromUnixTimeSeconds(1800000000);
var expiryBoundary=alertNow.AddDays(3).ToUnixTimeSeconds();
Check(QuotaAlerts.IsResetExpiring(new(2,1,expiryBoundary,true),alertNow),"reset expiry warning includes exactly three days");
Check(!QuotaAlerts.IsResetExpiring(new(2,1,expiryBoundary+1,true),alertNow),"reset expiry warning stays off before three-day window");
Check(!QuotaAlerts.IsResetExpiring(new(2,1,alertNow.ToUnixTimeSeconds(),true),alertNow),"expired cached credits are not shown as about to expire");
Check(!QuotaAlerts.IsResetExpiring(null,alertNow) && !QuotaAlerts.IsResetExpiring(new(2,null,null,false),alertNow) && !QuotaAlerts.IsResetExpiring(new(0,0,null,true),alertNow),"unknown and empty reset credits do not trigger warnings");
Check(QuotaAlerts.IsLow(new(80,300,expiryBoundary),alertNow) && !QuotaAlerts.IsLow(new(79.9,300,expiryBoundary),alertNow),"low quota warning uses inclusive twenty-percent threshold");
Check(!QuotaAlerts.IsLow(null,alertNow) && !QuotaAlerts.IsLow(new(95,300,alertNow.ToUnixTimeSeconds()),alertNow),"unknown and expired quota windows do not trigger low warnings");
var dir=Path.Combine(Path.GetTempPath(),"QuotaFloatTests-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);
var path=Path.Combine(dir,"test.db");var store=new UsageStore(path);var stamp=DateTimeOffset.UtcNow;
store.SaveSnapshot(s);store.SaveSnapshot(s with{Account="other",FiveHour=new(99,300,2000000000)});
Check(store.LastSnapshot("account")?.FiveHour?.Remaining==65 && store.LastSnapshot("other")?.FiveHour?.Remaining==1,"quota account isolation");
store.SaveSnapshot(s with{Resets=credits});Check(store.LastSnapshot("account")?.Resets?.NearestExpiryCount==2,"reset credits survive local cache round trip");
store.SaveDays("account",new[]{new DayUsage(DateTime.Today.ToString("yyyy-MM-dd"),1234)});store.SaveDays("other",new[]{new DayUsage(DateTime.Today.ToString("yyyy-MM-dd"),99)});store.SaveDays("account",new[]{new DayUsage(DateTime.Today.ToString("yyyy-MM-dd"),1235)});
Check(store.ReadDashboard("account",7).OfficialDays.Single().Tokens==1235 && store.ReadDashboard("other",7).OfficialDays.Single().Tokens==99,"official history account isolation and update");
Check(store.ReadDashboard("account",30).OfficialDays.Count==1,"missing days not fabricated");Check(store.ReadDashboard("third",30).OfficialDays.Count==0,"unknown account has no official history");
store.SaveSnapshot(s with{CapturedAt=stamp.AddDays(-100)});store.SaveDays("account",new[]{new DayUsage(DateTime.Today.AddDays(-100).ToString("yyyy-MM-dd"),1000)});store.Prune();Check(store.ReadDashboard("account",365).OfficialDays.Count==1 && store.ReadDashboard("account",365).Quotas.Count==1,"90-day retention");
using(var db=new SqliteConnection($"Data Source={path}"))
{
    db.Open();using var cmd=db.CreateCommand();cmd.CommandText="CREATE TABLE events(id TEXT, model TEXT); INSERT INTO events VALUES('old','deepseek'); CREATE TABLE checkpoints(path TEXT); INSERT INTO checkpoints VALUES('old-log');";cmd.ExecuteNonQuery();
}
var upgraded=new UsageStore(path);
using(var db=new SqliteConnection($"Data Source={path}"))
{
    db.Open();using var cmd=db.CreateCommand();cmd.CommandText="SELECT count(*) FROM sqlite_master WHERE name IN ('events','checkpoints')";
    Check(Convert.ToInt64(cmd.ExecuteScalar())==0,"upgrade removes local model events and import checkpoints");
}
Check(upgraded.LastSnapshot("account")?.FiveHour?.Remaining==65 && upgraded.ReadDashboard("account",30).OfficialDays.Single().Tokens==1235,"upgrade preserves official quota and daily history");
var reopened=new UsageStore(path);Check(reopened.LastSnapshot("other")?.FiveHour?.Remaining==1,"official-only migration is idempotent");
QuotaFloat.Settings.DataDirectory=Path.Combine(dir,"monitor");
var localHome=Path.Combine(dir,"local");
var localFolder=Directory.CreateDirectory(Path.Combine(localHome,"sessions","older")).FullName;
var localFile=Path.Combine(localFolder,"rollout-test.jsonl");
var noon=new DateTimeOffset(DateTime.Today.AddHours(12));
var fiveEnd=noon.AddHours(1).ToUnixTimeSeconds();
var weekEnd=noon.AddDays(2).ToUnixTimeSeconds();
var currentQuota=new QuotaSnapshot("test","plus",noon,new(75,300,fiveEnd),new(24,10080,weekEnd));
string Meter(string id,int minute,int five,int week,int drift=0)
{
    var timestamp=noon.AddMinutes(minute).ToUniversalTime();
    var request=new {timestamp,type="token_usage_record",payload=new {response_id=id,usage=new {total_tokens=123,cached_input_tokens=50},thread_token_usage=new {total_tokens=20000}}};
    var limits=new {limit_id="codex",primary=new {window_minutes=10080,used_percent=week,resets_at=weekEnd+drift},secondary=new {window_minutes=300,used_percent=five,resets_at=fiveEnd+drift}};
    var sample=new {timestamp,type="event_msg",payload=new {type="token_count",info=new {last_token_usage=new {total_tokens=123}},rate_limits=limits}};
    return JsonSerializer.Serialize(request)+"\n"+JsonSerializer.Serialize(sample)+"\n";
}
var localReader=new LocalUsageReader();
File.WriteAllText(localFile,Meter("yesterday",-1450,2,1)+Meter("a",-21,10,3)+Meter("b",-20,13,4,1)+new string('x',160000)+"\n"+Meter("c",-10,50,10)+Meter("d",-9,53,12)+Meter("e",-8,51,11)+Meter("f",-7,53,12)+Meter("foreign",-6,85,40,500));
File.WriteAllText(Path.Combine(localFolder,"rollout-copy.jsonl"),Meter("b",-20,13,4,1));
var measured=localReader.Read(localHome,currentQuota,noon);
Check(measured is {Tokens:861,FiveHour:6,Week:3},"today deduplicates local response IDs and excludes idle gaps, stale samples and different reset windows");
File.AppendAllText(localFile,Meter("g",-1,60,16)+Meter("h",0,62,17)+"{\"type\":\"token_usage_record\"");
Check(localReader.Read(localHome,currentQuota,noon) is {Tokens:1107,FiveHour:8,Week:4},"appended records counted once despite partial last line");
Check(localReader.Read(localHome,currentQuota with {FiveHour=null,Week=new(24,10080,weekEnd+600)},noon) is {Tokens:1107,FiveHour:null,Week:null},"unmatched account has no quota estimate");
Check(localReader.Read(localHome,currentQuota,noon.AddDays(1)) is {Tokens:null,FiveHour:null,Week:null},"new local day does not reuse old samples");
var calibrationHome=Path.Combine(dir,"calibration");
var calibrationFile=Path.Combine(Directory.CreateDirectory(Path.Combine(calibrationHome,"sessions")).FullName,"rollout-synthetic.jsonl");
string Sample(int index,int used,string model="demo",int cached=80,int output=23)
{
    var timestamp=noon.AddSeconds(-600+index*10);
    var usage=new {input_tokens=100,cached_input_tokens=cached,output_tokens=output,total_tokens=100+output};
    var record=new {timestamp,type="token_usage_record",payload=new {response_id="sample-"+index,model,usage}};
    var limits=new {limit_id="codex",primary=new {window_minutes=300,used_percent=used,resets_at=fiveEnd}};
    var sample=new {timestamp,type="event_msg",payload=new {type="token_count",info=new {last_token_usage=usage},rate_limits=limits}};
    return JsonSerializer.Serialize(record)+"\n"+JsonSerializer.Serialize(sample)+"\n";
}
LocalUsage Replay(string extra,int baseline=5)
{
    File.WriteAllText(calibrationFile,string.Concat(Enumerable.Range(0,baseline+1).Select(i=>Sample(i,i)))+extra);
    return new LocalUsageReader().Read(calibrationHome,currentQuota,noon);
}
Check(Replay(Sample(6,13)) is {FiveHour:6,Calibrated:true,Adjusted:true,Tokens:861},"isolated jump is capped without changing raw tokens");
Check(Replay(Sample(6,13,"different")) is {FiveHour:13,Calibrated:false},"models do not share calibration");
Check(Replay(Sample(6,13,cached:0)) is {FiveHour:13,Calibrated:false},"cache bands do not share calibration");
Check(Replay(Sample(6,13,output:350)) is {FiveHour:13,Adjusted:false},"large local output can explain a large increase");
Check(Replay(Sample(5,12),4) is {FiveHour:12,Calibrated:false},"sparse samples retain uncalibrated increases");
Check(Replay(Sample(6,5)+Sample(7,5)+Sample(8,10)) is {FiveHour:10,Adjusted:false},"work accumulates while account percentage is flat");
Check(Replay(Sample(6,13)+Sample(7,14)+Sample(8,15)) is {FiveHour:8,Adjusted:true},"later increments do not restore the discarded spike");
var unpaired=Sample(6,5,output:350).Split('\n')[0]+"\n";
Check(Replay(unpaired+Sample(7,13)) is {FiveHour:13,Adjusted:false},"missing quota sample prevents undercounting a large local request");
Check(Replay(Sample(6,5,"other")+Sample(7,13)) is {FiveHour:13,Adjusted:false},"mixed models within one increase bypass calibration");
await using(var localMonitor=new QuotaFloat.MonitorService(new QuotaFloat.Settings(),()=>new FakeSession(),()=>new FakeAntigravitySession()))
{
    await localMonitor.RefreshAsync();
    Check(localMonitor.Verified && localMonitor.Snapshot?.Week?.Remaining==90 && localMonitor.TodayUsage==null,
        "unavailable local source does not interrupt account quota refresh");
}
var fake=new FakeSession();var fakeAg=new FakeAntigravitySession();await using(var monitor=new QuotaFloat.MonitorService(new QuotaFloat.Settings{ShowLocalUsage=false},()=>fake,()=>fakeAg))
{
    await monitor.RefreshAsync(true);var captured=monitor.Snapshot;
    Check(monitor.Verified && captured?.FiveHour?.Remaining==75 && captured.Resets?.AvailableCount==2 && captured.Resets.NearestExpiryCount==1,"monitor successful refresh with reset credits");
    Check(monitor.Store.ReadDashboard(monitor.Account,30).OfficialDays.Count==0 && monitor.HistoryStatus.Contains("不代表零消耗"),"empty official history remains empty and explained");
    fake.Offline=true;await monitor.RefreshAsync();Check(!monitor.Verified && monitor.Snapshot==captured && monitor.Status.Contains("缓存"),"offline preserves timestamped cache");
    fake.Offline=false;fake.LoggedOut=true;await monitor.RefreshAsync();Check(!monitor.Verified && monitor.Snapshot==captured,"expired login preserves marked stale data");
    fake.LoggedOut=false;fake.ApiKey=true;await monitor.RefreshAsync();Check(!monitor.Verified && monitor.Snapshot==captured && monitor.Status.Contains("API Key"),"API key login is clearly labeled");
    fake.ApiKey=false;fake.Account="second";fake.Offline=true;await monitor.RefreshAsync();Check(monitor.Account=="second" && monitor.Snapshot==null,"switch account never shows previous account quota");
    fake.Offline=false;fake.Reset=1;await monitor.RefreshAsync();Check(monitor.Snapshot?.FiveHour?.Remaining==75 && monitor.Snapshot.FiveHour.Reset==1,"expired reset never fabricates 100 percent");
    Check(fake.Disposals==6,"query session disposed on success and failure");
    Check(fake.HomeReads==0,"disabled local statistics never access the session directory");
    fake.FailProcessQuery=true;await monitor.RefreshAsync();
    Check(monitor.Verified && !monitor.Busy,"unavailable optional process metrics never break quota refresh");
    fake.FailProcessQuery=false;fake.Failure=new System.ComponentModel.Win32Exception(5,"secret-sentinel");
    await monitor.RefreshAsync();
    Check(!monitor.Verified && !monitor.Busy && monitor.Snapshot!=null && monitor.Status.Contains("缓存"),"Windows data-service failure preserves cache without escaping refresh");
    fake.Failure=new SqliteException("secret-sentinel",5);await monitor.RefreshAsync();
    Check(!monitor.Busy && monitor.Status.Contains("缓存暂不可用"),"transient storage error is reported without escaping refresh");
    var errorLog=File.ReadAllText(QuotaFloat.Diagnostics.FilePath);
    Check(errorLog.Contains("Win32Exception") && errorLog.Contains("SqliteException") && !errorLog.Contains("secret-sentinel"),"diagnostics record error kinds without exception message payloads");
    fake.Failure=null;await monitor.RefreshAsync();
    Check(monitor.Verified && !monitor.Busy,"refresh recovers after transient Windows or storage errors");
    Action brokenView=()=>throw new InvalidOperationException("secret-sentinel");
    var healthyUpdates=0;Action healthyView=()=>healthyUpdates++;
    monitor.Changed+=brokenView;monitor.Changed+=healthyView;
    Exception? viewFailure=null;
    try{await monitor.RefreshAsync();}catch(Exception error){viewFailure=error;}
    finally{monitor.Changed-=brokenView;monitor.Changed-=healthyView;}
    Check(viewFailure==null && monitor.Verified && !monitor.Busy,"manual refresh survives a broken view without reporting a connection failure");
    Check(healthyUpdates>=2,"broken view does not block other observers from receiving refresh updates");
    monitor.Changed+=brokenView;await monitor.TickAsync();monitor.Changed-=brokenView;
    Check(monitor.Verified && monitor.Status.StartsWith("已更新") && File.ReadAllText(QuotaFloat.Diagnostics.FilePath).Contains("view.changed"),"timer records broken views without interrupting data refresh");
    await monitor.RefreshAsync();Check(monitor.Verified && !monitor.Busy,"refresh stays usable after a timer view failure");
}

// Antigravity tests
var agNow=DateTimeOffset.FromUnixTimeSeconds(1800000000);
var agPayload=J($$"""
{
  "email":"User@Example.COM",
  "plan_tier":"Pro",
  "quota":{
    "gpt-weekly":{"remaining_fraction":0.85,"reset_time":"2026-12-06T00:00:00Z"},
    "claude-5h":{"remaining_fraction":0.15,"reset_in_seconds":3600},
    "claude-weekly":{"remaining_fraction":0.60,"reset_in_seconds":400000},
    "gemini-weekly":{"remaining_fraction":0.92,"reset_in_seconds":500000},
    "gemini-5h":{"remaining_fraction":0.75,"reset_in_seconds":7200}
  }
}
""");
var agSnap=AntigravitySnapshot.Parse(agPayload,agNow)!;
Check(agSnap!=null && agSnap.Plan=="Pro" && !agSnap.Account.Contains("example.com",StringComparison.OrdinalIgnoreCase),"antigravity parses plan and hashes email");
Check(agSnap!.Groups.Select(g=>g.Key).SequenceEqual(["gemini","claude","gpt"]),"antigravity groups ordered and classified by type");
Check(Math.Abs((agSnap.Groups[0].FiveHour?.Remaining ?? -1)-75)<0.01 && Math.Abs((agSnap.Groups[0].Week?.Remaining ?? -1)-92)<0.01,"antigravity gemini 5h and weekly mapped");
Check(agSnap.Groups[2].FiveHour==null && Math.Abs((agSnap.Groups[2].Week?.Remaining ?? -1)-85)<0.01,"antigravity partial group keeps missing 5h as null");
Check(QuotaAlerts.IsLow(agSnap.Groups[1].FiveHour,agNow) && !QuotaAlerts.IsLow(agSnap.Groups[0].FiveHour,agNow),"antigravity low quota warning applies per group");
Check(AntigravitySnapshot.Parse(J("""{"email":"a@b.com","quota":{}}"""))==null,"empty antigravity quota object returns null");
var mergedSnap=AntigravitySnapshot.Parse(J("""{"quota":{"gemini-pro-5h":{"remaining_fraction":0.4,"reset_in_seconds":3000},"gemini-5h":{"remaining_fraction":0.9,"reset_in_seconds":3000},"gemini-extra-5h":{"remaining_fraction":0.2,"reset_in_seconds":3000}}}"""),agNow)!;
Check(mergedSnap.Groups.Any(g=>g.Key=="gemini" && Math.Abs((g.FiveHour?.Remaining ?? 0)-90)<0.01),"distinct gemini sub-groups keep separate or exact keys");
var stricterSnap=AntigravitySnapshot.Parse(J("""{"quota":{"gemini-5h":{"remaining_fraction":0.8,"reset_in_seconds":3000},"gemini-five":{"remaining_fraction":0.3,"reset_in_seconds":2500}}}"""),agNow)!;
Check(stricterSnap.Groups.Single().FiveHour?.Remaining is >=29.9 and <=30.1,"same group duplicate windows pick stricter remaining");

store.SaveAntigravitySnapshot(agSnap);
store.SaveAntigravitySnapshot(agSnap with{Account="ag-other",Plan="Free"});
Check(store.LastAntigravitySnapshot(agSnap.Account)?.Groups.Count==3 && store.LastAntigravitySnapshot("ag-other")?.Plan=="Free","antigravity store account isolation");
var agDash=store.ReadAntigravityDashboard(agSnap.Account,7);
Check(agDash.Count==3 && agDash.First(h=>h.Key=="gemini").Quotas.Count==1,"antigravity dashboard reads per-group time series");
store.SaveAntigravitySnapshot(agSnap with{CapturedAt=stamp.AddDays(-100)});store.Prune();
Check(store.ReadAntigravityDashboard(agSnap.Account,365).Count==3 && store.ReadAntigravityDashboard(agSnap.Account,365).First(h=>h.Key=="gemini").Quotas.Count==1,"antigravity 90-day prune");

var agDir=Path.Combine(dir,"ag-bridge");Directory.CreateDirectory(agDir);
var agDataDir=Path.Combine(agDir,"data");
var cliSettingsPath=Path.Combine(agDir,"cli","settings.json");
var launcherExe=@"C:\Apps\QuotaFloat\QuotaFloat.Launcher.exe";
var initialInspect=QuotaFloat.Startup.AntigravityBridge.Inspect(launcherExe,agDataDir,cliSettingsPath);
Check(!initialInspect.Enabled && !initialInspect.CliDirectoryExists,"bridge detects missing CLI directory");

Directory.CreateDirectory(Path.GetDirectoryName(cliSettingsPath)!);
File.WriteAllText(cliSettingsPath,"""{"model":"Gemini 4 Hydrogen","statusLine":{"type":"command","command":"echo custom-bar","stack_with_default":false}}""");
var preEnable=QuotaFloat.Startup.AntigravityBridge.Inspect(launcherExe,agDataDir,cliSettingsPath);
Check(!preEnable.Enabled && preEnable.HasUpstreamCommand,"bridge detects existing custom statusLine before enable");

QuotaFloat.Startup.AntigravityBridge.Enable(launcherExe,agDataDir,cliSettingsPath);
var postEnable=QuotaFloat.Startup.AntigravityBridge.Inspect(launcherExe,agDataDir,cliSettingsPath);
Check(postEnable.Enabled && !postEnable.NeedsPathUpdate && postEnable.HasUpstreamCommand,"bridge enables while preserving upstream command");
Check(File.ReadAllText(cliSettingsPath).Contains("Gemini 4 Hydrogen"),"bridge preserves existing CLI settings keys");

var forwardedOut=QuotaFloat.Startup.AntigravityBridge.ProcessStatusLineInput("""{"email":"secret@corp.com","plan_tier":"Ultra","quota":{"gemini-5h":{"remaining_fraction":0.8,"reset_in_seconds":3600},"claude-weekly":{"remaining_fraction":0.1,"reset_in_seconds":86400}}}""",agDataDir);
Check((forwardedOut ?? "").Trim()=="custom-bar","bridge forwards stdin to previous custom statusLine command");
var statusFileText=File.ReadAllText(QuotaFloat.Startup.AntigravityBridge.GetStatusFilePath(agDataDir));
Check(!statusFileText.Contains("secret@corp.com",StringComparison.OrdinalIgnoreCase) && statusFileText.Contains("Ultra"),"bridge status cache omits plain email and retains plan and quota");

var movedInspect=QuotaFloat.Startup.AntigravityBridge.Inspect(@"D:\Moved\QuotaFloat.Launcher.exe",agDataDir,cliSettingsPath);
Check(movedInspect.Enabled && movedInspect.NeedsPathUpdate,"bridge detects moved launcher path");

QuotaFloat.Startup.AntigravityBridge.Disable(agDataDir,cliSettingsPath);
var afterDisable=QuotaFloat.Startup.AntigravityBridge.Inspect(launcherExe,agDataDir,cliSettingsPath);
Check(!afterDisable.Enabled && File.ReadAllText(cliSettingsPath).Contains("echo custom-bar"),"bridge disable restores original custom statusLine");

File.WriteAllText(cliSettingsPath,"{bad-json");
Check(QuotaFloat.Startup.AntigravityBridge.Inspect(launcherExe,agDataDir,cliSettingsPath).SettingsCorrupted,"bridge reports corrupt settings.json safely");
File.WriteAllText(cliSettingsPath,"{}");
QuotaFloat.Startup.AntigravityBridge.Enable(launcherExe,agDataDir,cliSettingsPath);

QuotaFloat.Settings.DataDirectory=agDataDir;
QuotaFloat.Settings.AntigravityCliSettingsPathOverride=cliSettingsPath;
await using(var agMon=new QuotaFloat.MonitorService(new QuotaFloat.Settings(),()=>fake,()=>fakeAg))
{
    Check(agMon.Antigravity.Snapshot?.Plan=="Ultra" && agMon.Antigravity.Snapshot.Groups.Count==2,"monitor loads antigravity snapshot from status file");
    Check(agMon.Antigravity.HasWarning(DateTimeOffset.UtcNow),"monitor reports antigravity low quota warning");
    var preservedAccount=agMon.Antigravity.Account;
    await agMon.Antigravity.RefreshAsync();
    Check(agMon.Antigravity.Connected && agMon.Antigravity.Account==preservedAccount && agMon.Antigravity.Snapshot?.Plan=="Ultra","active /usage refresh preserves statusLine account and plan");
    Check(agMon.Antigravity.Snapshot?.Groups.Select(g=>g.Key).SequenceEqual(["gemini","3p"])==true,"active /usage parses gemini and 3p groups");
    Check(Math.Abs((agMon.Antigravity.Snapshot?.Groups[0].FiveHour?.Remaining ?? 0)-92.32)<0.1 && Math.Abs((agMon.Antigravity.Snapshot?.Groups[0].Week?.Remaining ?? 0)-77.87)<0.1,"active /usage maps exact remaining fractions");
    agMon.Antigravity.Refresh();
    Check(agMon.Antigravity.SourceLabel=="agy /usage","older statusLine file never overwrites newer /usage snapshot");
    fakeAg.LoginRequired=true;await agMon.Antigravity.RefreshAsync(manual:true);
    Check(!agMon.Antigravity.Connected && agMon.Antigravity.AutoPollPaused && agMon.Antigravity.Status.Contains("暂停自动查询"),"login required pauses automatic antigravity polling");
    var callsBeforePause=fakeAg.Calls;
    await agMon.Antigravity.RefreshAsync(manual:false);
    await agMon.Antigravity.TickAsync(visible:true,suspended:false);
    Check(fakeAg.Calls==callsBeforePause,"paused antigravity monitor skips background polling");

    fakeAg.LoginRequired=false;fakeAg.Offline=true;await agMon.Antigravity.RefreshAsync(manual:true);
    Check(!agMon.Antigravity.Connected && agMon.Antigravity.AutoPollPaused && agMon.Antigravity.Status.Contains("暂停") && !agMon.Antigravity.Busy,"timeout pauses automatic antigravity polling and preserves cache");
    fakeAg.Offline=false;await agMon.Antigravity.RefreshAsync(manual:true);
    Check(agMon.Antigravity.Connected && !agMon.Antigravity.AutoPollPaused,"manual refresh recovers from paused state");

    agMon.Antigravity.Start(pollNow:false);
    var callsBeforeTray=fakeAg.Calls;
    await agMon.Antigravity.TickAsync(visible:false,suspended:false);
    Check(fakeAg.Calls==callsBeforeTray,"tray mode never spawns background agy polling");

    var defaultSettings=new QuotaFloat.Settings();
    Check(defaultSettings.AutoRefresh,"auto refresh defaults to enabled");
    agMon.SetAutoRefresh(false);
    Check(!agMon.Settings.AutoRefresh && agMon.Status.Contains("暂停") && agMon.Antigravity.Status.Contains("暂停"),"disabling auto refresh updates status for both providers");
    var agCallsPaused=fakeAg.Calls;
    var codexDisposalsPaused=fake.Disposals;
    await agMon.RefreshAsync(manual:false);
    await agMon.Antigravity.RefreshAsync(manual:false);
    await agMon.TickAsync();
    Check(fakeAg.Calls==agCallsPaused && fake.Disposals==codexDisposalsPaused,"disabled auto refresh skips background codex and antigravity updates");
    await agMon.Antigravity.RefreshAsync(manual:true);
    Check(fakeAg.Calls==agCallsPaused+1,"manual refresh still works while auto refresh is paused");
    agMon.SetAutoRefresh(true);
    Check(agMon.Settings.AutoRefresh,"re-enabling auto refresh persists flag");

    File.WriteAllText(QuotaFloat.Startup.AntigravityBridge.GetStatusFilePath(agDataDir),"""{"accountHash":"AG2","plan_tier":"Free","capturedAt":"2099-01-01T00:00:00Z","quota":{"gemini-weekly":{"remaining_fraction":0.1,"reset_time":"2020-01-02T00:00:00Z"}}}""");
    agMon.Antigravity.Refresh();
    Check(agMon.Antigravity.Snapshot?.Account=="AG2" && agMon.Antigravity.Status.Contains("已过刷新时间") && agMon.Antigravity.Snapshot.Groups[0].Week?.Remaining is >=9.9 and <=10.1,"expired antigravity window never fabricates 100 percent");
}

var builtLauncher=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"..","..","..","..","..","src","QuotaFloat.Launcher","bin","Release","net10.0-windows","QuotaFloat.Launcher.exe"));
if(File.Exists(builtLauncher))
{
    var pipeDir=Path.Combine(dir,"ag-pipe");
    var psi=new System.Diagnostics.ProcessStartInfo(builtLauncher){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true};
    psi.ArgumentList.Add(QuotaFloat.Startup.AntigravityBridge.ArgumentFlag);
    psi.ArgumentList.Add(pipeDir);
    using var lp=System.Diagnostics.Process.Start(psi)!;
    lp.StandardInput.Write("""{"email":"pipe@test.com","plan_tier":"Pro","quota":{"gemini-5h":{"remaining_fraction":0.5,"reset_in_seconds":1800}}}""");
    lp.StandardInput.Close();
    lp.WaitForExit(5000);
    Check(lp.ExitCode==0 && File.Exists(QuotaFloat.Startup.AntigravityBridge.GetStatusFilePath(pipeDir)),"launcher --agy-statusline handles stdin pipe end-to-end");
}

var builtStatusLine=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"..","..","..","..","..","src","QuotaFloat.StatusLine","bin","Release","net10.0","QuotaFloat.StatusLine.exe"));
if(File.Exists(builtStatusLine))
{
    var cmdPipeDir=Path.Combine(dir,"ag-cmd-pipe");
    var psi=new System.Diagnostics.ProcessStartInfo("cmd.exe"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true};
    psi.ArgumentList.Add("/d");
    psi.ArgumentList.Add("/c");
    psi.ArgumentList.Add($"{builtStatusLine} {QuotaFloat.Startup.AntigravityBridge.ArgumentFlag} {cmdPipeDir}");
    using var sp=System.Diagnostics.Process.Start(psi)!;
    sp.StandardInput.Write("""{"email":"cmd@test.com","plan_tier":"Pro","quota":{"gemini-5h":{"remaining_fraction":0.6,"reset_in_seconds":1800}}}""");
    sp.StandardInput.Close();
    sp.WaitForExit(5000);
    Check(sp.ExitCode==0 && File.Exists(QuotaFloat.Startup.AntigravityBridge.GetStatusFilePath(cmdPipeDir)),"statusLine console exe handles cmd /d /c stdin pipe end-to-end");
}

var resetNow=DateTimeOffset.UtcNow;
JsonElement Limits(long expiry,string type="codexRateLimits",string status="available",string? id="test-card")=>
    JsonSerializer.SerializeToElement(new {rateLimitResetCredits=new {availableCount=1,credits=new[]{new{id,resetType=type,status,expiresAt=expiry}}}});
var due=Limits(resetNow.AddMinutes(15).ToUnixTimeSeconds());
Check(AutoReset.Due(due,resetNow,15).Single().Id=="test-card","auto reset includes the fifteen-minute boundary");
Check(!AutoReset.Due(Limits(resetNow.AddMinutes(16).ToUnixTimeSeconds()),resetNow,15).Any(),"auto reset never redeems early");
Check(!AutoReset.Due(Limits(resetNow.ToUnixTimeSeconds()),resetNow,15).Any(),"expired reset is not consumed");
Check(!AutoReset.Due(Limits(resetNow.AddMinutes(1).ToUnixTimeSeconds(),"unknown"),resetNow,15).Any()
    && !AutoReset.Due(Limits(resetNow.AddMinutes(1).ToUnixTimeSeconds(),status:"redeeming"),resetNow,15).Any()
    && !AutoReset.Due(Limits(resetNow.AddMinutes(1).ToUnixTimeSeconds(),id:null),resetNow,15).Any(),"unknown types, in-flight credits and missing IDs are excluded");
Check(!AutoReset.Due(J("""{"rateLimitResetCredits":{"availableCount":1,"credits":null}}"""),resetNow,15).Any(),"count-only data never authorizes a blind reset");
var resetDb=Path.Combine(dir,"reset.db");var resetStore=new UsageStore(resetDb);
var resetClient=new ResetSession{Limits=due,Fail=true};
try{await AutoReset.UseNextAsync(resetClient,resetStore,"a",due,resetNow,15);}catch(TimeoutException){}
var firstKey=resetClient.Keys.Single();
resetClient.Fail=false;resetClient.Outcome="alreadyRedeemed";
Check(await AutoReset.UseNextAsync(resetClient,new UsageStore(resetDb),"a",due,resetNow,15)=="alreadyRedeemed"
    && resetClient.Keys.Last()==firstKey,"uncertain redemption reuses persisted idempotency key after restart");
Check(await AutoReset.UseNextAsync(resetClient,resetStore,"a",due,resetNow,15)==null && resetClient.Keys.Count==2,"stale available data cannot redeem a completed card again");
await AutoReset.UseNextAsync(resetClient,resetStore,"b",due,resetNow,15);
Check(resetClient.Keys.Last()!=firstKey,"reset requests are isolated by account");
resetClient.Outcome="nothingToReset";await AutoReset.UseNextAsync(resetClient,resetStore,"c",due,resetNow,15);
var ineligibleKey=resetClient.Keys.Last();resetClient.Outcome="reset";
Check(await AutoReset.UseNextAsync(resetClient,resetStore,"c",due,resetNow,15)=="reset" && resetClient.Keys.Last()!=ineligibleKey,"official ineligibility can be retried as a new logical attempt");
var order=JsonSerializer.SerializeToElement(new {rateLimitResetCredits=new {availableCount=2,credits=new[]{new{id="later",status="available",resetType="codexRateLimits",expiresAt=resetNow.AddMinutes(12).ToUnixTimeSeconds()},new{id="first",status="available",resetType="codexRateLimits",expiresAt=resetNow.AddMinutes(2).ToUnixTimeSeconds()}}}});
Check(AutoReset.Due(order,resetNow,15).First().Id=="first","earliest known expiry is used first");
Check(new QuotaFloat.Settings() is {AutoUseResetCredits:true,AutoResetMinutes:15},"auto reset defaults to enabled and fifteen minutes");
QuotaFloat.Settings.DataDirectory=Path.Combine(dir,"auto-monitor");
var liveReset=new ResetSession{Limits=Limits(DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds())};
var autoSettings=new QuotaFloat.Settings{AutoUseResetCredits=false,ShowLocalUsage=false};
await using(var monitor=new QuotaFloat.MonitorService(autoSettings,()=>liveReset))
{
    await monitor.RefreshAsync();Check(liveReset.Keys.Count==0,"disabled automation performs no reset requests");
    autoSettings.AutoUseResetCredits=true;
    monitor.SetAutoRefresh(false);
    await monitor.RefreshAsync(manual:true);
    Check(liveReset.Reads==2 && liveReset.Keys.Count==0,"manual checks while paused do not redeem a reset credit");
    autoSettings.AutoRefresh=true;
    await monitor.RefreshAsync();
    Check(liveReset.Keys.Count==1 && liveReset.Reads==4 && monitor.AutoResetStatus.Contains("已自动使用"),"enabled monitor redeems due credit then rereads official limits");
    await monitor.RefreshAsync();Check(liveReset.Keys.Count==1,"repeated monitor refresh does not double consume a stale card");
}
Console.WriteLine($"ALL {passed} CHECKS PASSED");

sealed class ResetSession : ICodexSession
{
    public JsonElement Limits;public bool Fail;public string Outcome="reset";public List<string> Keys=[];public int Reads;
    public string CodexHome=>throw new InvalidOperationException();public int? ProcessId=>null;
    public Task StartAsync(CancellationToken ct=default)=>Task.CompletedTask;
    public Task<(string Key,string Plan)> AccountAsync(CancellationToken ct=default)=>Task.FromResult(("reset-test-account","plus"));
    public Task<JsonElement> CallAsync(string method,object? parameters=null,CancellationToken ct=default)
    {
        if(method=="account/rateLimitResetCredit/consume")
        {
            var data=JsonSerializer.SerializeToElement(parameters);Keys.Add(data.GetProperty("idempotencyKey").GetString()!);
            if(string.IsNullOrWhiteSpace(data.GetProperty("creditId").GetString()))throw new Exception("Missing explicit card ID");
            if(Fail)throw new TimeoutException();return Task.FromResult(JsonSerializer.SerializeToElement(new{outcome=Outcome}));
        }
        if(method=="account/rateLimits/read"){Reads++;return Task.FromResult(Limits);}
        if(method=="account/usage/read")return Task.FromResult(JsonSerializer.SerializeToElement(new{dailyUsageBuckets=Array.Empty<object>()}));
        throw new Exception("Unexpected RPC: "+method);
    }
    public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
}

sealed class FakeSession : ICodexSession
{
    public bool Offline,LoggedOut,ApiKey,FailProcessQuery;public Exception? Failure;public string Account="first";public long Reset=2000000000;public int Disposals,HomeReads;
    public string CodexHome {get{HomeReads++;throw new InvalidOperationException("Local logs must not be accessed");}}
    public int? ProcessId=>FailProcessQuery?throw new System.ComponentModel.Win32Exception(5):null;
    public Task StartAsync(CancellationToken ct=default)=>Task.CompletedTask;
    public Task<(string Key,string Plan)> AccountAsync(CancellationToken ct=default)=>ApiKey?Task.FromException<(string,string)>(new CodexLoginRequiredException()):LoggedOut?Task.FromException<(string,string)>(new InvalidOperationException("login expired")):Task.FromResult((Account,"plus"));
    public Task<JsonElement> CallAsync(string method,object? parameters=null,CancellationToken ct=default)
    {
        if(Failure!=null)throw Failure;
        if(Offline)throw new TimeoutException();
        var json=method=="account/usage/read"?"""{"dailyUsageBuckets":[]}""":JsonSerializer.Serialize(new{rateLimits=new{primary=new{usedPercent=25,windowDurationMins=300,resetsAt=Reset},secondary=new{usedPercent=10,windowDurationMins=10080,resetsAt=2000000000}},rateLimitResetCredits=new{availableCount=2,credits=new[]{new{status="available",expiresAt=2000000000L},new{status="available",expiresAt=2100000000L}}}});
        return Task.FromResult(JsonDocument.Parse(json).RootElement.Clone());
    }
    public ValueTask DisposeAsync(){Disposals++;return ValueTask.CompletedTask;}
}

sealed class FakeAntigravitySession : IAntigravitySession
{
    public bool Offline,LoginRequired;
    public int Calls;
    public Task<JsonElement> ReadUsageAsync(CancellationToken ct=default)
    {
        Calls++;
        if(LoginRequired)throw new AntigravityLoginRequiredException();
        if(Offline)throw new TimeoutException();
        var json="""
        {
          "conversation_id":"",
          "status":"SUCCESS",
          "usage":{"total_tokens":0},
          "command":{
            "name":"usage",
            "data":{
              "groups":[
                {
                  "name":"Gemini Models",
                  "buckets":[
                    {"id":"gemini-weekly","window":"weekly","remaining_fraction":0.778749,"reset_time":"2099-12-06T03:35:46Z"},
                    {"id":"gemini-5h","window":"5h","remaining_fraction":0.923191,"reset_time":"2099-11-30T22:24:30Z"}
                  ]
                },
                {
                  "name":"Claude and GPT models",
                  "buckets":[
                    {"id":"3p-weekly","window":"weekly","remaining_fraction":1,"reset_time":"2099-12-07T17:34:07Z"},
                    {"id":"3p-5h","window":"5h","remaining_fraction":1,"reset_time":"2099-11-30T22:34:07Z"}
                  ]
                }
              ]
            }
          }
        }
        """;
        return Task.FromResult(JsonDocument.Parse(json).RootElement.Clone());
    }
}

