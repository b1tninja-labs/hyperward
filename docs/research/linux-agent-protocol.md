# Guest frame protocol, as a Linux agent must speak it

Written from the repository source on 2026-12-02: `src/HyperWard.Guest/Protocol.cs` (frames, messages), `src/HyperWard.Guest/GuestClient.cs` (the host side), `src/HyperWard.Agent/Session.cs` and `ChildProcess.cs` (the Windows agent: `PipeProcess` and `PtyProcess` live in `ChildProcess.cs`). The spike agent in `agent-linux/hyperward-agent.c` implements this document; `agent-linux/tests/test_agent.py` tests it. Version 1 is unchanged by this document; version 2 (see the end) is implemented by the Linux agent and, on the host, by `GuestClient`.

## Transport

A reliable byte stream (Hyper-V socket on Windows, AF_VSOCK on Linux, a TCP loopback socket in tests). Frames are written back to back; reads must cope with a frame split across reads and several frames in one read (`test_split_and_coalesced_writes`). Whoever writes frames from several threads must write each frame whole (the Windows agent takes a write lock per frame).

## Frame

All integers little-endian.

| Offset | Size | Field |
|---|---|---|
| 0 | 4 | `length`: bytes after this field = 5 + payload length |
| 4 | 1 | `type` |
| 5 | 4 | `channel` |
| 9 | `length - 5` | payload |

- `MaxPayload` = 1 048 576 (1 MiB). A reader rejects `length < 5` or `length - 5 > MaxPayload` (`Frame.ReadAsync` throws `InvalidDataException`; the Windows agent and the host both end the connection, no Error frame). A writer must refuse a larger payload (`Frame.Encode` throws), so data is chunked at 1 MiB (`GuestChannel.Write`); the agents read children in 16 KiB chunks.
- `channel` is one process. The host numbers channels; `GuestClient` starts at 1 and increments, never reusing an id. Channel 0 carries the Hello and is not a process.
- Control payloads are UTF-8 JSON. Data payloads (Stdin, Stdout, Stderr) are raw bytes.

## Types

| Value | Name | Direction | Payload |
|---|---|---|---|
| 0x01 | Hello | agent to host, channel 0, first frame, sent on connect | JSON `HelloMessage` |
| 0x10 | Start | host to agent | JSON `StartMessage` |
| 0x11 | Started | agent to host | JSON `StartedMessage` |
| 0x12 | Stdin | host to agent | raw bytes; an **empty** payload closes the child's stdin |
| 0x13 | Stdout | agent to host | raw bytes (in pty mode: all output) |
| 0x14 | Stderr | agent to host | raw bytes (pipe mode only) |
| 0x15 | Exit | agent to host | JSON `ExitMessage`; sent after all output; the channel is then finished |
| 0x16 | Resize | host to agent | JSON `PtySize` (pty mode only) |
| 0x17 | Kill | host to agent | empty |
| 0x1F | Error | agent to host | JSON `ErrorMessage`; on a channel that never started it ends that channel |

## JSON shapes

Written by `System.Text.Json` with source generation, `PropertyNamingPolicy = SnakeCaseLower`, default options otherwise: compact, members in declaration order, **null members are written as `null`**, member names are matched case-sensitively when reading, unknown members are ignored.

```
Hello    {"agent":"hyperward-agent","version":1,"os":"Microsoft Windows 10.0.26100"}
Start    {"file":"cmd.exe","args":"/c echo hi","cwd":null,"pty":null}
         {"file":"sh","args":null,"cwd":null,"pty":{"cols":80,"rows":24}}
Started  {"pid":4242}
Exit     {"exit_code":0}
Resize   {"cols":120,"rows":40}
Error    {"message":"..."}
```

- `Hello`: `agent` string, `version` int (`Session.ProtocolVersion` = 1), `os` string (`RuntimeInformation.OSDescription`). `GuestClient` waits for it and throws unless `version` is 1 or 2 (`GuestClient.MinProtocolVersion`/`MaxProtocolVersion`).
- `Start`: `file` string (executable path or name), `args` string or null, `cwd` string or null, `pty` object or null (null = pipe mode, an object = pseudo console of that size). The host builds `args` with `CommandLine.Join`.
- `PtySize`: `cols`, `rows`, 16-bit signed integers.
- `Started.pid` is the agent-side process id. `Exit.exit_code` is the process exit code.

### Exact bytes

