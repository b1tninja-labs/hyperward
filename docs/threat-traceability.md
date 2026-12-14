# Threat traceability

Status: written 2026-12-03 against the code at the head of this branch. It accompanies `docs/threat-model.md`, which numbers the risks (`R1` to `R34`; R26 to R34 were added on 2026-12-04 and are in their own section below, without mutation runs) and states the mitigations. This page answers a narrower question for each risk: which code mitigates it, and which test fails when that code is removed.

## How the table was made

Reading a test is not proof that it guards anything. For every mitigation below the control was removed or inverted in the source (for example `if (links != 1)` became `if (false)`, a tier check was deleted, a constant was widened), the named test classes were run, and the failing tests were recorded; the file was then restored from git. A mitigation is listed as **verified** only when at least one test failed. Where none did, a test was written (section "Tests added") and the mutation was repeated until it failed. Nothing in the source tree is left mutated: the only source change in the commit that added this page is documentation and tests.

Mutations used the C# suite (`tests/HyperWard.Core.Tests`, `dotnet test --filter`) and, for the Python layer, `pytest` in `python/`. Python tests that need the native library ran against a NativeAOT build of the main checkout through `HYPERWARD_NATIVE_DLL` (the worktree has no AOT publish). Test names are method names; a test with parameters is listed by its method.

Limits of the method: one mutation per control, chosen to remove the control wholesale. It shows the control is guarded, not that every branch of it is.

## Mitigated risks

