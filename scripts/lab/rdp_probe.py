"""Lab probe: the first RDP handshake bytes from a guest. Standard library only; not shipped in the wheel.

Sends exactly one X.224 Connection Request (optionally preceded by one MS-RDPEPS pre-connection PDU
when --pcb is given), reads the server's first reply under a hard size cap and a hard overall
timeout, decodes only that PDU, and writes the raw bytes of both directions as hex plus a JSON
summary to an --out directory that must be outside this repository. It never sends credentials,
never sends anything after the Connection Request, and the only identifying text it can send is the
--cookie value the caller chose.

Tests: tests/lab/test_lab_rdp_probe.py (outside python/, so not in the sdist); run scripts\test-lab.ps1
or `python -m pytest tests/lab` from the repository root.

Routes (docs/research/rdp-over-hvsocket.md, section 6):
  --tcp HOST:PORT          plain TCP, or route A when combined with --pcb (TCP to the management service)
  --hv-service SERVICE_ID  route B: AF_HYPERV stream to {--vm-id, SERVICE_ID}. UNTESTED ON A HOST:
                           only the address and GUID packing is unit-tested.

    python rdp_probe.py --i-own-this-vm --out D:\\lab-out --vm-id <guid> --hv-service <guid> --protocols ssl,hybrid
    python rdp_probe.py --i-own-this-vm --out D:\\lab-out --vm-id <guid> --tcp 127.0.0.1:<port> --pcb
"""

from __future__ import annotations

import argparse
import datetime
import json
import pathlib
import socket
import struct
import sys
import time
import uuid
from typing import Any

# MS-RDPBCGR 2.2.1.1.1 (RDP Negotiation Request): requestedProtocols flags.
PROTOCOL_FLAGS = {
    "standard": 0x00000000,
    "ssl": 0x00000001,
    "hybrid": 0x00000002,
    "hybrid_ex": 0x00000008,
}
PROTOCOL_NAMES = {
    0: "PROTOCOL_RDP",
    1: "PROTOCOL_SSL",
    2: "PROTOCOL_HYBRID",
    4: "PROTOCOL_RDSTLS",
    8: "PROTOCOL_HYBRID_EX",
    0x10: "PROTOCOL_RDSAAD",
}
# MS-RDPBCGR 2.2.1.2.2 (RDP Negotiation Failure): failureCode values.
FAILURE_NAMES = {
    1: "SSL_REQUIRED_BY_SERVER",
    2: "SSL_NOT_ALLOWED_BY_SERVER",
    3: "SSL_CERT_NOT_ON_SERVER",
    4: "INCONSISTENT_FLAGS",
    5: "HYBRID_REQUIRED_BY_SERVER",
    6: "SSL_WITH_USER_AUTH_REQUIRED_BY_SERVER",
    7: "ENTRA_AUTH_REQUIRED_BY_SERVER",
}
# MS-RDPBCGR 2.2.1.2.1 (RDP Negotiation Response): flags.
RSP_FLAGS = {
    0x01: "EXTENDED_CLIENT_DATA_SUPPORTED",
    0x02: "DYNVC_GFX_PROTOCOL_SUPPORTED",
    0x04: "NEGRSP_FLAG_RESERVED",
    0x08: "RESTRICTED_ADMIN_MODE_SUPPORTED",
    0x10: "REDIRECTED_AUTHENTICATION_MODE_SUPPORTED",
}
TYPE_RDP_NEG_REQ, TYPE_RDP_NEG_RSP, TYPE_RDP_NEG_FAILURE = 0x01, 0x02, 0x03
DEFAULT_CAP = 4096
MAX_CAP = 65536
ENHANCED_MODE_KEY = "EnhancedMode=1"  # MS-RDPEPS section 6 product notes <2>, <5>; see the research note.


def parse_protocols(text: str) -> int:
    value = 0
    for name in text.split(","):
        name = name.strip().lower()
        if name not in PROTOCOL_FLAGS:
            raise ValueError(
                f"unknown protocol {name!r}; choose from {', '.join(PROTOCOL_FLAGS)}"
            )
        value |= PROTOCOL_FLAGS[name]
    return value


