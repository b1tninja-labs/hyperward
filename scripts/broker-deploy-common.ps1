# Shared by install-broker.ps1 and uninstall-broker.ps1 (dot-sourced). Nothing here changes the machine except
# Set-BrokerDirectoryAcl; the rest is layout, naming and read-only checks, so it can be tested without rights.

Set-StrictMode -Version Latest

$script:SidAdministrators = 'S-1-5-32-544'
$script:SidSystem = 'S-1-5-18'
$script:SidCreatorOwner = 'S-1-3-0'
$script:SidTrustedInstaller = 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464'
$script:SidHyperVAdministrators = 'S-1-5-32-578'

function Get-BrokerLayout {
    <# Where everything goes. Pure: no disk access. #>
    param(
        [Parameter(Mandatory)][string]$ServiceName,
        [Parameter(Mandatory)][string]$InstallDir,
        [Parameter(Mandatory)][string]$DataDir,
        [Parameter(Mandatory)][string]$PipeName
    )
    $config = Join-Path $DataDir 'config'
    $audit = Join-Path $DataDir 'audit'
    $state = Join-Path $DataDir 'state'
    [pscustomobject]@{
        ServiceName   = $ServiceName
        ServiceAccount = "NT SERVICE\$ServiceName"
        InstallDir    = $InstallDir
        Exe           = Join-Path $InstallDir 'hyperward-broker.exe'
        DataDir       = $DataDir
        ConfigDir     = $config
        ConfigFile    = Join-Path $config 'broker.json'
        AuditDir      = $audit
        AuditFile     = Join-Path $audit 'hyperward-broker-audit.jsonl'
        StateDir      = $state
        OwnershipFile = Join-Path $state 'hyperward-broker-ownership.jsonl'
        PipeName      = $PipeName
        PipePath      = '\\.\pipe\' + $PipeName
        AdminPipePath = '\\.\pipe\' + $PipeName + '-admin'
    }
}

