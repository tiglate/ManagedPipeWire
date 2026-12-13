#!/usr/bin/env pwsh

$action = if ($args.Count -gt 0) { $args[0] } else { 'help' }
$arguments = @($args | Select-Object -Skip 1)
$configuration = if ($env:CONFIGURATION) { $env:CONFIGURATION } else { 'Debug' }

function Show-Usage {
    Write-Output 'Usage: ./make.ps1 {build|test|format|pack|clean|help} [arguments]'
    Write-Output 'Set CONFIGURATION=Release to override the default Debug configuration.'
}

switch -CaseSensitive ($action) {
    { $_ -cin 'help', '-h', '--help' } {
        Show-Usage
        exit 0
    }
    { $_ -cin 'build', 'test', 'clean' } {
        $command = @($action, 'ManagedPipeWire.slnx', '--configuration', $configuration) + $arguments
    }
    'pack' {
        $command = @('pack', 'src/ManagedPipeWire/ManagedPipeWire.csproj', '--configuration', $configuration) + $arguments
    }
    'format' {
        $command = @('format', 'whitespace', 'ManagedPipeWire.slnx') + $arguments
    }
    default {
        Show-Usage
        exit 2
    }
}

Push-Location $PSScriptRoot
try {
    & dotnet @command
    exit $LASTEXITCODE
}
finally {
    Pop-Location
}
