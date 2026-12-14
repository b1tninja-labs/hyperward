# Creates a throwaway guest VM and waits until hyperward-agent answers over a Hyper-V socket.
# Needs Hyper-V Administrators membership (or elevation), nothing else: no prompts, no guest
# credentials, no disk mounting. The VM's disk is a differencing disk over
# <fixtures>\prepared.vhdx (made once by prepare-guest.ps1), so every VM starts clean.
# -Replace deletes an existing VM of the same name and its disk first.

param(
    [string]$Fixtures = $env:HYPERWARD_FIXTURES,
    [string]$Name = 'hw-guest',
    [int]$Generation = 2,
    [long]$MemoryBytes = 4GB,
    [int]$Processors = 2,
    [switch]$Replace,
    [int]$ReadyTimeoutMinutes = 15
)

$ErrorActionPreference = 'Stop'
if (-not $Fixtures) { throw 'Pass -Fixtures or set HYPERWARD_FIXTURES (for example M:\hw\fixtures).' }

$prepared = Join-Path $Fixtures 'prepared.vhdx'
if (-not (Test-Path -LiteralPath $prepared)) { throw "Not found: $prepared. Run prepare-guest.ps1 once, elevated." }
$client = Join-Path (Split-Path -Parent $PSScriptRoot) 'spikes\hvagent\client.py'

$vmDir = Join-Path $Fixtures "vms\$Name"
$child = Join-Path $vmDir "$Name.vhdx"

$existing = Get-VM -Name $Name -ErrorAction SilentlyContinue
if ($existing) {
    if (-not $Replace) { throw "VM $Name already exists. Use -Replace to delete and recreate it." }
    Stop-VM -VM $existing -TurnOff -Force -ErrorAction SilentlyContinue
    Remove-VM -VM $existing -Force
}
# Remove-VM leaves the configuration folders behind, and New-VM then fails to take them over
# ("Failed to set security info ... Snapshots"), so clear the whole VM folder.
if (Test-Path -LiteralPath $vmDir) { Remove-Item -LiteralPath $vmDir -Recurse -Force }

New-Item -ItemType Directory -Force -Path $vmDir | Out-Null
New-VHD -Path $child -ParentPath $prepared -Differencing | Out-Null
$vm = New-VM -Name $Name -Generation $Generation -MemoryStartupBytes $MemoryBytes -VHDPath $child -Path $vmDir
Set-VMProcessor -VM $vm -Count $Processors
Start-VM -VM $vm
Write-Host "Started $Name (generation $Generation, id $($vm.Id)) on $child"

# Setup reboots at least once; the agent answers once its boot task has run. A prepared disk
# made before the agent existed has none, so once Windows answers PowerShell Direct and the agent
# still doesn't, install it that way (once).
$sw = [System.Diagnostics.Stopwatch]::StartNew()
$deadline = (Get-Date).AddMinutes($ReadyTimeoutMinutes)
$credFile = Join-Path $Fixtures 'guest.cred.xml'
$installTried = $false
$last = ''
$ErrorActionPreference = 'Continue'
while ((Get-Date) -lt $deadline) {
    $last = (& python $client --vm-id $vm.Id.Guid hello 2>&1 | Out-String).Trim()
    if ($LASTEXITCODE -eq 0) {
        Write-Host ("Ready after {0:N0} s: {1}" -f $sw.Elapsed.TotalSeconds, $last)
        exit 0
    }
    if (-not $installTried -and $sw.Elapsed.TotalSeconds -gt 60 -and (Test-Path -LiteralPath $credFile)) {
        try {
            $null = Invoke-Command -VMName $Name -Credential (Import-Clixml -LiteralPath $credFile) -ErrorAction Stop -ScriptBlock { 1 }
            $installTried = $true
            Write-Host 'Windows is up but the agent is not answering; installing it through PowerShell Direct.'
            & (Join-Path $PSScriptRoot 'install-agent.ps1') -Fixtures $Fixtures -Name $Name
        } catch {
            # Setup is still running; try again next time round.
        }
    }
    Start-Sleep -Seconds 10
}
throw "$Name's agent did not answer within $ReadyTimeoutMinutes minutes. Last: $last. Look with: vmconnect localhost $Name"
