"""The policy that decides what this process may do. The C# core owns the rules; this reports them.

The policy starts from the environment when the native library is first used:

    HYPERWARD_POLICY      tiers granted, such as "read,guest-exec" (default: read only)
    HYPERWARD_POLICY_VMS  VM ids the tiers above read apply to (default: any VM)

After that it can only be narrowed, never widened, so a host that starts with grants can drop them
before it loads code it does not trust. It is a guard inside one process, not a security boundary:
code in the same process can still change the environment before the library loads. The boundary
is the broker, which holds the Hyper-V rights (see the README).
"""

from __future__ import annotations

import enum
import json
import uuid
from collections.abc import Iterable
from dataclasses import dataclass
from typing import Any

from ._native import NativeLibrary, load


class Tier(str, enum.Enum):
    """Tiers are independent grants, not a ladder: guest-exec does not imply operate."""

    READ = "read"
    OPERATE = "operate"
    PROVISION = "provision"
    GUEST_EXEC = "guest-exec"
    DESTRUCTIVE = "destructive"


@dataclass(frozen=True, slots=True)
class PolicyLimits:
    """The caps on provision requests."""

    memory_mb: int
    processors: int
    vms: int
    disk_gb: int
    fixed_disks: bool


@dataclass(frozen=True, slots=True)
class SwitchPolicyInfo:
    """Which virtual switches adapters may connect to."""

    types: tuple[str, ...]
    ids: tuple[str, ...]


@dataclass(frozen=True, slots=True)
class PolicyInfo:
    tiers: frozenset[Tier]
    """The tiers granted."""
    vms: frozenset[uuid.UUID] | None
    """The VMs that tiers above read apply to, or None for any VM."""
    limits: PolicyLimits | None = None
    """Caps on provision requests, or None when the source did not report them."""
    paths: tuple[str, ...] | None = None
    """Directories files may be made or attached in, or None when not reported."""
    export_paths: tuple[str, ...] | None = None
    """Directories VM exports may be written in, or None when not reported."""
    copy_paths: tuple[str, ...] | None = None
    """Directories host files may be copied into a guest from, or None when not reported."""
    switches: SwitchPolicyInfo | None = None
    trust_existing_disks: bool | None = None
    approval_ops: tuple[str, ...] | None = None
    """Broker only: the operations held for an operator's approval for this caller. None in DLL mode, where there is no approval."""
    caller: str | None = None
    """Broker only: the account the broker identified this process as. Text from outside the agent."""
    server: str | None = None
    """Broker only: the account the broker runs as. Text from outside the agent."""
    matched: int | None = None
    """Broker only: how many entries of the broker's config matched this caller."""
    vhd_inspector: bool | None = None
    """Broker only: whether a reader of existing disks' headers is set up (never where it is)."""
    broker_version: str | None = None
    """Broker only: the broker's version."""
    iso_inspector: bool | None = None
    """Broker only: whether an ISO is checked with isokit before it is inserted."""
    protocol_version: int | None = None
    """Broker only: the version of the broker's request and reply shapes (the same number `capabilities` reports)."""

    @classmethod
    def from_json(cls, text: str) -> PolicyInfo:
        data = json.loads(text)
        vms = data["vms"]
        limits = data.get("limits")
        switches = data.get("switches")
        paths = data.get("paths")
        export_paths = data.get("export_paths")
        copy_paths = data.get("copy_paths")
        approval = data.get("approval_ops")
        trust = data.get("trust_existing_disks")
        caller, server, version = (
            data.get("caller"),
            data.get("server"),
            data.get("broker_version"),
        )
        matched, inspector, protocol = (
            data.get("matched"),
            data.get("vhd_inspector"),
            data.get("protocol_version"),
        )
        iso = data.get("iso_inspector")
        return cls(
            tiers=frozenset(Tier(t) for t in data["tiers"]),
            vms=None if vms is None else frozenset(uuid.UUID(v) for v in vms),
            limits=None
            if not isinstance(limits, dict)
            else PolicyLimits(
                memory_mb=int(limits["memory_mb"]),
                processors=int(limits["processors"]),
                vms=int(limits["vms"]),
                disk_gb=int(limits["disk_gb"]),
                fixed_disks=bool(limits["fixed_disks"]),
            ),
            paths=None if paths is None else tuple(str(p) for p in paths),
            export_paths=None
            if export_paths is None
            else tuple(str(p) for p in export_paths),
            copy_paths=None
            if copy_paths is None
            else tuple(str(p) for p in copy_paths),
            switches=None
            if not isinstance(switches, dict)
            else SwitchPolicyInfo(
                types=tuple(str(t) for t in switches.get("types", [])),
                ids=tuple(str(i) for i in switches.get("ids", [])),
            ),
            trust_existing_disks=None if trust is None else bool(trust),
            approval_ops=None if approval is None else tuple(str(o) for o in approval),
            caller=None if caller is None else str(caller),
            server=None if server is None else str(server),
            matched=None if matched is None else int(matched),
            vhd_inspector=None if inspector is None else bool(inspector),
            broker_version=None if version is None else str(version),
            protocol_version=None if protocol is None else int(protocol),
            iso_inspector=None if iso is None else bool(iso),
        )


