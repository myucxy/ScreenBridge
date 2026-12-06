[CmdletBinding()]
param(
    [ValidateSet('Verify','Windows','Receiver','All')]
    [string]$Target = 'Verify',
    [ValidatePattern('^\d+\.\d+\.\d+(-[A-Za-z0-9.-]+)?$')]
    [string]$WindowsVersion = '0.2.1'
)

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$manifest = Get-Content -LiteralPath 'D:\Dev\DEV_ENV_MANIFEST.json' -Raw | ConvertFrom-Json
$configuration = 'Release'
$tag = [DateTimeOffset]::Now.ToString('yyyyMMdd-HHmmss-fff')
$build = Join-Path $project "work\builds\$tag"
$assets = Join-Path $project 'assets\windows-setup'
$hostProject = Join-Path $project 'host\ScreenBridge\ScreenBridge.csproj'
$testProject = Join-Path $project 'host\ScreenBridge.Tests\ScreenBridge.Tests.csproj'
$receiver = Join-Path $project 'receiver'
$goId = 'go-1.27.3'
$dotnetId = 'dotnet-sdk-10.0.404'

function Find-Tool([string]$Id) {
    $entry = $manifest.tools | Where-Object id -EQ $Id | Select-Object -First 1
    if (-not $entry -or -not (Test-Path -LiteralPath $entry.selectedPath -PathType Leaf)) {
        throw "开发环境清单中的工具不可用：$Id"
    }
    return $entry.selectedPath
}

function Invoke-Tool([string]$Tool, [string[]]$ToolArguments) {
    & $Tool @ToolArguments
    if ($LASTEXITCODE -ne 0) { throw "$Tool returned $LASTEXITCODE" }
}

function Get-Sha256Info([string]$LiteralPath) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $stream = [System.IO.File]::OpenRead($LiteralPath)
        try {
            $hash = ([System.BitConverter]::ToString($sha.ComputeHash($stream))).Replace('-', '')
        } finally {
            $stream.Dispose()
        }
    } finally {
        $sha.Dispose()
    }
    [PSCustomObject]@{ Algorithm = 'SHA256'; Hash = $hash; Path = $LiteralPath }
}

function Test-WindowsHost {
    $dotnet = Find-Tool $dotnetId
    $go = Find-Tool $goId
    $pairing = Join-Path $build 'screenbridge-pair.exe'
    $platform = @{ GOOS = 'windows'; GOARCH = 'amd64'; GOAMD64 = 'v1'; CGO_ENABLED = '0' }
    $previous = @{}
    foreach ($variable in $platform.Keys) { $previous[$variable] = [Environment]::GetEnvironmentVariable($variable, 'Process') }
    Push-Location -LiteralPath $receiver
    try {
        foreach ($variable in $platform.Keys) { [Environment]::SetEnvironmentVariable($variable, $platform[$variable], 'Process') }
        Invoke-Tool $go @('build', '-buildvcs=false', '-trimpath', '-ldflags=-s -w', '-o', $pairing, './cmd/screenbridge-pair')
    } finally {
        foreach ($variable in $platform.Keys) { [Environment]::SetEnvironmentVariable($variable, $previous[$variable], 'Process') }
        Pop-Location
    }
    Invoke-Tool $dotnet @('--version')
    $testOutput = Join-Path $build 'windows-tests'
    Invoke-Tool $dotnet @('build', $testProject, '-c', $configuration, "-p:WyseSetupAssets=$assets", "-p:ScreenBridgePairingHelper=$pairing", "-p:Version=$WindowsVersion", "-p:ArtifactsPath=$build\obj", '-o', $testOutput)
    Invoke-Tool $dotnet @((Join-Path $testOutput 'ScreenBridge.Tests.dll'))
    if ($Target -in 'Windows','All') {
        $publish = Join-Path $build 'windows'
        Invoke-Tool $dotnet @('publish', $hostProject, '-c', $configuration, '-r', 'win-x64', '--self-contained', 'true',
            '-p:PublishSingleFile=true', '-p:EnableCompressionInSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
            '-p:DebugType=None', "-p:WyseSetupAssets=$assets", "-p:ScreenBridgePairingHelper=$pairing", "-p:Version=$WindowsVersion", "-p:ArtifactsPath=$build\obj", '-o', $publish)
        $portableExe = Join-Path $publish "ScreenBridge-$WindowsVersion-Windows-x64.exe"
        Rename-Item -LiteralPath (Join-Path $publish 'ScreenBridge.exe') -NewName "ScreenBridge-$WindowsVersion-Windows-x64.exe"
        Get-Sha256Info $portableExe
        $iscc = @(
            (Get-Command ISCC.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source),
            'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
            'C:\Program Files\Inno Setup 6\ISCC.exe'
        ) | Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Leaf) } | Select-Object -First 1
        $iss = Join-Path $project 'host\installer\ScreenBridge.iss'
        if ($iscc -and (Test-Path -LiteralPath $iss -PathType Leaf)) {
            Invoke-Tool $iscc @("/DAppVersion=$WindowsVersion", "/DSourceExe=$portableExe", "/DOutputDir=$publish", $iss)
            Get-Sha256Info (Join-Path $publish "ScreenBridge-$WindowsVersion-Setup-x64.exe")
        } else {
            Write-Verbose 'ISCC.exe (Inno Setup 6) 未安装，已跳过 Setup 安装向导构建。'
        }
    }
}

