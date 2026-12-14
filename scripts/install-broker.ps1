<#
.SYNOPSIS
  Installs the HyperWard broker as a Windows service. See docs\deployment.md.

.DESCRIPTION
  Needs an elevated PowerShell (except with -WhatIf, which only reports what it would do). Nothing is registered until
  every check has passed. In order:
    1. validates -InstallDir and -DataDir (end in HyperWard\Broker, fixed local drive, no links in the path) and the inputs;
    2. publishes the broker (or takes a published folder with -SourceDir);
    3. with -Reinstall: stops the old service (it stays registered for now) and moves the old install directory aside;
    4. creates the admin-only install directory and copies the broker into it;
    5. creates the config, audit and state directories under C:\ProgramData\HyperWard\Broker with protected ACLs:
       Administrators and SYSTEM full control, the service account read-only on config and modify on audit and state,
       nobody else anything; copies your broker config (-ConfigFile) into the config directory;
    6. runs the read-only ACL check on that final layout, the way the broker will (ConfigLoader, CliVhdInspector);
    7. only then registers the service (default account NT SERVICE\hyperward-broker, a virtual account, added to Hyper-V
       Administrators; or -Account LocalSystem), with a dependency on vmms, delayed automatic start and restart-on-failure.
  If any step fails, what this run created is rolled back (the service, the group membership, the directories it
  created, the config it replaced) and the script says what it did. Data that existed before is never deleted. It does
  not start the service unless you pass -Start. Run with -WhatIf first.

.PARAMETER ConfigFile
  The broker config (callers, tiers, paths). Required on a first install; an existing installed config is kept when omitted.
  It is copied, not moved, and parsed as JSON first; edit the installed copy only from an elevated shell. An installed
  config that this replaces is kept next to it as broker.json.before-<time>.

.PARAMETER SourceDir
  A folder that already holds a published broker (hyperward-broker.exe and its files). Omit to run dotnet publish.

.PARAMETER Account
  VirtualAccount (default): NT SERVICE\<ServiceName>, in Hyper-V Administrators. LocalSystem: no group change, far wider rights.

.PARAMETER Reinstall
  Replace an existing service of this name. The old service is stopped and its binaries moved aside first, but it is
  deleted only after the new layout has passed every check, just before the new one is registered. If anything fails
  the old binaries are put back and the old service is restarted (re-registered from its recorded command line if it had
  already been deleted). Config, audit and state are kept.

.EXAMPLE
  .\scripts\install-broker.ps1 -ConfigFile .\broker.json -WhatIf
  .\scripts\install-broker.ps1 -ConfigFile .\broker.json -Start
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$ConfigFile,
    [string]$SourceDir,
    [string]$VhdkitCli,
    [ValidateSet('VirtualAccount', 'LocalSystem')][string]$Account = 'VirtualAccount',
    [string]$ServiceName = 'hyperward-broker',
    [string]$PipeName = 'hyperward-broker',
    [string]$InstallDir = (Join-Path $env:ProgramFiles 'HyperWard\Broker'),
    [string]$DataDir = (Join-Path $env:ProgramData 'HyperWard\Broker'),
    [switch]$Reinstall,
    [switch]$Start
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'broker-deploy-common.ps1')

# --- Helpers that change the machine (only called from the mutation region below) ------------------------------------
function Wait-ServiceGone {
    param([string]$Name, [int]$Seconds = 15)
    for ($i = 0; $i -lt $Seconds; $i++) {
        if (-not (Get-Service -Name $Name -ErrorAction SilentlyContinue)) { return $true }
        Start-Sleep -Seconds 1
    }
    $false
}

function Remove-BrokerService {
    param([string]$Name)
    $svc = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if (-not $svc) { return }
    if ($svc.Status -ne 'Stopped') { Stop-Service -Name $Name -Force; $svc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30)) }
    & sc.exe delete $Name | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "sc delete $Name failed ($LASTEXITCODE)" }
    if (-not (Wait-ServiceGone $Name)) { throw "service $Name is marked for deletion but still present (a handle is open to it; close services.msc and Get-Service sessions)" }
}

