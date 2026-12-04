# 安装 / 卸载 NewDesktop 的高优先级开机启动
#
#   .\Install-Autostart.ps1                 # 安装（默认指向仓库里的 Debug 构建）
#   .\Install-Autostart.ps1 -StartNow       # 安装并立刻跑一次
#   .\Install-Autostart.ps1 -Watch          # 额外开启守护：主程序异常退出自动重启
#   .\Install-Autostart.ps1 -Uninstall      # 卸载
#
# 做了什么：
#   * 把 NewDesktop.Bootstrapper 发布到 %LOCALAPPDATA%\NewDesktop\Autostart
#   * 注册计划任务 "NewDesktop Autostart"：当前用户登录时触发、无延迟、可手动启动
#   * 任务启动启动器，由启动器等桌面就绪，再以 High 优先级拉起 NewDesktop
#
# 注意：刻意不使用"最高权限"运行。NewDesktop 要 SetParent 到 explorer 的桌面视图，
#       两边完整性级别不同会触发 UIPI，拖拽和窗口消息都会出问题。高优先级靠进程
#      优先级类（High）实现，不靠管理员权限。

[CmdletBinding()]
param(
    [string]$AppPath,
    [ValidateSet('high', 'aboveNormal', 'realtime', 'normal')]
    [string]$Priority = 'high',
    [switch]$Watch,
    [switch]$Uninstall,
    [switch]$StartNow
)

$ErrorActionPreference = 'Stop'

$taskName = 'NewDesktop Autostart'
$installDir = Join-Path $env:LOCALAPPDATA 'NewDesktop\Autostart'
$bootstrapperExe = Join-Path $installDir 'NewDesktop.Bootstrapper.exe'
$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$bootstrapperProject = Join-Path $repoRoot 'NewDesktop.Bootstrapper\NewDesktop.Bootstrapper.csproj'

function Write-Step([string]$Message) {
    Write-Host "==> $Message" -ForegroundColor Cyan
}

if ($Uninstall) {
    $query = & schtasks.exe /Query /TN $taskName 2>$null
    if ($LASTEXITCODE -eq 0) {
        & schtasks.exe /Delete /TN $taskName /F | Out-Null
        Write-Step "已删除计划任务：$taskName"
    }
    else {
        Write-Step "计划任务不存在：$taskName"
    }

    if (Test-Path -LiteralPath $bootstrapperExe) {
        & $bootstrapperExe --stop | Out-Null
        Write-Step '已通知守护进程退出（NewDesktop 本体保持运行）'
    }

    Write-Host ''
    Write-Host '卸载完成。' -ForegroundColor Green
    return
}

# ---------- 1. 找主程序 ----------
if (-not $AppPath) {
    $candidates = @(
        (Join-Path $repoRoot 'NewDesktop\bin\Debug\net9.0-windows\NewDesktop.exe'),
        (Join-Path $repoRoot 'NewDesktop\bin\Release\net9.0-windows\NewDesktop.exe')
    )

    $running = Get-Process -Name 'NewDesktop' -ErrorAction SilentlyContinue |
        Where-Object { $_.Path } |
        Select-Object -First 1
    if ($running) {
        $candidates += $running.Path
    }

    $AppPath = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
}

if (-not $AppPath -or -not (Test-Path -LiteralPath $AppPath)) {
    throw "找不到 NewDesktop.exe，请用 -AppPath 指定完整路径。"
}

$AppPath = (Resolve-Path -LiteralPath $AppPath).Path
Write-Step "主程序：$AppPath"

if (-not (Test-Path -LiteralPath $bootstrapperProject)) {
    throw "找不到启动器工程：$bootstrapperProject"
}

# ---------- 2. 停掉正在跑的守护，避免覆盖 exe 失败 ----------
if (Test-Path -LiteralPath $bootstrapperExe) {
    & $bootstrapperExe --stop | Out-Null
    Start-Sleep -Milliseconds 500
}

# ---------- 3. 发布启动器 ----------
$stage = Join-Path $env:TEMP ('NewDesktop.Bootstrapper.' + [Guid]::NewGuid().ToString('N'))
try {
    Write-Step '发布 NewDesktop.Bootstrapper（Release）'
    & dotnet publish $bootstrapperProject -c Release -o $stage --nologo | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish 失败（退出码 $LASTEXITCODE）"
    }

    New-Item -ItemType Directory -Force -Path $installDir | Out-Null
    Copy-Item -Path (Join-Path $stage '*') -Destination $installDir -Recurse -Force
}
finally {
    if (Test-Path -LiteralPath $stage) {
        Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Write-Step "启动器：$bootstrapperExe"

# ---------- 4. 生成计划任务 XML ----------
$identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
$sid = $identity.User.Value
$userName = $identity.Name
$escape = [System.Security.SecurityElement]

$exeXml = $escape::Escape($bootstrapperExe)
$watchArg = if ($Watch) { '' } else { ' --no-watch' }
$argsXml = $escape::Escape(('--exe "{0}" --priority {1}{2}' -f $AppPath, $Priority, $watchArg))
$workDirXml = $escape::Escape($installDir)

$taskXml = @"
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Author>NewDesktop</Author>
    <Description>NewDesktop 高优先级开机启动：登录后等待桌面就绪，以 High 进程优先级拉起并守护主程序。</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>$sid</UserId>
      <Delay>PT0S</Delay>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <UserId>$sid</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>LeastPrivilege</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
    <RestartOnFailure>
      <Interval>PT1M</Interval>
      <Count>3</Count>
    </RestartOnFailure>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>$exeXml</Command>
      <Arguments>$argsXml</Arguments>
      <WorkingDirectory>$workDirXml</WorkingDirectory>
    </Exec>
  </Actions>
</Task>
"@

$xmlPath = Join-Path $env:TEMP ('NewDesktop.Autostart.' + [Guid]::NewGuid().ToString('N') + '.xml')
try {
    [System.IO.File]::WriteAllText($xmlPath, $taskXml, [System.Text.Encoding]::Unicode)

    Write-Step "注册计划任务：$taskName"
    & schtasks.exe /Create /TN $taskName /XML $xmlPath /F | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "schtasks 创建任务失败（退出码 $LASTEXITCODE）"
    }
}
finally {
    if (Test-Path -LiteralPath $xmlPath) {
        Remove-Item -LiteralPath $xmlPath -Force -ErrorAction SilentlyContinue
    }
}

# ---------- 5. 结果 ----------
Write-Host ''
Write-Host '安装完成：' -ForegroundColor Green
Write-Host "  任务名    $taskName"
Write-Host "  触发      用户登录时（$userName），无延迟"
Write-Host "  运行级别  与 explorer 同级（保证能挂到桌面层）"
Write-Host "  进程优先级 $Priority"
if ($Watch) {
    Write-Host "  守护      已开启：异常退出自动重启"
}
else {
    Write-Host "  守护      关闭（加 -Watch 可开启异常退出自动重启）"
}
Write-Host "  日志      $(Join-Path $env:LOCALAPPDATA 'NewDesktop\bootstrapper.log')"
Write-Host ''

& schtasks.exe /Query /TN $taskName /V /FO LIST | Select-String -Pattern '任务名|状态|下次运行时间|要运行的任务|登录时|作为用户|最高权限' | Out-Host

if ($StartNow) {
    Write-Step '立即运行一次计划任务'
    & schtasks.exe /Run /TN $taskName | Out-Host
}
