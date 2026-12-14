# Installs or updates hyperward-agent in a running guest through PowerShell Direct, using the
# credential prepare-guest.ps1 generated. Needs Hyper-V Administrators membership, not elevation.
# Use it to update the agent without rebuilding prepared.vhdx, or for a guest prepared before the
# agent existed. Afterwards the agent answers over a Hyper-V socket with no credentials.

param(
    [string]$Fixtures = $env:HYPERWARD_FIXTURES,
    [string]$Name = 'hw-guest'
)

$ErrorActionPreference = 'Stop'
if (-not $Fixtures) { throw 'Pass -Fixtures or set HYPERWARD_FIXTURES (for example M:\hw\fixtures).' }

$agentExe = Join-Path $Fixtures 'agent\hyperward-agent.exe'
$credFile = Join-Path $Fixtures 'guest.cred.xml'
foreach ($f in $agentExe, $credFile) {
    if (-not (Test-Path -LiteralPath $f)) { throw "Not found: $f." }
}

# The task definition lives in prepare-guest.ps1; take it from there so the two can't drift.
$ast = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot 'prepare-guest.ps1'), [ref]$null, [ref]$null)
$fn = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'New-AgentTaskXml' }, $true)
Invoke-Expression $fn.Extent.Text
$taskXml = New-AgentTaskXml

$session = New-PSSession -VMName $Name -Credential (Import-Clixml -LiteralPath $credFile)
try {
    Invoke-Command -Session $session -ScriptBlock {
        New-Item -ItemType Directory -Force -Path C:\hyperward | Out-Null
        Stop-ScheduledTask -TaskName hyperward-agent -ErrorAction SilentlyContinue
        Get-Process hyperward-agent -ErrorAction SilentlyContinue | Stop-Process -Force
    }
    Copy-Item -ToSession $session -LiteralPath $agentExe -Destination C:\hyperward\hyperward-agent.exe -Force
    Invoke-Command -Session $session -ArgumentList $taskXml -ScriptBlock {
        param([string]$Xml)
        Register-ScheduledTask -TaskName hyperward-agent -Xml $Xml -User 'NT AUTHORITY\SYSTEM' -Force | Out-Null
        Start-ScheduledTask -TaskName hyperward-agent
        Start-Sleep -Seconds 2
        $p = Get-Process hyperward-agent -ErrorAction SilentlyContinue
        if (-not $p) { throw 'hyperward-agent is not running after Start-ScheduledTask.' }
        "agent running in the guest, pid $($p.Id)"
    }
} finally {
    Remove-PSSession $session
}