| Risk | Mitigation (code) | Tests that failed with it removed | Mutation |
|---|---|---|---|
| R1 export cannot be attached back | `Policy` constructor refuses export roots that overlap attach roots (`Policy.cs`, `PathPolicy.FindOverlap`) | `TransferTests.ExportRootsThatOverlapAnAttachRootRefuseTheConfiguration` (inside, contains and equal shapes), `TransferTests.ExportRootsThatReachAnAttachRootThroughAJunctionAreRefused` | overlap check disabled |
| R1 ownership | `DiskOperations.RequireOwnership` in `Attach` (`DiskOperations.cs`) | six tests in `OwnershipTests`, among them `AFileAttachedToOneVmIsRefusedOnAnotherEvenForAnUnscopedCaller`, `AVmScopedCallerAttachesOnlyFilesItOwnsAndAnUnscopedCallerMayTakeAnyUnattachedOne`, `TwoThreadsAttachingTheSameFileAttachItOnce` | call replaced by `null` |
| R1 parent chain on attach | `DiskOperations.CheckExistingDisk` and `Walk` (`DiskOperations.cs`) | 16 tests: `VhdChainTests` (`AParentOutsideTheRootsRefusesTheWholeAttachAndNamesIt`, `ALoopInTheChainIsRefused`, `AChainDeeperThanTheCapIsRefusedAndOneAtTheCapPasses`, `AParentThroughAJunctionThatLeadsOutsideIsRefused`, ...), `DifferencingTests.TheChildItselfIsHeldToTheChainRulesWhenItIsAttached`, `SweepDiskTests.AttachingAnExistingFileDoesNotMakeItKnownToThisProcess` | attach call to the gate removed |
| R1 parent chain on import | same gate, called from `TransferOperations.CheckPlan` | `ImportDiskGateTests` (`ADifferencingDiskWhoseParentIsOutsideTheRootsIsRefusedAndOneInsideIsAccepted`, `ADiskTheInspectorCannotReadIsRefused`, `AnExistingDiskTheProcessDidNotMakeIsRefusedWithoutAnInspectorOrTrust`, `EveryReportedStoragePathIsCheckedNotOnlyTheFirst`) | import call to the gate removed |
| R1 deny-by-default for existing disks | `CheckExistingDisk` refuses a file this process did not make unless `trust_existing_disks` | `VhdChainTests.WithNoInspectorAnExistingFileIsRefusedUnlessMadeHereOrTrusted`, `ImportDiskGateTests.AnExistingDiskTheProcessDidNotMakeIsRefusedWithoutAnInspectorOrTrust`, `OwnershipTests.AFileHyperwardNeverSawIsGovernedByTheExistingRulesAndRecordedWhenAttached`, `SweepDiskTests.AttachingAnExistingFileDoesNotMakeItKnownToThisProcess` | condition replaced by `false` |
| R1 parent must be inside the roots | `DiskOperations.RequireParent` calls `PathPolicy.RequireFile` | `VhdChainTests.ARelativeParentIsResolvedAgainstTheChildsDirectory` only (weak: the other parent-outside tests are caught by another check in the walk) | `RequireFile` replaced by `Path.GetFullPath` |
| R2 swap before Hyper-V's open | `PathPolicy.RequireExistingFile` re-checks the handle's final path against the roots (`ContainsFinal`) | `HardLinkTests.ANameThatOpensOutsideTheRootsIsRefusedByTheHandleCheck` (the only one) | check disabled |
| R3 hard links | `PathPolicy.RequireExistingFile` refuses a link count above 1 | `HardLinkTests.AHardLinkBetweenTwoNamesInsideTheRootIsAlsoRefused`, `AHardLinkInsideTheRootToAFileOutsideItIsRefusedAndNamed`, `AttachRefusesAHardLinkedDiskAndAcceptsOnceItIsAlone`, `ImportRefusesAHardLinkedDefinitionAndAHardLinkedDisk` | check disabled |
| R5 import plan fails closed | `TransferOperations.CheckPlan`: `Reported`, "reported nothing", and null memory, processors or switches are three separate refusals | `HardLinkTests.AnEmptyOrUnreportedPlanIsRefusedNotPassed` for each of the three (one test covers all three) | each of the three conditions disabled in turn |
| R6 names and text cleaned (Python) | `_clean` (escape, cap, marker), the filler and variation-selector sets, and the `untrusted_text` note at each of its nine result sites plus the wait and policy results (`python/hyperward/mcp_server.py`) | `test_untrusted_text.py`: `test_a_hostile_name_comes_back_escaped_and_flagged` (per tool), `test_a_ten_thousand_character_name_is_capped_with_a_marker`, `test_invisible_fillers_and_exotic_spaces_are_escaped`, `test_export_and_import_results_are_escaped_and_flagged`; `test_parity.py::test_the_policy_tool_reports_the_extensions_cleaned_and_only_behind_a_broker`. Added here: `test_audit_tail_text_is_escaped_and_flagged`, `test_wait_for_state_escapes_and_flags_the_vm_name` | each site and each helper stage removed in turn |
| R6 guest output flagged | `untrusted_output` in `guest_run`, `guest_open` and `guest_read` results | `test_mcp.py::test_guest_run_returns_output_marked_untrusted`; added: `test_guest_open_and_guest_read_results_carry_the_untrusted_note` | each of the three keys removed in turn |
| R7 frame size bound | `Frame.ReadAsync` refuses a length over `MaxPayload` (`src/HyperWard.Guest/Protocol.cs`) | added: `ThreatTraceabilityTests.AFrameLongerThanTheMaximumPayloadIsRefusedBeforeItsBodyIsRead` (nothing failed before) | check disabled |
| R10 approval binding | `ApprovalStore.Gate`: same caller SID, same request hash, single use, cap per caller, expiry (`ApprovalStore.cs`) | SID: `ApprovalTests.AnApprovalDoesNotServeADifferentRequestOrADifferentCaller`; hash: four `ApprovalTests` including `ARetryOfADifferentRequestOrByADifferentCallerOrAfterExpiryOrADenyIsRefused`; single use: `AnApprovalIsSingleUse`; cap: `ACallerIsCappedAndTheCapIsPerCaller`; expiry: five `ApprovalTests` including `ARequestNobodyApprovedLapsesAfterTheLifetimeAndIsJournalledAsExpired` | each condition removed in turn |
| R10 approval is required | `BrokerServer.Handle` holds an op when `NeedsApproval` | 14 `ApprovalTests`, among them `ADestructiveRequestIsHeldNotRunAndTheReplyCarriesAnIdAndWhatWouldRun` | gate disabled |
| R10 fails closed on the audit log | `RequireApproval` refuses while `IsHealthy` is false; `Gate` refuses when the journal write throws | health: `ApprovalTests.AnUnhealthyAuditFileRefusesAnApprovalRequestAndADecisionEvenWhileAppendsWork`. Journal catch: **equivalent mutant**, see "Findings" | health check disabled; journal catch turned into proceed |
| R10 operator side | `IsOperator`; `BuildAdminSecurity` | `ApprovalTests.OnlyAnAdministratorOrTheServiceAccountMayUseTheAdminOperations`, `ApprovalTests.TheAdminPipeAccessListHoldsOnlyTheNetworkDenyTheServiceAndAdministrators` | Administrators check forced true; Administrators ACE replaced by Everyone |
| R13 audit record bounded | `AuditLog.MaxRecordBytes`, `MaxFieldChars`, `Bounded` | `AuditHardeningTests.AnyRecordIsBoundedInSizeWhateverItsFieldsAndStaysOneJsonLine` (both constants) | each constant raised to a huge value |
| R13 `started` record before the backend | `BrokerServer.Handle` writes `started` for `Gated` ops | seven tests: `BrokerAuditTests.TheStartedRecordIsWrittenBeforeTheBackendRunsAndTheOutcomeAfter`, `ACrashMidOperationLeavesAStartedRecordWithNoOutcome`, `AuditHardeningTests.ManyHugeRequestsCannotRotateEarlierHistoryOut`, ... | write disabled |
| R13 gated ops refused when the audit log is unhealthy | `BrokerServer.Handle`: `IsHealthy(force: true)` before a gated op | `AuditHardeningTests.GatedOpsAreRefusedBeforeTheVolumeIsFullAndRunOnceThereIsRoom` | health check disabled |
| R13 free-space reserve | `AuditLog.IsHealthy` compares free space to `audit_min_free_mb` | same test | comparison disabled |
| R13 bad-request rate limit | `BadRequestLimiter.TryTake` | `AuditHardeningTests.UnknownAndMalformedRequestsAreRateLimitedPerCallerAndAKnownOpIsNot`, `TheLimiterRefillsOverTimeAndReportsWhatItSkipped` | token check disabled |
| R15 config ACL: NULL DACL | `ConfigLoader.HasNullDacl` | three `BrokerConfigGuardTests` (file, directory, directory above) | forced false |
| R15 config ACL: write ACE | `ConfigLoader.Findings` | `BrokerConfigGuardTests.AFileAnotherAccountCanWriteIsRefusedNamingTheFileAndTheAce`, `ADirectoryAnotherAccountCanAddFilesToIsRefused`, `WriteGrantedToAnOutsiderThroughInheritanceFromTheParentIsRefused` | rights test raised |
| R15 config ACL: owner | `ConfigLoader.Findings` owner rule | added: `ThreatTraceabilityTests.AnOwnerThatIsNotTrustedIsRefusedEvenWhenNoAceNamesIt` (the older owner test passed anyway because its ACE finding alone refused the file) | owner rule disabled |
| R15 broad group warning | `ConfigLoader.Load` warns on `IsBroadSid` | `BrokerConfigGuardTests.ABroadWellKnownGroupInTheConfigWarns` (three SIDs) | warning filter emptied |
| R15 intersection of entries | `PolicyMerge.Intersect` | tiers: `BrokerConfigGuardTests.ACallerMatchingSeveralEntriesGetsTheIntersectionInAnyOrder`, `AGroupCannotWidenAUsersEntryAndAnEntryWithNoTiersIsReadOnly`; VM scope: the first of those | `Intersect` replaced by `Union` |
| R16 (partly) subscription cap | `VmEventHub` per-owner cap | `SubscribeTests.APerCallerCapRefusesTheNextOneAndAnotherCallerIsUnaffected`, `ClosingTheConnectionEndsTheSubscriptionAndFreesTheSlot`, `Sweep3HubTests.AnOwnersSlotIsFreedByDisposeAndCountsAreExactPerOwnerWithoutCase` | check disabled |
| R16 (partly) guest session cap | `GuestSessionTable.Open` | `BrokerGuestTests.AnOwnerIsRefusedPastTheSessionLimitNotEvicted`, `GuestHardeningTests.ParallelOpensCannotExceedTheOwnersSessionCap` | cap raised |
| R16 (partly) network denied on the pipe | `BrokerServer.BuildSecurity` deny ACE | `BrokerTests.TheAccessListDeniesTheNetworkAndNamesOnlyTheCallers` | deny turned into allow |
| R14 (partly) session owner | `GuestSessionTable.Find` compares the owner | `BrokerGuestTests.ASessionIsTheOwnersAloneAndAnIdleOneExpires` | owner comparison removed |
| R17 (consequence of) first pipe instance | `BrokerServer.RunAsync`: `FirstPipeInstance` | `GuestHardeningTests.AServerCannotTakeAPipeNameSomeoneElseAlreadyHolds` | flag removed |
| R18 DLL path | `_checked_override`, `_untrusted_writers`, `_location_problem`, `_default_dll_path` (`python/hyperward/_native.py`) | `test_hooks.py`: `test_a_relative_dll_path_is_refused`, `test_a_directory_is_not_a_dll`, `test_the_override_on_a_network_drive_is_refused_unless_the_hatch_is_set`, `test_a_dll_in_a_folder_a_user_can_write_is_refused`, `test_the_packaged_dll_wins_over_the_variable_unless_the_hatch_is_set` | each check disabled in turn; `resolve(strict=True)` is redundant with the `is_file` check (equivalent mutant) |
| R19 test hooks | `TestHooks.Require` | `TestHooksTests.AHookIsRefusedUnlessTheVariableIsExactlyOne` (and its cases) | opt-in forced true |
| R22 `vhdkit-cli` child confinement | `JobObject.Create` limit flags | memory and process caps: `CliVhdInspectorTests.TheJobCapsTheMemoryOfTheChild`, `TheJobAllowsOnlyOneProcessByDefaultSoTheChildCannotStartAnother`; kill on close: added `ThreatTraceabilityTests.ClosingTheJobKillsAProcessThatWasInIt` (nothing failed before) | flags reduced one at a time |
| R24 thumbnail bounds (the part that exists) | `ThumbnailOperations.Get`: `read` tier on the VM, requested size, returned size against pixel data | tier: `ThumbnailTests.TheBrokerNeedsTheReadTierAndAVm`, `ThePolicyIsCheckedFirstAndAnUnknownVmIsNotFound`, `BrokerGuiOpsTests.EveryOpsTierInTheTableIsTheTierTheBrokerRefusesWithout`; requested size: `ThumbnailFuzzTests.SizesAreCheckedBeforeTheBackendAndAnOutOfScopeCallerNeverReachesIt`; returned size: `ThumbnailTests.AReplyWhoseSizeDoesNotMatchItsPixelsIsDiscarded` | each check removed |

