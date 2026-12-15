<#
.SYNOPSIS
  Real-host verification of the OpCatalog operations marked `written` that verify-provision.ps1 does not reach:
  internal and external switches, differencing disks, export then import, TPM, the secure boot template,
  get_thumbnail, (through the broker only) the expect_state precondition and the subscribe event stream, and the
  network-boot settings: generation 1 boot order, generation 2 network boot protocol and the legacy adapter (steps
  X11 to X13; X14 only records a generation 2 VM's boot sources).

.DESCRIPTION
  Run from an elevated PowerShell, or as a member of Hyper-V Administrators. Every object it creates is named
  hw-wo-<runid>-... with a random run id; cleanup runs in a finally and selects by that exact prefix only.
  Each step ends PASS, FAIL or SKIP in a JSON results file, and the run prints which OpCatalog statuses may then
  be flipped from written to verified. It never runs against the in-memory backend.

  -WhatIf (or -DryRun) creates nothing and does not need Hyper-V rights: it lists the steps and what each would do.

  EXTERNAL SWITCH: skipped by default (-SkipExternal is the default, and wins if given). -IncludeExternal -ExternalAdapter '<name>' binds that physical adapter to a
  new external switch. The host loses that adapter until the switch is deleted at the end. Use a spare adapter and a
  local console, never the adapter you are connected through.

.PARAMETER ScratchRoot       Where hw-wo-<runid> (the scratch directory, with a marker file) is made. Default: temp.
.PARAMETER ResultsPath       The JSON results file (kept after cleanup). Default: temp\hyperward-verify-written-ops-<stamp>.json.
.PARAMETER SkipExternal      The default: the external switch step is SKIP. Given explicitly, it overrides -IncludeExternal.
.PARAMETER IncludeExternal   Run the external switch step. Needs -ExternalAdapter. Prints a loud warning and waits 15 seconds first.
.PARAMETER ExternalAdapter   The name (Get-NetAdapter Name) of the one adapter an external switch may bind.
.PARAMETER AllowDefaultRouteAdapter  Allow -ExternalAdapter to be the adapter that carries the host's default route. Refused otherwise.
.PARAMETER SecureBootTemplateId  The GUID Hyper-V reports for the template (read it from a VM Hyper-V Manager made with it).
                             Without it the template step is SKIP.
.PARAMETER SecureBootTemplateWord  The hyperward word that id is pinned to. Default microsoft-uefi-ca.
.PARAMETER BrokerPipe        Run through the broker on this pipe. Required for the expect_state and subscribe steps (SKIP without it).
                             The broker's config must then allow: the scratch directory, internal switches (and external, with
                             adapter:NAME), allow_tpm=1, and the pinned template.
.PARAMETER NativeDll         Path to hyperward_native.dll (default: python\hyperward\_bin).
.PARAMETER Python            Python 3.12 or newer. Default: python.
.PARAMETER DryRun            Same as -WhatIf.
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$ScratchRoot = $env:TEMP,
    [string]$ResultsPath,
    [switch]$IncludeExternal,
    [switch]$SkipExternal,
    [string]$ExternalAdapter,
    [switch]$AllowDefaultRouteAdapter,
    [string]$SecureBootTemplateId,
    [string]$SecureBootTemplateWord = 'microsoft-uefi-ca',
    [string]$BrokerPipe,
    [string]$NativeDll,
    [string]$Python = 'python',
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'verify-written-ops-lib.ps1')
$repo = Split-Path -Parent $PSScriptRoot
$runner = Join-Path $PSScriptRoot 'verify_written_ops.py'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
if (-not $ResultsPath) { $ResultsPath = Join-Path $env:TEMP "hyperward-verify-written-ops-$stamp.json" }
$ResultsPath = [IO.Path]::GetFullPath($ResultsPath)
if (-not (Test-Path -LiteralPath $runner)) { throw "missing $runner" }
if ($SecureBootTemplateId -and -not (Test-WoGuid $SecureBootTemplateId)) { throw "-SecureBootTemplateId '$SecureBootTemplateId' is not a GUID." }
# Skipping is the default: the external step runs only with -IncludeExternal and a named adapter, and -SkipExternal always wins.
$wantExternal = ($IncludeExternal -and -not $SkipExternal)
if ($wantExternal -and -not $ExternalAdapter) { throw '-IncludeExternal needs -ExternalAdapter <name>: no adapter is ever chosen for you.' }
if ($ExternalAdapter -and -not $wantExternal) { Write-Warning '-ExternalAdapter was given without -IncludeExternal (or with -SkipExternal): the external switch step is skipped.'; $ExternalAdapter = $null }
$adapterArg = if ($wantExternal) { $ExternalAdapter } else { $null }

