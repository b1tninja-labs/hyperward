# Deploying the broker as a Windows service

**Status: written and parse-checked, never run.** The account that wrote `scripts\install-broker.ps1` and `scripts\uninstall-broker.ps1` cannot create services, write under Program Files or change local groups. What was checked: the scripts parse (Windows PowerShell 5.1 parser), `scripts\test-broker-deploy-lib.ps1` passes (the pure helpers, the path validation, the final ACL check on a user-writable temp tree, and an AST check that `New-Service` is reached only after the ACL check), `-WhatIf` prints the steps in order, the pure helpers in `scripts\broker-deploy-common.ps1` return what this page says, and the ACL checker flags a user-owned directory and passes a stock Program Files path. The C# service host has unit tests for its start/stop logic (`ServiceLifetimeTests`) but has not run under the real Service Control Manager in this form. `docs\real-host-verification.md` and `docs\phase0.md` record the one earlier real run: the broker as `NT SERVICE\hyperward-broker`, reads only (`scripts\verify-broker.ps1`).

## Install

From an elevated PowerShell in the repository root, with the .NET 10 runtime on the host (the broker is published framework-dependent, as `verify-broker.ps1` did; it is not NativeAOT):

```powershell
.\scripts\install-broker.ps1 -ConfigFile .\broker.json -WhatIf   # report only; needs no elevation
.\scripts\install-broker.ps1 -ConfigFile .\broker.json -Start
```

The config is the one described in `docs\quickstart.md` and `docs\policy.md`: one entry per caller SID. The script refuses a file that is not JSON or has no `callers`. Options: `-SourceDir` (a folder you already published; default runs `dotnet publish`), `-VhdkitCli` (copies `vhdkit-cli.exe` next to the broker; then set `"vhdkit_cli"` in the config to `C:\Program Files\HyperWard\Broker\vhdkit-cli.exe`), `-Account LocalSystem`, `-ServiceName`, `-PipeName`, `-InstallDir`, `-DataDir`, `-Reinstall` (replace an existing service; config, audit and state are kept), `-Start`.

### Order of the steps: nothing is registered until every check has passed

`-WhatIf` lists these in this order.

1. **Validate** (read-only). `-InstallDir` and `-DataDir` must be plain drive-letter paths ending in `HyperWard\Broker` (no UNC or device path, no `..`, no alternate stream), on a fixed local disk, with no link (junction, symbolic link, mount point) in any existing component of the path; the config, `-SourceDir` (not inside the install directory) and the service state are checked. A failure here changes nothing.
2. Publish the broker to a temp folder (or take `-SourceDir`).
3. With `-Reinstall`: record the old service's command line and account, stop it, and move the old install directory aside. The old service stays registered.
4. Create the install directory with a protected ACL (Administrators and SYSTEM full, the service account read and execute) and copy the binaries into it.
5. Create the config, audit and state directories and the data directory with their protected ACLs; copy the config (an installed config that is replaced is kept as `broker.json.before-<time>`).
6. **ACL check** on the final layout, read-only, mirroring `ConfigLoader` and `CliVhdInspector.UntrustedLocation`: the binaries and every ancestor to the drive root, the config and its ancestors, the audit and state directories. The virtual account's SID is computed from the service name (it is a hash, `Get-BrokerServiceSid`), so the ACLs can name the account before the service exists. Any finding stops the install.
7. **Only now**: with `-Reinstall`, delete the old service; then `New-Service` plus delayed start, account and recovery; then add the account to Hyper-V Administrators.
8. With `-Start`, start the service. A service that fails to start does not undo the install (it passed every check); the script says so.

**Failure and rollback.** If anything fails after step 1, the script removes what this run created, newest first: the new service, the group membership it added, the config it copied (the previous one is put back), the data directories and the install directory it created, and parent directories it created if empty. A directory that existed before is never deleted, and the old install directory is moved back. Data that existed before (config, audit, state) is never touched except that existing data directories get the tightened ACL, which is not reverted. The script prints each rollback step, and any step that itself failed is marked `COULD NOT`.

**`-Reinstall` failure path.** The old service is stopped in step 3 but deleted only in step 7, after every check. A failure before step 7 leaves it registered; the rollback restores its binaries and restarts it if it was running. A failure after it was deleted (for example `New-Service` fails) makes the rollback restore the binaries and register the old service again from the command line and account recorded in step 3, with the standard recovery settings (other settings it may have had, such as a custom description, are not restored); the script says whether that worked, and if it did not, that no service is registered and the install must be run again. After a successful install the old install directory is deleted.

