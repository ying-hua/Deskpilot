[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Invoke-Dotnet([string[]] $Arguments) {
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($Arguments[0]) failed ($LASTEXITCODE)." }
}

Push-Location -LiteralPath $PSScriptRoot
try {
    if ($env:OS -ne 'Windows_NT' -or -not [Environment]::Is64BitOperatingSystem -or
        (dotnet --version) -notmatch '^10\.') {
        throw 'Use Windows x64 and the .NET 10 SDK.'
    }
    $project = '.\src\DeskPilot.Indicator\DeskPilot.Indicator.csproj'
    $tests = '.\tests\Windowing\DeskPilot.Windowing.Tests.csproj'
    $output = Join-Path $PSScriptRoot 'artifacts\deskpilot-indicator'
    $exe = Join-Path $output 'DeskPilot.Indicator.exe'
    $preview = Join-Path $PSScriptRoot 'artifacts\deskpilot-indicator-preview.png'
    Invoke-Dotnet @('publish', $project, '-c', 'Release', '--nologo', '-warnaserror', '-v:minimal',
        '-p:CopyOutputSymbolsToPublishDirectory=false', '-o', $output)
    Invoke-Dotnet @('build', $tests, '-c', 'Release', '--nologo', '-warnaserror', '-v:minimal')
    Invoke-Dotnet @('run', '--project', $tests, '-c', 'Release', '--no-build', '--no-launch-profile', '--', '--indicator')
    Get-FileHash -LiteralPath $exe, $preview -Algorithm SHA256 | ForEach-Object {
        Write-Host "SHA256 $($_.Hash)  $($_.Path)"
    }
}
finally {
    Pop-Location
}
