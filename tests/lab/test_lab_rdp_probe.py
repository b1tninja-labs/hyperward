"""scripts/lab/rdp_probe.py against a loopback fake server. The AF_HYPERV route is untested on a host:
only its address and GUID packing is covered here. Not part of the wheel."""

from __future__ import annotations

import importlib.util
import json
import pathlib
import socket
import struct
import sys
import threading
import time
from collections.abc import Callable

import pytest

ROOT = pathlib.Path(__file__).resolve().parents[2]
_spec = importlib.util.spec_from_file_location(
    "rdp_probe", ROOT / "scripts" / "lab" / "rdp_probe.py"
)
assert _spec and _spec.loader
rp = importlib.util.module_from_spec(_spec)
sys.modules["rdp_probe"] = rp
_spec.loader.exec_module(rp)

VM = "1b3f0a54-9a4c-4d2e-8f10-0123456789ab"
SVC = "00000d3d-facb-11e6-bd58-64006a7986d3"


def confirm(neg_type: int, value: int, flags: int = 0) -> bytes:
    body = struct.pack(">BBHHB", 6 + 8, 0xD0, 0, 0, 0)
    body += struct.pack("<BBHI", neg_type, flags, 8, value)
    return struct.pack(">BBH", 3, 0, 4 + len(body)) + body


class Fake:
    """One-shot TCP server: `behave(conn)` runs after the request bytes are read; records everything received."""

    def __init__(self, behave: Callable[[socket.socket], None]) -> None:
        self.received = bytearray()
        self._behave = behave
        self.srv = socket.socket()
        self.srv.bind(("127.0.0.1", 0))
        self.srv.listen(1)
        self.port = self.srv.getsockname()[1]
        self.thread = threading.Thread(target=self._run, daemon=True)
        self.thread.start()

    def _run(self) -> None:
        conn, _ = self.srv.accept()
        with conn:
            conn.settimeout(2)
            try:
                head = conn.recv(4)
                self.received += head
                need = struct.unpack(">H", head[2:4])[0] - len(head)
                while need > 0:
                    chunk = conn.recv(need)
                    self.received += chunk
                    need -= len(chunk)
                self._behave(conn)
                # anything the client sends after its Connection Request would show up here
                conn.settimeout(0.3)
                try:
                    self.received += conn.recv(4096)
                except OSError:
                    pass
            except OSError:
                pass
        self.srv.close()


def run(
    fake: Fake,
    tmp_path: pathlib.Path,
    *extra: str,
    timeout: float = 2.0,
    cap: int = 4096,
) -> dict:
    rc = rp.main(
        [
            "--i-own-this-vm",
            "--tcp",
            f"127.0.0.1:{fake.port}",
            "--out",
            str(tmp_path / "out"),
            "--timeout",
            str(timeout),
            "--cap",
            str(cap),
            *extra,
        ]
    )
    fake.thread.join(5)
    summaries = sorted((tmp_path / "out").glob("*summary.json"))
    assert len(summaries) == 1
    data = json.loads(summaries[0].read_text())
    data["_rc"] = rc
    return data


def test_request_bytes_default_ssl_hybrid() -> None:
    req = rp.build_connection_request(0x3)
    assert req == bytes.fromhex(
        "0300 0013 0e e0 0000 0000 00 01 00 0800 03000000".replace(" ", "")
    )


def test_request_with_cookie_and_li() -> None:
    req = rp.build_connection_request(0x2, "lab")
    cookie = b"Cookie: mstshash=lab\r\n"
    assert (
        req[:4] == struct.pack(">BBH", 3, 0, len(req)) and req[4] == 6 + len(cookie) + 8
    )
    assert cookie in req and req.endswith(struct.pack("<BBHI", 1, 0, 8, 2))
    with pytest.raises(ValueError):
        rp.build_connection_request(0, "a\r\nb")


def test_protocol_flags() -> None:
    assert rp.parse_protocols("ssl,hybrid") == 3
    assert rp.parse_protocols("standard") == 0
    assert rp.parse_protocols("hybrid_ex,hybrid,ssl") == 0xB
    with pytest.raises(ValueError):
        rp.parse_protocols("rdstls")


def test_preconnection_pdu_matches_spec_example() -> None:
    # MS-RDPEPS section 4, the Windows Server 2012 R2 example: cbSize 0x7a, cchPCB 0x34.
    pdu = rp.build_preconnection_pdu("BA1B6DBD-89AC-4630-A737-C4BCC3BB99FB")
    assert pdu[:18].hex() == "7a0000000000000002000000000000003400"
    assert pdu[18:] == "ba1b6dbd-89ac-4630-a737-c4bcc3bb99fb;EnhancedMode=1\0".encode(
        "utf-16-le"
    )
    assert len(pdu) == 0x7A


def test_hv_address_packing() -> None:
    assert rp.hv_address("{1B3F0A54-9A4C-4D2E-8F10-0123456789AB}", SVC.upper()) == (
        VM,
        SVC,
    )
    with pytest.raises(ValueError):
        rp.hv_address("not-a-guid", SVC)


