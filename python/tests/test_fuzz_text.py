"""Seeded randomised tests of the text the MCP server shows to the agent and of the policy helpers.

Plain loops over a seeded generator (no extra dependency). The seed is fixed and printed in every failure, so a case reproduces
with HYPERWARD_FUZZ_SEED=<seed>; HYPERWARD_FUZZ_ITERATIONS raises the iteration count (default below, a second or two per test).
Nothing here needs the native library or Hyper-V.
"""

from __future__ import annotations

import importlib.util
import json
import os
import random
import unicodedata
import uuid
from collections.abc import Callable
from typing import Any

import pytest

from hyperward import ErrorCode, HyperWardError
from hyperward.policy import PolicyInfo, Tier, restrict

pytestmark = pytest.mark.skipif(
    importlib.util.find_spec("mcp") is None,
    reason="needs the mcp package (pip install mcp)",
)

from hyperward.mcp_server import (  # noqa: E402  (after the skip marker, which must not import mcp itself)
    MAX_ARG_CHARS,
    MAX_FIELD_CHARS,
    MAX_OUTPUT_CHARS,
    _check_argv,
    _clean,
    _s,
    _text,
)

DEFAULT_ITERATIONS = 3000
ITERATIONS = int(os.environ.get("HYPERWARD_FUZZ_ITERATIONS") or DEFAULT_ITERATIONS)
SEED = int(os.environ.get("HYPERWARD_FUZZ_SEED") or 0x48595045)

#: Categories `_clean` must never let through: control, format (bidi and zero-width), surrogate, private use, unassigned, line/paragraph separators.
FORBIDDEN = {"Cc", "Cf", "Cs", "Co", "Cn", "Zl", "Zp"}

PRINTABLE_ASCII = "".join(chr(c) for c in range(0x20, 0x7F))
BIDI = "؜‎‏‪‫‬‭‮⁦⁧⁨⁩"
INVISIBLE = "​‌‍⁠﻿­᠎  \u0085"
OTHER = "éé日本\U0001f600 　ＣＯＮKſ\U000f0000͸\U0010ffff"
CONTROLS = (
    "".join(chr(c) for c in range(0x20))
    + "\x7f"
    + "".join(chr(c) for c in range(0x80, 0xA0))
)
LONE_SURROGATES = "\ud800􏰀\udfff"


class Case:
    """One iteration's generator, and the text of the case for the failure message."""

    def __init__(self, area: str, iteration: int) -> None:
        self.rng = random.Random(f"{SEED}:{area}:{iteration}")
        self.area = area
        self.iteration = iteration
        self.what = ""

    def note(self, what: object) -> None:
        self.what = repr(what)[:600]

    def fail(self, why: str) -> None:
        pytest.fail(
            f"[fuzz {self.area} seed={SEED} iteration={self.iteration}] {why}\ncase: {self.what}",
            pytrace=False,
        )


def run(area: str, body: Callable[[Case], None], count: int | None = None) -> None:
    for i in range(count or ITERATIONS):
        case = Case(area, i)
        try:
            body(case)
        except pytest.fail.Exception:
            raise
        except Exception as exc:
            case.fail(f"{type(exc).__name__}: {exc}")


def random_text(rng: random.Random, max_len: int = 60) -> str:
    """A mix of ordinary text, controls, bidi and invisible characters, lone surrogates and arbitrary code points."""
    pools = [
        PRINTABLE_ASCII,
        PRINTABLE_ASCII,
        PRINTABLE_ASCII,
        BIDI,
        INVISIBLE,
        OTHER,
        CONTROLS,
        LONE_SURROGATES,
    ]
    parts: list[str] = []
    for _ in range(rng.randint(0, max_len)):
        if rng.randrange(12) == 0:
            parts.append(chr(rng.randrange(0x110000)))
        else:
            parts.append(rng.choice(rng.choice(pools)))
    return "".join(parts)


def test_clean_output_has_no_control_bidi_format_or_other_hidden_characters() -> None:
    def body(case: Case) -> None:
        rng = case.rng
        value = random_text(rng, rng.choice([5, 60, 400]))
        limit = rng.choice([1, 5, 50, MAX_FIELD_CHARS, 1000])
        case.note((value, limit))
        out = _clean(value, limit)
        assert out is not None
        bad = [c for c in out if unicodedata.category(c) in FORBIDDEN]
        assert not bad, f"left {[hex(ord(c)) for c in bad]} in the output"
        assert "\n" not in out and "\r" not in out and "\t" not in out
        assert all(ch not in out for ch in BIDI + INVISIBLE), (
            "a bidi or invisible character survived"
        )
        # The cut is announced, and what is kept is the first `limit` characters, cleaned.
        if len(value) > limit:
            marker = f"...[truncated, {len(value) - limit} more characters]"
            assert out.endswith(marker), "the cut is not announced"
            assert out[: -len(marker)] == _clean(value[:limit], limit)
        else:
            assert "[truncated" not in out or "[truncated" in value
        # Longest an escaped character gets is \UXXXXXXXX (10 characters), plus the marker.
        assert len(out) <= limit * 10 + 64, "the output is not capped"

    run("clean.hidden", body)


