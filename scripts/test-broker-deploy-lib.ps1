# Checks broker-deploy-common.ps1 and the shape of install-broker.ps1 without rights, a service or Hyper-V. Run under
# Windows PowerShell 5.1 and PowerShell 7:
#   powershell -NoProfile -File scripts\test-broker-deploy-lib.ps1
#   pwsh -NoProfile -File scripts\test-broker-deploy-lib.ps1
# Exit code 0 when every check holds.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'broker-deploy-common.ps1')
$fail = 0
function Check([string]$Name, $Actual, $Expected) {
    if ($Actual -ceq $Expected) { Write-Host "ok   $Name" } else { Write-Host "FAIL $Name : got '$Actual', expected '$Expected'"; $script:fail++ }
}

# --- Service SID: the value `sc.exe showsid hyperward-broker` prints -------------------------------------------------
Check 'virtual account SID matches the SCM' (Get-BrokerServiceSid 'hyperward-broker') 'S-1-5-80-3134158880-805270529-1553239435-2860461215-3492906461'
Check 'virtual account SID ignores case' (Get-BrokerServiceSid 'HyperWard-Broker') (Get-BrokerServiceSid 'hyperward-broker')

# --- Install path validation (pure) ----------------------------------------------------------------------------------
function Problems($p) { @(Test-BrokerInstallPath $p).Count }
Check 'default path passes' (Problems 'C:\Program Files\HyperWard\Broker') 0
Check 'case of the last two segments is not significant' (Problems 'D:\x\hyperward\broker') 0
Check 'wrong leaf is refused' ((Problems 'C:\Program Files\HyperWard\Other') -gt 0) $true
Check 'missing HyperWard parent is refused' ((Problems 'C:\Broker') -gt 0) $true
Check 'user profile path with the right tail passes the string check (the ACL check catches it)' (Problems 'C:\Users\x\HyperWard\Broker') 0
Check 'UNC is refused' ((Problems '\\srv\share\HyperWard\Broker') -gt 0) $true
Check 'device path is refused' ((Problems '\\?\C:\HyperWard\Broker') -gt 0) $true
Check 'drive-relative is refused' ((Problems 'C:HyperWard\Broker') -gt 0) $true
Check 'relative is refused' ((Problems 'HyperWard\Broker') -gt 0) $true
Check 'dot-dot is refused' ((Problems 'C:\Users\x\..\..\HyperWard\Broker') -gt 0) $true
Check 'alternate data stream is refused' ((Problems 'C:\a\HyperWard\Broker:evil') -gt 0) $true
Check 'wildcard is refused' ((Problems 'C:\a*\HyperWard\Broker') -gt 0) $true
Check 'trailing dot segment is refused' ((Problems 'C:\a.\HyperWard\Broker') -gt 0) $true
Check 'empty is refused' ((Problems '') -gt 0) $true
Check 'a percent sign is refused (the SCM expands %VAR% in the service command line)' ((Problems 'C:\a%PATH%b\HyperWard\Broker') -gt 0) $true

