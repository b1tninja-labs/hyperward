# Continuous integration

`.github/workflows/ci.yml` runs on every push to `main` and on every pull request. It has two jobs.

## `windows` (windows-latest)

1. Checks out hyperward into `hyperward/` with `submodules: recursive`, which brings in CimSharp (`ext/CimSharp`, a public repository), so the reference in `src/HyperWard.Wmi` resolves with no second checkout and no secret.
2. Sets up the .NET SDK from `global.json`, a pinned Python 3.12, and caches NuGet packages (keyed on the project files) and pip (keyed on `python/pyproject.toml`).
3. `dotnet restore`, `dotnet build` and `dotnet test` on `hyperward.slnx`, which includes the CimSharp library (`NativeCim`) and its tests from the submodule.
4. Publishes the NativeAOT DLL (`src/HyperWard.Native`, win-x64) and the broker (`src/HyperWard.Broker`, to `artifacts\broker`).
5. From `python/`: installs `.[dev,mcp]` (which holds `ruff` and `mypy`), runs `ruff check .` and `mypy hyperward`, then `pytest` with `HYPERWARD_NATIVE_DLL` pointing at the published DLL. The guest and broker tests use the Debug builds from step 3.
6. `scripts\verify-wheel.ps1 -Dll <the published DLL>`.

Tests that need a real Hyper-V or a guest running the agent skip, as they do locally.

**mypy** takes its settings from `[tool.mypy]` in `python/pyproject.toml`: the `hyperward` package only (not the tests), as Python 3.12 on `win32`, with mypy's default strictness (no `--strict` and no `check_untyped_defs`). The `dev` extra holds it to 1.x from 1.20. The step was added on 2026-12-13 and **has not run on GitHub**, which cannot run the workflow at present (billing); locally `mypy hyperward` 1.20.2 reported no issues in 15 source files under CPython 3.14.3 (2026-12-13). `ruff` runs with its defaults and is pinned in the `dev` extra to 0.15.12: the first public run used the newest release (0.17.7) and it reported 59 findings the pinned one does not (2026-12-15). Move the pin on purpose, with the findings fixed in the same change.

## `agent-linux` (ubuntu-latest)

Loads `vsock_loopback` and runs `python3 agent-linux/tests/test_agent.py`, which builds `hyperward-agent.c` with gcc and talks to it over AF_VSOCK loopback. The step fails with a clear message if the runner kernel has no `vsock_loopback` module. That was not checked against a hosted runner; if it fails there, the tests need a runner with vsock support.

## What a human must configure

Nothing. The `windows` job needs no secret: the MI library is a public submodule (`ext/CimSharp`), so the former `NATIVECIM_CHECKOUT_TOKEN` secret is unused and can be deleted from the repository or organisation settings. Pull requests from forks build and test like any other.
- Windows hosted runners are assumed to have the Visual Studio C++ build tools that NativeAOT needs; this has not been run.

## Pinned actions

Actions are pinned to full commit SHAs (the comment gives the release): `actions/checkout` v7.0.1, `actions/setup-dotnet` v6.1.0, `actions/setup-python` v7.1.0, `actions/cache` v6.1.0. Each SHA was resolved from its release tag through the GitHub API.

## Static review (2026-12-03, never run)

Reviewed by reading only; the workflow has not executed anywhere.

Confirmed:

- `ci.yml` parses with `yaml.safe_load` and has the two jobs `windows` and `agent-linux`.
- All four pinned SHAs exist in their repositories and match the tag in the comment (checked through the GitHub API: `actions/checkout` v7.0.1, `actions/setup-dotnet` v6.1.0, `actions/setup-python` v7.1.0, `actions/cache` v6.1.0).
- Python is a single pinned 3.12, consistent with `requires-python = ">=3.12"` in `python/pyproject.toml`; there is no matrix, so 3.13 and later are not exercised.
- The test commands (`dotnet test`, `python -m pytest` from `python/` with `HYPERWARD_NATIVE_DLL`, `scripts\verify-wheel.ps1 -Dll`) match the README, and the publish output path matches `net10.0-windows` from `Directory.Build.props`.
The `NATIVECIM_CHECKOUT_TOKEN` secret that this review originally checked is gone (nativecim was folded in on 2026-12-06); the workflow-level `permissions: contents: read` applies.

Fixed in this review:

- All checkouts set `persist-credentials: false`, so no token is left in `.git/config` for later steps.
- The NuGet cache path is `~/.nuget/packages` (forward slashes) instead of `~\.nuget\packages`.

Unconfirmed or open (nothing here was run):

- `vsock_loopback` on `ubuntu-latest`: not checked; the job may fail at the modprobe step.
- Visual Studio C++ tools and `vswhere.exe` at `%ProgramFiles(x86)%\Microsoft Visual Studio\Installer` on `windows-latest`: assumed from the usual image layout, not observed. The PATH addition applies to that one step only, which is all NativeAOT needs.
- `windows-latest` and `ubuntu-latest` move to new images over time; pin `windows-2025` and `ubuntu-24.04` if a drifting runner is unwanted. The .NET 10 SDK is installed by `setup-dotnet` from `global.json`, so the image's own SDK does not matter.
- `ruff` is pinned to 0.15.12 (see above), and `build` is installed unpinned by `verify-wheel.ps1`.
- The NuGet cache key hashes only project files and props, not lock files (none exist), so a floating package version would be served stale from the cache until a project file changes.
- Pull requests from forks used to fail the `windows` job at the nativecim checkout (forks get no secrets); with the public `ext/CimSharp` submodule that no longer applies, but a fork run has not been observed.
