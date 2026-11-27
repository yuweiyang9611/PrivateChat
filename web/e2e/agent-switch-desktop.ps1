# 在测试虚拟机的交互式桌面运行。先固定托盘图标，发起一次远程，从托盘打开管理员预览。
# 使用同一登录会话的管理员 PowerShell，传入按用户运行的进程号和安装窗口的进程号。
param(
    [Parameter(Mandatory)][int]$SenderPid,
    [Parameter(Mandatory)][int]$InstallerPid
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms
$desktop = [Windows.Automation.AutomationElement]::RootElement
$children = [Windows.Automation.TreeScope]::Children
$descendants = [Windows.Automation.TreeScope]::Descendants
$all = [Windows.Automation.Condition]::TrueCondition
function Find-Window([int]$processId) {
    $condition = [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::ProcessIdProperty, $processId)
    $desktop.FindAll($children, $condition)
}
function Test-Banner {
    foreach ($window in (Find-Window $SenderPid)) {
        if ($window.FindAll($descendants, $all).Current.Name -like '*正在被*远程*') { return $true }
    }
    return $false
}
function Test-TrayIcon {
    foreach ($shell in $desktop.FindAll($children, $all)) {
        if ($shell.Current.ClassName -ne 'Shell_TrayWnd') { continue }
        foreach ($item in $shell.FindAll($descendants, $all)) {
            if (!$item.Current.IsOffscreen -and $item.Current.Name -like '*PrivateChat 远程协助*') { return $true }
        }
    }
    return $false
}
$preview = Find-Window $InstallerPid | Where-Object { $_.Current.Name -eq 'PrivateChat 远程协助 · 安装' } | Select-Object -First 1
if (!$preview -or !(Test-TrayIcon) -or !(Test-Banner)) { throw '请在远程进行中打开安装预览，并让原托盘图标显示在任务栏。' }
# 安装窗口还在等选择。真的按全局断开键，用原进程红条消失验证注册者和实际作用。
[System.Windows.Forms.SendKeys]::SendWait('^%+q')
$wait = [Diagnostics.Stopwatch]::StartNew()
while ((Test-Banner) -and $wait.Elapsed.TotalSeconds -lt 5) { Start-Sleep -Milliseconds 100 }
if ((Test-Banner) -or !(Test-TrayIcon)) { throw '预览期间原托盘或紧急断开键不可用。' }
$cancel = $preview.FindFirst($descendants, [Windows.Automation.PropertyCondition]::new(
    [Windows.Automation.AutomationElement]::NameProperty, '取消'))
if (!$cancel) { throw '安装预览没有取消按钮。' }
$cancel.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
$wait.Restart()
while ((Find-Window $InstallerPid | Where-Object { $_.Current.Name -eq 'PrivateChat 远程协助 · 安装' }) -and $wait.Elapsed.TotalSeconds -lt 5) {
    Start-Sleep -Milliseconds 100
}
if (Find-Window $InstallerPid | Where-Object { $_.Current.Name -eq 'PrivateChat 远程协助 · 安装' }) { throw '取消后安装预览还在。' }
if (!(Get-Process -Id $SenderPid) -or !(Test-TrayIcon)) { throw '取消后原程序或托盘图标已退出。' }
Write-Output 'PASS  安装预览期间原托盘可见，紧急断开键结束了远程，取消后原程序仍在。'