# ---- dry run: no Hyper-V, no files made, no rights needed ------------------------------------------------
if ($DryRun -or -not $PSCmdlet.ShouldProcess('this Hyper-V host', 'create scratch VMs, switches and disks (hw-wo-<runid>-*) and verify the written operations')) {
    $dry = @('-u', $runner, '--dry-run', '--results', $ResultsPath)
    if ($BrokerPipe) { $dry += '--broker' }
    if ($adapterArg) { $dry += @('--external-adapter', $adapterArg) }
    if ($SecureBootTemplateId) { $dry += @('--template-word', $SecureBootTemplateWord, '--template-id', $SecureBootTemplateId) }
    & $Python @dry
    Write-Host "== dry run only; nothing was created. results: $ResultsPath"
    exit $LASTEXITCODE
}

$rid = New-WoRunId
$runPrefix = Get-WoRunPrefix $rid
$cleanup = [ordered]@{ vms_removed = @(); switches_removed = @(); files_removed = @(); left_behind = @(); errors = @(); clean = $false }
function Add-CleanupError([string]$what, $err) { $cleanup.errors += "$what : $($err.Exception.Message)" }

# ---- 1. refuse unless it can do the work ---------------------------------------------------------------
if ($env:HYPERWARD_BACKEND) { throw "HYPERWARD_BACKEND is set ('$env:HYPERWARD_BACKEND'): the in-memory backend would make every result meaningless. Unset it." }
if ($env:HYPERWARD_TEST_HOOKS) { throw "HYPERWARD_TEST_HOOKS is set ('$env:HYPERWARD_TEST_HOOKS'). Unset it." }
$id = [Security.Principal.WindowsIdentity]::GetCurrent()
$me = [Security.Principal.WindowsPrincipal]$id
$isAdmin = $me.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
$isHvAdmin = $me.IsInRole([Security.Principal.SecurityIdentifier]'S-1-5-32-578')
if (-not ($isAdmin -or $isHvAdmin)) { throw "$($id.Name) is neither elevated nor in Hyper-V Administrators. Nothing was created." }
if (-not (Get-Module -ListAvailable -Name Hyper-V)) { throw 'The Hyper-V PowerShell module is not installed; the checks use it as the independent oracle.' }
try { $existingVms = @(Get-VM -Name 'hw-wo-*' -ErrorAction Stop) } catch { throw "Get-VM failed ($($_.Exception.Message)). Nothing was created." }
try { $existingSwitches = @(Get-VMSwitch -ErrorAction Stop) } catch { throw "Get-VMSwitch failed ($($_.Exception.Message)). Nothing was created." }
$older = @($existingVms | Where-Object { $_.Name.StartsWith('hw-wo-', [StringComparison]::OrdinalIgnoreCase) } | ForEach-Object { "VM $($_.Name)" }) + @($existingSwitches | Where-Object { $_.Name.StartsWith('hw-wo-', [StringComparison]::OrdinalIgnoreCase) } | ForEach-Object { "switch $($_.Name)" })
if ($older.Count) { Write-Warning "Leftovers of an earlier run exist and will NOT be touched (cleanup selects this run's prefix $runPrefix only): $($older -join ', ')" }