def canonical_guid(text: str) -> str:
    """A GUID as 8-4-4-4-12 lowercase without braces: the only form MS-RDPEPS section 6 note <2> allows."""
    try:
        return str(uuid.UUID(text.strip().strip("{}")))
    except ValueError:
        raise ValueError(f"not a GUID: {text!r}") from None


def hv_address(vm_id: str, service_id: str) -> tuple[str, str]:
    """The (VmId, ServiceId) tuple socket.AF_HYPERV takes (as spikes/hvagent/client.py does). UNTESTED ON A HOST."""
    return canonical_guid(vm_id), canonical_guid(service_id)


def build_connection_request(
    requested_protocols: int, cookie: str | None = None
) -> bytes:
    """TPKT + X.224 Class 0 Connection Request + optional cookie + RDP Negotiation Request.

    MS-RDPBCGR 2.2.1.1 (layout), 2.2.1.1.1 (negotiation request: type 1, flags 0, length 8, requestedProtocols);
    TPKT per T.123 section 8; CR TPDU per X.224 section 13.3 (LI, 0xE0, dst-ref 0, src-ref 0, class 0).
    The cookie, when given, is "Cookie: mstshash=<id>\\r\\n" (2.2.1.1 `cookie`).
    """
    cookie_bytes = b""
    if cookie is not None:
        if not cookie or any(c in cookie for c in "\r\n") or not cookie.isascii():
            raise ValueError("cookie must be non-empty ASCII without CR or LF")
        cookie_bytes = b"Cookie: mstshash=" + cookie.encode("ascii") + b"\r\n"
    neg = struct.pack("<BBHI", TYPE_RDP_NEG_REQ, 0, 8, requested_protocols)
    x224 = (
        struct.pack(">BBHHB", 6 + len(cookie_bytes) + len(neg), 0xE0, 0, 0, 0)
        + cookie_bytes
        + neg
    )
    return struct.pack(">BBH", 3, 0, 4 + len(x224)) + x224


def build_preconnection_pdu(vm_id: str) -> bytes:
    """MS-RDPEPS RDP_PRECONNECTION_PDU_V2 (2.2.1.2; section 4 example): V2, Id 0, "<GUID>;EnhancedMode=1" + NUL.

    cchPCB counts characters including the terminator (the section 4 example: 52); cbSize = 18 + 2 * cchPCB.
    """
    text = f"{canonical_guid(vm_id)};{ENHANCED_MODE_KEY}\0"
    body = text.encode("utf-16-le")
    return struct.pack("<IIIIH", 18 + len(body), 0, 2, 0, len(text)) + body


def decode_reply(data: bytes) -> dict[str, Any]:
    """Decodes only the first PDU: TPKT, X.224 Connection Confirm (MS-RDPBCGR 2.2.1.2) and its rdpNegData."""
    out: dict[str, Any] = {"bytes": len(data)}
    if len(data) < 4:
        return {**out, "kind": "short"}
    version, _, length = struct.unpack(">BBH", data[:4])
    out["tpkt_version"], out["tpkt_length"] = version, length
    if version != 3 or length < 7:
        return {**out, "kind": "garbage"}
    if len(data) < length:
        return {**out, "kind": "short"}
    li, code = data[4], data[5]
    out["x224_li"], out["x224_code"] = li, f"0x{code:02x}"
    if 4 + 1 + li != length or li < 6:
        return {**out, "kind": "garbage"}
    if code & 0xF0 != 0xD0:  # X.224 section 13.4: Connection Confirm is 1101 xxxx
        return {**out, "kind": "x224_not_confirm"}
    rest = data[11 : 5 + li]
    if not rest:
        return {**out, "kind": "confirm_no_negdata"}
    if len(rest) < 8:
        return {**out, "kind": "garbage", "note": "rdpNegData shorter than 8 bytes"}
    ntype, flags, nlen, value = struct.unpack("<BBHI", rest[:8])
    out.update(neg_type=ntype, neg_flags=flags, neg_length=nlen)
    if nlen != 8:
        return {**out, "kind": "garbage", "note": "rdpNegData length is not 8"}
    if ntype == TYPE_RDP_NEG_RSP:
        out.update(
            kind="negotiation_response",
            selected_protocol=value,
            selected_protocol_name=PROTOCOL_NAMES.get(value, "unknown"),
            response_flags=[n for b, n in RSP_FLAGS.items() if flags & b],
        )
    elif ntype == TYPE_RDP_NEG_FAILURE:
        out.update(
            kind="negotiation_failure",
            failure_code=value,
            failure_name=FAILURE_NAMES.get(value, "unknown"),
        )
    else:
        out.update(kind="unknown_negdata", value=value)
    return out