function Get-BrokerBinaryPath {
    <# The service's command line, as CreateService wants it: the exe quoted, then arguments, every path absolute
       (the SCM starts a service in the system directory, so a relative path would be wrong). #>
    param([Parameter(Mandatory)]$Layout)
    '"{0}" --service --config "{1}" --audit-file "{2}" --ownership-file "{3}" --pipe {4}' -f `
        $Layout.Exe, $Layout.ConfigFile, $Layout.AuditFile, $Layout.OwnershipFile, $Layout.PipeName
}

function Test-BrokerPipeName {
    param([string]$Name)
    $Name -match '^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$' -and $Name -notmatch '-admin$'
}

function Test-BrokerServiceName {
    param([string]$Name)
    $Name -match '^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$'
}

function Get-BrokerRecoveryArguments {
    <# sc.exe failure arguments: restart after 5 s, 30 s, then 2 min; the counter resets after a day. #>
    param([Parameter(Mandatory)][string]$ServiceName)
    @('failure', $ServiceName, 'reset=', '86400', 'actions=', 'restart/5000/restart/30000/restart/120000')
}

function Get-HyperVAdministratorsName {
    <# The group's name on this machine (it is localized), found from its well-known SID. #>
    $nt = ([Security.Principal.SecurityIdentifier]$script:SidHyperVAdministrators).Translate([Security.Principal.NTAccount]).Value
    $nt.Substring($nt.IndexOf('\') + 1)
}

function ConvertTo-WriteFinding {
    <# Names the rights in a FileSystemRights value that let the holder change or replace the object. Pure. #>
    param([int]$Rights, [bool]$Directory)
    $bits = @(
        @(0x10000000, 'generic all'), @(0x40000000, 'generic write'),
        @(0x2, $(if ($Directory) { 'add file' } else { 'write data' })),
        @(0x4, $(if ($Directory) { 'add subdirectory' } else { 'append data' })),
        @(0x10, 'write extended attributes'), @(0x10000, 'delete'), @(0x40000, 'change permissions'), @(0x80000, 'take ownership')
    )
    if ($Directory) { $bits += , @(0x40, 'delete child') }
    $found = @()
    foreach ($b in $bits) { if (($Rights -band $b[0]) -ne 0) { $found += $b[1] } }
    , $found
}

function Get-UntrustedWriter {
    <# Read-only. Lists the allow ACEs on a path that let someone outside $TrustedSid change it, and the owner if it
       is not trusted. This mirrors the broker's own refusal (ConfigLoader, CliVhdInspector), so a deployment that passes
       here will pass there. A NULL DACL is reported too. #>
    param(
        [Parameter(Mandatory)][string]$Path,
        [string[]]$TrustedSid = @($script:SidAdministrators, $script:SidSystem, $script:SidCreatorOwner, $script:SidTrustedInstaller),
        # For a directory above the one that matters: adding a file or subdirectory there does not replace the child,
        # so only the rights that rename, delete or re-ACL it count (the same rule as CliVhdInspector).
        [switch]$Ancestor
    )
    $item = Get-Item -LiteralPath $Path -Force
    $directory = $item.PSIsContainer
    $acl = Get-Acl -LiteralPath $Path
    $findings = @()
    $raw = New-Object Security.AccessControl.RawSecurityDescriptor($acl.GetSecurityDescriptorBinaryForm(), 0)
    if ($null -eq $raw.DiscretionaryAcl) { $findings += "$Path has a NULL DACL (everyone has every right)" }
    $owner = $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
    if ($TrustedSid -notcontains $owner) { $findings += "$Path is owned by $owner" }
    foreach ($rule in $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
        if ($rule.AccessControlType -ne 'Allow') { continue }
        $who = $rule.IdentityReference.Value
        if ($TrustedSid -contains $who) { continue }
        if ($directory -and ($rule.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly)) { continue }
        $rights = [int]$rule.FileSystemRights
        if ($Ancestor) { $rights = $rights -band (0x10000000 -bor 0x10000 -bor 0x40 -bor 0x40000 -bor 0x80000) }
        $names = ConvertTo-WriteFinding -Rights $rights -Directory $directory
        if ($names.Count -gt 0) { $findings += "$Path grants ${who}: $($names -join ', ')" }
    }
    , $findings
}

function Get-UntrustedWriterChain {
    <# The path and every ancestor up to the drive root (the CliVhdInspector location screen walks the same chain). #>
    param([Parameter(Mandatory)][string]$Path, [string[]]$TrustedSid)
    $all = @()
    for ($p = $Path; $p; $p = Split-Path -Parent $p) {
        if (Test-Path -LiteralPath $p) {
            $args2 = @{ Path = $p; Ancestor = ($p -ne $Path) }
            if ($TrustedSid) { $args2.TrustedSid = $TrustedSid }
            $all += Get-UntrustedWriter @args2
        }
    }
    , $all
}

function New-BrokerAclSpec {
    <# The access rules a broker directory gets, as data: @{ Sid; Rights; } pairs, all inherited by children.
       Config: Administrators and SYSTEM full, the service account read-only. Audit and state: the same, but the service
       account can add and change files (it writes the log). Install (the binaries): Administrators and SYSTEM full, the
       service account read and execute only. Pure; the service account SID is passed in. #>
    param(
        [Parameter(Mandatory)][ValidateSet('Config', 'Audit', 'State', 'Install')][string]$Kind,
        [string]$ServiceSid
    )
    $spec = @(
        @{ Sid = $script:SidAdministrators; Rights = 'FullControl' },
        @{ Sid = $script:SidSystem; Rights = 'FullControl' }
    )
    if ($ServiceSid -and $ServiceSid -ne $script:SidSystem) {
        $spec += @{ Sid = $ServiceSid; Rights = $(if ($Kind -in @('Config', 'Install')) { 'ReadAndExecute' } else { 'Modify' }) }
    }
    , $spec
}

function Set-BrokerDirectoryAcl {
    <# Replaces the directory's ACL: inheritance off, exactly the spec, owner Administrators. An elevated administrator
       creates the directory owned by Administrators already, so if assigning the owner is refused the rest still applies
       and Get-UntrustedWriter (which checks the owner) reports it. #>
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)]$Spec)
    foreach ($setOwner in @($true, $false)) {
        $security = New-Object Security.AccessControl.DirectorySecurity
        $security.SetAccessRuleProtection($true, $false)
        if ($setOwner) { $security.SetOwner((New-Object Security.Principal.SecurityIdentifier($script:SidAdministrators))) }
        foreach ($entry in $Spec) {
            $sid = New-Object Security.Principal.SecurityIdentifier($entry.Sid)
            $security.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule(
                $sid, $entry.Rights, 'ContainerInherit, ObjectInherit', 'None', 'Allow')))
        }
        try { Set-Acl -LiteralPath $Path -AclObject $security -ErrorAction Stop; return }
        catch [UnauthorizedAccessException] { if (-not $setOwner) { throw } }
    }
}

function Get-BrokerServiceSid {
    <# The SID of the virtual account NT SERVICE\<name>, computed the way the SCM does it: SHA-1 of the upper-cased name in
       UTF-16LE, read as five little-endian 32-bit words after S-1-5-80. It exists before the service does, which is what
       lets the ACLs be applied and checked before anything is registered. Pure. (`sc.exe showsid <name>` agrees.) #>
    param([Parameter(Mandatory)][string]$ServiceName)
    $sha = [Security.Cryptography.SHA1]::Create()
    try { $hash = $sha.ComputeHash([Text.Encoding]::Unicode.GetBytes($ServiceName.ToUpperInvariant())) } finally { $sha.Dispose() }
    $words = for ($i = 0; $i -lt 5; $i++) { [BitConverter]::ToUInt32($hash, 4 * $i) }
    'S-1-5-80-' + ($words -join '-')
}

function Test-BrokerInstallPath {
    <# Pure, string-only validation of -InstallDir or -DataDir. Returns the problems (empty when none): the path must be a
       plain drive-letter path with no relative segments, alternate streams or wildcards, and must end in HyperWard\Broker
       (the same shape uninstall-broker.ps1 insists on before it deletes anything). #>
    param([string]$Path)
    $problems = @()
    if (-not $Path) { return 'the path is empty' }
    if ($Path -notmatch '^[A-Za-z]:\\') { $problems += "$Path is not an absolute drive-letter path (UNC, device and drive-relative paths are refused)" }
    if ($Path.IndexOfAny([IO.Path]::GetInvalidPathChars()) -ge 0 -or $Path.IndexOfAny(@('*', '?', '%')) -ge 0 -or $Path.LastIndexOf(':') -gt 1) {
        $problems += "$Path contains characters a directory name cannot have (wildcards, a percent sign the SCM would expand, alternate data streams)"
    }
    $segments = @($Path.Substring([Math]::Min(3, $Path.Length)).Split('\') | Where-Object { $_ -ne '' })
    if ($segments | Where-Object { $_ -eq '.' -or $_ -eq '..' }) { $problems += "$Path has '.' or '..' segments; give the normalized path" }
    if ($segments | Where-Object { $_ -match '[ .]$' }) { $problems += "$Path has a segment ending in a space or a dot" }
    if ($segments.Count -lt 2 -or $segments[-1] -ne 'Broker' -or $segments[-2] -ne 'HyperWard') {
        $problems += "$Path does not end in HyperWard\Broker (the shape the delete guard of uninstall-broker.ps1 requires)"
    }
    $problems
}

function Get-BrokerPathProblems {
    <# Read-only. Test-BrokerInstallPath plus what needs the disk: the drive must be a fixed local disk, and no existing
       component of the path may be a link (junction, symbolic link, mount point), because the ACL check and the later
       delete would then act on the target, not on the path that was typed. #>
    param([Parameter(Mandatory)][string]$Path)
    $problems = @(Test-BrokerInstallPath $Path)
    if ($problems.Count -gt 0) { return $problems }
    $root = [IO.Path]::GetPathRoot($Path)
    try {
        $type = (New-Object IO.DriveInfo($root)).DriveType
        if ($type -ne [IO.DriveType]::Fixed) { $problems += "$root is a $type drive; the broker must live on a fixed local disk" }
    }
    catch { $problems += "could not determine the type of drive $root`: $($_.Exception.Message)" }
    $problems += Get-BrokerLinkProblems $Path
    $problems
}