Python's `json.dumps(obj, separators=(",", ":"), ensure_ascii=False)` gives the same bytes as the C# writer **except** that `System.Text.Json`'s default encoder writes `"`, `'`, `<`, `>`, `&`, `+`, backtick and every non-ASCII character as `\uXXXX`. Both are valid JSON, so receivers must parse, never compare bytes. `agent-linux/tests/crosscheck.ps1` compares 14 frames from the Python client against the real `Frame.Encode`/`AgentJson`: 13 are byte-identical (including a 1 MiB payload and channel 0xFFFFFFFF), and the one with `"` in `args` differs only in that escaping and is compared after parsing.

## Behaviour of the Windows agent (what a client sees)

- **Connect**: Hello is the first frame. One process per Start; Started follows once the process exists. A failed Start (bad JSON, channel in use, process could not be created) is an Error on that channel instead of Started.
- **Output**: Stdout and Stderr in the order the pumps read them (no ordering between the two streams). Exit comes after both streams reached end of file and the process exited.
- **Stdin**: written in order on a per-channel task so a child that does not read cannot stall the frame loop; more than 4 MiB waiting makes the agent send an Error and kill the child. A write failure sends an Error (`stdin: ...`). Input for a channel that already ended is ignored.
- **Resize**: ignored in pipe mode. **Kill**: `Process.Kill(entireProcessTree: true)` in pipe mode, `TerminateProcess` (exit code 1) in pty mode; late Kill for a finished channel is ignored.
- **Unknown or misdirected frame types** (including Hello from the host, or agent-to-host types) get an Error on the frame's channel; the connection continues. The host, for its part, ignores frames for channels it does not know, so an Error on channel 0 is dropped by `GuestClient`.
- **Connection end** (either side): the agent kills every process the connection started.
- **Host buffering**: `GuestClient` keeps a bounded buffer per channel and per session and discards output beyond it (the Exit event reports the discarded byte count). The protocol has no flow control, so a host must read while it writes.

### Windows-specific parts

