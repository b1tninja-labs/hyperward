# Mutation sweep of the Linux guest agent

Status: done 2026-12-04 against `b341cd4` (the head of the branch at the start). This is the first sweep of `agent-linux/hyperward-agent.c`; the five sweeps in `mutation-sweep.md` covered the C# code and the Python binding and never touched it. It adds tests, fixes one real bug (with its test written first) and adds this document. The method is the one in `mutation-sweep.md`; what differs is written down below.

## Result

| | count |
|---|---|
| mutations written | 476 |
| did not compile under `-Wall -Wextra -Werror` in any form (J16, J17, P14, R50) | 4 |
| mutations run | 472 |
| killed by `make check` as it was | 193 |
| survived (no test failed) | 279 |
| survivors now killed by a new or strengthened test | 164 |
| survivors killed by `make fuzz` (LeakSanitizer) and not by `make check` | 3 |
| survivors judged equivalent or not observable | 112 |

The pattern is the same as in the C# sweeps, with a twist. The tests that existed pin what the agent does when a host behaves (output, exit codes, kill, the caps in their headline form) and the fuzzer pins that it does not crash or leak on hostile input; neither pins the *exact* rules of the parser (which bytes are UTF-8, which escapes, which window sizes, what a member may be), the exact constants (1024 argv entries, 4 MiB of stdin, 1 MiB of queue, 8 MiB of hard cap, the 500 ms final flush), the memory behaviour of the queue under a host that reads slowly, or the child's environment (descriptors, signal dispositions, `TERM`, the program lookup). Those are where the survivors were. Of the 279 survivors, 115 are in the JSON reader, the UTF-8 check, `json_str` and the Start and window-size parsers (R 50 of 66 mutations survived, U 15 of 20, J 14 of 17, S 18 of 28, D and P 18 of 24), 62 in the output queue and the constants (Q 47 of 58, C 15 of 23), 45 in the child's setup and the program lookup (K, of 88), and 54 in the connection loop and `main` (L 30 of 64, M 24 of 33). Frame handling (F) and stdin (T) were already well pinned: one survivor each. Many of the survivors are equivalent (see below), which is what a defensive parser written twice over looks like.

A note on the first pass. It was run ten at a time, and the flood tests (`test_unread_output_flood_*`, `test_two_channels_at_once`, `test_too_many_unanswered_requests_close_the_connection`) are timing-sensitive: under that load they failed for mutations that cannot affect them (a comparison in the UTF-8 check, for one). Every mutation killed only by those tests was therefore run again, at three to six at a time, against the strengthened suite, and counted as killed only if a test that is not timing-sensitive failed or a test that asserts the very thing mutated (a log line, an option) did. The 193 "killed by `make check` as it was" are kills by a test that is not in that list, or a hang or a crash of the whole run. The table gives the test.

## A real bug, found by this sweep

`json_str` (which writes every Error message and the Hello) bounds its output so that it cannot overrun its buffer, and wrote the closing quote through the same bounded macro. A message whose escaped form reaches the bound lost the closing quote, so the Error frame was not JSON. Control characters are escaped six-fold (`\u0001`), so a program name of about 80 of them is enough: the name is echoed in `could not start <name>: ...`, and the host's `JsonDocument.Parse` throws on the frame. A bad Start from a hostile or buggy host can therefore make the agent send the host an unparseable frame. The fuzzer did not find it because its programs are mostly printable. B01 is the mutation that puts the bug back.

The test, `test_error_message_is_escaped_and_always_valid_json`, was written first and failed (`JSONDecodeError: Unterminated string`) on the unchanged source. The fix is one line: the closing quote is written unconditionally. Room for it is guaranteed because every other write stops 8 bytes short of the bound. No other line of the agent changed.

## What was in scope