function Register-BrokerService {
    <# The only place a service is created. The main flow calls it once, after every check has passed; the rollback of a
       -Reinstall calls it to put the old service back. #>
    param([string]$Name, [string]$BinaryPath, [string]$ObjectName)
    # New-Service takes the command line verbatim; sc.exe would need its quoting re-escaped by Windows PowerShell 5.1.
    New-Service -Name $Name -BinaryPathName $BinaryPath -DisplayName 'HyperWard broker' `
        -Description 'Policy-checked access to Hyper-V for AI agents and tools. See docs\deployment.md.' `
        -StartupType Automatic -DependsOn 'vmms' | Out-Null
    & sc.exe config $Name start= delayed-auto | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "sc config $Name start= delayed-auto failed ($LASTEXITCODE)" }
    if ($ObjectName) {
        & sc.exe config $Name obj= $ObjectName | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "could not set the service account to $ObjectName" }
    }
    & sc.exe @(Get-BrokerRecoveryArguments $Name) | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "sc failure $Name failed ($LASTEXITCODE)" }
    & sc.exe failureflag $Name 1 | Out-Null
}

function Undo-BrokerInstall {
    <# Rolls back what this run did, newest first, and returns lines saying what happened. Only things recorded in $State
       (all created by this run) are touched; a directory that existed before is never removed. Each step is attempted
       even if an earlier one failed. #>
    param($State, $Layout, [string]$ServiceName, [string]$GroupAccount)
    $script:undoLog = @()
    $try = {
        param([string]$What, [scriptblock]$Do)
        try { & $Do; $script:undoLog += $What } catch { $script:undoLog += "COULD NOT $What : $($_.Exception.Message)" }
    }
    if ($State.ServiceCreated) { & $try "remove the new service $ServiceName" { Remove-BrokerService $ServiceName } }
    if ($State.GroupAdded) { & $try "remove $GroupAccount from the local group $($State.Group)" { & net.exe localgroup $State.Group $GroupAccount /delete | Out-Null } }
    if ($State.ConfigBackup) {
        & $try "put the previous config back ($($Layout.ConfigFile))" { Move-Item -LiteralPath $State.ConfigBackup -Destination $Layout.ConfigFile -Force }
    }
    elseif ($State.ConfigCopied) {
        & $try 'remove the config this run copied' { if (Test-Path -LiteralPath $Layout.ConfigFile) { Remove-Item -LiteralPath $Layout.ConfigFile -Force } }
    }
    foreach ($d in @($State.CreatedData | Sort-Object { $_.Length } -Descending)) {
        if (Test-Path -LiteralPath $d) { & $try "remove the data directory this run created ($d)" { Remove-Item -LiteralPath $d -Recurse -Force } }
    }
    if ($State.InstallDirCreated -and (Test-Path -LiteralPath $Layout.InstallDir)) {
        & $try "remove the install directory this run created ($($Layout.InstallDir))" { Remove-Item -LiteralPath $Layout.InstallDir -Recurse -Force }
    }
    foreach ($d in @($State.CreatedParents | Sort-Object { $_.Length } -Descending)) {
        if ((Test-Path -LiteralPath $d) -and -not (Get-ChildItem -LiteralPath $d -Force)) { & $try "remove the empty directory this run created ($d)" { Remove-Item -LiteralPath $d -Force } }
    }
    if ($State.InstallBackup -and (Test-Path -LiteralPath $State.InstallBackup)) {
        & $try "put the previous install directory back ($($Layout.InstallDir))" { Move-Item -LiteralPath $State.InstallBackup -Destination $Layout.InstallDir }
    }
    if ($State.OldServiceDeleted) {
        & $try "re-register the old service from its recorded command line (standard recovery settings; check sc.exe qc $ServiceName)" {
            Register-BrokerService -Name $ServiceName -BinaryPath $State.OldImagePath -ObjectName $State.OldObjectName
        }
    }
    if ($State.OldWasRunning -and (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue)) {
        & $try 'restart the old service' { Start-Service -Name $ServiceName }
    }
    $script:undoLog
}