def read_reply(sock: socket.socket, cap: int, timeout: float) -> tuple[bytes, str]:
    """Reads one TPKT PDU under a hard cap and one overall deadline. Returns (bytes, ended).

    ended: complete, oversize, bad_header, closed, timeout, error:<name>. Never reads more than cap + 1 bytes.
    """
    deadline = time.monotonic() + timeout
    buf = bytearray()
    while True:
        if len(buf) >= 4:
            want = struct.unpack(">H", buf[2:4])[0]
            if buf[0] != 3 or want < 4:
                return bytes(buf), "bad_header"
            if want > cap:
                return bytes(buf), "oversize"
            if len(buf) >= want:
                return bytes(buf[:want]), "complete"
            limit = want - len(buf)
        else:
            limit = 4 - len(buf)
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            return bytes(buf), "timeout"
        try:
            sock.settimeout(remaining)
            chunk = sock.recv(min(limit, cap + 1 - len(buf)))
        except TimeoutError:
            return bytes(buf), "timeout"
        except OSError as exc:
            return bytes(buf), f"error:{type(exc).__name__}"
        if not chunk:
            return bytes(buf), "closed"
        buf += chunk


def repo_root() -> pathlib.Path | None:
    for parent in pathlib.Path(__file__).resolve().parents:
        if (parent / ".git").exists():
            return parent
    return None


def check_out_dir(out: pathlib.Path) -> pathlib.Path:
    """Refuses any directory inside this repository, or inside any other git working tree."""
    resolved = out.resolve()
    root = repo_root()
    if root is not None and (resolved == root or root in resolved.parents):
        raise ValueError(
            f"--out {resolved} is inside the repository {root}; capture output must stay outside"
        )
    for parent in (resolved, *resolved.parents):
        if (parent / ".git").exists():
            raise ValueError(
                f"--out {resolved} is inside a git working tree ({parent}); use a directory outside any repository"
            )
    return resolved


def connect(args: argparse.Namespace) -> socket.socket:
    if args.hv_service:
        # Route B. UNTESTED ON A HOST (AF_HYPERV only exists on Windows builds of CPython 3.12+).
        if not hasattr(socket, "AF_HYPERV"):
            raise OSError(
                "this Python has no socket.AF_HYPERV (Windows, CPython 3.12+ required)"
            )
        sock = socket.socket(
            socket.AF_HYPERV, socket.SOCK_STREAM, socket.HV_PROTOCOL_RAW
        )
        sock.settimeout(args.timeout)
        sock.connect(hv_address(args.vm_id, args.hv_service))
        return sock
    host, _, port = args.tcp.rpartition(":")
    return socket.create_connection((host, int(port)), timeout=args.timeout)


def probe(args: argparse.Namespace) -> dict[str, Any]:
    requested = parse_protocols(args.protocols)
    request = build_connection_request(requested, args.cookie)
    pcb = build_preconnection_pdu(args.vm_id) if args.pcb else b""
    if args.hv_service:
        vm, service = hv_address(args.vm_id, args.hv_service)
        target: Any = {"vm_id": vm, "service_id": service}
        route = "hv-socket (route B, untested on a host)"
    else:
        target = args.tcp
        route = "tcp+pcb (route A)" if args.pcb else "tcp"
    summary: dict[str, Any] = {
        "started_utc": datetime.datetime.now(datetime.UTC).isoformat(),
        "route": route,
        "target": target,
        "requested_protocols": requested,
        "cookie_sent": args.cookie is not None,
        "preconnection_pdu_sent": bool(pcb),
        "cap": args.cap,
        "timeout": args.timeout,
    }
    sent = b""
    received = b""
    try:
        sock = connect(args)
    except (OSError, ValueError) as exc:
        summary.update(
            connect_error=f"{type(exc).__name__}: {exc}", ended="connect_failed"
        )
    else:
        with sock:
            started = time.monotonic()
            try:
                sock.settimeout(args.timeout)
                if pcb:
                    sock.sendall(pcb)
                    sent += pcb
                sock.sendall(
                    request
                )  # the one and only Connection Request; nothing is sent after it
                sent += request
                received, ended = read_reply(sock, args.cap, args.timeout)
            except OSError as exc:
                ended = f"error:{type(exc).__name__}"
            summary["elapsed_s"] = round(time.monotonic() - started, 3)
            summary["ended"] = ended
    summary["sent_bytes"], summary["received_bytes"] = len(sent), len(received)
    summary["decoded"] = decode_reply(received) if received else None
    summary["_sent"], summary["_received"] = sent, received
    return summary


