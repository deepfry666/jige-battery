<#
.SYNOPSIS
  几格安装器端到端验收：静默安装旧正式版 → 覆盖升级到新构建 → 静默卸载，并逐步核对结果。

.DESCRIPTION
  在 GitHub Actions 的 windows-latest 上运行（也可在干净的 Windows 测试账户里手动运行）。
  会写入当前用户的 %LOCALAPPDATA%\Programs\Jige、%LOCALAPPDATA%\Jige 与 HKCU 自启 / 卸载注册表项，
  因此脚本开头会拒绝在已经装有几格的账户上运行，避免覆盖真实用户数据。

  覆盖的历史回归：
  - 0.2.20–0.2.23：托盘仍在运行时静默升级因 Jige.exe 被占用而以退出码 5 回滚（#28）；
  - 覆盖升级后开机自启路径、config.json 与桌面快捷方式的保留；
  - 静默卸载后安装目录、卸载项、自启项与数据目录的清理，以及托盘进程的退出。

.PARAMETER OldInstaller
  旧正式版安装包路径（例如 Jige-Setup-0.2.28-x64.exe）。

.PARAMETER NewInstaller
  本次构建的安装包路径。

.PARAMETER NewVersion
  本次构建的版本号（X.Y.Z），用于核对 Jige.exe 文件版本与卸载项 DisplayVersion。

.PARAMETER LogDir
  Inno Setup 日志输出目录。
#>
[CmdletBinding()]
param(
  [Parameter(Mandatory)] [string] $OldInstaller,
  [Parameter(Mandatory)] [string] $NewInstaller,
  [Parameter(Mandatory)] [string] $NewVersion,
  [string] $LogDir = (Join-Path ([IO.Path]::GetTempPath()) 'jige-installer-e2e')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$InstallDir = Join-Path $env:LOCALAPPDATA 'Programs\Jige'
$DataDir = Join-Path $env:LOCALAPPDATA 'Jige'
$ExePath = Join-Path $InstallDir 'Jige.exe'
$UninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{DD33BE43-6D23-45E0-936F-9B6B067067E8}_is1'
$RunKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$RunName = 'Jige Battery'
$TrayMutex = 'Local\Jige.Battery.Tray'
$SilentArgs = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-')

function Step([string] $Message) { Write-Host "::group::$Message" }
function EndStep { Write-Host '::endgroup::' }
function Fail([string] $Message) { throw "安装器验收失败：$Message" }

function Assert-True([bool] $Condition, [string] $Message) {
  if (-not $Condition) { Fail $Message }
  Write-Host "  ✓ $Message"
}

function Test-TrayRunning {
  $mutex = $null
  $exists = [System.Threading.Mutex]::TryOpenExisting($TrayMutex, [ref] $mutex)
  if ($mutex) { $mutex.Dispose() }
  return $exists
}

function Wait-Until([scriptblock] $Condition, [int] $TimeoutSeconds, [string] $What) {
  $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
  while ([DateTime]::UtcNow -lt $deadline) {
    if (& $Condition) { return $true }
    Start-Sleep -Milliseconds 250
  }
  Write-Host "  · 等待超时（${TimeoutSeconds}s）：$What"
  return $false
}

function Get-InstalledFileVersion {
  if (-not (Test-Path $ExePath)) { return $null }
  return [version] (Get-Item $ExePath).VersionInfo.FileVersion
}

function Get-DisplayVersion {
  $item = Get-ItemProperty -Path $UninstallKey -Name DisplayVersion -ErrorAction SilentlyContinue
  if ($item) { return $item.DisplayVersion }
  return $null
}

function Get-RunValue {
  $item = Get-ItemProperty -Path $RunKey -Name $RunName -ErrorAction SilentlyContinue
  if ($item) { return $item.$RunName }
  return $null
}

# 不能用 Start-Process -Wait：它会等待整棵进程树，而静默安装结束时会以 --after-setup 拉起常驻托盘，
# 导致永远等不到返回（首次 CI 因此卡满 20 分钟）。这里只等安装程序本身，并设超时尽快失败。
function Start-AndWait([string] $Path, [string[]] $Arguments, [int] $TimeoutSeconds, [string] $LogPath) {
  $process = Start-Process -FilePath $Path -ArgumentList $Arguments -PassThru
  $null = $process.Handle # 先取句柄，进程退出后才能读到 ExitCode
  if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
    try { $process.Kill($true) } catch { }
    if ($LogPath -and (Test-Path $LogPath)) { Get-Content $LogPath -Tail 60 | Write-Host }
    Fail "$([IO.Path]::GetFileName($Path)) 在 ${TimeoutSeconds}s 内没有退出"
  }
  return $process.ExitCode
}