| What | Where (default) | Who can change it |
|---|---|---|
| Binaries | `C:\Program Files\HyperWard\Broker\` | Administrators and SYSTEM full; the service account read and execute; inheritance off |
| Config | `C:\ProgramData\HyperWard\Broker\config\broker.json` | Administrators and SYSTEM full; the service account read-only; inheritance off; owner Administrators |
| Audit file | `...\audit\hyperward-broker-audit.jsonl` | Administrators and SYSTEM full; the service account modify |
| Disk ownership file | `...\state\hyperward-broker-ownership.jsonl` | the same as audit |
| Data directory | `C:\ProgramData\HyperWard\Broker\` | Administrators and SYSTEM full; the service account read |

Why these ACLs. `ProgramData` grants `Users` the right to create files and folders, which is why the data directories are re-created with inheritance off rather than left to inherit. The broker refuses to start when the config file or its directory is writable by anyone but the service account, Administrators, SYSTEM, TrustedInstaller and CREATOR OWNER, or is owned by someone else, or when any directory above has a NULL DACL (`ConfigLoader`, `docs\policy.md`). The VHD inspector's location screen applies the same rule to `vhdkit-cli.exe`, its directory and every ancestor to the drive root (`CliVhdInspector.UntrustedLocation`), which is why the binaries go under Program Files and not under a profile or ProgramData. The script grants the service account less than the broker's check tolerates (read-only on the config, so a compromised broker cannot rewrite the policy that confines it), and the audit and state directories are the only places it writes. Before registering the service, the script runs the same checks read-only on the finished layout (`Get-BrokerInstallProblems`, built on `Get-UntrustedWriterChain`, including the walk up to the drive root, where an ancestor counts only for rights that rename, delete or re-ACL the child), and rolls everything back with the findings if any fail. The install directory gets an explicit protected ACL (Administrators and SYSTEM full, the service account read and execute) rather than the stock Program Files one; an ancestor that a normal user can rename or replace still fails the check, which is why a `-InstallDir` that ends in `HyperWard\Broker` but sits under a writable directory is refused after the copy and leaves nothing behind.

Registered service: name `hyperward-broker`; command line `"<exe>" --service --config "<config>" --audit-file "<audit>" --ownership-file "<ownership>" --pipe <name>`, every path absolute, because the SCM starts a service in the system directory; startup type delayed automatic, dependent on `vmms` (the Hyper-V Virtual Machine Management service); recovery: restart after 5 s, 30 s, then 2 min, counter reset after a day, also applied when the service ends with a non-zero exit code (`sc failureflag`).

## Which account

Default: **`NT SERVICE\hyperward-broker`, a virtual service account, added to Hyper-V Administrators.** Why:

- It is the configuration that has run on a real host (`phase0.md`, spike 3): reads, with a non-member caller refused by the pipe's access list and a member of the config served.
- The broker needs the right to manage Hyper-V and nothing else. Hyper-V Administrators carries that and does not make the broker a local administrator. That is not a small grant (`phase0.md` says to treat the group as equivalent to local Administrator for anything touching guests or disks), but it is smaller than SYSTEM: no write access to the rest of the system, no SYSTEM token to impersonate into other services.
- A virtual account has no password to store or rotate and is its own SID, so the ACLs above name exactly this service and nothing else, and the audit directory warning ("can be changed by an account that is not the service account...") does not fire.
- It counts as a service identity for the VHD inspector's trusted-writer set (NT SERVICE\\* is accepted, a person's account is not).

`-Account LocalSystem` is offered, not recommended: it works without the group change and sidesteps the open question in `phase0.md` of whether `vmms` checks file access against the service or the caller, but a compromise of the broker is then a compromise of the machine, and the broker parses requests from less-trusted callers by design. Use it only to separate "the virtual account lacks a right" from "the broker is wrong" while debugging, then reinstall with `-Reinstall`.

Membership of Hyper-V Administrators is read when the service's token is built, so it applies from the next start. The script adds the member before starting and finds the group by its SID (S-1-5-32-578), so a localized group name works.

## The service host (`--service`)

`Program.cs` already supported `--service` before this work: it builds the server, then hands it to `ServiceBase.Run`. What was added: the service name is set; a run that throws or ends by itself (for example the pipe name is already taken, which `RunAsync` reports on its first instance) now stops the service with exit code 1 and lets the recovery actions restart it, where before the service stayed "Running" and served nothing; stop cancels the token and waits up to 20 seconds, asking the SCM for more time; shutdown takes the same path; and the process exit code is the service's. The only dependency is `System.ServiceProcess.ServiceController`, which was already referenced. This is not NativeAOT: the broker project is a framework-dependent publish today and this was not changed or tried as AOT.

Without `--service` the same command line runs in the foreground and stops on Ctrl+C, which is how to see a startup refusal (below).

## After installing: use it

The script prints these with your names filled in:

- Caller pipe `\\.\pipe\hyperward-broker`; the MCP server and Python client read `HYPERWARD_BROKER_PIPE=hyperward-broker`.
- Operator pipe `\\.\pipe\hyperward-broker-admin`, present only when some caller in the config has `approval`; elevated Administrators only.
- `& "C:\Program Files\HyperWard\Broker\hyperward-broker.exe" --pending --pipe hyperward-broker`, then `--approve <id>` or `--deny <id>`, from an elevated prompt.
- As a caller: `--client whoami` and `--client list_vms`.
- Audit: `Get-Content C:\ProgramData\HyperWard\Broker\audit\hyperward-broker-audit.jsonl -Tail 20`.

## If it does not start

The broker refuses to start on a bad or writable config, or a taken pipe name. As a service, that shows only as a Service Control Manager event (7000 or 7034) and the audit file, because a service has no console. To read the message, run the printed command line without `--service` in an elevated console as an account in Hyper-V Administrators (or `-Account LocalSystem` via `psexec -s`), and read stderr. The usual causes: an ACE the ACL check names (fix it, do not widen the trusted set); the audit directory is not writable by the service account (reads still work, destructive requests are refused); the ownership file is damaged (disk operations are refused until it is repaired); the group change has not taken effect (restart the service).

There is deliberately no startup log file: the broker's own record is the audit file. A startup refusal before the audit file is open is therefore not recorded anywhere persistent. That is a known gap.

## Upgrade, uninstall

Upgrade: `.\scripts\install-broker.ps1 -Reinstall` (no `-ConfigFile` keeps the installed config). It stops the service, replaces the binaries, re-applies the ACLs and runs the ACL check, and only then deletes and recreates the service (see \"Order of the steps\" for what happens on failure). Pending approvals live in memory and are lost; open guest sessions are closed.

Uninstall: `.\scripts\uninstall-broker.ps1` stops and deletes the service, removes the account from Hyper-V Administrators and deletes the install directory. The config, audit log and ownership file are kept, because the audit log is the record of what the callers did; `-RemoveData` deletes them too and cannot be undone. The script refuses an `-InstallDir` or `-DataDir` that does not end in `HyperWard\Broker`. Both scripts accept `-WhatIf`.

## What a person with administrator rights must check

None of this has run. In order:

1. `.\scripts\install-broker.ps1 -ConfigFile <yours> -WhatIf`, then read every line it would run.
2. Run it for real without `-Start`. Check that \"ACL check passed\" is printed before the service is created. Then `Get-Acl` on the three data directories and the config file by hand, and `sc.exe qc hyperward-broker`, `sc.exe qfailure hyperward-broker`, `sc.exe qfailureflag hyperward-broker`: the account, `DELAYED`, the `vmms` dependency, three restart actions.
3. `net localgroup "Hyper-V Administrators"` lists `NT SERVICE\hyperward-broker`.
4. `Start-Service hyperward-broker`; `--client whoami` as a listed caller shows caller and `NT SERVICE\hyperward-broker`; an unlisted account is refused at the pipe; `--pending` works elevated and is refused non-elevated.
5. `Stop-Service` returns within a few seconds and the audit file ends cleanly; `Restart-Service` works; killing the process (`Stop-Process -Name hyperward-broker -Force`) brings it back after about 5 seconds.
6. Start a second broker in a console on the same pipe name while the service runs: the second one must fail, and with the pipe taken before the service starts, the service must stop itself with exit code 1 rather than sit "Running".
7. A config that a non-administrator can write (add an ACE for Users, start the service): it must refuse to start. Then remove the ACE.
8. Reboot: the service comes up after `vmms`.
9. Failure paths, each on a disposable machine: `-InstallDir C:\Users\<you>\HyperWard\Broker` (or a folder under a directory Users can write) must print the ACL findings, leave no `hyperward-broker` service (`sc.exe query hyperward-broker`), no membership in Hyper-V Administrators and no directory it created; a path through a junction, a non-fixed drive and a path not ending in `HyperWard\Broker` are refused before anything changes; `-Reinstall` with a deliberately bad `-InstallDir` leaves the old service registered and running as before; to exercise the post-delete rollback, make `New-Service` fail (for example give `-ServiceName` an invalid dependency by editing a copy of the script) and confirm the old service comes back with `sc.exe qc`; the confirmation that the rollback also removed `NT SERVICE\hyperward-broker` from the group.
10. `.\scripts\install-broker.ps1 -Reinstall` over a running install, and `.\scripts\uninstall-broker.ps1` leave what this page says.
11. Windows PowerShell 5.1 and PowerShell 7 both run the scripts (they were parse-checked on 5.1 only). Things most likely to need fixing are `New-Service` followed by `sc.exe config ... obj=` for a virtual account, and `Set-Acl` assigning the Administrators owner, which the helper skips if refused.
