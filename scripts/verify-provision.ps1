<#
.SYNOPSIS
  Real-host verification of the provision tier: every provision operation against a real Hyper-V, with
  scratch resources, a JSON results file, and cleanup by name prefix.

.DESCRIPTION
  Run from an elevated PowerShell, or as a member of Hyper-V Administrators (sign out and in after being added).
  It:
    1. refuses to start unless it can really see and manage VMs, and refuses if any VM or virtual switch
       already has the name prefix hw-prov- (so everything with that prefix afterwards is this run's),
    2. makes a scratch directory it owns (marker file inside), sets the hyperward policy to that directory only,
    3. runs scripts\verify_provision.py, which calls the hyperward Python API for every operation and
       compares each result with an independent PowerShell read, writing the results JSON,
    4. ALWAYS cleans up, even when the run fails: stops and removes VMs, their checkpoints, switches and files,
       selecting by the prefix only. A VM's own folder is removed only if its name starts with the prefix;
       any other leftover folder is listed in the results, not touched.
  Nothing else on the host is changed, except with -IncludeHostSetting, which flips the host's enhanced session
  mode and flips it back (also in the cleanup, to the value found at the start).

  It never runs against the in-memory backend: it stops if HYPERWARD_BACKEND is set.

.PARAMETER ScratchRoot
  Where the scratch directory (hw-prov-<runid>) is made. Default: the temp directory. Hyper-V's service must be
  able to write VHDX files there; if the first disk test fails with access denied, pass another local folder.

.PARAMETER ResultsPath
  The JSON results file. Default: hyperward-verify-provision-<timestamp>.json in the temp directory (kept after cleanup).

.PARAMETER IncludeHostSetting
  Also run the host enhanced-session-mode check (flip and restore a host-wide setting).

.PARAMETER BrokerPipe
  Run the operations through the broker on this pipe name instead of loading the DLL (the policy is then the
  broker's config, which must grant read, operate, provision and destructive, with the scratch directory in its
  paths). The PowerShell reads of Hyper-V still use this account, which therefore still needs the rights.

.PARAMETER NativeDll
  Path to hyperward_native.dll (default: python\hyperward\_bin, as scripts\publish-native.ps1 leaves it).

.PARAMETER Python
  The Python interpreter (3.11 or newer). Default: python.
#>
[CmdletBinding()]
param(
    [string]$ScratchRoot = $env:TEMP,
    [string]$ResultsPath,
    [switch]$IncludeHostSetting,
    [string]$BrokerPipe,
    [string]$NativeDll,
    [string]$Python = 'python'
)

$ErrorActionPreference = 'Stop'
$Prefix = 'hw-prov-'
$repo = Split-Path -Parent $PSScriptRoot
$runner = Join-Path $PSScriptRoot 'verify_provision.py'
$rid = [guid]::NewGuid().ToString('N').Substring(0, 8)
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
if (-not $ResultsPath) { $ResultsPath = Join-Path $env:TEMP "hyperward-verify-provision-$stamp.json" }
$ResultsPath = [IO.Path]::GetFullPath($ResultsPath)

function Test-Prefixed([string]$name) { $name.StartsWith($Prefix, [StringComparison]::OrdinalIgnoreCase) }

# ---- 1. refuse unless it can do the work ----------------------------------------------------------------
if ($env:HYPERWARD_BACKEND) { throw "HYPERWARD_BACKEND is set ('$env:HYPERWARD_BACKEND'): that selects the in-memory backend, and every result would be meaningless. Unset it." }
if ($env:HYPERWARD_TEST_HOOKS) { throw "HYPERWARD_TEST_HOOKS is set ('$env:HYPERWARD_TEST_HOOKS'): that enables the test hooks (fake backend, guest loopback), which this script must never run beside. Unset it." }
$id = [Security.Principal.WindowsIdentity]::GetCurrent()
$me = [Security.Principal.WindowsPrincipal]$id
$isAdmin = $me.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
$isHvAdmin = $me.IsInRole([Security.Principal.SecurityIdentifier]'S-1-5-32-578')
if (-not ($isAdmin -or $isHvAdmin)) {
    throw "$($id.Name) is neither elevated nor in Hyper-V Administrators, so Hyper-V would hide the VMs (Get-VM fails with 'object not found'). Nothing was created. Run from an elevated PowerShell, or add the account to the group and sign in again."
}
if (-not (Get-Module -ListAvailable -Name Hyper-V)) { throw 'The Hyper-V PowerShell module is not installed; the checks use it as the independent oracle.' }
try { $existingVms = @(Get-VM -Name 'hw-prov-*' -ErrorAction Stop) } catch { throw "Get-VM failed ($($_.Exception.Message)). Nothing was created. The account cannot manage Hyper-V in this session." }
try { $existingSwitches = @(Get-VMSwitch -ErrorAction Stop) } catch { throw "Get-VMSwitch failed ($($_.Exception.Message)). Nothing was created." }
$clash = @($existingVms | Where-Object { Test-Prefixed $_.Name } | ForEach-Object { "VM $($_.Name)" }) + @($existingSwitches | Where-Object { Test-Prefixed $_.Name } | ForEach-Object { "switch $($_.Name)" })
if ($clash.Count) { throw "Refusing to run: these already carry the prefix $Prefix, and cleanup selects by prefix, so it could not tell them from this run's: $($clash -join ', '). Rename or remove them yourself first." }

if (-not (Test-Path -LiteralPath $runner)) { throw "missing $runner" }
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
$env:HYPERWARD_REAL_HYPERV = '1'
$env:PYTHONPATH = Join-Path $repo 'python'

# ---- 2. the scratch directory this run owns ----------------------------------------------------------------
$scratchParent = [IO.Path]::GetFullPath($ScratchRoot)
if (-not (Test-Path -LiteralPath $scratchParent -PathType Container)) { throw "ScratchRoot $scratchParent does not exist." }
$scratch = Join-Path $scratchParent "$Prefix$rid"
$hostEsm = $null
if ($IncludeHostSetting) { $hostEsm = [bool](Get-VMHost).EnableEnhancedSessionMode }
$cleanup = [ordered]@{ vms_removed = @(); switches_removed = @(); files_removed = @(); left_behind = @(); errors = @(); host_setting_restored = $null }
$runnerExit = $null

function Add-CleanupError([string]$what, $err) { $cleanup.errors += "$what : $($err.Exception.Message)" }

try {
    New-Item -ItemType Directory -Path $scratch | Out-Null
    Set-Content -LiteralPath (Join-Path $scratch '.hw-prov-owned') -Value $rid
    Write-Host "== run $rid; scratch $scratch; results $ResultsPath"
    $argList = @('-u', $runner, '--results', $ResultsPath, '--scratch', $scratch, '--run-id', $rid)
    if ($IncludeHostSetting) { $argList += '--host-setting' }

    # ---- 3. the operations ------------------------------------------------------------------------------------
    & $Python @argList
    $runnerExit = $LASTEXITCODE
}
finally {
    # ---- 4. cleanup, by prefix only, each step on its own so one failure does not stop the rest ------------------
    Write-Host '== cleanup (prefix only)'
    $vms = @()
    try { $vms = @(Get-VM -Name 'hw-prov-*' -ErrorAction Stop | Where-Object { Test-Prefixed $_.Name }) } catch { Add-CleanupError 'Get-VM' $_ }
    foreach ($vm in $vms) {
        $folders = @($vm.Path, $vm.ConfigurationLocation, $vm.SnapshotFileLocation, $vm.SmartPagingFilePath) | Where-Object { $_ } | Select-Object -Unique
        $vmId = $vm.Id
        try {
            if ($vm.State -ne 'Off') { Stop-VM -VM $vm -TurnOff -Force -ErrorAction Stop }
        } catch { Add-CleanupError "turn off $($vm.Name)" $_ }
        try { Get-VMSnapshot -VM $vm -ErrorAction SilentlyContinue | Remove-VMSnapshot -ErrorAction Stop } catch { Add-CleanupError "checkpoints of $($vm.Name)" $_ }
        try {
            $deadline = (Get-Date).AddSeconds(60)
            while ((Get-VMSnapshot -VM $vm -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 2 }
        } catch { }
        try {
            Remove-VM -VM $vm -Force -ErrorAction Stop
            $cleanup.vms_removed += "$($vm.Name) $vmId"
        } catch { Add-CleanupError "remove VM $($vm.Name)" $_ }
        foreach ($f in $folders) {
            try {
                if (Test-Path -LiteralPath $f -PathType Container) {
                    $leaf = Split-Path -Leaf $f.TrimEnd('\')
                    if (Test-Prefixed $leaf) { Remove-Item -LiteralPath $f -Recurse -Force -ErrorAction Stop; $cleanup.files_removed += $f }
                    elseif ($cleanup.left_behind -notcontains "$f (the folder name has no prefix, so it was not touched)") { $cleanup.left_behind += "$f (the folder name has no prefix, so it was not touched)" }
                }
            } catch { Add-CleanupError "folder $f" $_ }
        }
    }
    try {
        foreach ($sw in @(Get-VMSwitch -ErrorAction Stop | Where-Object { Test-Prefixed $_.Name })) {
            try { Remove-VMSwitch -VMSwitch $sw -Force -ErrorAction Stop; $cleanup.switches_removed += $sw.Name } catch { Add-CleanupError "remove switch $($sw.Name)" $_ }
        }
    } catch { Add-CleanupError 'Get-VMSwitch' $_ }

    # files: the scratch directory (only if this run made it: prefix and marker), and the refusal canaries by exact name
    try {
        if ((Test-Path -LiteralPath $scratch) -and (Test-Prefixed (Split-Path -Leaf $scratch)) -and (Test-Path -LiteralPath (Join-Path $scratch '.hw-prov-owned'))) {
            Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction Stop
            $cleanup.files_removed += $scratch
        }
    } catch { Add-CleanupError "scratch $scratch" $_ }
    $canary = "${Prefix}canary-$rid"
    foreach ($c in @((Join-Path $scratchParent "$canary.vhdx"), (Join-Path $scratchParent "$canary-export"), "C:\Windows\$canary.vhdx", "$scratch-x", "$scratch-export")) {
        try { if (Test-Path -LiteralPath $c) { Remove-Item -LiteralPath $c -Recurse -Force -ErrorAction Stop; $cleanup.files_removed += $c } } catch { Add-CleanupError "canary $c" $_ }
    }

    if ($null -ne $hostEsm) {
        try {
            if ([bool](Get-VMHost).EnableEnhancedSessionMode -ne $hostEsm) { Set-VMHost -EnableEnhancedSessionMode $hostEsm }
            $cleanup.host_setting_restored = [bool](Get-VMHost).EnableEnhancedSessionMode -eq $hostEsm
        } catch { Add-CleanupError 'restore host enhanced session mode' $_ }
    }

    # prove it: nothing with the prefix is left
    try {
        $leftVm = @(Get-VM -Name 'hw-prov-*' -ErrorAction Stop | Where-Object { Test-Prefixed $_.Name } | ForEach-Object { $_.Name })
        $leftSw = @(Get-VMSwitch -ErrorAction Stop | Where-Object { Test-Prefixed $_.Name } | ForEach-Object { $_.Name })
        if ($leftVm.Count -or $leftSw.Count) { $cleanup.errors += "STILL PRESENT after cleanup: VMs [$($leftVm -join ', ')] switches [$($leftSw -join ', ')]. Remove them by hand." }
    } catch { Add-CleanupError 'final check' $_ }
    $cleanup.clean = ($cleanup.errors.Count -eq 0)
    $cleanupFile = Join-Path $env:TEMP "hyperward-verify-provision-cleanup-$rid.json"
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
if ($runnerExit -ne 0) { Write-Host "runner exit code $runnerExit (1 means at least one operation FAILED; 2 or 3 means it refused or hit a fatal error)" }
if (-not $cleanup.clean) { exit 4 }
exit $(if ($null -eq $runnerExit) { 3 } else { $runnerExit })