def test_clean_leaves_printable_ascii_unchanged_and_none_alone() -> None:
    assert _clean(None) is None

    def body(case: Case) -> None:
        rng = case.rng
        value = "".join(
            rng.choice(PRINTABLE_ASCII) for _ in range(rng.randint(0, MAX_FIELD_CHARS))
        )
        case.note(value)
        assert _clean(value) == value
        assert _s(value) == value
        # Ordinary text in other scripts and emoji is unchanged too (but not an unassigned or private-use code point).
        other = "".join(
            rng.choice("é日本Ж\U0001f600 ") for _ in range(rng.randint(0, 40))
        )
        case.note(other)
        assert _clean(other) == other

    run("clean.ascii", body)


def test_clean_cuts_long_text_at_the_limit_and_says_how_much_was_dropped() -> None:
    def body(case: Case) -> None:
        rng = case.rng
        limit = rng.randint(1, 400)
        extra = rng.randint(1, 5000)
        value = "".join(rng.choice(PRINTABLE_ASCII) for _ in range(limit + extra))
        case.note((limit, extra))
        out = _clean(value, limit)
        assert out == value[:limit] + f"...[truncated, {extra} more characters]"
        assert _s(value, limit) == out

    run("clean.cut", body)


def test_clean_is_stable_on_its_own_output_when_nothing_was_cut() -> None:
    def body(case: Case) -> None:
        value = random_text(case.rng, 80)
        case.note(value)
        once = _clean(value, 10_000)
        assert _clean(once, 10_000) == once

    run("clean.idempotent", body)


def test_escapes_can_be_read_back_to_the_original_text() -> None:
    """Nothing is lost: undoing the \\u escapes of the cleaned text gives the cut input."""

    def unescape(text: str) -> str:
        out: list[str] = []
        i = 0
        while i < len(text):
            if text[i] == "\\" and i + 1 < len(text) and text[i + 1] in "uU":
                width = 4 if text[i + 1] == "u" else 8
                digits = text[i + 2 : i + 2 + width]
                if len(digits) == width and all(
                    c in "0123456789abcdef" for c in digits
                ):
                    out.append(chr(int(digits, 16)))
                    i += 2 + width
                    continue
            out.append(text[i])
            i += 1
        return "".join(out)

    def body(case: Case) -> None:
        # A literal backslash-u in the input is ambiguous after escaping, so draw without backslashes here.
        value = random_text(case.rng, 80).replace("\\", "/")
        case.note(value)
        out = _clean(value, 10_000)
        assert out is not None
        assert unescape(out) == value

    run("clean.roundtrip", body)