def test_confirm_ssl(tmp_path: pathlib.Path) -> None:
    reply = confirm(2, 1, flags=0x01)
    fake = Fake(lambda c: c.sendall(reply))
    s = run(fake, tmp_path)
    assert s["_rc"] == 0 and s["ended"] == "complete"
    assert s["decoded"]["kind"] == "negotiation_response"
    assert s["decoded"]["selected_protocol_name"] == "PROTOCOL_SSL"
    assert s["decoded"]["response_flags"] == ["EXTENDED_CLIENT_DATA_SUPPORTED"]
    assert bytes(fake.received) == rp.build_connection_request(
        3
    )  # exactly one request, nothing else
    assert (
        next((tmp_path / "out").glob("*received.hex")).read_text().strip()
    ) == reply.hex()
    assert (next((tmp_path / "out").glob("*sent.hex")).read_text().strip()) == bytes(
        fake.received
    ).hex()
    assert s["cookie_sent"] is False and s["preconnection_pdu_sent"] is False


def test_negotiation_failure(tmp_path: pathlib.Path) -> None:
    fake = Fake(lambda c: c.sendall(confirm(3, 5)))
    s = run(fake, tmp_path)
    assert s["decoded"]["kind"] == "negotiation_failure"
    assert s["decoded"]["failure_name"] == "HYBRID_REQUIRED_BY_SERVER"


def test_garbage(tmp_path: pathlib.Path) -> None:
    fake = Fake(lambda c: c.sendall(b"HTTP/1.1 400 Bad\r\n\r\n"))
    s = run(fake, tmp_path)
    assert s["ended"] == "bad_header" and s["decoded"]["kind"] == "garbage"
    assert s["received_bytes"] <= 4


def test_oversize_reply_is_capped(tmp_path: pathlib.Path) -> None:
    fake = Fake(lambda c: c.sendall(struct.pack(">BBH", 3, 0, 60000) + b"\0" * 5000))
    s = run(fake, tmp_path, cap=64)
    assert s["ended"] == "oversize"
    assert s["received_bytes"] <= 65


def test_data_beyond_the_pdu_is_not_read(tmp_path: pathlib.Path) -> None:
    fake = Fake(lambda c: c.sendall(confirm(2, 1) + b"\x99" * 200))
    s = run(fake, tmp_path)
    assert s["ended"] == "complete" and s["received_bytes"] == len(confirm(2, 1))


def test_slow_drip_hits_overall_deadline(tmp_path: pathlib.Path) -> None:
    reply = confirm(2, 1)

    def drip(conn: socket.socket) -> None:
        for b in reply:
            conn.sendall(bytes([b]))
            time.sleep(0.25)

    fake = Fake(drip)
    started = time.monotonic()
    s = run(fake, tmp_path, timeout=0.6)
    assert s["ended"] == "timeout"
    assert time.monotonic() - started < 3
    assert 0 < s["received_bytes"] < len(reply)


def test_close_without_reply(tmp_path: pathlib.Path) -> None:
    fake = Fake(lambda c: None)
    s = run(fake, tmp_path)
    assert s["ended"] == "closed" and s["decoded"] is None and s["_rc"] == 1


def test_pcb_and_cookie_precede_exactly_one_request(tmp_path: pathlib.Path) -> None:
    # The fake reads the PDU as a TPKT, so give it a reader for the pre-connection PDU: use a raw server here.
    srv = socket.socket()
    srv.bind(("127.0.0.1", 0))
    srv.listen(1)
    got = bytearray()

    def serve() -> None:
        conn, _ = srv.accept()
        with conn:
            conn.settimeout(1)
            pcb = conn.recv(4)
            size = struct.unpack("<I", pcb)[0]
            got.extend(pcb)
            while len(got) < size:
                got.extend(conn.recv(size - len(got)))
            head = conn.recv(4)
            got.extend(head)
            while len(got) < size + struct.unpack(">H", head[2:4])[0]:
                got.extend(conn.recv(4096))
            conn.sendall(confirm(2, 2))
            conn.settimeout(0.3)
            try:
                got.extend(conn.recv(4096))
            except OSError:
                pass

    t = threading.Thread(target=serve, daemon=True)
    t.start()
    rc = rp.main(
        [
            "--i-own-this-vm",
            "--tcp",
            f"127.0.0.1:{srv.getsockname()[1]}",
            "--vm-id",
            VM,
            "--pcb",
            "--cookie",
            "lab",
            "--out",
            str(tmp_path / "o"),
            "--timeout",
            "2",
        ]
    )
    t.join(5)
    srv.close()
    assert rc == 0
    assert bytes(got) == rp.build_preconnection_pdu(VM) + rp.build_connection_request(
        3, "lab"
    )


def test_out_dir_inside_repo_is_refused(
    tmp_path: pathlib.Path, capsys: pytest.CaptureFixture[str]
) -> None:
    inside = ROOT / "scripts" / "lab" / "probe-out-should-not-exist"
    rc = rp.main(["--i-own-this-vm", "--tcp", "127.0.0.1:9", "--out", str(inside)])
    assert rc == 2 and not inside.exists()
    assert "inside the repository" in capsys.readouterr().err


def test_requires_acknowledgement(tmp_path: pathlib.Path) -> None:
    with pytest.raises(SystemExit):
        rp.main(["--tcp", "127.0.0.1:9", "--out", str(tmp_path)])


def test_hv_and_pcb_need_vm_id(tmp_path: pathlib.Path) -> None:
    with pytest.raises(SystemExit):
        rp.main(["--i-own-this-vm", "--hv-service", SVC, "--out", str(tmp_path)])
