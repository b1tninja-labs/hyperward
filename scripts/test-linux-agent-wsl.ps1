# End to end: builds agent-linux/hyperward-agent inside a WSL2 distro, runs it there on an AF_VSOCK port, and drives it
# from this Windows host with the real GuestClient over AF_HYPERV (protocol v2, argv Start) through the xunit tests in
# tests/HyperWard.Core.Tests/LinuxAgentE2ETests.cs. Nothing is installed in the distro and no registry key is written.
#
# Needs: a running WSL2 distro with gcc and make, and membership of Hyper-V Administrators (or elevation) so that
# `hcsdiag list` and the AF_HYPERV connect work. See docs/research/linux-guests.md ("What a connect from the Windows host needs").

param(
    [string]$Distro = 'archlinux',
    [uint32]$Port = 5000
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$agentDir = Join-Path $root 'agent-linux'

function Invoke-Wsl {
    # Runs a command in the distro and returns its stdout lines; throws on a non-zero exit.
    $out = & wsl.exe -d $Distro --exec @args
    if ($LASTEXITCODE -ne 0) { throw "wsl $($args -join ' ') failed with exit code $LASTEXITCODE`n$out" }
    $out
}

$agentWsl = (& wsl.exe -d $Distro --exec wslpath -a $agentDir).Trim()
if (-not $agentWsl) { throw "Distro '$Distro' is not available." }

Write-Host "Building the agent in $Distro ..."
Invoke-Wsl make -C $agentWsl | Out-Host
$agentBin = "$agentWsl/hyperward-agent"

# The VM id of the WSL utility VM: the line after "VM, Running, <id>, WSL" in hcsdiag list.
$vmId = $null
foreach ($line in (& hcsdiag.exe list)) {
    if ($line -match 'VM,\s+Running,\s+([0-9A-Fa-f-]{36}),\s+WSL') { $vmId = $Matches[1]; break }
}
if (-not $vmId) { throw 'No running WSL VM found in `hcsdiag list` (is the distro running, and are you in Hyper-V Administrators?).' }
Write-Host "WSL VM id: $vmId"

$log = Join-Path ([IO.Path]::GetTempPath()) "hyperward-agent-wsl-$PID.log"
$agent = Start-Process wsl.exe -ArgumentList @('-d', $Distro, '--exec', $agentBin, "$Port") -PassThru -WindowStyle Hidden `
    -RedirectStandardOutput "$log.out" -RedirectStandardError "$log.err"
try {
    for ($i = 0; $i -lt 50; $i++) {
        if ((Test-Path "$log.out") -and (Select-String -Path "$log.out" -Pattern '^LISTENING' -Quiet)) { break }
        if ($agent.HasExited) { throw "The agent exited early: $(Get-Content "$log.err" -Raw)" }
        Start-Sleep -Milliseconds 200
    }
    Write-Host "Agent listening on vsock port $Port"

    $env:HYPERWARD_LINUX_AGENT_VMID = $vmId
    $env:HYPERWARD_LINUX_AGENT_PORT = "$Port"
    dotnet test (Join-Path $root 'tests\HyperWard.Core.Tests') --filter 'FullyQualifiedName~LinuxAgentE2ETests' --nologo
    $code = $LASTEXITCODE
}
finally {
    # Stopping wsl.exe may leave the agent running in the distro; kill it by name.
    if (-not $agent.HasExited) { Stop-Process -Id $agent.Id -Force -ErrorAction SilentlyContinue }
    & wsl.exe -d $Distro --exec pkill -x hyperward-agent 2>$null
    Write-Host '--- agent log ---'
    foreach ($f in "$log.out", "$log.err") {
        if (Test-Path $f) { Get-Content $f; Remove-Item $f -ErrorAction SilentlyContinue }
    }
    Remove-Item Env:HYPERWARD_LINUX_AGENT_VMID, Env:HYPERWARD_LINUX_AGENT_PORT -ErrorAction SilentlyContinue
}
exit $code
