# Runs the whole Python suite with everything it can use built: the NativeAOT DLL, the agent and the broker.
# Without these the tests that need them skip ("agent not built", "broker not built", no DLL), so a bare
# `python -m pytest` in a fresh checkout reports many skips that are not failures.
# It sets only HYPERWARD_NATIVE_DLL (the DLL this script just published). It does not set
# HYPERWARD_ALLOW_UNSAFE_DLL or HYPERWARD_TEST_HOOKS: the tests do that themselves, per test, and the DLL-path
# safety checks stay as documented.
# Extra arguments go to pytest, for example: scripts\test-python.ps1 -k broker

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot

& (Join-Path $PSScriptRoot "publish-native.ps1")
foreach ($project in "HyperWard.Agent", "HyperWard.Broker") {
    dotnet build (Join-Path $root "src\$project") -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "dotnet build $project failed" }
}

$env:HYPERWARD_NATIVE_DLL = Join-Path $root "python\hyperward\_bin\hyperward_native.dll"
Push-Location (Join-Path $root "python")
try {
    python -m pytest -rs @args
    exit $LASTEXITCODE
}
finally {
    Pop-Location
}
