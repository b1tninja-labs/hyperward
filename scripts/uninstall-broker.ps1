<#
.SYNOPSIS
  Removes the HyperWard broker service installed by install-broker.ps1. See docs\deployment.md.

.DESCRIPTION
  Needs an elevated PowerShell (except with -WhatIf). It stops and deletes the service, removes the virtual account from
  Hyper-V Administrators and deletes the install directory. The config, audit and state directories are KEPT unless
  -RemoveData is given: the audit file is the record of what the agents did, and a removal that deletes it is a decision.

.PARAMETER RemoveData
  Also delete the data directory (config, audit log, disk ownership file). Not reversible.

.EXAMPLE
  .\scripts\uninstall-broker.ps1 -WhatIf
  .\scripts\uninstall-broker.ps1
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$ServiceName = 'hyperward-broker',
    [string]$PipeName = 'hyperward-broker',
    [string]$InstallDir = (Join-Path $env:ProgramFiles 'HyperWard\Broker'),
    [string]$DataDir = (Join-Path $env:ProgramData 'HyperWard\Broker'),
    [switch]$RemoveData
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'broker-deploy-common.ps1')

if (-not (Test-BrokerServiceName $ServiceName)) { throw "ServiceName '$ServiceName' is not a valid name." }
$layout = Get-BrokerLayout -ServiceName $ServiceName -InstallDir $InstallDir -DataDir $DataDir -PipeName $PipeName
$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    if ($WhatIfPreference) { Write-Warning 'Not elevated: reporting only.' }
    else { throw 'Run this from an elevated PowerShell.' }
}

# Refuse to delete a directory that is not what the installer made: a typo in -InstallDir must not remove something else.
foreach ($p in @($InstallDir, $DataDir)) {
    $leaf = Split-Path -Leaf $p
    if ($leaf -ne 'Broker' -or (Split-Path -Leaf (Split-Path -Parent $p)) -ne 'HyperWard') {
        throw "$p does not end in HyperWard\Broker; refusing to delete it. Remove a custom location by hand."
    }
}

# Remove-Item -Recurse through a junction or symbolic link would act on the target, so a link in either path is refused.
$linkProblems = @()
foreach ($p in @($InstallDir, $DataDir)) { $linkProblems += @(Get-BrokerLinkProblems $p) }
if ($linkProblems.Count -gt 0) { throw ("Refusing to uninstall; nothing was changed:`n  " + ($linkProblems -join "`n  ")) }

$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($service) {
    if ($PSCmdlet.ShouldProcess($ServiceName, 'stop the service')) {
        if ($service.Status -ne 'Stopped') {
            Stop-Service -Name $ServiceName -Force
            $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
        }
    }
    if ($PSCmdlet.ShouldProcess($ServiceName, 'delete the service')) {
        & sc.exe delete $ServiceName | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "sc delete $ServiceName failed ($LASTEXITCODE)" }
    }
}
else {
    Write-Host "No service named $ServiceName."
}

$group = Get-HyperVAdministratorsName
if ($PSCmdlet.ShouldProcess($group, "remove $($layout.ServiceAccount) from the local group")) {
    $members = & net.exe localgroup $group
    if ($members -match [regex]::Escape($layout.ServiceAccount)) {
        & net.exe localgroup $group $layout.ServiceAccount /delete | Out-Null
    }
}

if ((Test-Path -LiteralPath $layout.InstallDir) -and $PSCmdlet.ShouldProcess($layout.InstallDir, 'delete the install directory')) {
    Remove-Item -LiteralPath $layout.InstallDir -Recurse -Force
    $parent = Split-Path -Parent $layout.InstallDir
    if ((Test-Path -LiteralPath $parent) -and -not (Get-ChildItem -LiteralPath $parent -Force)) { Remove-Item -LiteralPath $parent -Force }
}

if (Test-Path -LiteralPath $layout.DataDir) {
    if ($RemoveData) {
        if ($PSCmdlet.ShouldProcess($layout.DataDir, 'delete the config, audit log and ownership file (not reversible)')) {
            Remove-Item -LiteralPath $layout.DataDir -Recurse -Force
            $parent = Split-Path -Parent $layout.DataDir
            if ((Test-Path -LiteralPath $parent) -and -not (Get-ChildItem -LiteralPath $parent -Force)) { Remove-Item -LiteralPath $parent -Force }
        }
    }
    else {
        Write-Host "Kept $($layout.DataDir) (config, audit log, ownership file). Pass -RemoveData to delete it."
    }
}
