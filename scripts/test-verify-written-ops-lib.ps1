# Checks the pure helpers of verify-written-ops.ps1 without Hyper-V. Run under Windows PowerShell 5.1 and PowerShell 7:
#   powershell -NoProfile -File scripts\test-verify-written-ops-lib.ps1
#   pwsh -NoProfile -File scripts\test-verify-written-ops-lib.ps1
# Exit code 0 when every check holds.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'verify-written-ops-lib.ps1')
$fail = 0
function Check([string]$Name, $Actual, $Expected) {
    if ($Actual -ceq $Expected) { Write-Host "ok   $Name" } else { Write-Host "FAIL $Name : got '$Actual', expected '$Expected'"; $script:fail++ }
}

$rid = New-WoRunId
Check 'run id is 8 lowercase hex' (Test-WoRunId $rid) $true
Check 'two run ids differ' ((New-WoRunId) -ne (New-WoRunId)) $true
Check 'bad run id (upper case)' (Test-WoRunId 'ABCDEF12') $false
Check 'bad run id (short)' (Test-WoRunId 'abc') $false
Check 'prefix' (Get-WoRunPrefix 'deadbeef') 'hw-wo-deadbeef-'
Check 'owned' (Test-WoOwned 'hw-wo-deadbeef-int' 'deadbeef') $true
Check 'owned ignores case' (Test-WoOwned 'HW-WO-DEADBEEF-int' 'deadbeef') $true
Check 'another run is not owned' (Test-WoOwned 'hw-wo-cafebabe-int' 'deadbeef') $false
Check 'the bare prefix of an older harness is not owned' (Test-WoOwned 'hw-prov-deadbeef-int' 'deadbeef') $false
Check 'a user VM is not owned' (Test-WoOwned 'web01' 'deadbeef') $false
Check 'an invalid run id owns nothing' (Test-WoOwned 'hw-wo--x' '') $false
Check 'scratch name' (Test-WoScratchName 'hw-wo-deadbeef' 'deadbeef') $true
Check 'scratch name with suffix is refused' (Test-WoScratchName 'hw-wo-deadbeef-x' 'deadbeef') $false
Check 'guid' (Test-WoGuid '{1b3f0a54-9a4c-4d2e-8f10-0123456789ab}') $true
Check 'not a guid' (Test-WoGuid 'microsoft-windows') $false

$nic = [pscustomobject]@{ Name = 'Ethernet 2'; InterfaceIndex = 7; Virtual = $false }
Check 'free physical adapter is allowed' ($null -eq (Get-WoExternalRefusal $nic @(4) @() 'Intel X' $false)) $true
Check 'no adapter is refused' ($null -ne (Get-WoExternalRefusal $null @(4) @() '' $false)) $true
Check 'virtual adapter is refused' ($null -ne (Get-WoExternalRefusal ([pscustomobject]@{ Name = 'v'; InterfaceIndex = 9; Virtual = $true }) @() @() 'x' $false)) $true
Check 'default-route adapter is refused' ($null -ne (Get-WoExternalRefusal $nic @(7) @() 'Intel X' $false)) $true
Check 'default-route adapter allowed on request' ($null -eq (Get-WoExternalRefusal $nic @(7) @() 'Intel X' $true)) $true
Check 'already bound adapter is refused' ($null -ne (Get-WoExternalRefusal $nic @() @('Intel X') 'Intel X' $true)) $true

$a = Get-WoRunnerArguments 'r.py' 'o.json' 'S' 'deadbeef' $null 'w' ''
Check 'runner args without options' ($a -join ' ') '-u r.py --results o.json --scratch S --run-id deadbeef'
$b = Get-WoRunnerArguments 'r.py' 'o.json' 'S' 'deadbeef' 'Ethernet 2' 'microsoft-uefi-ca' '1b3f0a54-9a4c-4d2e-8f10-0123456789ab'
Check 'runner args with external and template' ($b.Count) 14
Check 'external adapter is one argument' ($b[9]) 'Ethernet 2'

if ($fail) { Write-Host "$fail check(s) failed"; exit 1 }
Write-Host 'all checks passed'
exit 0