## Risks with no mitigation in the code

These rows say what the threat model already says: the risk is open. No test is expected, and none guards a control that does not exist.

| Risk | State |
|---|---|
| R4 WMI write sequences never run on a real host | Open. Nothing to remove; the in-memory backend tests prove only the logic around the calls. |
| R8 anyone with Hyper-V rights bypasses the broker | Open by design; an operator rule (`threat-model.md` section 8). |
| R9 no aggregate resource cap | Open. Per-VM caps and the VM-count cap exist (`ProvisionRules`) but are not the mitigation this risk asks for and were not mutated. |
| R11 `guest-exec` is a SYSTEM shell | Open by design. The tier check on `guest_open`, `guest_start` and `guest_write` guards who gets it, not what it can do. |
| R12 DLL mode second session table | Closed in code: `GuestExports` uses `GuestSessionTable`. Python tests `test_idle_session_expires` and `test_ninth_open_is_refused_and_a_close_frees_a_slot` cover it but were not mutation-checked (they need a NativeAOT publish of the branch, which the worktree does not have). The C# session table they share is covered by the R14 and R16 rows. |
| R14 shared account and guessable handles | Open. Handles are `Interlocked.Increment`. The owner rule above is the only guard. |
| R16 no connection cap or rate limit | Open. The three partial caps above do not bound connections. |
| R20 disk files remain after `delete_vm` | Open; documented behaviour. |
| R21 GUID byte order unverified | Open. |
| R23 job joined after `Process.Start` | Open. |
| R24 `get_thumbnail` is not VM-scoped | Open. The bounds on the reply exist (row above); the missing `console` tier does not. |
| R25 rdpkit credentials | Planned; nothing built. |

