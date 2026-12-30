[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Invoke-Dotnet([string[]] $Arguments) {
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($Arguments[0]) failed ($LASTEXITCODE)." }
}

function Test-RelocatedPackage([string] $Package) {
    $probe = Join-Path (Split-Path -Parent $Package) ("portable test " + [guid]::NewGuid().ToString('N'))
    $files = @('deskpilot.exe', 'deskpilot.dll', 'deskpilot.deps.json', 'deskpilot.runtimeconfig.json',
        'DeskPilot.Windowing.dll', 'Microsoft.Windows.SDK.NET.dll', 'WinRT.Runtime.dll')
    $null = New-Item -ItemType Directory -Path $probe
    try {
        foreach ($file in $files) {
            Copy-Item -LiteralPath (Join-Path $Package "bin\$file") -Destination $probe
        }
        Push-Location -LiteralPath $probe
        try {
            $raw = '{"observation":"invalid","element":3,"text":"not sent"}' | & .\deskpilot.exe type
            $status = $LASTEXITCODE
            $errorResult = $raw | ConvertFrom-Json
            if ($status -ne 2 -or $errorResult.ok -or $errorResult.error -ne 'bad_request' -or
                $errorResult.reason -ne 'bad_request') {
                throw 'The relocated executable did not reject an invalid request.'
            }
            $raw = & .\deskpilot.exe help
            if ($LASTEXITCODE -ne 0) { throw 'The relocated executable could not start.' }
            $help = $raw | ConvertFrom-Json
            if (-not $help.ok -or $help.commands.observe -notlike '*ocr*' -or -not $help.commands.restore -or
                -not $help.authorization -or -not $help.placement -or -not $help.ocr -or -not $help.commands.move -or
                -not $help.emergencyStop -or $help.keys -contains 'Escape' -or
                -not $help.commands.'move-at' -or -not $help.commands.'move-random' -or
                -not $help.pointer) { throw 'Missing JSON help.' }
            Write-Host 'PASS: relocated package help and invalid input (no desktop access)'
        }
        finally {
            Pop-Location
        }
    }
    finally {
        foreach ($file in $files) {
            [IO.File]::Delete((Join-Path $probe $file))
        }
        [IO.Directory]::Delete($probe)
    }
}

Push-Location -LiteralPath $PSScriptRoot
try {
    if ($env:OS -ne 'Windows_NT' -or -not [Environment]::Is64BitOperatingSystem -or
        (dotnet --version) -notmatch '^10\.') {
        throw 'Use Windows x64 and the .NET 10 SDK.'
    }
    $project = '.\src\DeskPilot\DeskPilot.csproj'
    $tests = '.\tests\DeskPilot.Tests\DeskPilot.Tests.csproj'
    $package = Join-Path $PSScriptRoot 'artifacts\deskpilot'
    $bin = Join-Path $package 'bin'
    Invoke-Dotnet @('build', $tests, '-c', 'Release', '--nologo', '-warnaserror', '-v:minimal')
    Invoke-Dotnet @('run', '--project', $tests, '-c', 'Release', '--no-build', '--no-launch-profile', '--', '--trajectory')
    Invoke-Dotnet @('publish', $project, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'false',
        '--no-restore', '--nologo', '-p:CopyOutputSymbolsToPublishDirectory=false', '-o', $bin)
    [IO.File]::Delete((Join-Path $bin 'DeskPilot.Windowing.pdb'))
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'SKILL.md') -Destination $package -Force
    Test-RelocatedPackage $package
    Write-Host "Ready: $package"
}
finally {
    Pop-Location
}
