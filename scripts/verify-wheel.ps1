# Builds the sdist and the wheel from python/, installs the wheel into fresh scratch venvs (without and with
# the mcp extra) and checks it the way a user meets it: tag, contents, entry point, import, MCP tools/list.
# Everything lands under -Scratch (default: a new directory in the temp folder); no existing venv is touched.
#
#   scripts\verify-wheel.ps1                       publishes the NativeAOT DLL first (needs the C++ build tools)
#   scripts\verify-wheel.ps1 -Dll path\to\hyperward_native.dll    uses a DLL that is already built (CI)
#   -Python selects the interpreter that creates the venvs (default: python).

param(
    [string]$Dll,
    [string]$Scratch = (Join-Path ([IO.Path]::GetTempPath()) ("hyperward-wheel-" + [guid]::NewGuid().ToString("N").Substring(0, 8))),
    [string]$Python = "python"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$pyproject = Join-Path $root "python"
$helper = Join-Path $PSScriptRoot "verify_wheel.py"
$docs = Join-Path $root "docs\mcp.md"
$binDir = Join-Path $pyproject "hyperward\_bin"
$binDll = Join-Path $binDir "hyperward_native.dll"

function Invoke-Checked([string]$what, [scriptblock]$run) {
    # Windows PowerShell 5.1 turns any native stderr line (pip's upgrade notice) into a terminating error under Stop.
    $ErrorActionPreference = "Continue"
    & $run
    $ErrorActionPreference = "Stop"
    if ($LASTEXITCODE -ne 0) { throw "$what failed (exit $LASTEXITCODE)" }
}

New-Item -ItemType Directory -Force -Path $Scratch | Out-Null
Write-Host "scratch directory: $Scratch"

# 1. The DLL, where the packaging expects it (python\hyperward\_bin, which git ignores).
if ($Dll) {
    New-Item -ItemType Directory -Force -Path $binDir | Out-Null
    Copy-Item -LiteralPath $Dll -Destination $binDll -Force
} else {
    & (Join-Path $PSScriptRoot "publish-native.ps1")
    if (-not (Test-Path $binDll)) { throw "publish-native.ps1 did not leave $binDll" }
}

# 2. A wheel build must refuse to run without the DLL.
$dist = Join-Path $Scratch "dist"
$buildVenv = Join-Path $Scratch "build-venv"
Invoke-Checked "creating the build venv" { & $Python -m venv $buildVenv }
$buildPy = Join-Path $buildVenv "Scripts\python.exe"
Invoke-Checked "installing build" { & $buildPy -m pip install -q --disable-pip-version-check build }

# 3. sdist and wheel, separately: the sdist deliberately leaves the DLL out.
Invoke-Checked "building the sdist" { & $buildPy -m build --sdist --outdir $dist $pyproject }
Invoke-Checked "building the wheel" { & $buildPy -m build --wheel --outdir $dist $pyproject }
$wheel = Get-ChildItem $dist -Filter "hyperward-*.whl" | Select-Object -First 1
$sdist = Get-ChildItem $dist -Filter "hyperward-*.tar.gz" | Select-Object -First 1
if (-not $wheel -or -not $sdist) { throw "build produced no wheel or no sdist in $dist" }
$sdistNames = & $buildPy -I -c "import sys, tarfile; print('\n'.join(tarfile.open(sys.argv[1]).getnames()))" $sdist.FullName
if ($sdistNames -match "_bin/") { throw "the sdist contains the DLL: $($sdistNames -match '_bin/')" }
if (-not ($sdistNames -match "hatch_build.py")) { throw "the sdist lacks hatch_build.py" }
Write-Host "ok:   sdist $($sdist.Name) holds no DLL and keeps hatch_build.py"

# 4. The wheel itself.
Invoke-Checked "inspecting the wheel" { & $buildPy -I $helper inspect $wheel.FullName }

# 5. Install without and with the mcp extra, in fresh venvs, and use the result from a neutral directory.
$env:HYPERWARD_BACKEND = "fake"
$env:HYPERWARD_TEST_HOOKS = "1"
$env:HYPERWARD_POLICY = "read"
Remove-Item Env:HYPERWARD_NATIVE_DLL -ErrorAction SilentlyContinue
Remove-Item Env:HYPERWARD_BROKER_PIPE -ErrorAction SilentlyContinue
Push-Location $Scratch
try {
    $plain = Join-Path $Scratch "venv-plain"
    Invoke-Checked "creating venv-plain" { & $Python -m venv $plain }
    $plainPy = Join-Path $plain "Scripts\python.exe"
    Invoke-Checked "installing the wheel" { & $plainPy -m pip install -q --disable-pip-version-check $wheel.FullName }
    Invoke-Checked "import check (no extra)" { & $plainPy $helper import }

    $withMcp = Join-Path $Scratch "venv-mcp"
    Invoke-Checked "creating venv-mcp" { & $Python -m venv $withMcp }
    $mcpPy = Join-Path $withMcp "Scripts\python.exe"
    Invoke-Checked "installing the wheel with the mcp extra" { & $mcpPy -m pip install -q --disable-pip-version-check "$($wheel.FullName)[mcp]" }
    Invoke-Checked "import check (mcp extra)" { & $mcpPy $helper import }
    Invoke-Checked "MCP stdio check" { & $mcpPy $helper mcp $docs }
} finally {
    Pop-Location
}

Write-Host "verify-wheel: all checks passed ($($wheel.Name))"