def get(*, lib: NativeLibrary | None = None) -> PolicyInfo:
    """The policy in force now."""
    return PolicyInfo.from_json((lib or load()).policy_get())


@dataclass(frozen=True, slots=True)
class OpCapability:
    """One broker operation, as the table in the C# core describes it."""

    op: str
    tier: Tier | None
    """The tier the broker requires, or None when it checks none."""
    names_vm: bool
    status: str
    """`verified` (checked on a real host), `written` (not verified on one) or `not_implemented` (refuses on the real backend)."""
    unimplemented: tuple[str, ...]
    """Features of the operation the real backend refuses."""

    @classmethod
    def from_json(cls, data: dict[str, Any]) -> OpCapability:
        tier = data["tier"]
        return cls(
            op=str(data["op"]),
            tier=None if tier is None else Tier(tier),
            names_vm=bool(data["names_vm"]),
            status=str(data["status"]),
            unimplemented=tuple(str(u) for u in data.get("unimplemented", [])),
        )


@dataclass(frozen=True, slots=True)
class Capabilities:
    protocol_version: int
    ops: tuple[OpCapability, ...]

    def get(self, op: str) -> OpCapability | None:
        return next((o for o in self.ops if o.op == op), None)


@dataclass(frozen=True, slots=True)
class AuditRecord:
    """One of the caller's own audit records. Only fields the broker already writes."""

    ts: str | None
    seq: int | None
    phase: str | None
    rid: str | None
    op: str | None
    ids: dict[str, str]
    code: int | None
    outcome: str | None
    result_id: str | None

    @classmethod
    def from_json(cls, data: dict[str, Any]) -> AuditRecord:
        ids = data.get("ids") or {}
        return cls(
            ts=data.get("ts"),
            seq=data.get("seq"),
            phase=data.get("phase"),
            rid=data.get("rid"),
            op=data.get("op"),
            ids={str(k): str(v) for k, v in ids.items()},
            code=data.get("code"),
            outcome=data.get("outcome"),
            result_id=data.get("result_id"),
        )


@dataclass(frozen=True, slots=True)
class AuditPage:
    records: tuple[AuditRecord, ...]
    """Newest first."""
    next_before: int | None
    """Pass as `before` to get the next, older page; None when there is no more."""
    corrupt_lines: int
    """Lines the broker skipped because they were not records."""
    enabled: bool
    """False when the broker keeps no durable audit file."""


def capabilities(*, lib: NativeLibrary | None = None) -> Capabilities:
    """Every operation the broker offers with its required tier and implementation status. Needs no tier."""
    data = (lib or load()).capabilities()
    return Capabilities(
        protocol_version=int(data["protocol_version"]),
        ops=tuple(OpCapability.from_json(o) for o in data["ops"]),
    )


def audit_tail(
    limit: int | None = None,
    before: int | None = None,
    *,
    lib: NativeLibrary | None = None,
) -> AuditPage:
    """The caller's own audit records, newest first (at most 200 per call). Needs the broker and the read tier.

    Records of other callers are never returned. Page with `before=page.next_before`.
    """
    data = (lib or load()).audit_tail(limit, before)
    return AuditPage(
        records=tuple(AuditRecord.from_json(r) for r in data["records"]),
        next_before=data.get("next_before"),
        corrupt_lines=int(data.get("corrupt_lines", 0)),
        enabled=bool(data.get("enabled", True)),
    )


def restrict(
    tiers: Iterable[Tier | str] | None = None,
    vms: Iterable[uuid.UUID | str] | None = None,
    *,
    lib: NativeLibrary | None = None,
) -> PolicyInfo:
    """Keeps only what both the current policy and this request allow, and returns the result.

    It can never widen: a tier that is not already granted is dropped, not added. Leave an argument
    out to leave that part alone. Restricting vms when the policy covers any VM sets the scope.
    Calls already made are not undone, but the next guest start or write is checked again.
    """
    request: dict[str, list[str]] = {}
    if tiers is not None:
        request["tiers"] = [Tier(t).value for t in tiers]
    if vms is not None:
        request["vms"] = [str(uuid.UUID(str(v))) for v in vms]
    return PolicyInfo.from_json((lib or load()).policy_restrict(request))
