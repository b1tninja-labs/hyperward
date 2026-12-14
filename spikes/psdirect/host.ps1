# Phase 0 spike 2: a long-lived Windows PowerShell process that holds PowerShell Direct
# sessions and runs commands in them. One JSON request per stdin line; each response is one
# stdout line prefixed with "@@HW " so stray host output (warnings, banners) can't be mistaken
# for a reply.
#
# Requests:
#   {"id":1,"op":"open","vm":"name","credential_file":"C:\\path\\guest.cred.xml"}
#   {"id":1,"op":"open","target":"local"}      # same exec path, no VM (for tests)
#   {"id":2,"op":"exec","session":"s1","file":"cmd.exe","args":"/c echo hi","stdin":"","timeout_ms":30000}
#   {"id":3,"op":"close","session":"s1"}
#
# The credential file is made by the user with Export-Clixml (DPAPI, this user on this host):
#   Get-Credential | Export-Clixml C:\path\guest.cred.xml

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$WarningPreference = 'SilentlyContinue'
[Console]::InputEncoding = New-Object System.Text.UTF8Encoding($false)
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)

# Runs in the guest (or locally). Starting a real process keeps stdout, stderr and the exit
# code separate, which PowerShell's own streams don't do for native commands.
$exec = {
    param([string]$File, [string]$Arguments, [string]$StdIn, [int]$TimeoutMs)
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $File
    $psi.Arguments = $Arguments
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
    $psi.StandardErrorEncoding = [System.Text.Encoding]::UTF8
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $p = [System.Diagnostics.Process]::Start($psi)
    $out = $p.StandardOutput.ReadToEndAsync()
    $err = $p.StandardError.ReadToEndAsync()
    if ($StdIn) { $p.StandardInput.Write($StdIn) }
    $p.StandardInput.Close()
    $timedOut = $false
    if (-not $p.WaitForExit($TimeoutMs)) {
        $timedOut = $true
        try { $p.Kill() } catch { }
    }
    $p.WaitForExit()
    [pscustomobject]@{
        stdout    = $out.Result
        stderr    = $err.Result
        exit_code = $p.ExitCode
        timed_out = $timedOut
        guest_ms  = $sw.ElapsedMilliseconds
    }
}

$sessions = @{}
$next = 0

function Reply($obj) {
    [Console]::Out.WriteLine('@@HW ' + ($obj | ConvertTo-Json -Compress -Depth 5))
    [Console]::Out.Flush()
}

while ($null -ne ($line = [Console]::In.ReadLine())) {
    if (-not $line.Trim()) { continue }
    $id = $null
    try {
        $req = $line | ConvertFrom-Json
        $id = $req.id
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        switch ($req.op) {
            'open' {
                $next++
                $name = "s$next"
                if ($req.target -eq 'local') {
                    $sessions[$name] = 'local'
                } else {
                    if (-not $req.vm) { throw 'open needs vm or target=local' }
                    $cred = Import-Clixml -LiteralPath $req.credential_file
                    $sessions[$name] = New-PSSession -VMName $req.vm -Credential $cred
                }
                Reply @{ id = $id; ok = $true; session = $name; ms = $sw.ElapsedMilliseconds }
            }
            'exec' {
                $s = $sessions[$req.session]
                if ($null -eq $s) { throw "no session $($req.session)" }
                $timeout = if ($req.timeout_ms) { [int]$req.timeout_ms } else { 30000 }
                $argList = @([string]$req.file, [string]$req.args, [string]$req.stdin, $timeout)
                $r = if ($s -eq 'local') {
                    & $exec @argList
                } else {
                    Invoke-Command -Session $s -ScriptBlock $exec -ArgumentList $argList
                }
                Reply @{
                    id = $id; ok = $true
                    stdout = [string]$r.stdout; stderr = [string]$r.stderr
                    exit_code = [int]$r.exit_code; timed_out = [bool]$r.timed_out
                    guest_ms = [long]$r.guest_ms; ms = $sw.ElapsedMilliseconds
                }
            }
            'close' {
                $s = $sessions[$req.session]
                if ($s -and $s -ne 'local') { Remove-PSSession $s }
                $sessions.Remove($req.session)
                Reply @{ id = $id; ok = $true }
            }
            default { throw "unknown op $($req.op)" }
        }
    } catch {
        Reply @{ id = $id; ok = $false; error = $_.Exception.Message }
    }
}

foreach ($s in $sessions.Values) { if ($s -ne 'local') { Remove-PSSession $s } }
