[CmdletBinding()]
param(
    [switch]$SelfContained,
    [ValidatePattern('^\d+\.\d+\.\d+(-[A-Za-z0-9.-]+)?$')]
    [string]$Version,
    [string]$InstallerOutput
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (!$Version) { $Version = (Get-Content -LiteralPath (Join-Path $root 'VERSION') -Raw).Trim() }
if ($Version -notmatch '^\d+\.\d+\.\d+(-[A-Za-z0-9.-]+)?$') { throw 'Invalid controller version' }
if ($InstallerOutput) { $SelfContained = $true }
$useManifest = !$env:GITHUB_ACTIONS -and (Test-Path -LiteralPath 'D:\Dev\DEV_ENV_MANIFEST.json')
if ($useManifest) {
    $manifest = Get-Content -LiteralPath 'D:\Dev\DEV_ENV_MANIFEST.json' -Raw | ConvertFrom-Json
    $ensure = 'D:\Dev\Scripts\Ensure-DevEnv.ps1'
    if (Test-Path -LiteralPath $ensure) { & $ensure -ToolIds @('go-1.27.3', 'dotnet-sdk-10.0.404') }
    $go = ($manifest.tools | Where-Object id -EQ 'go-1.27.3').selectedPath
    $dotnet = ($manifest.tools | Where-Object id -EQ 'dotnet-sdk-10.0.404').selectedPath
} else {
    $go = (Get-Command go -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    $dotnet = (Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
}
$build = Join-Path $root ('work\builds\desktop-controller-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
$desktop = Join-Path $build $(if($SelfContained){'app'}else{'desktop'})
$windows = Join-Path $desktop 'WindowsHost'
$helper = Join-Path $build 'screenbridge-pair.exe'
New-Item -ItemType Directory -Path $desktop -Force | Out-Null

function Run($executable, [string[]]$arguments) {
    & $executable @arguments
    if ($LASTEXITCODE -ne 0) { throw "$executable failed with exit code $LASTEXITCODE" }
}

$platform = @{ GOOS = 'windows'; GOARCH = 'amd64'; GOAMD64 = 'v1'; CGO_ENABLED = '0' }
$previousGo = @{}
foreach ($variable in $platform.Keys) { $previousGo[$variable] = [Environment]::GetEnvironmentVariable($variable, 'Process') }
try {
    foreach ($variable in $platform.Keys) { [Environment]::SetEnvironmentVariable($variable, $platform[$variable], 'Process') }
    Run $go @('-C', (Join-Path $root 'receiver'), 'build', '-trimpath', '-buildvcs=false', '-ldflags=-s -w', '-o', $helper, './cmd/screenbridge-pair')
} finally {
    foreach ($variable in $platform.Keys) { [Environment]::SetEnvironmentVariable($variable, $previousGo[$variable], 'Process') }
}
$oldPackages = $env:NUGET_PACKAGES
$oldFallback = $env:NUGET_FALLBACK_PACKAGES
try {
    if ($useManifest) { $env:NUGET_PACKAGES = 'D:\Dev\Env\nuget-packages' }
    $project = Join-Path $root 'host\ScreenBridge.Desktop\ScreenBridge.Desktop.csproj'
    Run $dotnet @('restore', $project, '--locked-mode', "-p:ArtifactsPath=$build\ui-obj")
    if($SelfContained){
        if ($useManifest) { $env:NUGET_FALLBACK_PACKAGES = Join-Path $env:USERPROFILE '.nuget\packages' }
        Run $dotnet @('publish',$project,'-c','Release','-r','win-x64','--self-contained','true',"-p:Version=$Version",'-p:DebugType=None',
            '-p:RestoreLockedMode=true',"-p:ArtifactsPath=$build\publish-obj",'-o',$desktop)
    } else {
        Run $dotnet @('build', $project, '-c', 'Release', '--no-restore',"-p:ArtifactsPath=$build\ui-obj", "-p:Version=$Version", '-o', $desktop)
    }
} finally { $env:NUGET_PACKAGES = $oldPackages; $env:NUGET_FALLBACK_PACKAGES=$oldFallback }

Run $dotnet @('publish', (Join-Path $root 'host\ScreenBridge\ScreenBridge.csproj'), '-c', 'Release', '-r', 'win-x64',
    '--self-contained', 'true', '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
    "-p:Version=$Version", '-p:DebugType=None', "-p:ScreenBridgePairingHelper=$helper", "-p:WyseSetupAssets=$root\assets\windows-setup",
    "-p:ArtifactsPath=$build\windows-obj", '-o', $windows)

if(!$SelfContained){
    $launcher = Join-Path $desktop 'Launch-ScreenBridge.cmd'
    @('@echo off', ('"' + $dotnet + '" "%~dp0ScreenBridge.Desktop.dll" %*')) | Set-Content -LiteralPath $launcher -Encoding ascii
}
if ($InstallerOutput) {
    $iscc = @((Get-Command ISCC.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source),
        'C:\Program Files (x86)\Inno Setup 6\ISCC.exe','C:\Program Files\Inno Setup 6\ISCC.exe') |
        Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Leaf) } | Select-Object -First 1
    if (!$iscc) { throw 'Inno Setup 6 (ISCC.exe) is required for the Windows installer.' }
    $out = (New-Item -ItemType Directory -Path $InstallerOutput -Force).FullName
    foreach ($file in 'ScreenBridge.Desktop.exe','ScreenBridge.Desktop.dll','WindowsHost\ScreenBridge.exe') {
        $binary = Get-Item -LiteralPath (Join-Path $desktop $file)
        if ($binary.VersionInfo.ProductVersion.Split('+')[0] -ne $Version) { throw "Unexpected version for $file" }
    }
    $compilerLog = Join-Path $build 'installer-compiler.log'
    $PSNativeCommandUseErrorActionPreference = $false
    & $iscc '/Qp' "/DAppVersion=$Version" "/DAppDir=$desktop" "/DOutputDir=$out" (Join-Path $root 'host\installer\ScreenBridge.iss') 2>&1 | Tee-Object -FilePath $compilerLog
    if ($LASTEXITCODE) { throw "Inno Setup failed: $((Get-Content -LiteralPath $compilerLog -Tail 4) -join ' ')" }
    if (!(Test-Path -LiteralPath "$out\ScreenBridge-$Version-Setup-x64.exe")) { throw 'Installer missing' }
}
Write-Output $desktop