## Risks added on 2026-12-04 (R26 to R34)

These rows were added by reading the code, the tests and the documents named; **no mutation was run for any of them, and no test was run for this update**. Where a row says "not mutation-checked" it means exactly that: I did not remove the control and watch the test fail, so I do not claim the test fails without the mitigation. Every test name below was checked to exist with a text search. Some of these tests lived in a sweep: `docs/mutation-sweep.md` (sixth sweep) reports mutating the agent child processes and session, the guest table and client, and the broker client's timeout and reply handling, but it was not re-run or re-read line by line here.

| Risk | Mitigation (code) | Tests | Mutation |
| --- | --- | --- | --- |
| R26 Linux agent outbound queue | soft 1 MiB, hard 8 MiB, 30 s stall timeout (`agent-linux/hyperward-agent.c`, constants at the top) | `agent-linux/tests/test_agent.py`: `test_unread_output_flood_does_not_block_kill_pipe`, `test_unread_output_flood_does_not_block_kill_pty`, `test_stdin_still_works_while_output_is_backed_up`, `test_wedged_host_is_disconnected_after_the_stall_timeout`, `test_too_many_unanswered_requests_close_the_connection`; fuzz scenario `sc_unread_flood` (`fuzz_agent.py`) | not mutation-checked; needs a vsock-capable Linux kernel |
| R27 Linux agent UTF-8, sanitizers, fuzzer | UTF-8 validation of Start text; `make asan`, `make fuzz` | `test_invalid_utf8_in_start_is_refused_and_every_error_is_valid_json`; `fuzz_agent.py` (invariants listed in `agent-linux/README.md`) | not mutation-checked |
| R28 Windows agent lifecycle | `HyperWard.Agent` `Session`, `PipeProcess`, `PtyProcess` | `AgentReviewTests`: `AMalformedResizeFrameDoesNotTearDownTheConnection`, `AChannelThatWasKilledForStdinOverflowCanBeReusedAfterItEnded`, `KillingAProcessAfterItWasDisposedIsHarmless`, `AFailedPtyStartDoesNotLeakHandles`; `AgentResidualTests`: `AFailedSecondCreatePipeClosesTheFirstPipesHandles`, `AFailedFirstCreatePipeThrowsWithNothingOpen`, `AStartWithArgvAndNoArgsIsRefusedNotRunWithoutArguments`, `AnUnexpectedExceptionFromRunAsyncReportsAnErrorAndKillsTheChild` | not mutation-checked |
| R29 idle expiry versus a read in flight | `GuestSessionTable` (a read counts as activity and blocks expiry) | `AgentResidualTests.ASessionIsNotExpiredWhileAReadIsStillWaiting` | not mutation-checked |
| R29 Finish and Read races | `GuestChannel.Finish` queues the exit before publishing `IsFinished`; `GuestSessionTable.Read` does one more zero-timeout read (`ReadGapHook`, `FinishHook` seams) | `RaceTests`: `AReadThatTimesOutWhileTheExitIsBeingQueuedDoesNotLoseTheExit`, `AFinishBetweenTheEmptyReadAndTheFinishedCheckDoesNotLoseTheExit`, `ADrainedFinishedChannelAnswersNullAndIsFinished` | not mutation-checked |
| R30 Python broker client reply handling | `python/hyperward/broker.py` reply parsing and shape guards | `test_fuzz_broker.py`: `test_malformed_replies_always_end_as_a_hyperward_error`, `test_an_oversize_reply_is_cut_off_with_bounded_memory`, `test_a_broker_that_closes_mid_reply_is_disconnected_not_a_parse_error`; `test_sweep6.py`: `test_only_a_json_integer_is_an_error_code`, `test_a_reply_that_is_the_wrong_shape_says_it_cannot_be_read`, `test_a_dict_method_refuses_null_and_a_string`, `test_a_handle_is_an_integer_and_not_a_boolean` | not mutation-checked |
| R30 optional read timeout | `read_timeout`, `HYPERWARD_BROKER_TIMEOUT` (`broker.py`) | `test_broker_timeout.py`: `test_partial_line_then_stall_times_out`, `test_timeout_discards_the_connection_so_the_late_reply_is_never_read`, `test_no_timeout_by_default_waits_for_a_slow_reply`, `test_environment_variable`; `test_sweep6.py`: `test_a_bad_environment_timeout_is_refused_by_name` | not mutation-checked. The `test_no_timeout_by_default...` test documents the residual: there is no default limit |
| R30 MCP tools under hostile arguments | tool argument handling in `python/hyperward/mcp_server.py` | `test_fuzz_mcp.py`: `test_every_tool_survives_hostile_arguments_with_every_tier_granted`, `test_a_tool_the_policy_does_not_grant_is_refused_as_unknown_and_changes_nothing`, `test_the_checks_themselves_catch_a_leak_and_a_missing_marker` | not mutation-checked |
| R34 packaging | `requires-python`, `_native.py` missing-DLL error, `scripts/verify_wheel.py` | `test_hooks.py`: `test_load_without_any_dll_names_the_fix`; `verify_wheel.py` checks `Requires-Python` when run on a built wheel | not mutation-checked |
| evidence for R13 and R16 (partial caps) | the broker under load | `StressTests.ManyClientsDoingEverythingAtOnceLeaveTheBrokerExactAndLeakFree` (`docs/stress.md`): per-caller subscription and approval caps and the VM cap reached and never exceeded, one reply per request, audit records complete, no handle or memory growth in the tail round. In-memory backend; this is a soak, not a mutation result | not mutation-checked |