if ($wantExternal) {
    $adapter = Get-NetAdapter -Name $ExternalAdapter -ErrorAction SilentlyContinue | Select-Object -First 1
    $routes = @(Get-NetRoute -DestinationPrefix '0.0.0.0/0', '::/0' -ErrorAction SilentlyContinue | ForEach-Object { [int]$_.InterfaceIndex })
    $bound = @($existingSwitches | Where-Object { $_.SwitchType -eq 'External' } | ForEach-Object { $_.NetAdapterInterfaceDescription })
    $desc = if ($adapter) { [string]$adapter.InterfaceDescription } else { '' }
    $why = Get-WoExternalRefusal $adapter $routes $bound $desc ([bool]$AllowDefaultRouteAdapter)
    if ($why) { throw "Refusing the external switch step: $why. Nothing was created." }
    Write-Warning '*****************************************************************************************'
    Write-Warning "EXTERNAL SWITCH: adapter '$ExternalAdapter' will be bound to a new virtual switch for about a minute."
    Write-Warning 'The host LOSES that adapter (and any connection over it) until the switch is deleted at the end.'
    Write-Warning 'Be at a local console. Press Ctrl+C within 15 seconds to abort; nothing has been created yet.'
    Write-Warning '*****************************************************************************************'
    Start-Sleep -Seconds 15
}

& $Python -c 'import sys; sys.exit(0 if sys.version_info >= (3, 12) else 1)'
if ($LASTEXITCODE -ne 0) { throw "$Python is not Python 3.12 or newer." }
if ($BrokerPipe) {
    $env:HYPERWARD_BROKER_PIPE = $BrokerPipe
} else {
    Remove-Item Env:\HYPERWARD_BROKER_PIPE -ErrorAction SilentlyContinue
    if ($NativeDll) { $env:HYPERWARD_NATIVE_DLL = (Resolve-Path -LiteralPath $NativeDll).Path }
    $dll = if ($env:HYPERWARD_NATIVE_DLL) { $env:HYPERWARD_NATIVE_DLL } else { Join-Path $repo 'python\hyperward\_bin\hyperward_native.dll' }
    if (-not (Test-Path -LiteralPath $dll)) { throw "hyperward_native.dll not found at $dll. Build it with scripts\publish-native.ps1, or pass -NativeDll or -BrokerPipe." }
}
Get-ChildItem Env:\HYPERWARD_POLICY* -ErrorAction SilentlyContinue | ForEach-Object { Remove-Item "Env:\$($_.Name)" }
Remove-Item Env:\HYPERWARD_SECURE_BOOT_TEMPLATES -ErrorAction SilentlyContinue
$env:HYPERWARD_REAL_HYPERV = '1'
$env:PYTHONPATH = Join-Path $repo 'python'

# ---- 2. the scratch directory this run owns --------------------------------------------------------------
$scratchParent = [IO.Path]::GetFullPath($ScratchRoot)
if (-not (Test-Path -LiteralPath $scratchParent -PathType Container)) { throw "ScratchRoot $scratchParent does not exist." }
$scratch = Join-Path $scratchParent "hw-wo-$rid"
$runnerExit = $null