- `Start.args` is "already quoted with the MS C runtime rules" (`CommandLine.Join`, which mirrors `subprocess.list2cmdline`) because `CreateProcess`/`Process.Start` take a command line. **Linux has argv, not a command line**: a Linux agent cannot recover the original argument list from that string without guessing, and a split that works for most strings is a security bug for the rest. Hence version 2.
- `Start.file` on Windows is searched with Windows rules. `pty` means ConPTY (output is VT text including stderr).
- Exit codes are Win32 codes; `Kill` in pty mode yields 1. The Linux agent reports `128 + signal` for a signalled child (what .NET's `Process.ExitCode` reports on Linux), so a killed child is 137.
- `Hello.os` is `RuntimeInformation.OSDescription`; the spike agent sends `Linux <kernel release>`.

## Protocol version 2 (host side implemented in `GuestClient`; the Windows agent still says 1)

Version 1 stays exactly as above. Version 2 adds one member and changes no frame type:

```
Start (v2)  {"file":"/bin/echo","args":null,"cwd":null,"pty":null,"argv":["echo","a b","$(id)"]}
```

- `argv`: array of strings, the complete argument vector including `argv[0]`. No string may contain NUL. When present, `args` must be null or absent.
- `file`: the path or name to execute; if null or empty, `argv[0]` is used. A name without `/` is searched along the agent's `PATH` **without a shell** (the spike does its own search, because `execvp` falls back to `/bin/sh` for a script without `#!`).
- A v2 agent that receives a Start with a non-empty `args` and no `argv` answers with an Error (the spike does; `args` null or empty with only `file` runs `file` with no arguments, which is what a v1 `Start` for a bare command means).
- The Hello `version` is 2. The host must choose the Start shape from `Hello.Version`: v1 agents ignore unknown members (`argv` would be silently dropped and the program run with no arguments), so a host must never send `argv` without having seen `version >= 2`. `GuestClient` does exactly this: it accepts a Hello of 1 or 2 (anything else is refused, as before), and `Start` sends `args` built by `CommandLine.Join` to a version 1 agent (no `argv` member at all: `StartMessage.Argv` is omitted from the JSON when null, so version 1 frames are unchanged) and `argv` with `args` null to a version 2 agent. Under version 2 `Start` also refuses, before sending anything, an argument containing NUL. The guest-exec tier check and the output caps are in the broker and the channel, not in the frame shape, and are unchanged. Tests: `GuestProtocolVersionTests`.
- The Windows agent announces version 1 and has no `argv` start: a Start carrying `argv` is answered with an Error (it would otherwise run the program with no arguments, since `args` is null). `AgentResidualTests.AStartWithArgvAndNoArgsIsRefusedNotRunWithoutArguments`.
- Everything else (channels, Stdin close, Kill, Exit, Error) is shared. The host needs no change for pty against a v2 Linux agent: `GuestClient.Start` already sends `pty` with the `argv` shape (`GuestProtocolVersionTests.AVersion2StartWithPtyKeepsThePtyAndArgv`).

### Pty mode on Linux

- **Start**: `pty` is `{"cols":N,"rows":N}`, both required, each 1..32767 (PtySize is 16-bit signed; zero, negative, fractional, missing or non-numeric is an Error "bad start message" and nothing starts). The agent opens a pseudo terminal with `posix_openpt`/`grantpt`/`unlockpt`/`ptsname_r` (not `forkpty`, which needs libutil in a static glibc build) and sets the size on the master before the fork. The child calls `setsid()`, opens the slave, makes it the controlling terminal (`TIOCSCTTY`), dups it onto fds 0, 1 and 2, sets `TERM=xterm-256color` if the agent has none, then `chdir`/`execve` as in pipe mode. The child is therefore a session leader and its process group is the terminal's foreground group. A failed `chdir`/`execve`/terminal setup is still an Error before Started.
- **Output**: stdout and stderr are the same terminal, so everything arrives as Stdout frames (VT text, with the line discipline's `\r\n`); there are no Stderr frames. The echo of typed input is part of the output.
- **Stdin**: bytes are written to the master, so the line discipline applies: `0x03` (Ctrl-C) becomes SIGINT for the foreground group (a `sleep` exits 130, shown as `^C` in the output), `0x04` (Ctrl-D) at the start of a line is end of file for the reader. An **empty Stdin does not close anything** in pty mode (there is no EOF to send); it is ignored, as on Windows.
- **Resize**: `{"cols":N,"rows":N}` becomes `ioctl(TIOCSWINSZ)` on the master, and the kernel sends SIGWINCH to the foreground group. A malformed or out-of-range Resize, or one for a pipe or unknown channel, is ignored (logged), not an Error: an Error on a live channel would end it at the host.
- **Kill** and connection end: `killpg(SIGKILL)` on the child's group (the child's pgid is its pid because of `setsid`), then the exit code is 137. Processes that left the group or session (`setsid sleep`) are not reached; closing the master also hangs up the session, which kills most of them.
- **Exit**: sent after the child has been reaped and the master has been drained. Output the child wrote before exiting stays in the kernel's pty buffer and is still delivered (`test_pty_exit_with_output_still_queued`, and 300 000 bytes unread at exit). The master reports end of file only when every holder of the slave is gone, so after the reap the agent waits only until one poll round finds nothing to read; a background process that kept the terminal open does not hold the Exit back.
- **Buffering** is bounded as in pipe mode: output is read 16 KiB at a time and forwarded at once (the kernel's pty buffer is the only queue; a host that does not read stalls the child, not the agent's memory), and input waiting for a child that does not read is capped at 4 MiB, after which the agent sends an Error and kills the child.
- **Cleanup**: the master and its duplicate (one for reading, one for writing) are closed when the channel finishes, fails to start or the connection ends, and every child is reaped; `test_pty_open_close_cycles_leak_no_fd_and_no_zombie` runs 100 open/exit/kill cycles and compares the connection process's open descriptors and children before and after.

## What the spike agent does beyond the Windows agent (and where it differs)

- Refuses a Start on channel 0 or on a channel in use (an Error); at most 64 live channels (an Error, "too many channels"); at most 1024 argv entries.
- Oversize or undersize `length`: sends an Error on channel 0, then closes (the Windows agent closes without the Error).
- A child that exits while stdin data is still queued: the queued input is dropped silently (the Windows agent sends an Error). Reporting the same would end the channel at the host, which is wrong for `true`-style commands that never read stdin; worth deciding before the real agent.
- A failed `execve` or `chdir` is reported before Started (through a close-on-exec pipe), as an Error, not as a started process that exits 127.
- Children get their own process group; Kill and connection close use `killpg(SIGKILL)`, so grandchildren die too (`test_kill_takes_the_process_group`).
- Each accepted connection is served by a forked process, so one stuck connection does not block the next, and the children of one connection die with that connection.
