# PORTFOLIO.md text for hyperward

Written 2026-12-06. This is the text to add to `D:\code\PORTFOLIO.md`, section 3 (a row in the table) and section 10 (a log
entry). It was **not applied**: the agent that wrote it ran in an isolated worktree and could not run `git` against the shared
checkout at `D:\code` (the sandbox refused every `git -C D:\code` command), so it could not show that `PORTFOLIO.md` was clean
and on the branch the other registration sessions used (`cursor/portfolio-vehicle-rows-724f`). Whoever applies it should check
`git -C D:\code status --short PORTFOLIO.md` first, stage only `PORTFOLIO.md`, never use `-A`, and not push.

**Tier and wave.** `PORTFOLIO.md` states none for hyperward: it appears in section 3 only inside the `vhdkit`, `rdpkit` and
`CimSharp` rows and in the section 10 log. Every project registered since 2026-11-21 that the owner did not tier is written
"untiered and unsequenced" (`gmdtcdb`, `rdpkit`, `vhdkit`, `tlskit`, `CimSharp`, `netlab`), so the row below says that too. It is a
default and not an owner decision (`vcikit` shows the owner does sometimes tier one), and the owner may want hyperward tiered.
**Flagged for ratification.**

## Section 3 row

| **hyperward** | **.NET solution (C# on .NET 10, NativeAOT core with a C ABI), with a thin Python binding and MCP server, one Linux guest agent in C and PowerShell scripts; registered 2026-12-06 (the project the portfolio's Hyper-V and RDP work grew out of, first written 2026-11); untiered and unsequenced (flagged for the owner's ratification); <https://github.com/b1tninja-labs/hyperward> (private; whether to push the history and whether it is ever public is owner decision 24); not published.** A typed, policy-guarded control library for Hyper-V with an MCP server on top: list, power, checkpoints, provisioning (VMs, virtual disks, switches, adapters, settings, export, import, delete) through the Hyper-V WMI v2 provider, and guest processes over a Hyper-V socket with no guest credentials, behind five independent policy tiers, read-only by default. The privileged side is a named-pipe broker with a durable audit file and operator approval; the agent-facing side holds no Hyper-V rights. 2026-12-06: 1974 passed and 6 skipped in `HyperWard.Core.Tests` plus 50 in the in-tree `nativecim/` (the MI/CIM client folded in on 2026-12-06 with its history, same code as `CimSharp`), and 608 passed and 12 skipped in the Python suite. **Of 38 operations, 14 are verified on a real host (list, power, four checkpoint operations, eight guest operations) and 24 are written and tested in memory only: the whole provision tier has never run against Hyper-V**, and nothing has run in GitHub Actions. The language is C#, decided at Phase 0 from a research note that did not evaluate Rust; the owner asked about Rust on 2026-12-03, a scoping note recommends no rewrite and one time-boxed spike, none has run, and the C ABI is kept stable so the core can be swapped. 25 owner decisions are open or recorded in `docs/plan.md`. Not built: a GUI, a `console` tier, any RDP connection (`rdpkit` is the codec), device assignment, a production Linux agent, guest flow control, release signing. Not registered in `projecthub` (`HAND_OWNED` does not list it and the .NET issue boilerplate was being written), so no issues are filed and `sync --check` does not cover it by default. | `hyperward/PLAN.md`, `hyperward/ROADMAP.md` (147 rows: 46 `[ok]` with a named passing test, 36 `[part]`, 65 `[open]`), `hyperward/docs/sources.md`, `hyperward/AGENTS.md`, `hyperward/docs/plan.md`; measured 2026-12-06 at `d68881a`. |

## Section 10 log entry

- **2026-12-06** `hyperward` was registered as a .NET solution (section 3), untiered and unsequenced, with no dependency arrow, after
  being the project the rest of the portfolio's Hyper-V and RDP work grew out of without a row of its own (other rows only
  mention it). It got an `AGENTS.md`, a `PLAN.md` (scope, boundaries, what is deliberately not built, and the language question:
  C# core and Python binding only, with the 2026-12-03 Rust scoping note recorded neutrally), a `ROADMAP.md` in the grammar
  `projecthub` reads (147 rows: a row for each of the 38 operations, the unconfirmed WMI rows of the desk check, the testing
  programme, the 25 owner decisions and the four open usability decisions) and a `docs/sources.md` saying which sources were read
  by `primarysource` ref and which only by a web fetch, summarised until rechecked. Its plan had been `docs/plan.md`, a different
  form from the `Status | Obligation | Anchor | Test` matrix. A read-only `projecthub sync --check` on a scratch copy parsed all 147
  rows with no unparsable line and reported 100 rows needing issues; **no issue was filed and `--apply` was not run**, because the
  issue body is Rust and Python specific and a .NET agent was fixing it. Left to the owner or the projecthub session:
  `hyperward` in `HAND_OWNED` (as with `CimSharp`, whose D7 is the same question), the tier and wave, and the issue filing.