def write_outputs(out: pathlib.Path, summary: dict[str, Any]) -> list[pathlib.Path]:
    out.mkdir(parents=True, exist_ok=True)
    stamp = datetime.datetime.now(datetime.UTC).strftime("%Y%m%dT%H%M%S%fZ")
    sent, received = summary.pop("_sent"), summary.pop("_received")
    files = {
        "sent.hex": sent.hex() + "\n",
        "received.hex": received.hex() + "\n",
        "summary.json": json.dumps(summary, indent=2) + "\n",
    }
    paths = []
    for name, text in files.items():
        path = out / f"rdp-probe-{stamp}-{name}"
        path.write_text(text, encoding="ascii")
        paths.append(path)
    return paths


def build_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(
        description="First RDP handshake probe for a lab VM (one Connection Request, nothing more)."
    )
    dest = p.add_mutually_exclusive_group(required=True)
    dest.add_argument(
        "--tcp",
        metavar="HOST:PORT",
        help="plain TCP (route A when combined with --pcb)",
    )
    dest.add_argument(
        "--hv-service",
        metavar="SERVICE_ID",
        help="route B: AF_HYPERV service id (untested on a host)",
    )
    p.add_argument("--vm-id", help="VM GUID (required for --hv-service and --pcb)")
    p.add_argument(
        "--pcb",
        action="store_true",
        help="send the MS-RDPEPS V2 pre-connection PDU first",
    )
    p.add_argument(
        "--protocols",
        default="ssl,hybrid",
        help=f"comma list of {', '.join(PROTOCOL_FLAGS)} (default ssl,hybrid)",
    )
    p.add_argument(
        "--cookie", help="identifier for 'Cookie: mstshash=<id>'; omitted unless given"
    )
    p.add_argument(
        "--timeout",
        type=float,
        default=10.0,
        help="overall seconds for connect and reply (default 10)",
    )
    p.add_argument(
        "--cap",
        type=int,
        default=DEFAULT_CAP,
        help=f"max reply bytes (default {DEFAULT_CAP}, max {MAX_CAP})",
    )
    p.add_argument(
        "--out",
        required=True,
        type=pathlib.Path,
        help="output directory, must be outside any repository",
    )
    p.add_argument(
        "--i-own-this-vm",
        action="store_true",
        help="required acknowledgement: the target is a lab VM you own",
    )
    return p


def main(argv: list[str] | None = None) -> int:
    p = build_parser()
    args = p.parse_args(argv)
    if not args.i_own_this_vm:
        p.error("--i-own-this-vm is required: run this only against a lab VM you own")
    if (args.hv_service or args.pcb) and not args.vm_id:
        p.error("--vm-id is required with --hv-service or --pcb")
    if not 1 <= args.cap <= MAX_CAP or args.timeout <= 0:
        p.error(f"--cap must be 1..{MAX_CAP} and --timeout positive")
    try:
        out = check_out_dir(args.out)
        parse_protocols(args.protocols)
        if args.tcp and not args.tcp.rpartition(":")[2].isdigit():
            raise ValueError("--tcp needs HOST:PORT")
        summary = probe(args)
    except ValueError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 2
    paths = write_outputs(out, summary)
    print(json.dumps(summary, indent=2))
    print("\n".join(str(path) for path in paths), file=sys.stderr)
    return 0 if summary.get("ended") == "complete" else 1


if __name__ == "__main__":
    sys.exit(main())