function Test-Receiver {
    $go = Find-Tool $goId
    Invoke-Tool $go @('version')
    Push-Location -LiteralPath $receiver
    try {
        Invoke-Tool $go @('test', './...')
        Invoke-Tool $go @('vet', './...')
        if ($Target -in 'Receiver','All') {
            $python = @(
                'D:\Dev\Env\python314\python.exe',
                (Get-Command python -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source)
            ) | Where-Object { $_ -and $_ -notlike '*\WindowsApps\*' -and (Test-Path -LiteralPath $_ -PathType Leaf) } | Select-Object -First 1
            if (-not $python) { throw '未找到可用的 Python 解释器。' }
            Invoke-Tool $python @('--version')
            $staging = Join-Path $build 'receiver'
            New-Item -ItemType Directory -Path $staging | Out-Null
            $player = Join-Path $project 'assets\receiver\moonlight-output-final'
            $version = (Select-String -LiteralPath (Join-Path $receiver 'control') -Pattern '^Version: (\S+)$').Matches[0].Groups[1].Value
            $platform = @{ GOOS = 'linux'; GOARCH = 'amd64'; GOAMD64 = 'v1'; CGO_ENABLED = '0' }
            $previous = @{}
            foreach ($variable in $platform.Keys) { $previous[$variable] = [Environment]::GetEnvironmentVariable($variable, 'Process') }
            try {
                foreach ($variable in $platform.Keys) { [Environment]::SetEnvironmentVariable($variable, $platform[$variable], 'Process') }
                Invoke-Tool $go @('build', '-buildvcs=false', '-trimpath', "-ldflags=-s -w -X main.agentVersion=$version", '-o', (Join-Path $staging 'wyse-receiver-agent'), '.')
                Invoke-Tool $go @('build', '-buildvcs=false', '-trimpath', '-ldflags=-s -w', '-o', (Join-Path $staging 'apply-update'), './cmd/screenbridge-apply-update')
            } finally {
                foreach ($variable in $platform.Keys) { [Environment]::SetEnvironmentVariable($variable, $previous[$variable], 'Process') }
            }
            $package = Join-Path $staging "wyse-3040-receiver_${version}_amd64.deb"
            Invoke-Tool $python @((Join-Path $receiver 'build.py'), $package, $player, '--agent', (Join-Path $staging 'wyse-receiver-agent'), '--apply-update', (Join-Path $staging 'apply-update'))
            Get-Sha256Info $package
        }
    } finally {
        Pop-Location
    }
}

$ensure = 'D:\Dev\Scripts\Ensure-DevEnv.ps1'
if (-not (Test-Path -LiteralPath $ensure -PathType Leaf)) {
    Write-Verbose 'Ensure-DevEnv.ps1 不可用，使用清单中验证存在的固定工具。'
}
New-Item -ItemType Directory -Path $build -Force | Out-Null
if ($Target -in 'Verify','Receiver','All') { Test-Receiver }
if ($Target -in 'Verify','Windows','All') { Test-WindowsHost }
Write-Output $build