try {
    New-Item -ItemType Directory -Path $scratch | Out-Null
    Set-Content -LiteralPath (Join-Path $scratch '.hw-wo-owned') -Value $rid
    Write-Host "== run $rid; prefix $runPrefix; scratch $scratch; results $ResultsPath"
    # ---- 3. the steps ----------------------------------------------------------------------------------
    $argList = Get-WoRunnerArguments $runner $ResultsPath $scratch $rid $adapterArg $SecureBootTemplateWord $SecureBootTemplateId
    & $Python @argList
    $runnerExit = $LASTEXITCODE
}
finally {
    # ---- 4. cleanup, by this run's prefix only, each step on its own ------------------------------------
    Write-Host "== cleanup (prefix $runPrefix only)"
    $vms = @()
    try { $vms = @(Get-VM -Name 'hw-wo-*' -ErrorAction Stop | Where-Object { Test-WoOwned $_.Name $rid }) } catch { Add-CleanupError 'Get-VM' $_ }
    foreach ($vm in $vms) {
        $folders = @($vm.Path, $vm.ConfigurationLocation, $vm.SnapshotFileLocation, $vm.SmartPagingFilePath) | Where-Object { $_ } | Select-Object -Unique
        $vmId = $vm.Id
        try { if ($vm.State -ne 'Off') { Stop-VM -VM $vm -TurnOff -Force -ErrorAction Stop } } catch { Add-CleanupError "turn off $($vm.Name)" $_ }
        try { Get-VMSnapshot -VM $vm -ErrorAction SilentlyContinue | Remove-VMSnapshot -ErrorAction Stop } catch { Add-CleanupError "checkpoints of $($vm.Name)" $_ }
        try { Remove-VM -VM $vm -Force -ErrorAction Stop; $cleanup.vms_removed += "$($vm.Name) $vmId" } catch { Add-CleanupError "remove VM $($vm.Name)" $_ }
        foreach ($f in $folders) {
            try {
                if (Test-Path -LiteralPath $f -PathType Container) {
                    $leaf = Split-Path -Leaf $f.TrimEnd('\')
                    if (Test-WoOwned $leaf $rid) { Remove-Item -LiteralPath $f -Recurse -Force -ErrorAction Stop; $cleanup.files_removed += $f }
                    else { $note = "$f (the folder name has no prefix, so it was not touched)"; if ($cleanup.left_behind -notcontains $note) { $cleanup.left_behind += $note } }
                }
            } catch { Add-CleanupError "folder $f" $_ }
        }
    }
    try {
        foreach ($sw in @(Get-VMSwitch -ErrorAction Stop | Where-Object { Test-WoOwned $_.Name $rid })) {
            try { Remove-VMSwitch -VMSwitch $sw -Force -ErrorAction Stop; $cleanup.switches_removed += $sw.Name } catch { Add-CleanupError "remove switch $($sw.Name)" $_ }
        }
    } catch { Add-CleanupError 'Get-VMSwitch' $_ }
    try {
        if ((Test-Path -LiteralPath $scratch) -and (Test-Path -LiteralPath (Join-Path $scratch '.hw-wo-owned')) -and (Test-WoScratchName (Split-Path -Leaf $scratch) $rid)) {
            Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction Stop
            $cleanup.files_removed += $scratch
            if (Test-Path -LiteralPath "$scratch-export") { Remove-Item -LiteralPath "$scratch-export" -Recurse -Force -ErrorAction Stop; $cleanup.files_removed += "$scratch-export" }
        }
    } catch { Add-CleanupError "scratch $scratch" $_ }
    # prove it: nothing with this run's prefix is left
    try {
        $leftVm = @(Get-VM -Name 'hw-wo-*' -ErrorAction Stop | Where-Object { Test-WoOwned $_.Name $rid } | ForEach-Object { $_.Name })
        $leftSw = @(Get-VMSwitch -ErrorAction Stop | Where-Object { Test-WoOwned $_.Name $rid } | ForEach-Object { $_.Name })
        if ($leftVm.Count -or $leftSw.Count) { $cleanup.errors += "STILL PRESENT after cleanup: VMs [$($leftVm -join ', ')] switches [$($leftSw -join ', ')]. Remove them by hand." }
    } catch { Add-CleanupError 'final check' $_ }
    $cleanup.clean = ($cleanup.errors.Count -eq 0)
    $cleanupFile = Join-Path $env:TEMP "hyperward-verify-written-ops-cleanup-$rid.json"
    try {
        $cleanup | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $cleanupFile -Encoding utf8
        & $Python $runner --results $ResultsPath --merge-cleanup $cleanupFile
        Remove-Item -LiteralPath $cleanupFile -ErrorAction SilentlyContinue
    } catch { Write-Warning "could not merge the cleanup report into the results: $($_.Exception.Message)" }
    Write-Host ("removed VMs: {0}; switches: {1}; paths: {2}" -f $cleanup.vms_removed.Count, $cleanup.switches_removed.Count, $cleanup.files_removed.Count)
    foreach ($l in $cleanup.left_behind) { Write-Host "left behind: $l" }
    foreach ($e in $cleanup.errors) { Write-Warning $e }
}

Write-Host "== results: $ResultsPath"
if (-not $cleanup.clean) { exit 4 }
exit $(if ($null -eq $runnerExit) { 3 } else { $runnerExit })
