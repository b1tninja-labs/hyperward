# Platforms and architectures

**Status: record, measured 2026-12-03 on one x64 Windows 11 development machine (SDK 10.0.403, Visual Studio Community 2026 18.5, MSVC 14.50.35717, Windows SDK 10.0.26100.0, WSL2 Arch Linux with gcc 16.2.1).** Words used below: **supported** (built and its tests run on that machine), **builds** (compiles for the target, never run there), **untested** (no attempt, or an attempt that could not finish), **unsupported** (the design excludes it).

## Summary

| Component | win-x64 | win-arm64 | Linux x86_64 | Linux aarch64 |
|---|---|---|---|---|
| NativeAOT DLL `hyperward_native.dll` (`src/HyperWard.Native`) | supported (published, loaded by the Python suite) | **untested: the managed code compiles for win-arm64, the native link fails, see below** | unsupported (Hyper-V and WMI are Windows only) | unsupported |
| Windows guest agent `hyperward-agent.exe` (`src/HyperWard.Agent`) | supported (published NativeAOT, run over loopback by the Python and .NET tests) | **untested: same link failure** | unsupported (the Linux guest has its own agent) | unsupported |
| Broker `hyperward-broker` (`src/HyperWard.Broker`, framework dependent) | supported | builds (`dotnet publish -r win-arm64 --self-contained false` succeeds; never run) | unsupported (named pipes with Windows identity, WMI) | unsupported |
| Managed libraries (`Core`, `Wmi`, `Guest`, `Broker.Client`) | supported | builds | unsupported (`net10.0-windows`) | unsupported |
| Python package `hyperward` | wheel tagged `py3-none-win_amd64` | no wheel tag exists; the build hook hard-codes `py3-none-win_amd64`, so an arm64 wheel would need a different tag, DLL and hook | unsupported | unsupported |
| Linux guest agent `agent-linux/hyperward-agent.c` | not applicable | not applicable | supported as a spike (static build and 51 protocol tests pass under WSL2; AF_VSOCK loopback) | untested (no cross compiler, see below) |

## win-arm64: what was tried

The managed projects need no runtime identifier: `dotnet build hyperward.slnx -c Release` succeeds with 0 warnings and 0 errors, and the broker publishes both for `-r win-x64` and for `-r win-arm64 --self-contained false` (framework dependent, so no arm64 runtime pack is needed). `dotnet publish -r win-arm64` compiles `HyperWard.Core`, `HyperWard.Guest`, `HyperWard.Wmi` and the `HyperWard.Native` and `HyperWard.Agent` assemblies themselves for win-arm64.

The two NativeAOT projects stop at the link step, for both `src/HyperWard.Native` and `src/HyperWard.Agent`:

    Microsoft.NETCore.Native.Windows.targets(142,5): error : Platform linker not found. ... For ARM64 development also install C++ ARM64 build tools.

The cause is a missing Visual Studio component, not the project. The installed MSVC (`...\VC\Tools\MSVC\14.50.35717`) has `bin\Hostx64\x64` and `bin\Hostx64\x86` but no `bin\Hostx64\arm64`, the cross linker an x64 host needs to produce ARM64 code. Only the arm64 sanitizer libraries are present under `lib\arm64`. The missing component is **"MSVC Build Tools for ARM64/ARM64EC (Latest)"** (`Microsoft.VisualStudio.Component.VC.Tools.ARM64`) of the "Desktop development with C++" workload. Nothing was installed. After installing it, repeat:

    dotnet publish src/HyperWard.Native -c Release -r win-arm64
    dotnet publish src/HyperWard.Agent  -c Release -r win-arm64

(`scripts\publish-native.ps1` and `scripts\publish-agent.ps1` hard-code `win-x64`.) The earlier restore of the win-arm64 runtime pack also hit one dropped NuGet download that succeeded on the retry; that is the network, not the project.

Even with the component installed, three things would be open and are not claimed here: the DLL and agent have never run on an ARM64 Windows machine; Hyper-V on ARM64 Windows exposes the same WMI namespace but nobody has checked this code against it; and the Python wheel build, `scripts\verify-wheel.ps1` and the CI workflow all assume `win_amd64`.

## Linux agent

`agent-linux/` was built and checked in the `archlinux` WSL2 distribution (x86_64): `make check` builds a static, stripped x86-64 ELF and the 51 protocol tests pass in 2.7 s.

No aarch64 cross compiler exists in that distribution (`aarch64-linux-gnu-gcc`, `aarch64-linux-musl-gcc` and `qemu-aarch64` are all absent, and gcc is the native x86_64 one), so the aarch64 build was not attempted. Whether the C file is portable to aarch64 was not examined. To try it: install an aarch64 cross toolchain and build with `make CC=aarch64-linux-gnu-gcc` (static linking needs the target's static libc; `CC=musl-gcc`-style toolchains avoid that), then run the protocol tests under `qemu-aarch64-static` or on an arm64 guest with AF_VSOCK.

## What is unsupported by design

Anything that talks to Hyper-V (the DLL, the broker, the WMI backend) runs on a Windows host with the Hyper-V role; the target framework is `net10.0-windows`. The Python broker client opens its pipe with Windows APIs, so it is Windows only as written, and the Windows agent runs only in a Windows guest.