# --- Disk-aware path checks, against a temp tree -----------------------------------------------------------------------
$tmp = Join-Path ([IO.Path]::GetTempPath()) ('hw-deploy-test-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tmp | Out-Null
try {
    $good = Join-Path $tmp 'HyperWard\Broker'
    Check 'a fresh path on the temp drive passes' (@(Get-BrokerPathProblems $good).Count) 0
    $missing = @(Get-MissingDirectories $good)
    Check 'missing directories are listed shallowest first' ($missing -join '|') ((Join-Path $tmp 'HyperWard') + '|' + $good)
    $target = Join-Path $tmp 'real'
    New-Item -ItemType Directory -Path (Join-Path $target 'HyperWard\Broker') -Force | Out-Null
    $link = Join-Path $tmp 'link'
    cmd /c mklink /J "$link" "$target" | Out-Null
    if (Test-Path -LiteralPath $link) {
        $viaLink = Join-Path $link 'HyperWard\Broker'
        Check 'a path through a junction is refused' ((@(Get-BrokerPathProblems $viaLink) -join ' ') -match 'is a link') $true
    }
    else { Write-Host 'skip junction check (mklink failed)' }

    # uninstall-broker.ps1 deletes recursively, so it must refuse a link in the path too, not only install-broker.ps1.
    if (Test-Path -LiteralPath $link) {
        Check 'Get-BrokerLinkProblems names a junction in the path' ((@(Get-BrokerLinkProblems (Join-Path $link 'HyperWard\Broker')) -join ' ') -match 'is a link') $true
        Check 'Get-BrokerLinkProblems is silent for a plain path' (@(Get-BrokerLinkProblems (Join-Path $tmp 'real\HyperWard\Broker')).Count) 0
    }

    # A published folder whose name holds wildcard characters, reached by a relative path while the .NET current
    # directory differs from the PowerShell location (the usual state in a PowerShell session).
    $odd = Join-Path $tmp 'build[1]'
    New-Item -ItemType Directory -Path (Join-Path $odd 'sub') -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $odd 'hyperward-broker.exe') -Value 'x'
    Set-Content -LiteralPath (Join-Path $odd 'sub\a.dll') -Value 'y'
    $dest = Join-Path $tmp 'dest'
    New-Item -ItemType Directory -Path $dest | Out-Null
    Copy-BrokerPublishedFiles -Source $odd -Destination $dest
    Check 'a source folder with [ ] in its name is copied whole' ((Test-Path -LiteralPath (Join-Path $dest 'hyperward-broker.exe')) -and (Test-Path -LiteralPath (Join-Path $dest 'sub\a.dll'))) $true
    $oldLocation = Get-Location; $oldDir = [Environment]::CurrentDirectory
    try {
        Set-Location -LiteralPath $tmp
        [Environment]::CurrentDirectory = [IO.Path]::GetTempPath()
        $resolved = Resolve-BrokerSourceDir '.\real'
        Check 'a relative source folder resolves against the PowerShell location' $resolved (Join-Path $tmp 'real')
    }
    finally { Set-Location -LiteralPath $oldLocation; [Environment]::CurrentDirectory = $oldDir }

    # --- The final check reports a layout a normal user can write -----------------------------------------------------
    $layout = Get-BrokerLayout -ServiceName 'hyperward-broker' -InstallDir (Join-Path $tmp 'inst\HyperWard\Broker') -DataDir (Join-Path $tmp 'data\HyperWard\Broker') -PipeName 'hyperward-broker'
    $incomplete = @(Get-BrokerInstallProblems -Layout $layout)
    Check 'an empty layout is a problem, not an exception' ($incomplete.Count -gt 0) $true
    foreach ($d in @($layout.InstallDir, $layout.ConfigDir, $layout.AuditDir, $layout.StateDir)) { New-Item -ItemType Directory -Path $d -Force | Out-Null }
    Set-Content -LiteralPath $layout.Exe -Value 'x'
    Set-Content -LiteralPath $layout.ConfigFile -Value '{}'
    $found = @(Get-BrokerInstallProblems -Layout $layout -ServiceSid (Get-BrokerServiceSid 'hyperward-broker'))
    $isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    # A temp tree owned by the current user is exactly "a directory a normal user can write" unless the user is an
    # elevated Administrator, in which case the owner is Administrators and the ACEs may be trusted.
    if (-not $isAdmin) { Check 'a layout under a user-writable directory fails the final check' ($found.Count -gt 0) $true }
    else { Write-Host "skip user-writable check (running elevated; found $($found.Count) finding(s))" }
}
finally { cmd /c rmdir "$tmp\link" 2>$null; Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }

# --- ACL specs (pure) --------------------------------------------------------------------------------------------------
$sid = Get-BrokerServiceSid 'hyperward-broker'
$inst = New-BrokerAclSpec -Kind Install -ServiceSid $sid
Check 'install spec has three entries' $inst.Count 3
Check 'install spec gives the service account read and execute only' ($inst[2].Rights) 'ReadAndExecute'
Check 'audit spec gives the service account modify' ((New-BrokerAclSpec -Kind Audit -ServiceSid $sid)[2].Rights) 'Modify'
Check 'LocalSystem install spec has no extra entry' ((New-BrokerAclSpec -Kind Install).Count) 2

