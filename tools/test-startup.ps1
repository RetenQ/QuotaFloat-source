$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$fixtureExe = Join-Path $root 'artifacts\OpenAI.Codex_Fixture\ChatGPT.exe'
$control = Join-Path $root 'artifacts\startup-fixture-command.txt'
$installed = Join-Path $env:LOCALAPPDATA 'Programs\QuotaFloat\QuotaFloat.exe'
$launcher = Join-Path $env:LOCALAPPDATA 'Programs\QuotaFloat\QuotaFloat.Launcher.exe'
if (-not (Test-Path -LiteralPath $fixtureExe)) { throw 'Publish tests/CodexWindowFixture to artifacts/OpenAI.Codex_Fixture first.' }
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class QuotaWindowTest {
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr window, uint message, IntPtr first, IntPtr second);
}
'@
function Widget {
    return @(Get-Process -Name QuotaFloat -ErrorAction SilentlyContinue | Where-Object { $_.Path -ieq $installed })
}
function Assert($condition, $message) {
    if (-not $condition) { throw $message }
    Write-Host ('PASS ' + $message)
}
function Handle($id) {
    $condition = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, [int]$id)
    $windows = [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, $condition)
    if ($windows.Count -eq 0) { throw 'No widget window found.' }
    return [IntPtr]$windows[0].Current.NativeWindowHandle
}
$fixture = $null
function Recover-Monitor {
    $monitor = Get-Process -Name QuotaFloat.Launcher | Where-Object { $_.Path -ieq $launcher }
    Stop-Process -Id $monitor.Id -Force
    $monitor.WaitForExit(10000) | Out-Null
    $scheduler = New-Object -ComObject 'Schedule.Service'
    $scheduler.Connect()
    $name = 'QuotaFloat.Startup.' + [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $scheduler.GetFolder('\').GetTask($name).Run($null) | Out-Null
    Start-Sleep -Seconds 5
    Assert (@(Get-Process -Name QuotaFloat.Launcher | Where-Object { $_.Path -ieq $launcher }).Count -eq 1) 'scheduler recovers one monitor'
}
function Open-Widget {
    # Start-Process -Wait waits for descendants too; the widget is intentionally long-lived.
    $process = Start-Process -FilePath $launcher -WindowStyle Hidden -PassThru
    if (-not $process.WaitForExit(10000)) { throw 'Launcher did not exit.' }
}
try {
    $monitor = @(Get-Process -Name QuotaFloat.Launcher -ErrorAction SilentlyContinue)
    Assert ($monitor.Count -eq 1) 'independent monitor is running'
    $probe = Join-Path $root 'artifacts\startup-probe.json'
    Start-Process -FilePath $launcher -ArgumentList @('--probe',('"' + $probe + '"')) -WindowStyle Hidden -Wait
    Assert ((Get-Content -LiteralPath $probe -Raw | ConvertFrom-Json).windows.Count -gt 0) 'real Codex remains open throughout this test'
    Open-Widget
    Start-Sleep -Seconds 4
    $widgets = Widget
    Assert ($widgets.Count -eq 1) 'explicit launcher opens exactly one widget'
    $widgetId = $widgets[0].Id
    $handle = Handle $widgetId
    [QuotaWindowTest]::PostMessage($handle, 0x10, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
    Start-Sleep -Seconds 3
    Assert (-not [QuotaWindowTest]::IsWindowVisible($handle)) 'widget was minimized to tray'
    Set-Content -LiteralPath $control -Value 'show' -Encoding ASCII
    $fixture = Start-Process -FilePath $fixtureExe -ArgumentList ('"' + $control + '"') -WindowStyle Hidden -PassThru
    Start-Sleep -Seconds 4
    Assert (-not [QuotaWindowTest]::IsWindowVisible($handle)) 'additional Codex window does not restore tray widget'
    Set-Content -LiteralPath $control -Value 'hide' -Encoding ASCII
    Start-Sleep -Seconds 8
    Set-Content -LiteralPath $control -Value 'show' -Encoding ASCII
    Start-Sleep -Seconds 4
    Assert (-not [QuotaWindowTest]::IsWindowVisible($handle)) 'auxiliary window reopening does not restore tray widget'
    Recover-Monitor
    Assert (-not [QuotaWindowTest]::IsWindowVisible($handle) -and (Widget)[0].Id -eq $widgetId) 'monitor recovery preserves tray state and widget process'
    Set-Content -LiteralPath $control -Value 'close' -Encoding ASCII
    Assert ($fixture.WaitForExit(5000)) 'disposable Codex window closed'
    Start-Sleep -Seconds 3
    foreach ($widget in (Widget)) { Stop-Process -Id $widget.Id -Force }
    Start-Sleep -Seconds 3
    Assert ((Widget).Count -eq 0) 'exited widget remains exited'
    Recover-Monitor
    Assert ((Widget).Count -eq 0) 'monitor recovery does not relaunch exited widget'
    Set-Content -LiteralPath $control -Value 'show' -Encoding ASCII
    $fixture = Start-Process -FilePath $fixtureExe -ArgumentList ('"' + $control + '"') -WindowStyle Hidden -PassThru
    Start-Sleep -Seconds 5
    Assert ((Widget).Count -eq 0) 'additional process does not relaunch exited widget while Codex is open'
    Open-Widget
    Start-Sleep -Seconds 4
    Assert ((Widget).Count -eq 1) 'explicit launch still works after dismissal'
    $handle = Handle (Widget)[0].Id
    [QuotaWindowTest]::PostMessage($handle, 0x10, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
    Assert (@(Get-Process -Name QuotaFloat.Launcher).Count -eq 1) 'monitor remains a single instance'
} finally {
    if ($fixture -and -not $fixture.HasExited) {
        Set-Content -LiteralPath $control -Value 'close' -Encoding ASCII
        if (-not $fixture.WaitForExit(5000)) { Stop-Process -Id $fixture.Id -Force }
    }
}