def test_text_cuts_guest_output_at_the_limit_and_never_raises() -> None:
    def body(case: Case) -> None:
        rng = case.rng
        size = rng.choice(
            [
                0,
                1,
                100,
                MAX_OUTPUT_CHARS - 1,
                MAX_OUTPUT_CHARS,
                MAX_OUTPUT_CHARS + 1,
                MAX_OUTPUT_CHARS * 2,
            ]
        )
        data = bytes(rng.randrange(256) for _ in range(min(size, 3000))) + b"x" * max(
            0, size - 3000
        )
        case.note((size, data[:40]))
        text, cut = _text(data)
        assert len(text) <= MAX_OUTPUT_CHARS
        assert cut == (len(data.decode("utf-8", errors="replace")) > MAX_OUTPUT_CHARS)

    run("text", body, count=max(50, ITERATIONS // 10))


def test_check_argv_raises_only_a_hyperward_error_and_refuses_empty_or_oversized() -> (
    None
):
    def body(case: Case) -> None:
        rng = case.rng
        argv = [
            rng.choice(
                [
                    "",
                    "cmd",
                    random_text(rng, 10),
                    "x" * MAX_ARG_CHARS,
                    "x" * (MAX_ARG_CHARS + 1),
                ]
            )
            for _ in range(rng.randint(0, 4))
        ]
        case.note([a[:20] for a in argv])
        should_fail = (
            not argv or not argv[0] or any(len(a) > MAX_ARG_CHARS for a in argv)
        )
        try:
            _check_argv(argv)
        except HyperWardError as exc:
            assert should_fail, "refused an acceptable argv"
            assert exc.code == ErrorCode.INVALID_ARGUMENT
        else:
            assert not should_fail, (
                "accepted an argv that has no program or an oversized argument"
            )

    run("argv", body)


def _mutate_policy_json(rng: random.Random) -> str:
    doc: dict[str, Any] = {
        "tiers": rng.sample([t.value for t in Tier], rng.randint(0, len(Tier))),
        "vms": None
        if rng.randrange(3) == 0
        else [
            str(uuid.UUID(int=rng.getrandbits(128))) for _ in range(rng.randint(0, 3))
        ],
    }
    weird: list[Any] = [
        None,
        True,
        0,
        -1,
        1.5,
        10**30,
        "",
        "read",
        "READ",
        "guest_exec",
        "\u0000",
        "x" * 5000,
        [],
        {},
        [[]],
        [None],
        ["read", None],
        [1],
        "00000000-0000-0000-0000-000000000001",
    ]
    for _ in range(rng.randint(0, 2)):
        kind = rng.randrange(5)
        key = rng.choice(["tiers", "vms"])
        if kind == 0:
            doc[key] = rng.choice(weird)
        elif kind == 1:
            doc.pop(key, None)
        elif kind == 2:
            doc[rng.choice(["extra", "Tiers", "VMS"])] = rng.choice(weird)
        elif kind == 3 and isinstance(doc.get(key), list):
            doc[key] = [*doc[key], rng.choice(weird)]
        else:
            doc[key] = [str(rng.choice(weird))]
    text = json.dumps(doc)
    if rng.randrange(5) == 0 and text:
        at = rng.randrange(len(text))
        text = rng.choice(
            [
                text[:at],
                text[:at] + text[at + 1 :],
                text[:at] + rng.choice('"{}[],\\\u0000') + text[at:],
                text + "x",
            ]
        )
    return text


def test_policy_from_json_accepts_only_known_tiers_and_real_uuids() -> None:
    accepted = 0

    def body(case: Case) -> None:
        nonlocal accepted
        text = _mutate_policy_json(case.rng)
        case.note(text)
        try:
            info = PolicyInfo.from_json(text)
        except (ValueError, KeyError, TypeError, AttributeError):
            return
        accepted += 1
        data = json.loads(text)
        assert all(isinstance(t, Tier) for t in info.tiers)
        assert {t.value for t in info.tiers} == set(data["tiers"]), (
            "a tier appeared that the text did not name"
        )
        if info.vms is not None:
            assert all(isinstance(v, uuid.UUID) for v in info.vms)
            assert len(info.vms) <= len(data["vms"])

    run("policy.from_json", body)
    assert accepted >= ITERATIONS // 10, (
        f"only {accepted} documents parsed: the generator is lopsided"
    )


class _EchoLib:
    """Stands in for the native library: records the restrict request and answers with the narrowed policy it describes."""

    def __init__(self) -> None:
        self.request: dict[str, list[str]] | None = None

    def policy_restrict(self, request: dict[str, list[str]]) -> str:
        self.request = request
        return json.dumps(
            {"tiers": request.get("tiers", ["read"]), "vms": request.get("vms")}
        )


def test_restrict_builds_a_request_of_known_tiers_and_canonical_ids_or_raises_valueerror() -> (
    None
):
    def body(case: Case) -> None:
        rng = case.rng
        tier_pool: list[Any] = [
            *Tier,
            *(t.value for t in Tier),
            "READ",
            "guest_exec",
            "",
            "\u0000",
            "read ",
            None,
            5,
        ]
        vm_pool: list[Any] = [
            uuid.UUID(int=rng.getrandbits(128)),
            str(uuid.UUID(int=rng.getrandbits(128))),
            "{" + str(uuid.UUID(int=rng.getrandbits(128))) + "}",
            uuid.UUID(int=rng.getrandbits(128)).hex,
            "",
            "x",
            "\u0000",
            "0" * 40,
            None,
            5,
        ]
        tiers = (
            None
            if rng.randrange(4) == 0
            else [rng.choice(tier_pool) for _ in range(rng.randint(0, 4))]
        )
        vms = (
            None
            if rng.randrange(4) == 0
            else [rng.choice(vm_pool) for _ in range(rng.randint(0, 3))]
        )
        case.note((tiers, vms))
        lib = _EchoLib()
        try:
            info = restrict(tiers, vms, lib=lib)  # type: ignore[arg-type]
        except (ValueError, TypeError, AttributeError):
            assert lib.request is None, (
                "the library was called with a request that did not validate"
            )
            return
        request = lib.request
        assert request is not None
        assert set(request) <= {"tiers", "vms"}
        assert {t.value for t in info.tiers} <= {t.value for t in Tier}
        for text in request.get("vms", []):
            assert str(uuid.UUID(text)) == text, (
                "a VM id was not sent in canonical form"
            )
        # Nothing was added: only what was named is in the request.
        assert len(request.get("tiers", [])) == (
            0 if tiers is None else len(list(tiers))
        )

    run("policy.restrict", body)