function Get-BrokerLinkProblems {
    <# Read-only. The existing components of $Path (up to the drive root) that are a link or a file. uninstall-broker.ps1
       calls it too: it deletes recursively, and through a junction that would delete the target's contents. #>
    param([Parameter(Mandatory)][string]$Path)
    $problems = @()
    $root = [IO.Path]::GetPathRoot($Path)
    for ($p = $Path; $p -and $p -ne $root; $p = Split-Path -Parent $p) {
        if (Test-Path -LiteralPath $p) {
            $item = Get-Item -LiteralPath $p -Force
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { $problems += "$p is a link ($($item.LinkType) -> $($item.Target -join ', ')); name the real directory" }
            elseif (-not $item.PSIsContainer) { $problems += "$p exists and is a file" }
        }
    }
    $problems
}

function Resolve-BrokerSourceDir {
    <# A -SourceDir as a full path. Relative paths are resolved against the PowerShell location, the way Copy-Item and
       Test-Path read them; [IO.Path]::GetFullPath uses the process directory, which differs in a PowerShell session. #>
    param([Parameter(Mandatory)][string]$Path)
    (Resolve-Path -LiteralPath $Path).ProviderPath.TrimEnd('\')
}

function Copy-BrokerPublishedFiles {
    <# Copies the contents of $Source into $Destination. -Path with a '*' treats [ and ] in the folder's name as a wildcard
       set and copies nothing, so the children are enumerated by literal path. #>
    param([Parameter(Mandatory)][string]$Source, [Parameter(Mandatory)][string]$Destination)
    Get-ChildItem -LiteralPath $Source -Force | Copy-Item -Destination $Destination -Recurse -Force
}

function Get-MissingDirectories {
    <# The directories of $Path that do not exist yet, shallowest first: exactly the ones a run that creates $Path will
       create, and so the only ones it may remove again. #>
    param([Parameter(Mandatory)][string]$Path)
    $missing = @()
    for ($p = $Path; $p -and -not (Test-Path -LiteralPath $p); $p = Split-Path -Parent $p) { $missing = , $p + $missing }
    $missing
}

function Get-BrokerInstallProblems {
    <# Read-only. The final check of the laid-out deployment, the same refusals the broker will make (ConfigLoader for the
       config, CliVhdInspector.UntrustedLocation for the binaries). Returns the problems; empty means every check passed.
       install-broker.ps1 calls this before it registers anything. $ServiceSid is the service account (virtual account)
       that may write the audit and state directories; omit it for LocalSystem. #>
    param([Parameter(Mandatory)]$Layout, [string]$ServiceSid, [bool]$CheckVhdkit = $false)
    $problems = @()
    foreach ($f in @($Layout.Exe, $Layout.ConfigFile)) {
        if (-not (Test-Path -LiteralPath $f -PathType Leaf)) { $problems += "$f does not exist" }
    }
    foreach ($d in @($Layout.AuditDir, $Layout.StateDir)) {
        if (-not (Test-Path -LiteralPath $d -PathType Container)) { $problems += "$d does not exist" }
    }
    if ($problems.Count -gt 0) { return $problems }
    $problems += Get-UntrustedWriterChain -Path $Layout.Exe
    if ($CheckVhdkit) { $problems += Get-UntrustedWriterChain -Path (Join-Path $Layout.InstallDir 'vhdkit-cli.exe') }
    $problems += Get-UntrustedWriterChain -Path $Layout.ConfigFile
    $auditTrusted = @($script:SidAdministrators, $script:SidSystem, $script:SidCreatorOwner, $script:SidTrustedInstaller)
    if ($ServiceSid) { $auditTrusted += $ServiceSid }
    $problems += Get-UntrustedWriter -Path $Layout.AuditDir -TrustedSid $auditTrusted
    $problems += Get-UntrustedWriter -Path $Layout.StateDir -TrustedSid $auditTrusted
    $problems
}