Risks added with no test, because there is no code to remove:

| Risk | State |
| --- | --- |
| R31 guest output dropped on overflow | The drop is real code (`GuestChannel.Buffer`) and the existing test `OutputNobodyReadsIsCappedAndTheExitSaysHowMuchWasDropped` covers the cap and the report. It is a **data-integrity property, not a security control**, so it has no row in the mitigated table. Flow control is an owner decision (`docs/guest-flow-control-design.md`); nothing is implemented. |
| R32 RDP over hvsocket | Research only; nothing built. Depends on the `console` tier (R24) and the credential tier (R25). |
| R33 WMI object-path keys and other unconfirmed rows | Open. A desk check cannot be traced to a test; the written operations need a real host. |
| R36 GUI console outside the broker | The pin from the machine's `vmms` certificate store before any credential (`ConsolePins.cs`, `ConsoleSession.cs`); DLL location rules (`ConsoleLibrary.cs`). The bypass of policy and audit is by design and has no mitigation. | `HyperWard.Gui.Tests` `ConsoleTests`, `ConsoleLibraryTests` (opt-in); not mutation-checked |
| R35 console input | Tier, VM scope, bounds and secrecy are tested (`ConsoleTests`, `python/tests/test_console.py`), not mutation-checked. The open parts are decisions and host checks. |