function Invoke-Installer([string] $Path, [string] $LogName) {
  $log = Join-Path $LogDir $LogName
  $exitCode = Start-AndWait $Path ($SilentArgs + "/LOG=`"$log`"") 180 $log
  if ($exitCode -ne 0) {
    if (Test-Path $log) { Get-Content $log -Tail 60 | Write-Host }
    Fail "$([IO.Path]::GetFileName($Path)) 静默安装退出码 $exitCode（5 = 文件被占用回滚，见 #28）"
  }
  Write-Host "  ✓ $([IO.Path]::GetFileName($Path)) 静默安装退出码 0"
}

function Get-InstallerVersion([string] $Path) {
  $name = [IO.Path]::GetFileName($Path)
  $match = [regex]::Match($name, '\AJige-Setup-((?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*))-x64\.exe\z')
  if (-not $match.Success) { Fail "无法从文件名 $name 解析旧版本号" }
  return $match.Groups[1].Value
}

New-Item -ItemType Directory -Force -Path $LogDir | Out-Null
$OldInstaller = (Resolve-Path $OldInstaller).Path
$NewInstaller = (Resolve-Path $NewInstaller).Path
$OldVersion = Get-InstallerVersion $OldInstaller
if ([version] $OldVersion -ge [version] $NewVersion) {
  Fail "旧版本 $OldVersion 不低于新版本 $NewVersion，无法验证覆盖升级"
}

Step '前置检查：当前账户未安装几格'
Assert-True (-not (Test-Path $UninstallKey)) '当前账户没有几格卸载项'
Assert-True (-not (Test-Path $ExePath)) '默认安装目录没有 Jige.exe'
Assert-True (-not (Test-Path $DataDir)) '没有几格数据目录'
Assert-True (-not (Test-TrayRunning)) '没有正在运行的几格托盘'
EndStep

Step "全新静默安装旧正式版 $OldVersion"
Invoke-Installer $OldInstaller 'install-old.log'
Assert-True ((Get-InstalledFileVersion) -eq [version] "$OldVersion.0") "Jige.exe 文件版本为 $OldVersion.0"
Assert-True ((Get-DisplayVersion) -eq $OldVersion) "卸载项 DisplayVersion 为 $OldVersion"
Assert-True (Test-Path (Join-Path $DataDir 'config.json')) '首次安装写入 config.json'
$expectedRun = '"' + $ExePath + '"'
Assert-True ((Get-RunValue) -eq $expectedRun) '静默安装默认登记开机自启并指向安装目录'
# 静默安装结束会以 --after-setup 拉起托盘；等它真正持有单实例互斥量，才能复现「托盘运行中覆盖升级」。
$trayStarted = Wait-Until { Test-TrayRunning } 20 '旧版托盘启动'
Write-Host "  · 旧版托盘运行中：$trayStarted"
# 模拟用户在旧版里改过设置：升级后必须原样保留。
$configPath = Join-Path $DataDir 'config.json'
$configBefore = Get-Content $configPath -Raw -Encoding utf8
# 静默安装默认勾选桌面快捷方式。模拟用户删掉它（或交给桌面整理软件收纳）：覆盖升级不得重建（0.2.17 修复）。
$desktopLink = Join-Path ([Environment]::GetFolderPath('Desktop')) '几格.lnk'
Assert-True (Test-Path $desktopLink) '首次静默安装创建桌面快捷方式'
Remove-Item $desktopLink -Force
EndStep

Step "托盘运行中静默覆盖升级到 $NewVersion"
Invoke-Installer $NewInstaller 'upgrade.log'
Assert-True ((Get-InstalledFileVersion) -eq [version] "$NewVersion.0") "Jige.exe 文件版本为 $NewVersion.0"
Assert-True ((Get-DisplayVersion) -eq $NewVersion) "卸载项 DisplayVersion 为 $NewVersion"
Assert-True ((Get-RunValue) -eq $expectedRun) '升级后开机自启仍指向安装目录'
Assert-True (Test-Path $configPath) '升级后 config.json 仍在'
$configAfterUpgrade = Get-Content $configPath -Raw -Encoding utf8
# 新版托盘启动后可能补写新字段，只要求升级过程不重置设置：原有的自启选择必须保留。
Assert-True (($configBefore -match '"startWithWindows"\s*:\s*true') -eq ($configAfterUpgrade -match '"startWithWindows"\s*:\s*true')) '升级未重置开机自启设置'
Assert-True (-not (Test-Path $desktopLink)) '覆盖升级不重建已删除的桌面快捷方式'
if ($trayStarted) {
  $trayRestarted = Wait-Until { Test-TrayRunning } 20 '新版托盘启动'
  Assert-True $trayRestarted '升级后新版托盘重新启动'
  # 0.2.31 及更早版本会把首份精简配置写坏（阈值 0%、30 秒查询、蓝牙与免打扰关闭），新版启动后必须修复。
  # 托盘读到正常配置时不会重写文件，因此允许字段缺失：缺失即使用程序默认值，由单元测试 LowOverheadTests 覆盖。
  $expectedDefaults = [ordered]@{
    lowBatteryThreshold = 15; pollSeconds = 60; gamePollSeconds = 300; showBluetoothDevices = $true; gameSilent = $true
  }
  $defaultsReady = Wait-Until {
    try { $config = Get-Content $configPath -Raw -Encoding utf8 | ConvertFrom-Json } catch { return $false }
    if ($null -eq $config) { return $false }
    foreach ($name in $expectedDefaults.Keys) {
      $field = $config.PSObject.Properties[$name]
      if ($field -and $field.Value -ne $expectedDefaults[$name]) { return $false }
    }
    return $true
  } 20 '默认设置就绪'
  if (-not $defaultsReady) { Get-Content $configPath -Raw -Encoding utf8 | Write-Host }
  Assert-True $defaultsReady '配置中没有丢失默认值造成的错误设置'
}
EndStep

Step '静默卸载'
$uninstaller = Join-Path $InstallDir 'unins000.exe'
Assert-True (Test-Path $uninstaller) '安装目录存在 unins000.exe'
$uninstallLog = Join-Path $LogDir 'uninstall.log'
$uninstallExit = Start-AndWait $uninstaller ($SilentArgs + "/LOG=`"$uninstallLog`"") 180 $uninstallLog
Assert-True ($uninstallExit -eq 0) "卸载程序退出码 0（实际 $uninstallExit）"
# Inno Setup 卸载程序会把自身复制到临时目录后再执行，原进程可能先于实际卸载结束。
$removed = Wait-Until { -not (Test-Path $UninstallKey) -and -not (Test-Path $ExePath) } 60 '卸载完成'
Assert-True $removed '卸载项与 Jige.exe 已移除'
Assert-True ($null -eq (Get-RunValue)) '开机自启项已移除'
Assert-True (Wait-Until { -not (Test-Path $DataDir) } 15 '数据目录删除') '静默卸载删除数据目录'
Assert-True (Wait-Until { -not (Test-TrayRunning) } 15 '托盘退出') '托盘已退出'
Assert-True ($null -eq (Get-Process -Name Jige -ErrorAction SilentlyContinue)) '没有残留的 Jige.exe 进程'
EndStep

Write-Host "安装器端到端验收通过：$OldVersion → $NewVersion → 卸载"
