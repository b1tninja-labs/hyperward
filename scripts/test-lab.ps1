# Runs the lab-tool tests (tests/lab): scripts/lab/rdp_probe.py against a loopback fake server, and
# scripts/rerun_flaky.py against a fake dotnet.
# They live outside python/ on purpose: python/pyproject.toml packs python/tests into the sdist, and these
# test a repository script that is not part of the package. Needs only pytest; no DLL, agent or broker.
# Extra arguments go to pytest.

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    python -m pytest tests/lab -p no:cacheprovider @args
    exit $LASTEXITCODE
}
finally {
    Pop-Location
}
