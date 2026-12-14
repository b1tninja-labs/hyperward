# Byte-for-byte cross-check of the Python client's frames against the repository's C# Frame.Encode.
# Builds FrameDump from a scratch copy (no obj/bin in the repo), dumps both sides, compares in WSL.
# Needs dotnet on Windows and python3 in WSL's default distro; downloads nothing.
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$repo = Resolve-Path (Join-Path $here '..\..')
$scratch = Join-Path ([IO.Path]::GetTempPath()) 'hw-framedump'
if (Test-Path $scratch) { Remove-Item -Recurse -Force $scratch }
New-Item -ItemType Directory $scratch | Out-Null
Copy-Item (Join-Path $here 'FrameDump\*') $scratch
$protocol = Join-Path $repo 'src\HyperWard.Guest\Protocol.cs'
dotnet run --project (Join-Path $scratch 'FrameDump.csproj') -p:ProtocolSource=$protocol | Set-Content -Encoding ascii (Join-Path $scratch 'csharp.txt')
$wslScratch = '/mnt/' + $scratch.Substring(0, 1).ToLower() + ($scratch.Substring(2) -replace '\\', '/')
$wslHere = '/mnt/' + $here.Substring(0, 1).ToLower() + ($here.Substring(2) -replace '\\', '/')
wsl.exe -- python3 "$wslHere/test_agent.py" --dump-frames "$wslScratch/python.txt"
wsl.exe -- python3 "$wslHere/crosscheck.py" "$wslScratch/python.txt" "$wslScratch/csharp.txt"