## Findings

### Mitigations that no test guarded

Each was found by mutation, then given a test.

- **R7**: removing the frame-length check left the suite green. Added `AFrameLongerThanTheMaximumPayloadIsRefusedBeforeItsBodyIsRead`.
- **R15 owner rule**: the existing owner test also tripped the ACE rule, so the owner rule itself was unguarded. Added `AnOwnerThatIsNotTrustedIsRefusedEvenWhenNoAceNamesIt`.
- **R22 kill on close**: nothing checked that closing the job kills the child. Added `ClosingTheJobKillsAProcessThatWasInIt`.
- **R6 (Python)**: three result sites had no test: `guest_open` and `guest_read` (`untrusted_output`), `hyperward_audit_tail` (`untrusted_text`) and `wait_for_vm_state` (`untrusted_text` on the VM name). Added `test_guest_open_and_guest_read_results_carry_the_untrusted_note`, `test_audit_tail_text_is_escaped_and_flagged` and `test_wait_for_state_escapes_and_flags_the_vm_name`.

### Mitigations left unguarded because they cannot matter today

- **R24**: the `png.Length > MaxPngBytes` check in `ThumbnailOperations.Get` is unreachable while the size caps stand: a 640 by 480 RGB image with no compression is about 922 KB, under the 1 MiB cap. Removing it fails no test and no test can reach it. It is defence in depth against a future encoder change, and it is not a mitigation to rely on.
- **R10 journal catch**: `RequireApproval` turns an `ApprovalJournalException` from `Gate` into a refusal. Replacing that with "proceed" fails no test, because every approvable op is in the broker's `Gated` set and the `started` record then fails and refuses the call. The two checks overlap on purpose; the catch would matter for an approvable op that is not gated, and there is none (`ApprovalOps` and `Gated` agree). A change that took an op out of `Gated` would leave it unguarded.
- **R18**: `resolve(strict=True)` is redundant with the `is_file` check after it.

