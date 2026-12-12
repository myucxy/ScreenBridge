[CmdletBinding()]
param([Parameter(Mandatory)][string]$Version, [Parameter(Mandatory)][string]$InstallerOutput)

$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or !$IsWindows) {
    throw 'This install test requires an ephemeral, GitHub-hosted Windows runner.'
}
$setup = (Resolve-Path -LiteralPath (Join-Path $InstallerOutput "ScreenBridge-$Version-Setup-x64.exe")).Path
$install = Join-Path $env:RUNNER_TEMP 'ScreenBridge install test'
$report = Join-Path $env:RUNNER_TEMP 'screenbridge-dashboard.txt'
if (Test-Path -LiteralPath $install) { throw 'Unexpected pre-existing installation' }
$log = Join-Path $env:RUNNER_TEMP 'screenbridge-install.log'
$p = Start-Process -FilePath $setup -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG=`"$log`" /DIR=`"$install`" /TASKS=`"desktopicon,startmenuicon`"" -PassThru -WindowStyle Hidden
if (!$p.WaitForExit(180000) -or $p.ExitCode -ne 0) { throw "Controller setup failed, code $($p.ExitCode)" }
$ui = Join-Path $install 'ScreenBridge.exe'
$backend = Join-Path $install 'WindowsHost\ScreenBridge.exe'
foreach ($file in $ui,$backend,(Join-Path $install 'ScreenBridge.Desktop.dll')) {
    if ((Get-Item -LiteralPath $file).VersionInfo.ProductVersion.Split('+')[0] -ne $Version) { throw "Wrong version in $file" }
}
if ((Get-Item -LiteralPath $backend).Length -lt (Get-Item -LiteralPath 'assets/windows-setup/capture.zip').Length) {
    throw 'The Windows backend is missing the bundled runtime.'
}
$shell = New-Object -ComObject Shell.Application
$badLinks = @()
foreach ($folder in 'DesktopDirectory','Programs') {
    $directory = [Environment]::GetFolderPath($folder, [Environment+SpecialFolderOption]::Create)
    $link = Join-Path $directory '屏桥 ScreenBridge.lnk'
    # WScript.Shell uses the system ANSI code page for some .lnk paths. Use the Unicode shell namespace.
    $item = $shell.NameSpace($directory).ParseName('屏桥 ScreenBridge.lnk')
    $target = if ($item -and $item.IsLink) { $item.GetLink.Path }
    if (!(Test-Path -LiteralPath $link) -or !$target -or (Get-Item -LiteralPath $target).FullName -ne (Get-Item -LiteralPath $ui).FullName) {
        $details = (Select-String -LiteralPath $log -Pattern 'shortcut|\.lnk|selected tasks' | Select-Object -Last 6).Line -join ' '
        $badLinks += "$folder exists=$(Test-Path -LiteralPath $link) target=$target expected=$ui $details"
    }
}
foreach ($problem in $badLinks) { Write-Host "::error file=scripts/Test-DesktopInstaller.ps1::$problem" }
# Hosted Windows runners can expose a 1024-pixel desktop. Request the deterministic
# 760 x 570 layout and let the same UI tests assert the compact controls are active.
$p = Start-Process -FilePath $ui -ArgumentList "--zh --dashboard-smoke `"$report`" --narrow" -WorkingDirectory $install -PassThru -WindowStyle Hidden
if (!$p.WaitForExit(90000)) { throw 'Installed dashboard timed out' }
if ($p.ExitCode -ne 0 -or (Get-Content $report -Raw) -notlike 'PASS*') {
    $summary = if (Test-Path $report) { Get-Content $report -First 1 } else { 'No test report' }
    throw "Installed dashboard failed ($($p.ExitCode)): $summary"
}
$start = [Diagnostics.ProcessStartInfo]::new($backend,'--desktop-session --en --test-profile')
$start.WorkingDirectory = Split-Path -Parent $backend
$start.UseShellExecute = $false
$start.RedirectStandardInput = $true
$start.RedirectStandardOutput = $true
$start.CreateNoWindow = $true
$start.Environment['SCREENBRIDGE_DESKTOP_EXECUTABLE'] = $ui
$session = [Diagnostics.Process]::Start($start)
try {
    $read = $session.StandardOutput.ReadLineAsync()
    if (!$read.Wait(30000)) { throw 'Windows backend handshake timed out' }
    $hello = $read.Result | ConvertFrom-Json
    if ($hello.Error -or !$hello.Dashboard) { throw 'Windows backend handshake failed' }
} finally {
    $session.StandardInput.Close()
    if (!$session.WaitForExit(15000)) { $session.Kill($true); throw 'Windows backend did not exit' }
}
if ($session.ExitCode -ne 0) { throw 'Windows backend returned an error' }
if ($badLinks.Count) { throw "Shortcut mismatch: $($badLinks -join ' / ')" }
Write-Host "PASS Installed ScreenBridge $Version, shortcuts, Avalonia dashboard and Windows backend"