# --- install-broker.ps1: parses, and registers only after the checks (AST) -------------------------------------------
$scriptPath = Join-Path $PSScriptRoot 'install-broker.ps1'
$tokens = $null; $errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($scriptPath, [ref]$tokens, [ref]$errors)
Check 'install-broker.ps1 parses' $errors.Count 0
$commands = $ast.FindAll({ param($n) $n -is [Management.Automation.Language.CommandAst] }, $true)
function InFunction($node) { for ($p = $node.Parent; $p; $p = $p.Parent) { if ($p -is [Management.Automation.Language.FunctionDefinitionAst]) { return $p.Name } }; $null }
function Calls([string]$Name) { @($commands | Where-Object { $_.GetCommandName() -eq $Name }) }
function TopLevelOffset([string]$Name, [bool]$Last = $false) {
    $hits = @(Calls $Name | Where-Object { -not (InFunction $_) } | ForEach-Object { $_.Extent.StartOffset })
    if ($hits.Count -eq 0) { return $null }
    if ($Last) { ($hits | Measure-Object -Maximum).Maximum } else { ($hits | Measure-Object -Minimum).Minimum }
}
$newService = @(Calls 'New-Service')
Check 'New-Service is called exactly once in the script' $newService.Count 1
Check 'New-Service lives only in Register-BrokerService' (InFunction $newService[0]) 'Register-BrokerService'
$check = TopLevelOffset 'Get-BrokerInstallProblems'
$register = TopLevelOffset 'Register-BrokerService'
Check 'the ACL check is called from the main flow' ($null -ne $check) $true
Check 'Register-BrokerService is called from the main flow' ($null -ne $register) $true
Check 'the service is registered after the ACL check' ($register -gt $check) $true
$steps = [ordered]@{
    'ACL set on install dir'   = (Calls 'Set-BrokerDirectoryAcl' | Where-Object { -not (InFunction $_) } | ForEach-Object { $_.Extent.StartOffset } | Measure-Object -Minimum).Minimum
    'binaries copied'          = (Calls 'Copy-Item' | Where-Object { -not (InFunction $_) } | ForEach-Object { $_.Extent.StartOffset } | Measure-Object -Minimum).Minimum
    'path validation'          = TopLevelOffset 'Get-BrokerPathProblems'
}
Check 'paths are validated before anything is copied' ($steps['path validation'] -lt $steps['binaries copied']) $true
Check 'ACLs are applied before the check' ($steps['ACL set on install dir'] -lt $check) $true
Check 'binaries are copied before the check' ($steps['binaries copied'] -lt $check) $true
# Every sc.exe/net.exe call that changes the machine at top level must come after the check too: find the old-service
# delete (Remove-BrokerService) and the group add.
Check 'the old service is deleted only after the check' ((TopLevelOffset 'Remove-BrokerService') -gt $check) $true
$groupAdd = @($ast.FindAll({ param($n) $n -is [Management.Automation.Language.StringConstantExpressionAst] -and $n.Value -eq '/add' }, $true) | Where-Object { -not (InFunction $_) })
Check 'the group is changed only after the check' ($groupAdd[0].Extent.StartOffset -gt $check) $true
$undoScript = [Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot 'uninstall-broker.ps1'), [ref]$null, [ref]$null)
$unCommands = $undoScript.FindAll({ param($n) $n -is [Management.Automation.Language.CommandAst] }, $true)
$linkCheck = @($unCommands | Where-Object { $_.GetCommandName() -eq 'Get-BrokerLinkProblems' })
$firstDelete = @($unCommands | Where-Object { $_.GetCommandName() -eq 'Remove-Item' } | ForEach-Object { $_.Extent.StartOffset } | Measure-Object -Minimum).Minimum
Check 'uninstall refuses a link in the path before it deletes anything' (($linkCheck.Count -gt 0) -and ($linkCheck[0].Extent.StartOffset -lt $firstDelete)) $true
$undo = @(Calls "Undo-BrokerInstall")
Check 'a failure path rolls back' ($undo.Count -ge 1) $true
foreach ($f in @('uninstall-broker.ps1', 'broker-deploy-common.ps1')) {
    $e = $null; [void][Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot $f), [ref]$null, [ref]$e)
    Check "$f parses" $e.Count 0
}

if ($fail) { Write-Host "$fail check(s) failed"; exit 1 }
Write-Host 'all checks passed'
exit 0
