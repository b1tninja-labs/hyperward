# Downloads the Windows guest image used by the guest-channel spikes (Phase 0 spike 2).
# The image is ~10.9 GiB and is never stored in the repository. It goes to -Destination, or
# to $env:HYPERWARD_FIXTURES. Re-running resumes a partial download and re-checks the file.
#
# Image: Windows Server 2025 Datacenter Evaluation (build 26100.1742), en-US VHDX, published
# by Microsoft through the Evaluation Center. It is a 180-day evaluation; Microsoft's terms
# apply and are accepted during the VM's first-boot setup.

param(
    [string]$Destination = $env:HYPERWARD_FIXTURES
)

$ErrorActionPreference = 'Stop'
if (-not $Destination) { throw 'Pass -Destination or set HYPERWARD_FIXTURES (for example M:\hw\fixtures).' }

# The Evaluation Center's fwlink resolves (via aka.ms) to this file; pinned so a silent change
# upstream is noticed rather than downloaded.
$url = 'https://software-static.download.prss.microsoft.com/dbazure/888969d5-f34g-4e03-ac9d-1f9786c66749/26100.1742.amd64fre.ge_release_svc_refresh.240906-0331_server_serverdatacentereval_en-us.vhdx'
$name = 'ws2025-datacenter-eval-26100.1742-en-us.vhdx'
$expectedBytes = 11686379520
# Microsoft publishes no checksum for this file. This is the SHA-256 of the first download
# (2026-11-07, byte count matched the server's Content-Length).
$expectedSha256 = '2d175924c8e647969a82e36f931b22397108bd94a030e0e947b7e66e47e0be9a'

New-Item -ItemType Directory -Force -Path $Destination | Out-Null
$path = Join-Path $Destination $name

$have = if (Test-Path -LiteralPath $path) { (Get-Item -LiteralPath $path).Length } else { 0 }
if ($have -ne $expectedBytes) {
    Write-Host "Downloading to $path (have $have of $expectedBytes bytes)"
    # Windows PowerShell turns a native command's stderr into error records when output is
    # redirected, which 'Stop' would make fatal; judge curl by its exit code instead.
    $ErrorActionPreference = 'Continue'
    & curl.exe --fail --location --silent --show-error --continue-at - --retry 5 --retry-delay 10 --output $path $url
    $curlExit = $LASTEXITCODE
    $ErrorActionPreference = 'Stop'
    if ($curlExit -ne 0) { throw "curl failed with exit code $curlExit; re-run to resume." }
}

$size = (Get-Item -LiteralPath $path).Length
if ($size -ne $expectedBytes) { throw "Size is $size bytes, expected $expectedBytes." }

$hash = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
if ($expectedSha256 -and $hash -ne $expectedSha256) { throw "SHA-256 is $hash, expected $expectedSha256." }
Set-Content -LiteralPath "$path.sha256" -Value "$hash  $name" -Encoding ascii
Write-Host "OK: $path"
Write-Host "SHA-256: $hash"
