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
$p = Start-Process -FilePath $setup -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /DIR=`"$install`" /TASKS=`"desktopicon,startmenuicon,!prepareenv,!autostart`"" -PassThru -WindowStyle Hidden
if (!$p.WaitForExit(180000) -or $p.ExitCode -ne 0) { throw "Controller setup failed, code $($p.ExitCode)" }
$ui = Join-Path $install 'ScreenBridge.exe'
$backend = Join-Path $install 'WindowsHost\ScreenBridge.exe'
foreach ($file in $ui,$backend,(Join-Path $install 'ScreenBridge.Desktop.dll')) {
    if ((Get-Item -LiteralPath $file).VersionInfo.ProductVersion.Split('+')[0] -ne $Version) { throw "Wrong version in $file" }
}
if ((Get-Item -LiteralPath $backend).Length -lt (Get-Item -LiteralPath 'assets/windows-setup/capture.zip').Length) {
    throw 'The Windows backend is missing the bundled runtime.'
}
$shell = New-Object -ComObject WScript.Shell
foreach ($folder in 'DesktopDirectory','Programs') {
    $link = Join-Path ([Environment]::GetFolderPath($folder)) '屏桥 ScreenBridge.lnk'
    if (!(Test-Path -LiteralPath $link) -or $shell.CreateShortcut($link).TargetPath -ne $ui) { throw "Incorrect shortcut in $folder" }
}
$p = Start-Process -FilePath $ui -ArgumentList "--zh --dashboard-smoke `"$report`"" -WorkingDirectory $install -PassThru -WindowStyle Hidden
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
Write-Host "PASS Installed ScreenBridge $Version, shortcuts, Avalonia dashboard and Windows backend"