# --- 1. Validate: read-only, safe to run unelevated -----------------------------------------------------------------
if (-not (Test-BrokerServiceName $ServiceName)) { throw "ServiceName '$ServiceName' must be letters, digits, '.', '_' or '-' (at most 64)." }
if (-not (Test-BrokerPipeName $PipeName)) { throw "PipeName '$PipeName' must be letters, digits, '.', '_' or '-' (at most 64) and must not end in '-admin': the operator pipe is <name>-admin." }
$pathProblems = @()
foreach ($pair in @(@('InstallDir', $InstallDir), @('DataDir', $DataDir))) {
    foreach ($m in @(Get-BrokerPathProblems $pair[1])) { $pathProblems += "-$($pair[0]): $m" }
}
if ($pathProblems.Count -eq 0 -and $DataDir.TrimEnd('\') -eq $InstallDir.TrimEnd('\')) { $pathProblems += '-InstallDir and -DataDir are the same directory' }
if ($pathProblems.Count -gt 0) { throw ("Refusing to install; nothing was changed:`n  " + ($pathProblems -join "`n  ")) }
$InstallDir = $InstallDir.TrimEnd('\')
$DataDir = $DataDir.TrimEnd('\')

$layout = Get-BrokerLayout -ServiceName $ServiceName -InstallDir $InstallDir -DataDir $DataDir -PipeName $PipeName
$repo = Split-Path -Parent $PSScriptRoot
$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
$elevated = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $elevated) {
    if ($WhatIfPreference) { Write-Warning 'Not elevated: reporting only. The real run needs an elevated PowerShell.' }
    else { throw 'Run this from an elevated PowerShell. It writes under Program Files, creates a service and changes a local group.' }
}

$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existing -and -not $Reinstall) {
    throw "Service '$ServiceName' already exists (status $($existing.Status)). Pass -Reinstall to replace it (config, audit and state are kept), or run uninstall-broker.ps1."
}
$haveConfig = Test-Path -LiteralPath $layout.ConfigFile
if ($ConfigFile) {
    if (-not (Test-Path -LiteralPath $ConfigFile -PathType Leaf)) { throw "ConfigFile $ConfigFile does not exist." }
    try { $parsed = Get-Content -LiteralPath $ConfigFile -Raw | ConvertFrom-Json } catch { throw "ConfigFile $ConfigFile is not valid JSON: $($_.Exception.Message)" }
    if (-not ($parsed.PSObject.Properties.Name -contains 'callers') -or -not $parsed.callers) { throw "ConfigFile $ConfigFile has no 'callers': a broker with no callers refuses everyone." }
    if ($parsed.PSObject.Properties.Name -contains 'vhdkit_cli' -and $parsed.vhdkit_cli -and -not $parsed.vhdkit_cli.StartsWith($InstallDir, [StringComparison]::OrdinalIgnoreCase)) {
        Write-Warning "vhdkit_cli is $($parsed.vhdkit_cli), outside $InstallDir. The broker refuses a reader it could not trust; pass -VhdkitCli to have a copy installed and point the config at it."
    }
}
elseif (-not $haveConfig) {
    throw "No config: pass -ConfigFile (the installed copy $($layout.ConfigFile) does not exist yet)."
}
if ($VhdkitCli -and -not (Test-Path -LiteralPath $VhdkitCli -PathType Leaf)) { throw "VhdkitCli $VhdkitCli does not exist." }
if ($SourceDir) {
    if (-not (Test-Path -LiteralPath (Join-Path $SourceDir 'hyperward-broker.exe'))) { throw "SourceDir $SourceDir has no hyperward-broker.exe." }
    $SourceDir = Resolve-BrokerSourceDir $SourceDir
    $src = $SourceDir + '\'
    if ($src.StartsWith($InstallDir + '\', [StringComparison]::OrdinalIgnoreCase)) { throw "SourceDir $SourceDir is inside the install directory, which this run replaces; publish elsewhere." }
}

$serviceSid = if ($Account -eq 'VirtualAccount') { Get-BrokerServiceSid $ServiceName } else { $null }
$group = Get-HyperVAdministratorsName
$binaryPath = Get-BrokerBinaryPath $layout

Write-Host "Service     : $ServiceName as $(if ($Account -eq 'LocalSystem') { 'LocalSystem' } else { "$($layout.ServiceAccount) ($serviceSid)" })"
Write-Host "Binaries    : $($layout.InstallDir)"
Write-Host "Config      : $($layout.ConfigFile)"
Write-Host "Audit       : $($layout.AuditFile)"
Write-Host "Ownership   : $($layout.OwnershipFile)"
Write-Host "Command line: $binaryPath"
Write-Host 'Path checks passed: fixed local drive, no links, ends in HyperWard\Broker. The service is registered last, after the ACL check; a failure before that rolls back what this run created.'

# State of what this run did, so a failure can be undone and described.
$state = @{
    CreatedParents = @(); CreatedData = @(); InstallDirCreated = $false; InstallBackup = $null
    ConfigBackup = $null; ConfigCopied = $false
    OldWasRunning = $false; OldImagePath = $null; OldObjectName = $null; OldServiceDeleted = $false
    ServiceCreated = $false; GroupAdded = $false; Group = $group
}
$stage = $null
try {
    # --- 2. Binaries: publish (no machine state changes) ------------------------------------------------------------
    if (-not $SourceDir) {
        $stage = Join-Path ([IO.Path]::GetTempPath()) ('hyperward-broker-publish-' + [guid]::NewGuid().ToString('N'))
        if ($PSCmdlet.ShouldProcess($stage, 'dotnet publish the broker (framework-dependent, win-x64)')) {
            & dotnet publish (Join-Path $repo 'src\HyperWard.Broker') -c Release -r win-x64 --self-contained false -o $stage --nologo -v quiet
            if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }
            $SourceDir = $stage
            if (-not (Test-Path -LiteralPath (Join-Path $SourceDir 'hyperward-broker.exe'))) { throw 'dotnet publish produced no hyperward-broker.exe' }
        }
    }

    try {
        # --- 3. Reinstall: stop the old service (it stays registered until the new layout has passed) ---------------
        if ($existing -and $Reinstall) {
            if ($PSCmdlet.ShouldProcess($ServiceName, 'record and stop the existing service (it is deleted only after every check passes)')) {
                $reg = Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName"
                $state.OldImagePath = $reg.ImagePath
                $state.OldObjectName = if ($reg.ObjectName -and $reg.ObjectName -ne 'LocalSystem') { $reg.ObjectName } else { $null }
                if ($existing.Status -ne 'Stopped') {
                    $state.OldWasRunning = $true
                    Stop-Service -Name $ServiceName -Force
                    $existing.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
                }
            }
        }

        # --- 4. Install directory: aside, create, ACL, copy ---------------------------------------------------------
        if ((Test-Path -LiteralPath $layout.InstallDir) -and $PSCmdlet.ShouldProcess($layout.InstallDir, 'move the existing install directory aside (restored if anything fails, deleted when the install succeeds)')) {
            $state.InstallBackup = $layout.InstallDir + '.before-' + (Get-Date -Format 'yyyyMMddHHmmss')
            Move-Item -LiteralPath $layout.InstallDir -Destination $state.InstallBackup
        }
        if ($PSCmdlet.ShouldProcess($layout.InstallDir, "create the install directory with a protected ACL (Administrators and SYSTEM full$(if ($serviceSid) { "; $($layout.ServiceAccount) read and execute" }))")) {
            $state.CreatedParents = @(Get-MissingDirectories $layout.InstallDir | Where-Object { $_ -ne $layout.InstallDir })
            New-Item -ItemType Directory -Force -Path $layout.InstallDir | Out-Null
            $state.InstallDirCreated = $true
            Set-BrokerDirectoryAcl -Path $layout.InstallDir -Spec (New-BrokerAclSpec -Kind Install -ServiceSid $serviceSid)
        }
        if ($PSCmdlet.ShouldProcess($layout.InstallDir, 'copy the broker into it')) {
            Copy-BrokerPublishedFiles -Source $SourceDir -Destination $layout.InstallDir
            if ($VhdkitCli) { Copy-Item -LiteralPath $VhdkitCli -Destination (Join-Path $layout.InstallDir 'vhdkit-cli.exe') -Force }
        }

        # --- 5. Data directories and ACLs --------------------------------------------------------------------------
        foreach ($d in @(@('Config', $layout.ConfigDir), @('Audit', $layout.AuditDir), @('State', $layout.StateDir))) {
            if ($PSCmdlet.ShouldProcess($d[1], "create with a protected ACL (Administrators and SYSTEM full$(if ($serviceSid) { "; $($layout.ServiceAccount) $(if ($d[0] -eq 'Config') { 'read-only' } else { 'modify' })" }))")) {
                $state.CreatedData = @(@($state.CreatedData) + @(Get-MissingDirectories $d[1]) | Select-Object -Unique)
                New-Item -ItemType Directory -Force -Path $d[1] | Out-Null
                Set-BrokerDirectoryAcl -Path $d[1] -Spec (New-BrokerAclSpec -Kind $d[0] -ServiceSid $serviceSid)
            }
        }
        # The data directory itself: only administrators and SYSTEM may rename or replace the three directories below it.
        if ($PSCmdlet.ShouldProcess($layout.DataDir, 'protect the data directory (Administrators and SYSTEM full, the service account read and traverse)')) {
            Set-BrokerDirectoryAcl -Path $layout.DataDir -Spec @(New-BrokerAclSpec -Kind Config -ServiceSid $serviceSid)
        }
        if ($ConfigFile -and $PSCmdlet.ShouldProcess($layout.ConfigFile, "copy $ConfigFile there (an installed config is kept as broker.json.before-<time>)")) {
            if (Test-Path -LiteralPath $layout.ConfigFile) {
                $backup = $layout.ConfigFile + '.before-' + (Get-Date -Format 'yyyyMMddHHmmss')
                Copy-Item -LiteralPath $layout.ConfigFile -Destination $backup
                $state.ConfigBackup = $backup # recorded only once it exists, so a rollback never tries to restore a copy that was not made
            }
            $state.ConfigCopied = $true
            Copy-Item -LiteralPath $ConfigFile -Destination $layout.ConfigFile -Force
            $configAcl = Get-Acl -LiteralPath $layout.ConfigFile
            $configAcl.SetOwner((New-Object Security.Principal.SecurityIdentifier('S-1-5-32-544')))
            Set-Acl -LiteralPath $layout.ConfigFile -AclObject $configAcl
        }

        # --- 6. The ACL check on the final layout: nothing is registered unless this passes -------------------------
        if ($PSCmdlet.ShouldProcess($layout.InstallDir, 'run the read-only ACL check on the final layout (binaries and every ancestor, config, audit, state)')) {
            $problems = @(Get-BrokerInstallProblems -Layout $layout -ServiceSid $serviceSid -CheckVhdkit ([bool]$VhdkitCli))
            if ($problems.Count -gt 0) {
                Write-Warning 'The broker would refuse to start, or warn, because of:'
                $problems | ForEach-Object { Write-Warning "  $_" }
                throw 'the ACL check failed (see the findings above); a writable ancestor of -InstallDir is the usual cause: choose a directory under Program Files'
            }
            Write-Host 'ACL check passed: only Administrators, SYSTEM and (where intended) the service account can change the binaries, the config or the audit and state directories.'
        }

        # --- 7. Register (the first and only point where a service is created) ------------------------------------
        if ($existing -and $Reinstall -and $PSCmdlet.ShouldProcess($ServiceName, 'delete the old service')) {
            Remove-BrokerService $ServiceName
            $state.OldServiceDeleted = $true
        }
        if ($PSCmdlet.ShouldProcess($ServiceName, "create the service: $binaryPath; delayed automatic start, restart after 5 s, 30 s, 2 min, reset after a day, also on a non-zero exit code")) {
            $state.ServiceCreated = $true
            Register-BrokerService -Name $ServiceName -BinaryPath $binaryPath -ObjectName $(if ($Account -eq 'VirtualAccount') { $layout.ServiceAccount })
        }
        if ($Account -eq 'VirtualAccount' -and $PSCmdlet.ShouldProcess($group, "add $($layout.ServiceAccount) to the local group")) {
            $members = & net.exe localgroup $group
            if (-not ($members -match [regex]::Escape($layout.ServiceAccount))) {
                & net.exe localgroup $group $layout.ServiceAccount /add | Out-Null
                if ($LASTEXITCODE -ne 0) { throw "could not add $($layout.ServiceAccount) to $group" }
                $state.GroupAdded = $true
            }
        }
    }
    catch {
        $reason = $_.Exception.Message
        Write-Warning "INSTALL FAILED: $reason"
        Write-Warning 'Rolling back what this run did (anything that existed before it is kept):'
        $actions = @(Undo-BrokerInstall -State $state -Layout $layout -ServiceName $ServiceName -GroupAccount $layout.ServiceAccount)
        if ($actions.Count -eq 0) { Write-Warning '  nothing had been changed yet.' }
        $actions | ForEach-Object { Write-Warning "  $_" }
        $left = @($actions | Where-Object { $_ -like 'COULD NOT*' })
        if ($state.OldServiceDeleted) {
            $restored = (@($actions | Where-Object { $_ -like 're-register the old service*' }).Count -gt 0)
            if ($restored) { Write-Warning 'The previous service was deleted before the failure and has been registered again from its recorded command line; verify it with sc.exe qc.' }
            else { Write-Warning 'The previous service was deleted before the failure and is NOT registered now: re-run install-broker.ps1 once the cause is fixed.' }
        }
        elseif ($existing -and $Reinstall) { Write-Warning 'The previous service was never deleted; it is still registered.' }
        Write-Warning 'Not undone: ACL tightening on data directories that already existed (it only removes access).'
        if ($left.Count -gt 0) { Write-Warning 'Some rollback steps failed (marked COULD NOT above); finish them by hand.' }
        throw "Install failed and was rolled back: $reason"
    }
}
finally {
    if ($stage -and (Test-Path -LiteralPath $stage)) { Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue }
}

# The install is complete: the previous binaries are no longer needed.
if ($state.InstallBackup -and (Test-Path -LiteralPath $state.InstallBackup)) {
    try { Remove-Item -LiteralPath $state.InstallBackup -Recurse -Force } catch { Write-Warning "Could not delete the previous install directory $($state.InstallBackup): $($_.Exception.Message)" }
}
if ($state.ConfigBackup) { Write-Host "The previous config was kept as $($state.ConfigBackup)" }

# --- 8. Start (a failure here leaves a fully checked install in place) ------------------------------------------------
if ($Start -and $PSCmdlet.ShouldProcess($ServiceName, 'start the service')) {
    try {
        Start-Service -Name $ServiceName
        (Get-Service -Name $ServiceName).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
        Write-Host "Service $ServiceName is Running."
    }
    catch {
        Write-Warning "The install is complete and passed its checks, but the service did not start: $($_.Exception.Message). See 'If it does not start' in docs\deployment.md."
    }
}

# --- 9. Summary -----------------------------------------------------------------------------------------------------
$exe = '& "{0}"' -f $layout.Exe
Write-Host ''
Write-Host "Pipe (callers)  : $($layout.PipePath)       set HYPERWARD_BROKER_PIPE=$PipeName for the MCP server and Python client"
Write-Host "Pipe (operator) : $($layout.AdminPipePath)   exists only when some caller in the config has 'approval'; elevated Administrators only"
Write-Host ''
Write-Host 'Operator commands (elevated PowerShell):'
Write-Host "  Start-Service $ServiceName ; Get-Service $ServiceName"
Write-Host "  $exe --pending --pipe $PipeName"
Write-Host "  $exe --approve <id> --pipe $PipeName"
Write-Host "  $exe --deny <id> --pipe $PipeName"
Write-Host 'As a caller (a SID in the config):'
Write-Host "  $exe --client whoami --pipe $PipeName"
Write-Host "  $exe --client list_vms --pipe $PipeName"
Write-Host 'Logs and evidence:'
Write-Host "  Get-Content '$($layout.AuditFile)' -Tail 20"
Write-Host "  Get-WinEvent -FilterHashtable @{ LogName = 'System'; ProviderName = 'Service Control Manager' } -MaxEvents 10"
Write-Host 'Remove: .\scripts\uninstall-broker.ps1 (keeps the audit log unless -RemoveData)'