All of `agent-linux/hyperward-agent.c` (893 lines): the outbound queue and its three limits, the frame loop, the JSON reader and the UTF-8 check, `Start` (program lookup without a shell, the child's setup in pipe and pty mode), `Stdin`, `Resize`, `Kill`, the command line and the peer check. The `install.sh`, the systemd unit and `probe-vsock.sh` were not mutated.

## Method of this pass

- One mutation at a time. A script took the source, replaced one exact text, built it with the flags of `make` (static, `-Wall -Wextra -Werror`, stack protector, `_FORTIFY_SOURCE=2`, full RELRO, `noexecstack`; `strip` left out), ran `tests/test_agent.py` against that binary (`HW_AGENT`) and recorded the failing tests; a run that did not finish in 200 s counts as killed (the suite hangs or the agent crashes). The source in the tree was never edited for a mutation: each build was from a copy, so nothing needs reverting.
- Mutations that did not compile (an unused parameter after a check was removed, say) were rewritten in a form that does where one existed (14 of them); four have no form that compiles under `-Werror` and are listed as such.
- The sanitizer targets were run on the unmutated source (`make asan`, `make fuzz`, both green) and `make fuzz` (seed 1, 120 iterations) on the survivors that are leaks, which `make check` cannot see: K69, S27 and L61. Q55 was run too and is a false alarm (the pointer is a global, so LeakSanitizer treats it as reachable).
- Ids: `C` constants, `Q` the outbound queue, `U` the UTF-8 check, `J` `json_str`, `R` the JSON reader, `D` and `P` the window-size parser, `S` the Start parser, `K` the child and its setup, `T` stdin, `F` frame handling, `L` the connection loop, `M` the command line and `main`, `B` the bug.
- Test runs that matter on a loaded machine: the new tests for memory (`VmHWM`) and CPU time are skipped under `make asan` (`ASAN_OPTIONS` set), where the sanitizer's own allocations dominate; they run under `make check`.

## Equivalent or not observable

| Ids | Why no test can kill them |
|---|---|
| C18 | The default stall timeout (30 s) is only reached by a peer that is wedged for 30 s; every test passes `--stall-ms`, and the option is pinned (C21). A test of the default would add 30 s to the suite. |
| Q01, Q03 | The hard-cap test in `out_append` repeats the one in `send_frame`, which runs first (and logs); no frame is longer than 1 MiB, so `n > OUT_HARD_CAP` cannot hold. |
| Q02, Q20, Q29, Q35, Q38, Q39 | The edge of a cap by one byte (or nine, or one millisecond): the queue's exact size at that moment depends on the socket buffer. Each cap's value is pinned (the log line carries 8388608; the memory measured is 1 MiB, C11, C12, C13, C15, C16); the exact edge is not observable. |
| Q05, Q08, Q09, Q10, Q17, Q41, Q42, Q44, Q48 | How the queue's buffer is compacted and grown, and checks a frame of 0 bytes or over 1 MiB would trigger and the agent never builds (it reads 16 KiB at a time and its own messages are short): what is sent is the same. A slow reader's memory is pinned (Q04) so the compaction itself is not equivalent, only these variants of it. |
| Q13, Q45, J03 | Written as a no-op by mistake (`n - 0`, `type ^ 0`, a `continue` in both branches); the program is the same. |
| Q14, L31, K70, M15, L13 | No system call is interrupted: the agent installs no signal handler (SIGPIPE is ignored, SIGCHLD ignored or default), so `EINTR` never happens, and a spurious `EAGAIN` after `POLLIN` cannot be arranged. |
| Q18, L03 | The connection socket's blocking mode: sends carry `MSG_DONTWAIT` and `recv` is only called after `poll` says readable, so a blocking socket behaves the same. |
| Q19 | `MSG_NOSIGNAL` repeats the process-wide `SIG_IGN` for SIGPIPE (which is pinned, M05). |
| Q26, Q53 | `POLLOUT` on the connection and a `poll` in the final flush only change how soon the loop wakes; the loop runs every 20 ms and the final flush is bounded by time either way (C19, C20). |
| Q51, L04, Q46, Q49 | A failing send at the top of the loop, on the Hello, or of a frame past the 8 MiB hard cap: the next step fails the same way (the next `recv` or the next frame) and ends the connection. |
| L07, L08, L09, L12, L02, L15, M17, M18, M22, M10, M28, M33, L38 | Checks around `poll` and `accept` that cannot differ: `poll` fails only for a bad descriptor, a zero `revents` is skipped one line later, Linux reports `POLLIN` with the hang-up, 16 bytes of slack in the receive buffer, a length of 4 closes with the same message either way (the message is chosen by `len < 5`), `accept` always returns a full `sockaddr_vm` of the right family, the extra CID (-1) never equals a CID, the backlog of one connection at a time, the exit status of a connection process (nobody waits for it), and the monotonic clock against the real-time clock (they differ only when the wall clock steps during a stall), and `waitpid` returning -1 (only for a child that is not ours). |
| M20 | Needs a peer with CID 2. The loopback tests reach the agent as CID 1 and allow it with `--allow-peer-cid`, so the host's own CID is only exercised by `scripts/test-linux-agent-wsl.ps1` (the Windows host connects to the WSL agent as CID 2); that script was not run once per mutant. Not run. |
| M07 | The listening socket without `SOCK_CLOEXEC`: children are forked from a connection process that has already closed it (pinned, M25), so no `exec` could inherit it. |
| Q31, Q32, Q36, L41, L42, L43, L44, L32 | The pty end-of-output rule (`got_data`, `was_reaped`): it closes a pty master that is idle after the child was reaped, for a background process that keeps the terminal open. On this kernel the pty is hung up when the session leader exits, the master's read then returns `EIO` and is closed by the read path, so the rule never decides anything. `test_pty_exit_is_not_held_up_by_a_background_process_keeping_the_tty` passes with the rule removed (L43). Kept as the code of a kernel that does not hang up; not observable on this one. (L45, the same rule applied to pipes, is killed.) |
| Q11 | The stall clock restarting when the queue becomes non-empty: `out_flush` runs at the top of every pass and restarts it with every accepted byte, so a stale value is only seen when the socket is already full with an empty queue, which needs the peer's receive buffer exactly full. |
| Q55, K05, K06, K10, K24, K43, K62, L57, L58, L59, L60, L63 | Teardown and failure paths with no visible effect: `g_out` is a global (reachable for LeakSanitizer, and the process exits), the output descriptors are already closed when a channel is freed after exit, `kill` of a reaped pid (needs a pid that was reused), a no-op as written (K24), `fork` failing, the exit status of a child whose `exec` failed (the parent reads the errno from the pipe), zombies and memory of a connection process that exits at once after the `SIGKILL`, and `waitpid(0)` on an empty slot (children are in their own groups, so nothing matches). |
| K15, K39, K40, K46, K47, K48, K51, K55, K63 | Redundant steps of the child's setup: `<=` against `<` for a candidate path that still fits the 4096-byte buffer (dl + 1 + flen + 1), `O_NOCTTY` and `grantpt` do nothing on devpts, the slave descriptor is closed by `dup2`, `close` and `exec`, a session leader that opens a terminal with no controlling terminal gets it without `TIOCSCTTY`, and both the child and the parent set the process group. |
| D04, D06, P01, S01, D07, D08, D09, D10 | Redundant guards of the window-size parser: a 0, an empty number or `{}` is refused one line later by `!c || !r`; a `.`, `e` or `E` after the digits leaves a character that is neither `,` nor `}`, which is refused next. |
| S08, S15, S19, S28, R60, R63 | The error flag was already set by the function called (`parse_string`, `skip_value`), and every caller checks it before using anything. |
| R10, R11, R23, R35, R36, R46, R47, R61, R64, U09, R05 | A string, a container or a literal cut off by the end of the payload: it is unterminated, so it is refused whatever the length checks above it say (they only decide whether a stale byte past the end is read, and none of them can make the value complete). |
| R67 | Every caller of `is_null` skips white space first. |
| U06 | `0xEF` is taken by the three-byte range tested first, so lowering the four-byte range's start to `0xEF` changes nothing. |
| J04, J13, J14, J15 | Bounds of the output buffer of `json_str` that no message reaches: only control characters grow (six-fold) and they have a bound of their own (pinned by the 500-character message, B01), the other bounds are one byte of slack in a buffer that has four spare bytes. |
| T21 | `send_error` returns non-zero only past the hard cap, where the connection ends at the next frame anyway. |

## Tests added

All in `agent-linux/tests/test_agent.py`, class `AgentTests` (and one assertion in `PeerCidTests`). The helper `Agent` now takes `env=` and starts the agent with stdin on `/dev/null`.

| Test | Kills |
|---|---|
| `test_a_frame_one_byte_short_is_not_handled_yet` | a frame handled one byte early |
| `test_a_host_that_reads_slowly_but_steadily_is_served_in_bounded_memory` | the queue never compacting, and the stall clock not restarting with every accepted byte |
| `test_a_paused_connection_does_not_spin_and_never_queues_past_the_cap` | the loop spinning while the queue is full; the cap checked once per round instead of per read |
| `test_a_wedged_host_that_keeps_sending_requests_is_still_disconnected` | the stall clock restarting with every appended frame |
| `test_agent_log_lines` | the log lines that operators read (accepted, started, exit, bad frame length, connection closed) |
| `test_argv_limit_is_1024_entries` | the argv limit to the entry |
| `test_bad_frame_length_says_which_limit` | the two messages for a bad frame length, and a length of exactly 5 |
| `test_child_gets_default_signal_dispositions_and_its_own_argv0` | SIGPIPE ignored in children; the program as argv[0] when no argv is sent |
| `test_children_inherit_only_stdio_and_term_is_defaulted` | descriptors leaked into children (pipe and pty, from other channels), `TERM` |
| `test_command_line_is_checked` | usage, an unknown argument, an option without its value, a port already bound |
| `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` | a final flush that went on trying against a peer that is gone |
| `test_error_message_is_escaped_and_always_valid_json` | the bug above; the escaping of quote, backslash, control characters and DEL in an Error; a message cut mid-character becoming U+FFFD each; a cut that leaves a lone continuation byte; a message ending on a character boundary |
| `test_every_channel_with_pending_stdin_and_output_at_once` | the size of the poll array (64 channels, three descriptors each) |
| `test_exit_is_noticed_without_any_descriptor_event` | the poll timeout bounding the latency of noticing an exit |
| `test_exit_waits_for_stderr_held_open_by_a_background_process` | the exit condition (both output descriptors closed) |
| `test_exit_waits_for_stdout_held_open_by_a_background_process` | the pty end-of-output rule being applied to pipes |
| `test_hello_version_option` | `--hello-version` |
| `test_json_string_escapes_in_argv` | every JSON escape, upper- and lower-case hex, the boundaries of the 1-, 2-, 3- and 4-byte encodings, surrogate pairs and every way a pair can be wrong, NUL, an unknown escape, a literal control character |
| `test_json_structure_edge_cases` | white space of every kind, `null` members, nesting depth 17 against 18 and a million (stack), scalars, 40 malformed shapes (a missing colon, comma, bracket or brace, a wrong type, trailing text, a byte standing where a quote or bracket should be) |
| `test_kill_reaches_a_child_that_left_its_process_group` | `Kill` of a process that moved out of its group |
| `test_listener_descriptor_is_not_inherited_by_connection_processes` | the listening socket kept by connection processes |
| `test_output_queue_stops_at_the_soft_cap` | the soft cap, measured in the connection process's memory |
| `test_program_lookup_without_path_and_with_odd_path_entries` | no `PATH`, an empty `PATH` entry, an over-long entry, which error is reported when several directories fail |
| `test_pty_size_member_rules` | window sizes at 1 and 32767 and every way to refuse one (Start: error; Resize: ignored), extra members, repeated members |
| `test_stdin_close_and_kill_for_channel_zero_touch_nothing` | empty slots matching channel 0 |
| `test_stdin_queue_limit_is_4_mib_beyond_the_pipe` | the stdin limit to the byte (exactly 4 MiB queued is allowed, one byte more kills the process) |
| `test_stdin_still_reaches_a_child_while_output_is_backed_up` | stdin that waits in the agent not being flushed while output is paused |
| `test_stdin_to_a_child_that_closed_it_does_not_kill_the_connection` | SIGPIPE ignored in the agent |
| `test_the_final_flush_to_a_wedged_peer_is_bounded` | the length of the final flush |
| `test_utf8_acceptance_table` | every lead byte and range of the UTF-8 check: 14 valid sequences (one per boundary) accepted byte for byte, 32 invalid ones (stray continuation, overlong, surrogate, over U+10FFFF, truncated, bad continuation at each position) refused |
| `test_which_member_names_the_program` | `file` empty or missing, `args` with and without `argv`, no argv, a repeated member, a missing working directory |

Changed tests: `test_too_many_unanswered_requests_close_the_connection` now asserts the cap's value in the log line (`outbound queue over 8388608 bytes`), and `test_connection_from_unexpected_cid_is_refused` that a refused peer is not then served.

## Not run, or not observable here

- Peer CID 2 (the host) cannot be reached on the loopback: the Python tests connect as CID 1 with `--allow-peer-cid 1`. The line that admits CID 2 is M20 above; `scripts/test-linux-agent-wsl.ps1` (Windows host as CID 2) passes on the final tree but was not run against the mutant.
- The default stall timeout of 30 s (C18) is not tested; it would add 30 s to the suite.
- The pty end-of-output rule (Q31, Q32, Q36, L41-L44) cannot be exercised on a kernel that hangs the pty up when the session leader exits.
- `make check`, `make asan` and `make fuzz` were run on the final tree. The three tests that read `VmHWM` are skipped under `make asan`.

## Mutations

`Location` is the line in `agent-linux/hyperward-agent.c` of the unmutated source of the first replaced text. "Killed by" is the first failing test; a mutation that makes the suite hang or the agent crash is "killed (the suite hangs or the agent crashes)".

| Id | Location | Mutation | Result |
|---|---|---|---|
| C01 | `:56` | MAX_PAYLOAD 512K | killed by `test_exactly_max_payload_is_accepted` |
| C02 | `:56` | MAX_PAYLOAD 2M | killed by `test_oversized_frame_is_refused_and_connection_closed` |
| C03 | `:57` | MAX_CHANNELS 63 | killed by `test_too_many_channels` |
| C04 | `:57` | MAX_CHANNELS 65 | killed by `test_too_many_channels` |
| C05 | `:58` | MAX_ARGV 1023 | survived; now killed by `test_argv_limit_is_1024_entries` |
| C06 | `:58` | MAX_ARGV 1025 | survived; now killed by `test_argv_limit_is_1024_entries` |
| C07 | `:59` | MAX_PENDING_STDIN 3M | survived; now killed by `test_stdin_queue_limit_is_4_mib_beyond_the_pipe` |
| C08 | `:59` | MAX_PENDING_STDIN 5M | survived; now killed by `test_stdin_queue_limit_is_4_mib_beyond_the_pipe` |
| C09 | `:59` | MAX_PENDING_STDIN 1K | killed by `test_exactly_max_payload_is_accepted` |
| C10 | `:60` | PROTOCOL_VERSION 1 | killed by `test_hello` |
| C11 | `:72` | SOFT_CAP 2M | survived; now killed by `test_output_queue_stops_at_the_soft_cap` |
| C12 | `:72` | SOFT_CAP 256K | survived; now killed by `test_output_queue_stops_at_the_soft_cap` |
| C13 | `:72` | SOFT_CAP 1.5M | survived; now killed by `test_output_queue_stops_at_the_soft_cap` |
| C14 | `:73` | HARD_CAP 16M | survived; now killed by `test_too_many_unanswered_requests_close_the_connection` |
| C15 | `:73` | HARD_CAP 4M | survived; now killed by `test_too_many_unanswered_requests_close_the_connection` |
| C16 | `:73` | HARD_CAP 2M | survived; now killed by `test_too_many_unanswered_requests_close_the_connection` |
| C17 | `:74` | STALL default 1s | survived; now killed by `test_a_paused_connection_does_not_spin_and_never_queues_past_the_cap` |
| C18 | `:74` | STALL default 300s | survived; equivalent or not observable |
| C19 | `:75` | FINAL_FLUSH 0 | killed by `test_oversized_frame_is_refused_and_connection_closed` |
| C20 | `:75` | FINAL_FLUSH 5s | survived; now killed by `test_the_final_flush_to_a_wedged_peer_is_bounded` |
| C21 | `:851` | stall-ms option ignored | survived; now killed by `test_a_wedged_host_that_keeps_sending_requests_is_still_disconnected` |
| C22 | `:850` | hello-version ignored | survived; now killed by `test_hello_version_option` |
| C23 | `:79` | g_stall_ms init 0 | killed by `test_backed_up_output_is_delivered_in_full_and_in_order_once_the_host_reads` |
| Q01 | `:123` | append n>HARD removed | survived; equivalent or not observable |
| Q02 | `:123` | append hard >= | survived; equivalent or not observable |
| Q03 | `:123` | append no hard check | survived; equivalent or not observable |
| Q04 | `:124` | append memmove condition false | survived; now killed by `test_a_host_that_reads_slowly_but_steadily_is_served_in_bounded_memory` |
| Q05 | `:124` | append memmove always | survived; equivalent or not observable |
| Q06 | `:124` | append memmove len wrong | killed by `test_backed_up_output_is_delivered_in_full_and_in_order_once_the_host_reads` |
| Q07 | `:124` | append off not reset | killed by `test_backed_up_output_is_delivered_in_full_and_in_order_once_the_host_reads` |
| Q08 | `:127` | grow no doubling | survived; equivalent or not observable |
| Q09 | `:126` | grow initial small | survived; equivalent or not observable |
| Q10 | `:125` | grow cond >= | survived; equivalent or not observable |
| Q11 | `:133` | progress not set on empty | survived; equivalent or not observable |
| Q12 | `:133` | progress always reset on append | survived; now killed by `test_a_wedged_host_that_keeps_sending_requests_is_still_disconnected` |
| Q13 | `:134` | append memcpy off | survived; equivalent or not observable |
| Q14 | `:145` | flush EINTR->fail | survived; equivalent or not observable |
| Q15 | `:146` | flush EAGAIN->fail | killed by `test_backed_up_output_is_delivered_in_full_and_in_order_once_the_host_reads` |
| Q16 | `:149` | flush progress not updated | survived; now killed by `test_a_host_that_reads_slowly_but_steadily_is_served_in_bounded_memory` |
| Q17 | `:152` | flush reset omitted | survived; equivalent or not observable |
| Q18 | `:143` | flush no MSG_DONTWAIT | survived; equivalent or not observable |
| Q19 | `:143` | flush no MSG_NOSIGNAL | survived; equivalent or not observable |
| Q20 | `:156` | stalled >= | survived; equivalent or not observable |
| Q21 | `:156` | stalled // | killed by `test_backed_up_output_is_delivered_in_full_and_in_order_once_the_host_reads` |
| Q22 | `:156` | stalled never | survived; now killed by `test_a_wedged_host_that_keeps_sending_requests_is_still_disconnected` |
| Q23 | `:156` | stalled inverted | killed by `test_backed_up_output_is_delivered_in_full_and_in_order_once_the_host_reads` |
| Q24 | `:751` | stall check removed in serve | survived; now killed by `test_a_wedged_host_that_keeps_sending_requests_is_still_disconnected` |
| Q25 | `:751` | stall log removed | survived; now killed by `test_wedged_host_is_disconnected_after_the_stall_timeout` |
| Q26 | `:752` | POLLOUT never | survived; equivalent or not observable |
| Q27 | `:752` | POLLOUT always | killed by `test_stdin_not_closed_keeps_process_alive` |
| Q28 | `:753` | paused never | survived; now killed by `test_a_paused_connection_does_not_spin_and_never_queues_past_the_cap` |
| Q29 | `:753` | paused > | survived; equivalent or not observable |
| Q30 | `:753` | paused always | killed (the suite hangs or the agent crashes) |
| Q31 | `:757` | got_data=0 | survived; equivalent or not observable |
| Q32 | `:757` | got_data=1 | survived; equivalent or not observable |
| Q33 | `:759` | paused stdin pollout dropped | survived; now killed by `test_stdin_still_reaches_a_child_while_output_is_backed_up` |
| Q34 | `:795` | mid-round soft cap check removed | survived; now killed by `test_a_paused_connection_does_not_spin_and_never_queues_past_the_cap` |
| Q35 | `:795` | mid-round soft > | survived; equivalent or not observable |
| Q36 | `:795` | mid-round got_data not set | survived; equivalent or not observable |
| Q37 | `:166` | send_frame hard check removed | survived; now killed by `test_too_many_unanswered_requests_close_the_connection` |
| Q38 | `:166` | send_frame hard check >= | survived; equivalent or not observable |
| Q39 | `:166` | send_frame hard +9 -> +0 | survived; equivalent or not observable |
| Q40 | `:166` | send_frame log removed | survived; now killed by `test_too_many_unanswered_requests_close_the_connection` |
| Q41 | `:160` | send_frame len>MAX >= | survived; equivalent or not observable |
| Q42 | `:160` | send_frame len check removed | survived; equivalent or not observable |
| Q43 | `:162` | frame len 4+len | killed by `test_agent_serves_a_second_connection_after_the_first_closes` |
| Q44 | `:167` | send_frame len&& removed | survived; equivalent or not observable |
| Q45 | `:164` | send_frame type | survived; equivalent or not observable |
| Q46 | `:799` | hard-cap check ignores ret in read | survived; equivalent or not observable |
| Q47 | `:799` | stdout/stderr type swapped | killed by `test_connection_close_kills_children` |
| Q48 | `:797` | read buf 16384->1024 | survived; equivalent or not observable |
| Q49 | `:821` | handle_frame errors ignored (Exit) | survived; equivalent or not observable |
| Q50 | `:787` | handle_frame ret ignored | survived; now killed by `test_too_many_unanswered_requests_close_the_connection` |
| Q51 | `:750` | out_flush fail ignored at top | survived; equivalent or not observable |
| Q52 | `:827` | final flush skipped | killed by `test_oversized_frame_is_refused_and_connection_closed` |
| Q53 | `:829` | final flush no poll | survived; equivalent or not observable |
| Q55 | `:831` | final flush free skipped | survived; equivalent or not observable |
| Q56 | `:828` | final flush break removed | survived; now killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| Q57 | `:781` | no best-effort error on bad len | killed by `test_oversized_frame_is_refused_and_connection_closed` |
| Q58 | `:781` | bad len messages swapped | survived; now killed by `test_bad_frame_length_says_which_limit` |
| U01 | `:176` | c<0x80 -> <=0x80 | survived; now killed by `test_utf8_acceptance_table` |
| U02 | `:177` | C2 -> C0 | killed by `test_invalid_utf8_in_start_is_refused_and_every_error_is_valid_json` |
| U03 | `:177` | DF -> E0 | survived; now killed by `test_utf8_acceptance_table` |
| U04 | `:177` | E0 -> DF | killed by `test_stdin_not_closed_keeps_process_alive` |
| U05 | `:177` | EF -> F0 | killed by `test_argv_is_passed_verbatim_no_shell` |
| U06 | `:177` | F0 -> EF | survived; equivalent or not observable |
| U07 | `:177` | F4 -> F5 | survived; now killed by `test_utf8_acceptance_table` |
| U08 | `:178` | end-p < n -> <= n | survived; now killed by `test_error_message_is_escaped_and_always_valid_json` |
| U10 | `:179` | continuation loop from 2 | survived; now killed by `test_utf8_acceptance_table` |
| U11 | `:179` | continuation loop to n-1 | survived; now killed by `test_utf8_acceptance_table` |
| U12 | `:179` | continuation mask | survived; now killed by `test_utf8_acceptance_table` |
| U13 | `:180` | E0 overlong removed | survived; now killed by `test_utf8_acceptance_table` |
| U14 | `:180` | E0 A0->A1 | survived; now killed by `test_utf8_acceptance_table` |
| U15 | `:181` | ED surrogate removed | killed by `test_invalid_utf8_in_start_is_refused_and_every_error_is_valid_json` |
| U16 | `:181` | ED 9F->A0 | killed by `test_invalid_utf8_in_start_is_refused_and_every_error_is_valid_json` |
| U17 | `:182` | F0 overlong removed | survived; now killed by `test_utf8_acceptance_table` |
| U18 | `:182` | F0 90->91 | survived; now killed by `test_utf8_acceptance_table` |
| U19 | `:183` | F4 range removed | survived; now killed by `test_utf8_acceptance_table` |
| U20 | `:183` | F4 8F->90 | survived; now killed by `test_utf8_acceptance_table` |
| J01 | `:195` | json_str >=0x80 -> >0x80 | survived; now killed by `test_error_message_is_escaped_and_always_valid_json` |
| J02 | `:197` | json_str no invalid replace | survived; now killed by `test_error_message_is_escaped_and_always_valid_json` |
| J03 | `:197` | json_str invalid not advance p++ | survived; equivalent or not observable |
| J04 | `:198` | json_str utf8 copy bound <= | survived; equivalent or not observable |
| J05 | `:198` | json_str utf8 copy no bound | killed by `test_stdin_not_closed_keeps_process_alive` |
| J06 | `:199` | json_str utf8 p += 1 | killed by `test_invalid_utf8_in_start_is_refused_and_every_error_is_valid_json` |
| J07 | `:202` | json_str no quote escape | survived; now killed by `test_error_message_is_escaped_and_always_valid_json` |
| J08 | `:202` | json_str no backslash escape | survived; now killed by `test_error_message_is_escaped_and_always_valid_json` |
| J09 | `:203` | json_str control <0x20 -> <0x1f | survived; now killed by `test_error_message_is_escaped_and_always_valid_json` |
| J10 | `:203` | json_str control <=0x20 | survived; now killed by `test_error_message_is_escaped_and_always_valid_json` |
| J11 | `:203` | json_str 7F raw | survived; now killed by `test_error_message_is_escaped_and_always_valid_json` |
| J12 | `:203` | json_str ctrl bound | survived; now killed by `test_error_message_is_escaped_and_always_valid_json` |
| J13 | `:191` | json_str PUT bound <= | survived; equivalent or not observable |
| J14 | `:191` | json_str PUT bound +0 | survived; equivalent or not observable |
| J15 | `:215` | send_error buf-4 -> buf | survived; equivalent or not observable |
| J16 | `:230` | hello os trunc | does not compile under `-Werror` |
| J17 | `:231` | hello uname ignored | does not compile under `-Werror` |
| J18 | `:233` | hello version field | survived; now killed by `test_hello_version_option` |
| J19 | `:223` | send_num_msg key | killed by `test_stdin_not_closed_keeps_process_alive` |
| R01 | `:243` | jws no tab | killed by `test_stdin_not_closed_keeps_process_alive` |
| R02 | `:243` | jws no newline | survived; now killed by `test_json_structure_edge_cases` |
| R03 | `:243` | jws no CR | survived; now killed by `test_json_structure_edge_cases` |
| R04 | `:243` | jws no space | killed by `test_stdin_overflow_kills_once_and_later_input_is_dropped` |
| R05 | `:243` | jws bound removed | survived; equivalent or not observable |
| R06 | `:245` | hexv lowercase upper | survived; now killed by `test_error_message_is_escaped_and_always_valid_json` |
| R07 | `:245` | hexv upper range | survived; now killed by `test_json_string_escapes_in_argv` |
| R08 | `:245` | hexv digit range | killed by `test_invalid_utf8_in_start_is_refused_and_every_error_is_valid_json` |
| R09 | `:245` | hexv a-offset | killed by `test_invalid_utf8_in_start_is_refused_and_every_error_is_valid_json` |
| R10 | `:249` | hex4 length <4 -> <3 | survived; equivalent or not observable |
| R11 | `:249` | hex4 length removed | survived; equivalent or not observable |
| R12 | `:251` | hex4 invalid ignored | survived; now killed by `test_json_string_escapes_in_argv` |
| R13 | `:259` | put_utf8 <0x80 -> <=0x80 | survived; now killed by `test_json_string_escapes_in_argv` |
| R14 | `:260` | put_utf8 <0x800 -> <= | survived; now killed by `test_json_string_escapes_in_argv` |
| R15 | `:261` | put_utf8 <0x10000 -> <= | killed by `test_stdin_not_closed_keeps_process_alive` |
| R16 | `:260` | put_utf8 2-byte cont mask | killed by `test_invalid_utf8_in_start_is_refused_and_every_error_is_valid_json` |
| R17 | `:262` | put_utf8 4-byte shift | killed by `test_stdin_not_closed_keeps_process_alive` |
| R18 | `:276` | parse_string c<0x20 removed | killed by `test_stdin_not_closed_keeps_process_alive` |
| R19 | `:276` | parse_string c<=0x20 | killed by `test_argv_is_passed_verbatim_no_shell` |
| R20 | `:279` | parse_string utf8 invalid allowed | killed by `test_invalid_utf8_in_start_is_refused_and_every_error_is_valid_json` |
| R21 | `:282` | parse_string utf8 advance | killed by `test_argv_is_passed_verbatim_no_shell` |
| R22 | `:280` | parse_string utf8 n | killed by `test_argv_is_passed_verbatim_no_shell` |
| R23 | `:286` | parse_string escape at end | survived; equivalent or not observable |
| R24 | `:291` | parse_string \/ removed | survived; now killed by `test_json_string_escapes_in_argv` |
| R25 | `:292` | parse_string \b wrong | survived; now killed by `test_json_string_escapes_in_argv` |
| R26 | `:293` | parse_string \f wrong | survived; now killed by `test_json_string_escapes_in_argv` |
| R27 | `:294` | parse_string \n wrong | survived; now killed by `test_error_message_is_escaped_and_always_valid_json` |
| R28 | `:295` | parse_string \r wrong | survived; now killed by `test_json_string_escapes_in_argv` |
| R29 | `:296` | parse_string \t wrong | survived; now killed by `test_error_message_is_escaped_and_always_valid_json` |
| R30 | `:289` | parse_string \" removed | killed by `test_argv_is_passed_verbatim_no_shell` |
| R31 | `:290` | parse_string \\ removed | killed by `test_argv_is_passed_verbatim_no_shell` |
| R32 | `:299` | parse_string hex4 fail ignored | survived; now killed by `test_json_string_escapes_in_argv` |
| R33 | `:300` | parse_string high surrogate range D800 | survived; now killed by `test_json_string_escapes_in_argv` |
| R34 | `:300` | parse_string high surrogate DC00 | survived; now killed by `test_json_string_escapes_in_argv` |
| R35 | `:302` | parse_string pair length 6 -> 5 | survived; equivalent or not observable |
| R36 | `:302` | parse_string pair length 6 -> 7 | survived; equivalent or not observable |
| R37 | `:304` | parse_string low range DC00 -> DBFF | survived; now killed by `test_json_string_escapes_in_argv` |
| R38 | `:304` | parse_string low range DFFF -> E000 | survived; now killed by `test_json_string_escapes_in_argv` |
| R39 | `:306` | parse_string lone high ok | survived; now killed by `test_json_string_escapes_in_argv` |
| R40 | `:307` | parse_string lone low ok | survived; now killed by `test_json_string_escapes_in_argv` |
| R41 | `:307` | parse_string lone low E000 | survived; now killed by `test_json_string_escapes_in_argv` |
| R42 | `:307` | parse_string lone low DC01 | survived; now killed by `test_json_string_escapes_in_argv` |
| R43 | `:308` | parse_string NUL allowed | survived; now killed by `test_json_string_escapes_in_argv` |
| R44 | `:305` | parse_string pair math | survived; now killed by `test_json_string_escapes_in_argv` |
| R45 | `:312` | parse_string unknown escape ok | survived; now killed by `test_json_string_escapes_in_argv` |
| R46 | `:316` | parse_string unterminated ok | survived; equivalent or not observable |
| R47 | `:316` | parse_string end >= | survived; equivalent or not observable |
| R48 | `:314` | parse_string no err break | killed by `test_stdin_not_closed_keeps_process_alive` |
| R49 | `:269` | parse_string first-quote check | survived; now killed by `test_json_structure_edge_cases` |
| R50 | `:320` | parse_string shrink skipped | does not compile under `-Werror` |
| R51 | `:353` | skip_value depth >16 -> >17 | survived; now killed by `test_json_structure_edge_cases` |
| R52 | `:353` | skip_value depth >16 -> >15 | survived; now killed by `test_json_structure_edge_cases` |
| R53 | `:353` | skip_value depth removed | survived; now killed by `test_json_structure_edge_cases` |
| R55 | `:360` | skip_value scalar charset drop 'n' | survived; now killed by `test_json_structure_edge_cases` |
| R56 | `:360` | skip_value scalar charset drop '-' | survived; now killed by `test_json_structure_edge_cases` |
| R57 | `:329` | skip_container empty check removed | survived; now killed by `test_json_structure_edge_cases` |
| R58 | `:337` | skip_container colon check removed | survived; now killed by `test_json_structure_edge_cases` |
| R59 | `:339` | skip_container depth not incr | survived; now killed by `test_json_structure_edge_cases` |
| R60 | `:339` | skip_container err ignored | survived; equivalent or not observable |
| R61 | `:342` | skip_container end check removed | survived; equivalent or not observable |
| R62 | `:344` | skip_container bad sep ok | survived; now killed by `test_json_structure_edge_cases` |
| R63 | `:334` | skip_container key not string | survived; equivalent or not observable |
| R64 | `:368` | is_null length >=4 -> >=3 | survived; equivalent or not observable |
| R65 | `:368` | is_null memcmp 4 -> 3 | survived; now killed by `test_json_structure_edge_cases` |
| R66 | `:368` | is_null skip 4 -> 3 | killed by `test_agent_serves_a_second_connection_after_the_first_closes` |
| R67 | `:365` | is_null jws removed | survived; equivalent or not observable |
| D01 | `:379` | dim max 32767 -> 32768 | survived; now killed by `test_pty_size_member_rules` |
| D02 | `:379` | dim max 32767 -> 32766 | survived; now killed by `test_pty_size_member_rules` |
| D03 | `:379` | dim max removed | killed by `test_pty_bad_resize_is_ignored_and_pipe_resize_is_ignored` |
| D04 | `:381` | dim v<1 -> v<0 | survived; equivalent or not observable |
| D05 | `:381` | dim v<1 -> v<2 | survived; now killed by `test_pty_size_member_rules` |
| D07 | `:382` | dim fraction ok | survived; equivalent or not observable |
| D08 | `:382` | dim '.' only | survived; equivalent or not observable |
| D09 | `:382` | dim 'e' dropped | survived; equivalent or not observable |
| D10 | `:382` | dim 'E' dropped | survived; equivalent or not observable |
| D11 | `:377` | dim digit range 9 | killed by `test_pty_bad_resize_is_ignored_and_pipe_resize_is_ignored` |
| P01 | `:394` | pty_size empty obj ok | survived; equivalent or not observable |
| P03 | `:402` | pty_size cols->rows swapped | killed by `test_pty_bad_resize_is_ignored_and_pipe_resize_is_ignored` |
| P04 | `:404` | pty_size dim fail ignored | survived; now killed by `test_pty_size_member_rules` |
| P05 | `:405` | pty_size unknown not skipped | survived; now killed by `test_pty_size_member_rules` |
| P06 | `:405` | pty_size err ignored | survived; now killed by `test_pty_size_member_rules` |
| P07 | `:413` | pty_size trailing garbage ok | survived; now killed by `test_pty_size_member_rules` |
| P08 | `:413` | pty_size missing rows ok | killed by `test_pty_bad_size_is_an_error` |
| P09 | `:413` | pty_size missing cols ok | survived; now killed by `test_pty_size_member_rules` |
| P10 | `:413` | pty_size && ->// | killed by `test_pty_bad_size_is_an_error` |
| P11 | `:409` | pty_size end brace unterminated ok | survived; now killed by `test_pty_size_member_rules` |
| P13 | `:414` | pty_size cols,rows not assigned | killed by `test_pty_bad_resize_is_ignored_and_pipe_resize_is_ignored` |
| P14 | `:397` | pty_size k NULL | does not compile under `-Werror` |
| S01 | `:438` | start empty obj ok | survived; equivalent or not observable |
| S03 | `:447` | start file/args/cwd mapping file<->cwd | killed by `test_agent_serves_a_second_connection_after_the_first_closes` |
| S04 | `:447` | start args ignored | killed by `test_too_many_unanswered_requests_close_the_connection` |
| S05 | `:447` | start cwd ignored | killed by `test_cwd` |
| S06 | `:449` | start null file not allowed | killed by `test_agent_serves_a_second_connection_after_the_first_closes` |
| S07 | `:449` | start repeated string leaks/not replaced | survived; now killed by `test_which_member_names_the_program` |
| S08 | `:449` | start string fail ignored | survived; equivalent or not observable |
| S09 | `:451` | start argv repeated not freed (kept appended) | killed by `test_repeated_argv_member_replaces_the_first` |
| S10 | `:453` | start argv null allowed removed | survived; now killed by `test_json_structure_edge_cases` |
| S11 | `:454` | start argv bracket check | survived; now killed by `test_json_structure_edge_cases` |
| S12 | `:456` | start argv empty array not special | survived; now killed by `test_which_member_names_the_program` |
| S13 | `:459` | start argv max >= -> > | survived; now killed by `test_argv_limit_is_1024_entries` |
| S14 | `:459` | start argv max removed | killed by `test_stdin_not_closed_keeps_process_alive` |
| S15 | `:461` | start argv string fail ignored | survived; equivalent or not observable |
| S16 | `:467` | start argv comma loop | survived; now killed by `test_json_structure_edge_cases` |
| S17 | `:472` | start pty null ignored | killed by `test_agent_serves_a_second_connection_after_the_first_closes` |
| S18 | `:478` | start pty sub end j.p | killed by `test_pty_and_pipe_channels_side_by_side` |
| S19 | `:476` | start pty skip err ignored | survived; equivalent or not observable |
| S20 | `:479` | start pty size fail ignored | killed by `test_pty_bad_size_is_an_error` |
| S21 | `:480` | start pty has_pty not set | killed by `test_pty_and_pipe_channels_side_by_side` |
| S22 | `:482` | start unknown key not skipped | survived; now killed by `test_json_structure_edge_cases` |
| S23 | `:483` | start err check after key | survived; now killed by `test_json_structure_edge_cases` |
| S24 | `:490` | start trailing garbage ok | survived; now killed by `test_json_structure_edge_cases` |
| S25 | `:487` | start end brace/comma | survived; now killed by `test_json_structure_edge_cases` |
| S26 | `:445` | start colon check | survived; now killed by `test_json_structure_edge_cases` |
| S27 | `:427` | start_free argv elements not freed | survived `make check`; killed by `make fuzz` (LeakSanitizer) |
| S28 | `:442` | start key NULL | survived; equivalent or not observable |
| K01 | `:502` | find_chan active check | survived; now killed by `test_stdin_close_and_kill_for_channel_zero_touch_nothing` |
| K02 | `:506` | close_fd no close | killed (the suite hangs or the agent crashes) |
| K03 | `:506` | close_fd no reset | killed (the suite hangs or the agent crashes) |
| K04 | `:510` | free_chan in_fd not closed | survived; now killed by `test_stdin_close_and_kill_for_channel_zero_touch_nothing` |
| K05 | `:510` | free_chan out_fd not closed | survived; equivalent or not observable |
| K06 | `:510` | free_chan err_fd not closed | survived; equivalent or not observable |
| K07 | `:511` | free_chan memset removed | killed by `test_pty_and_pipe_channels_side_by_side` |
| K08 | `:517` | kill_chan no killpg | killed by `test_kill_takes_the_process_group` |
| K09 | `:517` | kill_chan no kill | survived; now killed by `test_kill_reaches_a_child_that_left_its_process_group` |
| K10 | `:517` | kill_chan reaped check removed | survived; equivalent or not observable |
| K11 | `:517` | kill_chan pid>0 -> >=0 | killed by `test_stdin_not_closed_keeps_process_alive` |
| K12 | `:517` | kill_chan SIGTERM | killed by `test_kill` |
| K13 | `:523` | exec_nosh slash check | survived; now killed by `test_which_member_names_the_program` |
| K14 | `:525` | exec_nosh default PATH | survived; now killed by `test_program_lookup_without_path_and_with_odd_path_entries` |
| K15 | `:532` | exec_nosh size check < | survived; equivalent or not observable |
| K16 | `:532` | exec_nosh size check removed | survived; now killed by `test_program_lookup_without_path_and_with_odd_path_entries` |
| K17 | `:534` | exec_nosh empty dir | survived; now killed by `test_program_lookup_without_path_and_with_odd_path_entries` |
| K18 | `:538` | exec_nosh first errno | survived; now killed by `test_program_lookup_without_path_and_with_odd_path_entries` |
| K19 | `:538` | exec_nosh first errno ENOTDIR | survived; now killed by `test_program_lookup_without_path_and_with_odd_path_entries` |
| K20 | `:538` | exec_nosh first errno keep first | survived; now killed by `test_program_lookup_without_path_and_with_odd_path_entries` |
| K21 | `:543` | exec_nosh final errno | survived; now killed by `test_program_lookup_without_path_and_with_odd_path_entries` |
| K22 | `:540` | exec_nosh colon end | killed (the suite hangs or the agent crashes) |
| K23 | `:536` | exec_nosh file copy NUL | killed by `test_agent_serves_a_second_connection_after_the_first_closes` |
| K24 | `:551` | start_child no free channel err | survived; equivalent or not observable |
| K25 | `:553` | start_child prog from file empty | survived; now killed by `test_which_member_names_the_program` |
| K26 | `:553` | start_child prog argv0 fallback | survived; now killed by `test_which_member_names_the_program` |
| K27 | `:554` | start_child no program check | survived; now killed by `test_which_member_names_the_program` |
| K28 | `:555` | start_child args refusal removed | killed by `test_v1_args_string_is_refused` |
| K29 | `:555` | start_child args refusal on empty string | survived; now killed by `test_which_member_names_the_program` |
| K30 | `:555` | start_child args refusal when argc>0 | survived; now killed by `test_which_member_names_the_program` |
| K31 | `:559` | start_child av size | killed by `test_argv_is_passed_verbatim_no_shell` |
| K32 | `:562` | start_child av0 prog when argc 0 | survived; now killed by `test_child_gets_default_signal_dispositions_and_its_own_argv0` |
| K33 | `:579` | start_child pipe2 no cloexec in | killed by `test_exactly_max_payload_is_accepted` |
| K34 | `:579` | start_child pipe2 no cloexec out | survived; now killed by `test_children_inherit_only_stdio_and_term_is_defaulted` |
| K35 | `:579` | start_child pipe2 no cloexec err | survived; now killed by `test_children_inherit_only_stdio_and_term_is_defaulted` |
| K36 | `:579` | start_child pipe2 no cloexec status (pipe) | killed by `test_backed_up_output_is_delivered_in_full_and_in_order_once_the_host_reads` |
| K37 | `:578` | start_child pty pst no cloexec | killed by `test_pty_and_pipe_channels_side_by_side` |
| K38 | `:570` | start_child posix_openpt no cloexec | survived; now killed by `test_children_inherit_only_stdio_and_term_is_defaulted` |
| K39 | `:570` | start_child posix_openpt no NOCTTY | survived; equivalent or not observable |
| K40 | `:571` | start_child grantpt skipped | survived; equivalent or not observable |
| K41 | `:574` | start_child ws rows/cols swapped | killed by `test_pty_bad_resize_is_ignored_and_pipe_resize_is_ignored` |
| K42 | `:575` | start_child TIOCSWINSZ skipped | killed by `test_pty_bad_resize_is_ignored_and_pipe_resize_is_ignored` |
| K43 | `:583` | start_child fork fail | survived; equivalent or not observable |
| K44 | `:588` | child SIGPIPE default removed | survived; now killed by `test_child_gets_default_signal_dispositions_and_its_own_argv0` |
| K45 | `:593` | child setsid removed | killed by `test_pty_and_pipe_channels_side_by_side` |
| K46 | `:594` | child slave open no cloexec | survived; equivalent or not observable |
| K47 | `:596` | child TIOCSCTTY removed | survived; equivalent or not observable |
| K48 | `:596` | child TIOCSCTTY check lax | survived; equivalent or not observable |
| K49 | `:597` | child dup2 stdin pty | killed by `test_pty_and_pipe_channels_side_by_side` |
| K50 | `:597` | child dup2 stderr pty | killed by `test_pty_child_has_a_session_and_a_controlling_terminal` |
| K51 | `:598` | child close sfd skipped | survived; equivalent or not observable |
| K52 | `:599` | child TERM not set | survived; now killed by `test_children_inherit_only_stdio_and_term_is_defaulted` |
| K53 | `:599` | child TERM overwrite | survived; now killed by `test_children_inherit_only_stdio_and_term_is_defaulted` |
| K54 | `:599` | child TERM wrong | survived; now killed by `test_children_inherit_only_stdio_and_term_is_defaulted` |
| K55 | `:601` | child setpgid removed | survived; equivalent or not observable |
| K56 | `:602` | child dup2 stdin pipe | killed by `test_stdin_overflow_kills_once_and_later_input_is_dropped` |
| K57 | `:602` | child dup2 stdout pipe | killed (the suite hangs or the agent crashes) |
| K58 | `:602` | child dup2 stderr pipe | killed by `test_backed_up_output_is_delivered_in_full_and_in_order_once_the_host_reads` |
| K59 | `:604` | child chdir removed | killed by `test_cwd` |
| K60 | `:604` | child chdir fail ignored | survived; now killed by `test_which_member_names_the_program` |
| K61 | `:607` | child fail errno saved wrong | survived; now killed by `test_error_message_is_escaped_and_always_valid_json` |
| K62 | `:610` | child fail exit code | survived; equivalent or not observable |
| K63 | `:612` | parent setpgid(pid,pid) removed | survived; equivalent or not observable |
| K64 | `:612` | parent setpgid for pty too | killed by `test_pty_and_pipe_channels_side_by_side` |
| K65 | `:613` | parent pin[0] not closed | survived; now killed by `test_stdin_close_and_kill_for_channel_zero_touch_nothing` |
| K66 | `:613` | parent pout[1] not closed | killed (the suite hangs or the agent crashes) |
| K67 | `:613` | parent perr[1] not closed | killed (the suite hangs or the agent crashes) |
| K68 | `:613` | parent pst[1] not closed | killed (the suite hangs or the agent crashes) |
| K69 | `:613` | parent av not freed | survived `make check`; killed by `make fuzz` (LeakSanitizer) |
| K70 | `:617` | parent status read no EINTR loop | survived; equivalent or not observable |
| K71 | `:618` | parent pst[0] not closed | survived; now killed by `test_stdin_close_and_kill_for_channel_zero_touch_nothing` |
| K72 | `:619` | parent exec failure not detected | killed by `test_invalid_utf8_in_start_is_refused_and_every_error_is_valid_json` |
| K73 | `:620` | parent failed start no waitpid | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| K74 | `:621` | parent failed start pin[1] leak | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| K75 | `:621` | parent failed start pout[0] leak | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| K76 | `:621` | parent failed start perr[0] leak | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| K77 | `:621` | parent failed start master leak | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| K78 | `:622` | parent failed start errno text | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| K79 | `:631` | parent pty in_fd dupfd min | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| K80 | `:631` | parent pty in_fd no cloexec | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| K81 | `:641` | parent pty out_fd nonblock removed | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| K82 | `:645` | parent in_fd nonblock removed | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| K83 | `:635` | parent pty dup fail cleanup kill | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| K84 | `:626` | parent chan fields | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| K85 | `:632` | parent pty err_fd | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| K86 | `:648` | fail_parent pin[0] leak | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| K87 | `:650` | fail_parent master leak | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| K88 | `:650` | fail_parent av leak | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| T01 | `:660` | flush EINTR->drop | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| T02 | `:661` | flush EAGAIN drops | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| T03 | `:663` | flush EPIPE no close | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| T04 | `:663` | flush EPIPE no drop | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| T05 | `:669` | flush after loop reset removed | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| T06 | `:670` | flush close_after removed | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| T07 | `:657` | flush in_fd check | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| T08 | `:667` | flush off advance | killed (the suite hangs or the agent crashes) |
| T09 | `:675` | stdin late input err | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| T10 | `:676` | stdin n==0 pty close | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| T11 | `:676` | stdin n==0 ignored | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| T12 | `:676` | stdin n==0 no flush | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| T13 | `:677` | stdin close_after ignored | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| T14 | `:679` | stdin cap >=  | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| T15 | `:679` | stdin cap n only | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| T16 | `:678` | stdin cap pending uses len | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| T17 | `:680` | stdin overflow no error | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| T18 | `:681` | stdin overflow no kill | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| T19 | `:681` | stdin overflow no close | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| T20 | `:682` | stdin overflow pend not reset | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| T22 | `:686` | stdin memmove removed | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| T23 | `:686` | stdin memmove no len | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| T24 | `:688` | stdin realloc fail kill removed | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| T25 | `:690` | stdin memcpy off | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| T26 | `:691` | stdin flush not called | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| F01 | `:704` | chan 0 allowed | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| F02 | `:704` | chan 0 error to chan | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| F03 | `:705` | find_chan check removed | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| F04 | `:705` | channel in use text | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| F05 | `:706` | parse_start fail msg | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| F06 | `:706` | parse_start fail ignored | killed by `test_argv_limit_is_1024_entries` |
| F07 | `:712` | start err reply chan | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| F08 | `:712` | start err ignored | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| F09 | `:711` | start_free skipped | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| F10 | `:713` | start log removed | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| F11 | `:714` | started key | killed by `test_agent_serves_a_second_connection_after_the_first_closes` |
| F12 | `:716` | stdin unknown chan error | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| F13 | `:719` | resize pty check removed | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| F14 | `:719` | resize out_fd check removed | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| F15 | `:722` | resize bad size applies | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| F16 | `:722` | resize bad log removed | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| F17 | `:723` | resize rows/cols swapped | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| F19 | `:724` | resize on in_fd | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| F20 | `:727` | kill ignored | killed by `test_channel_in_use_and_channel_zero` |
| F21 | `:727` | kill unknown error | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| F22 | `:731` | default no error | killed by `test_bad_frame_length_says_which_limit` |
| F23 | `:730` | default text | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| F24 | `:728` | hello from host accepted | killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| L01 | `:741` | serve in malloc size | killed by `test_agent_serves_a_second_connection_after_the_first_closes` |
| L02 | `:772` | serve recv size | survived; equivalent or not observable |
| L03 | `:744` | serve nonblock removed | survived; equivalent or not observable |
| L04 | `:744` | serve hello fail ignored | survived; equivalent or not observable |
| L05 | `:766` | serve poll timeout 20 -> 2000 | survived; now killed by `test_exit_is_noticed_without_any_descriptor_event` |
| L06 | `:766` | serve poll timeout 0 -> busy | survived; now killed by `test_a_paused_connection_does_not_spin_and_never_queues_past_the_cap` |
| L07 | `:767` | serve poll err break | survived; equivalent or not observable |
| L08 | `:767` | serve poll err ignored | survived; equivalent or not observable |
| L09 | `:768` | serve poll pr>0 removed | survived; equivalent or not observable |
| L10 | `:769` | serve revents zero skip removed | killed by `test_stdin_not_closed_keeps_process_alive` |
| L11 | `:771` | serve conn POLLOUT only | killed by `test_stdin_not_closed_keeps_process_alive` |
| L12 | `:771` | serve conn no POLLHUP | survived; equivalent or not observable |
| L13 | `:773` | serve recv EAGAIN fatal | survived; equivalent or not observable |
| L14 | `:773` | serve recv r==0 ignored | killed by `test_connection_close_kills_children` |
| L15 | `:779` | serve len<5 -> <4 | survived; equivalent or not observable |
| L16 | `:779` | serve len<5 -> <=5 | killed by `test_channel_in_use_and_channel_zero` |
| L17 | `:779` | serve len cap >= | killed by `test_exactly_max_payload_is_accepted` |
| L18 | `:779` | serve len cap removed | killed by `test_oversized_frame_is_refused_and_connection_closed` |
| L19 | `:780` | serve bad len log removed | survived; now killed by `test_agent_log_lines` |
| L20 | `:781` | serve bad len no close | killed by `test_oversized_frame_is_refused_and_connection_closed` |
| L21 | `:784` | serve frame complete < | survived; now killed by `test_a_frame_one_byte_short_is_not_handled_yet` |
| L22 | `:784` | serve frame complete <= | killed (the suite hangs or the agent crashes) |
| L23 | `:776` | serve header while >=4 -> >=9 | killed by `test_too_small_frame_length_closes` |
| L24 | `:786` | serve chan offset | killed by `test_split_and_coalesced_writes` |
| L25 | `:787` | serve payload len | killed by `test_agent_serves_a_second_connection_after_the_first_closes` |
| L26 | `:788` | serve off advance | killed (the suite hangs or the agent crashes) |
| L27 | `:790` | serve compaction removed | killed by `test_exactly_max_payload_is_accepted` |
| L28 | `:790` | serve compaction no have | killed by `test_exactly_max_payload_is_accepted` |
| L29 | `:791` | serve stdin kind3 flush removed | killed by `test_exactly_max_payload_is_accepted` |
| L30 | `:793` | serve out revents | killed (the suite hangs or the agent crashes) |
| L31 | `:800` | serve out read EINTR close | survived; equivalent or not observable |
| L32 | `:800` | serve out read err no close | survived; equivalent or not observable |
| L33 | `:796` | serve out fd select | killed (the suite hangs or the agent crashes) |
| L34 | `:762` | serve pollin out removed | killed (the suite hangs or the agent crashes) |
| L35 | `:763` | serve pollin err removed | killed (the suite hangs or the agent crashes) |
| L36 | `:764` | serve pollout stdin removed | killed by `test_exactly_max_payload_is_accepted` |
| L37 | `:809` | serve reap WNOHANG removed | killed (the suite hangs or the agent crashes) |
| L38 | `:810` | serve reap check pid | survived; equivalent or not observable |
| L39 | `:810` | serve reap status not stored | killed by `test_backed_up_output_is_delivered_in_full_and_in_order_once_the_host_reads` |
| L40 | `:806` | serve was_reaped uses current | killed by `test_pty_and_pipe_channels_side_by_side` |
| L41 | `:806` | serve was_reaped never | survived; equivalent or not observable |
| L42 | `:815` | serve pty close_out got_data ignored | survived; equivalent or not observable |
| L45 | `:815` | serve pty close_out non-pty too | survived; now killed by `test_exit_waits_for_stdout_held_open_by_a_background_process` |
| L46 | `:816` | serve exit cond && -> // | killed by `test_large_output_64k_and_more` |
| L47 | `:816` | serve exit ignores err_fd | survived; now killed by `test_exit_waits_for_stderr_held_open_by_a_background_process` |
| L48 | `:816` | serve exit ignores out_fd | killed by `test_large_stdin_through_cat_does_not_deadlock` |
| L49 | `:816` | serve exit not reaped | killed by `test_pty_open_close_cycles_leak_no_fd_and_no_zombie` |
| L50 | `:817` | serve exit code exited | killed by `test_kill` |
| L51 | `:817` | serve exit code signal | killed by `test_kill` |
| L52 | `:817` | serve exit code 128 | killed by `test_kill` |
| L53 | `:818` | serve exit free_chan removed | killed by `test_too_many_channels` |
| L54 | `:820` | serve exit log removed | survived; now killed by `test_agent_log_lines` |
| L55 | `:821` | serve exit key | killed by `test_agent_serves_a_second_connection_after_the_first_closes` |
| L56 | `:835` | serve done kill removed | killed by `test_connection_close_kills_children` |
| L57 | `:835` | serve done waitpid removed | survived; equivalent or not observable |
| L58 | `:836` | serve done reaped check removed | survived; equivalent or not observable |
| L59 | `:836` | serve done free_chan removed | survived; equivalent or not observable |
| L60 | `:834` | serve done active check removed | survived; equivalent or not observable |
| L61 | `:839` | serve done free(in) removed | survived `make check`; killed by `make fuzz` (LeakSanitizer) |
| L62 | `:755` | serve loop active check removed (outbound) | killed by `test_pty_and_pipe_channels_side_by_side` |
| L63 | `:804` | serve reap active check removed | survived; equivalent or not observable |
| L64 | `:736` | serve POLLMAX smaller | survived; now killed by `test_every_channel_with_pending_stdin_and_output_at_once` |
| M01 | `:845` | main usage argc<2 | survived; now killed by `test_command_line_is_checked` |
| M02 | `:846` | main port any | survived; now killed by `test_command_line_is_checked` |
| M03 | `:849` | main allow-peer-cid ignored | killed by `test_agent_serves_a_second_connection_after_the_first_closes` |
| M04 | `:852` | main unknown arg accepted | survived; now killed by `test_command_line_is_checked` |
| M05 | `:854` | main SIGPIPE ignore removed | survived; now killed by `test_every_channel_with_pending_stdin_and_output_at_once` |
| M06 | `:855` | main SIGCHLD ignore removed | survived; now killed by `test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone` |
| M07 | `:857` | main SOCK_CLOEXEC listen | survived; equivalent or not observable |
| M08 | `:859` | main cid any | killed by `setUpClass` |
| M09 | `:860` | main bind fail ignored | survived; now killed by `test_command_line_is_checked` |
| M10 | `:861` | main listen backlog 8 -> 0 | survived; equivalent or not observable |
| M12 | `:864` | main LISTENING line | killed by `setUpClass` |
| M13 | `:865` | main fflush removed | killed (the suite hangs or the agent crashes) |
| M14 | `:870` | main accept4 no cloexec | survived; now killed by `test_children_inherit_only_stdio_and_term_is_defaulted` |
| M15 | `:871` | main accept EINTR | survived; equivalent or not observable |
| M16 | `:871` | main accept error exits | killed by `test_stdin_not_closed_keeps_process_alive` |
| M17 | `:872` | peer pl check | survived; equivalent or not observable |
| M18 | `:872` | peer family check | survived; equivalent or not observable |
| M20 | `:873` | peer host only extra | survived; equivalent or not observable |
| M22 | `:873` | peer extra_cid>=0 -> >=-1 | survived; equivalent or not observable |
| M23 | `:874` | peer refusal close removed | killed by `test_connection_from_unexpected_cid_is_refused` |
| M24 | `:875` | peer refusal continue removed | survived; now killed by `test_connection_from_unexpected_cid_is_refused` |
| M25 | `:881` | main fork child closes ls | survived; now killed by `test_listener_descriptor_is_not_inherited_by_connection_processes` |
| M26 | `:882` | main SIGCHLD DFL removed | killed (the suite hangs or the agent crashes) |
| M27 | `:891` | main parent close(c) removed | killed by `test_oversized_frame_is_refused_and_connection_closed` |
| M28 | `:888` | main child exit | survived; equivalent or not observable |
| M29 | `:880` | main fork check f==0 -> f>=0 | killed by `test_agent_serves_a_second_connection_after_the_first_closes` |
| M30 | `:851` | main stall option bound | survived; now killed by `test_command_line_is_checked` |
| M31 | `:850` | main hello-version bound | survived; now killed by `test_command_line_is_checked` |
| M32 | `:88` | now_ms units | survived; now killed by `test_output_queue_stops_at_the_soft_cap` |
| M33 | `:87` | now_ms clock realtime | survived; equivalent or not observable |
| U09 | `:178` | utf8 bounds check removed | survived; equivalent or not observable |
| S02 | `:437` | start brace check | survived; now killed by `test_json_structure_edge_cases` |
| P02 | `:392` | pty_size brace check | survived; now killed by `test_pty_size_member_rules` |
| P12 | `:400` | pty_size colon check | survived; now killed by `test_pty_size_member_rules` |
| R54 | `:361` | skip_value empty scalar ok | survived; now killed by `test_json_structure_edge_cases` |
| D06 | `:381` | dim empty ok | survived; equivalent or not observable |
| F18 | `:724` | resize ioctl removed | survived; now killed by `test_pty_resize_delivers_sigwinch` |
| T21 | `:683` | stdin overflow returns 0 | survived; equivalent or not observable |
| L43 | `:815` | serve pty close_out removed | survived; equivalent or not observable |
| L44 | `:815` | serve pty close_out same round | survived; equivalent or not observable |
| M11 | `:863` | main getsockname removed | survived; now killed by `test_a_frame_one_byte_short_is_not_handled_yet` |
| M19 | `:873` | peer host check | survived; now killed by `test_connection_from_unexpected_cid_is_refused` |
| M21 | `:873` | peer extra only host | survived; now killed by `test_a_frame_one_byte_short_is_not_handled_yet` |
| B01 | `:207` | json_str closing quote bounded again (the bug) | survived; now killed by `test_error_message_is_escaped_and_always_valid_json` |
| Q54 | `:827` | final flush unbounded | survived; now killed by `test_a_wedged_host_that_keeps_sending_requests_is_still_disconnected` |
