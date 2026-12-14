# Publishes hyperward-agent with NativeAOT (one self-contained exe, no .NET needed in the guest)
# and copies it to <fixtures>\agent, where prepare-guest.ps1 picks it up.

param(
    [string]$Fixtures = $env:HYPERWARD_FIXTURES
)

$ErrorActionPreference = 'Stop'
if (-not $Fixtures) { throw 'Pass -Fixtures or set HYPERWARD_FIXTURES (for example M:\hw\fixtures).' }
$root = Split-Path -Parent $PSScriptRoot

# NativeAOT's linker detection calls vswhere.exe, which is not on the PATH by default.
$vsInstaller = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer"
if (-not (Test-Path (Join-Path $vsInstaller 'vswhere.exe'))) {
    throw 'vswhere.exe not found. Install Visual Studio with the C++ build tools.'
}
$env:PATH = "$vsInstaller;$env:PATH"

dotnet publish (Join-Path $root 'src\HyperWard.Agent') -c Release -r win-x64 -nologo
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }

$exe = Join-Path $root 'src\HyperWard.Agent\bin\Release\net10.0-windows\win-x64\publish\hyperward-agent.exe'
$dest = Join-Path $Fixtures 'agent'
New-Item -ItemType Directory -Force -Path $dest | Out-Null
Copy-Item -LiteralPath $exe -Destination $dest -Force
Write-Host "Copied hyperward-agent.exe to $dest"
