<#
.SYNOPSIS
    Builds rdpvm_ffi.dll from an rdpkit checkout and copies it beside the GUI.
.DESCRIPTION
    The console window of hyperward-gui loads rdpvm_ffi.dll from its own directory. The DLL is rdpkit's (tools\rdpvm-ffi), is not in
    this repository and must not be committed to it. This runs `cargo build --release` there and copies the one file. It connects to
    nothing and changes nothing in Hyper-V.
.PARAMETER RdpkitPath
    The root of an rdpkit checkout that has tools\rdpvm-ffi.
.PARAMETER Destination
    The directory of hyperward-gui.exe. Default: the GUI's build output for -Configuration in this repository.
.PARAMETER Configuration
    Which GUI build output to copy to when -Destination is not given.
.PARAMETER TargetDir
    Cargo's target directory. Default: CARGO_TARGET_DIR, else rdpvm-target in the temp directory, so no build tree lands in either
    checkout.
.EXAMPLE
    scripts\build-console-dll.ps1 -RdpkitPath D:\code\rdpkit
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$RdpkitPath,
    [string]$Destination,
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug',
    [string]$TargetDir
)

$ErrorActionPreference = 'Stop'
$manifest = Join-Path $RdpkitPath 'tools\rdpvm-ffi\Cargo.toml'
if (-not (Test-Path -LiteralPath $manifest)) {
    throw "No tools\rdpvm-ffi\Cargo.toml under '$RdpkitPath'. Give an rdpkit checkout that has the C ABI crate."
}

if (-not $Destination) {
    $Destination = Join-Path (Split-Path $PSScriptRoot -Parent) "src\HyperWard.Gui\bin\$Configuration\net10.0-windows"
}

if (-not $TargetDir) {
    $TargetDir = if ($env:CARGO_TARGET_DIR) { $env:CARGO_TARGET_DIR } else { Join-Path ([IO.Path]::GetTempPath()) 'rdpvm-target' }
}

cargo build --release --locked --manifest-path $manifest --target-dir $TargetDir
if ($LASTEXITCODE -ne 0) {
    throw "cargo build failed with exit code $LASTEXITCODE."
}

New-Item -ItemType Directory -Force -Path $Destination | Out-Null
$dll = Join-Path $TargetDir 'release\rdpvm_ffi.dll'
Copy-Item -LiteralPath $dll -Destination $Destination -Force
$copied = Join-Path $Destination 'rdpvm_ffi.dll'
Write-Host "Copied $copied (SHA-256 $((Get-FileHash -LiteralPath $copied -Algorithm SHA256).Hash))."
