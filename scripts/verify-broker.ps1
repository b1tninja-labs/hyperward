<#
.SYNOPSIS
  Spike 3 verification: the broker as a real service under a virtual service account.

.DESCRIPTION
  Needs an elevated shell, once. It:
    1. publishes the broker to C:\ProgramData\hyperward-verify, with its own access list in place of the inherited one
       (Administrators and SYSTEM full, the service account modify, Users read and execute), because the broker refuses a
       config directory that other accounts can write,
    2. creates two throwaway local users with random passwords (never printed): "listed", which is
       in the broker config with the read tier, and "unlisted", which is not. Neither holds any
       Hyper-V right,
    3. installs the service hyperward-broker as NT SERVICE\hyperward-broker and adds that virtual
       account to Hyper-V Administrators,
    4. runs the client as each throwaway user and prints what happened,
    5. removes everything it created, even when a step fails.

  Expected: "listed" gets the VM list and a policy denial for a power action (pause, the least harmful one, in case the policy were to fail open), and fails when it tries
  Hyper-V directly; "unlisted" is refused by the pipe's access list before any request.

  Three read-only requests of "listed" report on the broker itself. Compare what they print with:
    whoami        caller hw-listed, server the service account, tiers ["read"], vms null, matched 1, empty paths,
                  export_paths, copy_paths and approval_ops
    capabilities  protocol_version and one entry per operation, each with op, tier, names_vm and status
    audit_tail    enabled true, corrupt_lines 0, next_before null, and only this user's records, newest first: vm_power
                  twice (outcome PolicyDenied, then started), then the outcomes (Ok) of list_vms, capabilities and whoami.
                  No broker_start record, no caller or sid field.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this from an elevated PowerShell. It creates a service and two local users, then removes them.'
}

. (Join-Path $PSScriptRoot 'broker-deploy-common.ps1')
Set-StrictMode -Off  # the library turns strict mode on; this script was not written for it

$repo = Split-Path -Parent $PSScriptRoot
$dir = 'C:\ProgramData\hyperward-verify'
$exe = Join-Path $dir 'hyperward-broker.exe'
$cfg = Join-Path $dir 'broker.json'
$svc = 'hyperward-broker'
$svcAccount = "NT SERVICE\$svc"
$group = 'Hyper-V Administrators'
$users = @('hw-listed', 'hw-unlisted')
$passwords = @{}

function New-Secret { -join ((48..57) + (65..90) + (97..122) | Get-Random -Count 24 | ForEach-Object { [char]$_ }) }

function Invoke-As($user, [string[]]$arguments) {
    $psi = [Diagnostics.ProcessStartInfo]::new($exe)
    # Windows PowerShell 5.1 is .NET Framework: no ArgumentList, so join (our arguments have no spaces or quotes).
    $psi.Arguments = $arguments -join ' '
    $psi.UserName = $user
    $psi.Domain = $env:COMPUTERNAME
    $psi.Password = (ConvertTo-SecureString $passwords[$user] -AsPlainText -Force)
    $psi.LoadUserProfile = $true
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.WorkingDirectory = $dir
    $p = [Diagnostics.Process]::Start($psi)
    $out = $p.StandardOutput.ReadToEnd().Trim()
    $err = $p.StandardError.ReadToEnd().Trim()
    $p.WaitForExit()
    if ($out) { $out } else { "$user | no output; stderr: $err" }
}

try {
    Write-Host '== publish'
    if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
    New-Item -ItemType Directory -Path $dir | Out-Null
    # C:\ProgramData lets Users add files to its subdirectories. The service account's SID is known before the service exists.
    $spec = (New-BrokerAclSpec -Kind Audit -ServiceSid (Get-BrokerServiceSid $svc)) + @{ Sid = 'S-1-5-32-545'; Rights = 'ReadAndExecute' }
    Set-BrokerDirectoryAcl -Path $dir -Spec $spec
    dotnet publish "$repo\src\HyperWard.Broker" -c Release -r win-x64 --self-contained false -o $dir --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw 'publish failed' }

    Write-Host '== throwaway users'
    foreach ($u in $users) {
        $passwords[$u] = New-Secret
        New-LocalUser -Name $u -Password (ConvertTo-SecureString $passwords[$u] -AsPlainText -Force) `
            -PasswordNeverExpires -UserMayNotChangePassword -Description 'hyperward spike 3, temporary' | Out-Null
    }
    $listedSid = (Get-LocalUser 'hw-listed').SID.Value
    $unlistedSid = (Get-LocalUser 'hw-unlisted').SID.Value
    @{ callers = @(@{ sid = $listedSid; tiers = @('read') }) } | ConvertTo-Json -Depth 4 | Set-Content $cfg -Encoding utf8

    Write-Host '== service'
    sc.exe create $svc binPath= "`"$exe`" --config `"$cfg`" --service" obj= $svcAccount start= demand | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'sc create failed' }
    net localgroup $group $svcAccount /add | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "could not add $svcAccount to $group" }
    Start-Service $svc
    Start-Sleep -Seconds 2
    Write-Host ("service: " + (Get-Service $svc).Status + ", runs as " + (Get-CimInstance Win32_Service -Filter "Name='$svc'").StartName)

    Write-Host '== listed user (read tier, no Hyper-V rights)'
    $vm = (Get-VM | Select-Object -First 1).Id
    Invoke-As 'hw-listed' @('--direct')
    Invoke-As 'hw-listed' @('--client', 'whoami')
    Invoke-As 'hw-listed' @('--client', 'capabilities')
    Invoke-As 'hw-listed' @('--client', 'list_vms')
    Invoke-As 'hw-listed' @('--client', 'vm_power', "$vm", 'pause')
    # Last, so that the requests above are what it has to show.
    Invoke-As 'hw-listed' @('--client', 'audit_tail')

    Write-Host '== unlisted user'
    Invoke-As 'hw-unlisted' @('--client', 'list_vms')
}
finally {
    Write-Host '== cleanup'
    if (Get-Service $svc -ErrorAction SilentlyContinue) {
        Stop-Service $svc -Force -ErrorAction SilentlyContinue
        sc.exe delete $svc | Out-Null
    }
    net localgroup $group $svcAccount /delete 2>$null | Out-Null
    foreach ($u in $users) { Remove-LocalUser $u -ErrorAction SilentlyContinue }
    Start-Sleep -Seconds 1
    Remove-Item $dir -Recurse -Force -ErrorAction SilentlyContinue
    Write-Host 'removed service, users, group membership and files'
}
