# One-time, elevated: turns the downloaded fixture into a guest base that sets itself up and
# runs hyperward-agent. Run publish-agent.ps1 first.
#
#   * Creates <fixtures>\prepared.vhdx, a differencing disk over the pristine image, holding
#     C:\hyperward\hyperward-agent.exe and a Panther\unattend.xml that completes Windows setup
#     with no clicks and registers the agent as a boot-time SYSTEM task.
#   * Registers the agent's service id under the host's GuestCommunicationServices key, which
#     Hyper-V sockets require.
#   * Windows setup needs an Administrator password, so a random one is generated here. Nothing
#     needs it to reach the guest (the agent's channel takes no credentials). It is kept in
#     <fixtures>\guest.cred.xml (Export-Clixml: DPAPI, this user, this host) only as a way in
#     through PowerShell Direct if the agent doesn't come up.
#
# After this, new-guest-vm.ps1 only needs Hyper-V Administrators membership, not elevation.
#
# Skipping setup's licence page accepts Microsoft's evaluation terms, hence -AcceptEula.
# -Force rebuilds prepared.vhdx and the credential (delete the VMs built on the old one first).

param(
    [string]$Fixtures = $env:HYPERWARD_FIXTURES,
    [switch]$AcceptEula,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
if (-not $Fixtures) { throw 'Pass -Fixtures or set HYPERWARD_FIXTURES (for example M:\hw\fixtures).' }
if (-not $AcceptEula) {
    throw 'The prepared guest skips the evaluation licence page, which accepts Microsoft''s terms. Add -AcceptEula to confirm.'
}

$serviceId = '91546693-5ed0-457d-a6fb-eb9646751e08'
$pristine = Join-Path $Fixtures 'ws2025-datacenter-eval-26100.1742-en-us.vhdx'
$prepared = Join-Path $Fixtures 'prepared.vhdx'
$credFile = Join-Path $Fixtures 'guest.cred.xml'
$agentExe = Join-Path $Fixtures 'agent\hyperward-agent.exe'
if (-not (Test-Path -LiteralPath $pristine)) { throw "Fixture not found: $pristine. Run fetch-guest-fixture.ps1 first." }
if (-not (Test-Path -LiteralPath $agentExe)) { throw "Agent not found: $agentExe. Run publish-agent.ps1 first." }
if ((Test-Path -LiteralPath $prepared) -and -not $Force) { throw "$prepared already exists. Use -Force to rebuild it." }

function New-GuestPassword {
    # 24 characters from four classes, at least one of each, so Windows' complexity rule holds.
    $sets = 'ABCDEFGHJKLMNPQRSTUVWXYZ', 'abcdefghijkmnpqrstuvwxyz', '23456789', '-_.!#%+='
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    $pick = {
        param([string]$set)
        $b = [byte[]]::new(4); $rng.GetBytes($b)
        $set[[BitConverter]::ToUInt32($b, 0) % $set.Length]
    }
    $chars = [System.Collections.Generic.List[char]]::new()
    foreach ($s in $sets) { $chars.Add((& $pick $s)) }
    $all = -join $sets
    while ($chars.Count -lt 24) { $chars.Add((& $pick $all)) }
    # Shuffle so the class order isn't fixed.
    for ($i = $chars.Count - 1; $i -gt 0; $i--) {
        $b = [byte[]]::new(4); $rng.GetBytes($b)
        $j = [BitConverter]::ToUInt32($b, 0) % ($i + 1)
        $t = $chars[$i]; $chars[$i] = $chars[$j]; $chars[$j] = $t
    }
    -join $chars
}

function New-UnattendXml([string]$Password) {
    $pw = [System.Security.SecurityElement]::Escape($Password)
    $arch = 'processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS"'
    @"
<?xml version="1.0" encoding="utf-8"?>
<unattend xmlns="urn:schemas-microsoft-com:unattend" xmlns:wcm="http://schemas.microsoft.com/WMIConfig/2002/State">
  <settings pass="specialize">
    <component name="Microsoft-Windows-Shell-Setup" $arch>
      <TimeZone>UTC</TimeZone>
    </component>
    <component name="Microsoft-Windows-Deployment" $arch>
      <RunSynchronous>
        <RunSynchronousCommand wcm:action="add">
          <Order>1</Order>
          <Path>schtasks.exe /create /f /tn hyperward-agent /ru SYSTEM /xml C:\hyperward\agent-task.xml</Path>
        </RunSynchronousCommand>
      </RunSynchronous>
    </component>
  </settings>
  <settings pass="oobeSystem">
    <component name="Microsoft-Windows-International-Core" $arch>
      <InputLocale>en-US</InputLocale>
      <SystemLocale>en-US</SystemLocale>
      <UILanguage>en-US</UILanguage>
      <UserLocale>en-US</UserLocale>
    </component>
    <component name="Microsoft-Windows-Shell-Setup" $arch>
      <OOBE>
        <HideEULAPage>true</HideEULAPage>
        <SkipMachineOOBE>true</SkipMachineOOBE>
        <ProtectYourPC>3</ProtectYourPC>
      </OOBE>
      <UserAccounts>
        <AdministratorPassword>
          <Value>$pw</Value>
          <PlainText>true</PlainText>
        </AdministratorPassword>
      </UserAccounts>
    </component>
  </settings>
</unattend>
"@
}

function New-AgentTaskXml {
    # Task XML rather than schtasks flags: the defaults would stop the agent after 72 hours
    # and refuse to start it on battery power.
    @'
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <Triggers>
    <BootTrigger><Enabled>true</Enabled></BootTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <UserId>S-1-5-18</UserId>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <RestartOnFailure>
      <Interval>PT1M</Interval>
      <Count>999</Count>
    </RestartOnFailure>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>C:\hyperward\hyperward-agent.exe</Command>
      <Arguments>--hvsocket</Arguments>
    </Exec>
  </Actions>
</Task>
'@
}

foreach ($f in $prepared, $credFile) {
    if (Test-Path -LiteralPath $f) {
        Set-ItemProperty -LiteralPath $f -Name IsReadOnly -Value $false
        Remove-Item -LiteralPath $f -Force
    }
}

# Hyper-V sockets need the service id registered on the host.
$servicesKey = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Virtualization\GuestCommunicationServices'
$key = New-Item -Path $servicesKey -Name $serviceId -Force
$key.SetValue('ElementName', 'hyperward agent')

# Every differencing disk above it depends on the pristine image staying unchanged.
Set-ItemProperty -LiteralPath $pristine -Name IsReadOnly -Value $true
New-VHD -Path $prepared -ParentPath $pristine -Differencing | Out-Null

$password = New-GuestPassword
$disk = Mount-VHD -Path $prepared -Passthru | Get-Disk
try {
    $system = $null
    foreach ($part in ($disk | Get-Partition | Sort-Object Size -Descending)) {
        if (-not $part.DriveLetter) {
            if ($part.Type -notin 'Basic', 'IFS') { continue }
            $part | Add-PartitionAccessPath -AssignDriveLetter
            $part = Get-Partition -DiskNumber $disk.Number -PartitionNumber $part.PartitionNumber
        }
        if ($part.DriveLetter -and (Test-Path "$($part.DriveLetter):\Windows\System32")) {
            $system = "$($part.DriveLetter):"
            break
        }
    }
    if (-not $system) { throw "No Windows partition found in $prepared." }

    $panther = Join-Path $system 'Windows\Panther'
    New-Item -ItemType Directory -Force -Path $panther | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $panther 'unattend.xml'), (New-UnattendXml $password), (New-Object System.Text.UTF8Encoding($false)))

    $agentDir = Join-Path $system 'hyperward'
    New-Item -ItemType Directory -Force -Path $agentDir | Out-Null
    Copy-Item -LiteralPath $agentExe -Destination $agentDir -Force
    # schtasks expects UTF-16 to match the XML declaration.
    [System.IO.File]::WriteAllText((Join-Path $agentDir 'agent-task.xml'), (New-AgentTaskXml), [System.Text.Encoding]::Unicode)
} finally {
    Dismount-VHD -Path $prepared
}

$secure = ConvertTo-SecureString $password -AsPlainText -Force
[System.Management.Automation.PSCredential]::new('Administrator', $secure) | Export-Clixml -LiteralPath $credFile
Remove-Variable password
Set-ItemProperty -LiteralPath $prepared -Name IsReadOnly -Value $true

Write-Host "Prepared: $prepared (agent service id $serviceId registered on the host)"