### Doc and code disagreements fixed in `docs/threat-model.md`

No code was changed to fix any of these.

- **R12 and the B5 session row** said DLL mode keeps its own session table with no expiry. `GuestExports.cs` uses `GuestSessionTable` with a fixed owner, an 8-session cap and an idle-expiry timer (`docs/phase0.md` already said so). Rows, the known-gaps table and the R12 residual were rewritten.
- **"Guest operations are the exception" (B5)** was true only of the old table; corrected.
- **R21, section 6 and section 9** said there is no `vhdkit` in the tree. `CliVhdInspector` runs the external `vhdkit-cli` and `RealVhdkitCliTests` runs it when configured. The byte-order claim (unverified against a real Hyper-V VHDX) stands.
- **Section 6 and section 9: "a default that refuses existing disks"** was listed as not found. It is in `DiskOperations.CheckExistingDisk` and guarded by the tests in the R1 rows above.
- **Stale duplicate rows in B2 and B3**: two rows about the thread token and the test-mode flags, and two about the parent-chain check and import, each appeared twice, once in the pre-fix wording ("There is no parent-chain check", "nothing in the code refuses a plan which reports nothing", "`--fake` ... accidental"). The superseded copies were removed; the current ones stay.
- **Two risks were numbered R22** (the `vhdkit-cli` child, and rdpkit credentials). The rdpkit row is now R25 and section 3 says `R1` to `R25`.
- **Section 8 steps 13 and 14 appeared twice**, one pair superseded by the other. The superseded step was dropped and the list renumbered.
- **Section 8 step 6** called the root drive-type check untested; it is tested through an injectable lookup (`ThreatModelGapTests.cs`), and the text now says so.

### Not verified by mutation

- The R10 approval journal's audit records and the R13 rotation behaviour beyond the controls listed: covered by many tests in `ApprovalTests` and `AuditHardeningTests`, but each control was mutated only as shown.
- Anything that needs a real Hyper-V host, a real service account or a NativeAOT build of this branch (see R4, R12 and `docs/real-host-verification.md`).
- The C# tests that create symbolic links write a SKIPPED line and assert nothing on an account without the privilege (`ThreatModelGapTests.cs`).
