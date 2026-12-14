# Publishes the NativeAOT DLL and copies it into the Python package for local testing.
# NativeAOT's linker detection calls vswhere.exe, which is not on the PATH by default.

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot

$vsInstaller = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer"
if (-not (Test-Path (Join-Path $vsInstaller "vswhere.exe"))) {
    throw "vswhere.exe not found. Install Visual Studio with the C++ build tools."
}
$env:PATH = "$vsInstaller;$env:PATH"

dotnet publish (Join-Path $root "src\HyperWard.Native") -c Release -r win-x64 -nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

$dll = Join-Path $root "src\HyperWard.Native\bin\Release\net10.0-windows\win-x64\publish\hyperward_native.dll"
$dest = Join-Path $root "python\hyperward\_bin"
New-Item -ItemType Directory -Force -Path $dest | Out-Null
Copy-Item -LiteralPath $dll -Destination $dest -Force
Write-Host "Copied hyperward_native.dll to $dest"
