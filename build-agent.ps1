[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Invoke-Dotnet([string[]] $Arguments) {
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($Arguments[0]) failed ($LASTEXITCODE)." }
}

$project = Join-Path $PSScriptRoot 'src\DeskPilot.Agent\DeskPilot.Agent.csproj'
$tests = Join-Path $PSScriptRoot 'tests\DeskPilot.Agent.Tests\DeskPilot.Agent.Tests.csproj'
$work = Join-Path $PSScriptRoot 'tests\DeskPilot.Agent.Tests\obj'
$cache = Join-Path $work 'packages'
$build = Join-Path $work 'build'
$stage = Join-Path $build 'staging'
$runner = Join-Path $build 'bin\DeskPilot.Agent.Tests\release_win-x64\DeskPilot.Agent.Tests.exe'
$package = Join-Path $PSScriptRoot 'artifacts\deskpilot-agent'
$apphost = Join-Path $package 'deskpilot-agent.exe'
$oldCache = $env:NUGET_HTTP_CACHE_PATH
$oldTelemetry = $env:DOTNET_CLI_TELEMETRY_OPTOUT

Push-Location -LiteralPath $PSScriptRoot
try {
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:NUGET_HTTP_CACHE_PATH = Join-Path $work 'http'
    if ($env:OS -ne 'Windows_NT' -or -not [Environment]::Is64BitOperatingSystem -or
        (dotnet --version) -notmatch '^10\.') {
        throw 'Use Windows x64 and the .NET 10 SDK.'
    }

    Invoke-Dotnet @('restore', $tests, '--artifacts-path', $build, '--packages', $cache,
        '--source', 'https://api.nuget.org/v3/index.json', '--nologo', '-v:minimal')
    $options = @('--artifacts-path', $build, '-c', 'Release', '--no-restore', '--nologo', '-v:minimal',
        '-p:DebugType=None', '-p:DebugSymbols=false')
    Invoke-Dotnet (@('build', $tests, '--no-incremental', '-warnaserror') + $options)
    & $runner
    if ($LASTEXITCODE -ne 0) { throw 'Isolated MCP protocol tests failed.' }

    Invoke-Dotnet (@('publish', $project, '-r', 'win-x64', '--self-contained', 'false', '--no-build',
        '-p:CopyOutputSymbolsToPublishDirectory=false', '-o', $stage) + $options)

    # Publish also stages the referenced CLI apphost and symbols. Only deliver the MCP entry and runtime.
    $files = @(
        'DeskPilot.Agent.dll', 'DeskPilot.Agent.deps.json', 'DeskPilot.Agent.runtimeconfig.json',
        'deskpilot.dll', 'DeskPilot.Windowing.dll', 'Microsoft.Windows.SDK.NET.dll', 'WinRT.Runtime.dll',
        'ModelContextProtocol.Core.dll', 'Microsoft.Extensions.AI.Abstractions.dll',
        'Microsoft.Extensions.DependencyInjection.Abstractions.dll', 'Microsoft.Extensions.Logging.Abstractions.dll',
        'System.Diagnostics.DiagnosticSource.dll'
    )
    $expected = $files + @('deskpilot-agent.exe', 'THIRD-PARTY.txt', 'DOTNET-NOTICES.txt')
    $null = [IO.Directory]::CreateDirectory($package)
    foreach ($item in Get-ChildItem -LiteralPath $package -Force) {
        if ($item.PSIsContainer -or $item.Name -notin $expected -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Unexpected existing files in artifacts\deskpilot-agent. Use a clean package directory.'
        }
    }
    foreach ($file in $files) {
        Copy-Item -LiteralPath (Join-Path $stage $file) -Destination $package -Force
    }
    Copy-Item -LiteralPath (Join-Path $stage 'DeskPilot.Agent.exe') -Destination $apphost -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'src\DeskPilot.Agent\THIRD-PARTY.txt') -Destination $package -Force
    Copy-Item -LiteralPath (Join-Path $cache 'system.diagnostics.diagnosticsource\11.0.1\THIRD-PARTY-NOTICES.TXT') `
        -Destination (Join-Path $package 'DOTNET-NOTICES.txt') -Force

    & $runner --probe $apphost
    if ($LASTEXITCODE -ne 0) { throw 'Published stdio discovery failed.' }
    Write-Host "Ready: $apphost"
}
finally {
    $env:NUGET_HTTP_CACHE_PATH = $oldCache
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = $oldTelemetry
    Pop-Location
}
