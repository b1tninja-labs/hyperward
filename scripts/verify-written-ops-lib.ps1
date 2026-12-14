# Pure helpers of verify-written-ops.ps1, in their own file so they can be tested without Hyper-V.
# Dot-source it; it defines functions only and runs nothing. Must stay valid in Windows PowerShell 5.1 and PowerShell 7.

$script:WoPrefix = 'hw-wo-'

function New-WoRunId { -join ((1..8) | ForEach-Object { '{0:x}' -f (Get-Random -Maximum 16) }) }

function Get-WoRunPrefix([string]$RunId) { "$($script:WoPrefix)$RunId-" }

function Test-WoRunId([string]$RunId) { $RunId -cmatch '^[0-9a-f]{8}$' }

# True only for a name that carries this run's prefix. Cleanup selects with this and nothing else.
function Test-WoOwned([string]$Name, [string]$RunId) {
    (Test-WoRunId $RunId) -and $Name.StartsWith((Get-WoRunPrefix $RunId), [StringComparison]::OrdinalIgnoreCase)
}

# True for the scratch directory name of this run (hw-wo-<runid>, no trailing dash).
function Test-WoScratchName([string]$Leaf, [string]$RunId) {
    (Test-WoRunId $RunId) -and ($Leaf -ceq "$($script:WoPrefix)$RunId")
}

function Test-WoGuid([string]$Text) {
    $g = [guid]::Empty
    [guid]::TryParse($Text.Trim('{', '}'), [ref]$g)
}

# Why an external switch must not be made on this adapter, or $null if it may be.
# $Adapter: object with Name, InterfaceIndex, Virtual (Get-NetAdapter shape). $DefaultRouteIfIndexes: interfaces
# that carry a default route. $BoundDescriptions: NetAdapterInterfaceDescription of every existing external switch.
function Get-WoExternalRefusal($Adapter, [int[]]$DefaultRouteIfIndexes, [string[]]$BoundDescriptions, [string]$InterfaceDescription, [bool]$AllowDefaultRoute) {
    if ($null -eq $Adapter) { return 'no adapter with that name exists' }
    if ($Adapter.Virtual) { return "adapter '$($Adapter.Name)' is virtual; name a physical adapter" }
    if ($BoundDescriptions -contains $InterfaceDescription) { return "adapter '$($Adapter.Name)' already backs an external switch" }
    if (($DefaultRouteIfIndexes -contains [int]$Adapter.InterfaceIndex) -and -not $AllowDefaultRoute) {
        return "adapter '$($Adapter.Name)' carries this host's default route: binding it takes the host off the network (and a remote session with it). Name a spare adapter, or pass -AllowDefaultRouteAdapter from a local console"
    }
    return $null
}

# The arguments handed to verify_written_ops.py.
function Get-WoRunnerArguments([string]$Runner, [string]$ResultsPath, [string]$Scratch, [string]$RunId, [string]$ExternalAdapter, [string]$TemplateWord, [string]$TemplateId) {
    $a = @('-u', $Runner, '--results', $ResultsPath, '--scratch', $Scratch, '--run-id', $RunId)
    if ($ExternalAdapter) { $a += @('--external-adapter', $ExternalAdapter) }
    if ($TemplateId) { $a += @('--template-word', $TemplateWord, '--template-id', $TemplateId) }
    return $a
}
