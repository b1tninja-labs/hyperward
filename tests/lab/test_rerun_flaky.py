"""scripts/rerun_flaky.py: TRX parsing, rerun decisions and exit codes, with a fake `dotnet`."""

from __future__ import annotations

import pathlib
import sys
from xml.sax.saxutils import quoteattr

import pytest

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[2] / "scripts"))

import rerun_flaky

ASSEMBLY = "/nowhere/Sample.Tests.dll"


def trx(
    *results: tuple[str, str, str],
    summary: str | None = None,
    run_info: str | None = None,
) -> str:
    """A TRX file as VSTest writes it, from (class name, test name, outcome) triples."""
    definitions = "".join(
        f'<UnitTest name={quoteattr(name)} id="{i}"><TestMethod codeBase="{ASSEMBLY}" className="{cls}" name="m"/></UnitTest>'
        for i, (cls, name, _) in enumerate(results)
    )
    rows = "".join(
        f'<UnitTestResult testId="{i}" testName={quoteattr(name)} outcome="{o}"/>'
        for i, (_, name, o) in enumerate(results)
    )
    summary = summary or (
        "Failed" if any(o == "Failed" for *_, o in results) else "Completed"
    )
    infos = (
        f'<RunInfos><RunInfo outcome="Error"><Text>{run_info}</Text></RunInfo></RunInfos>'
        if run_info
        else ""
    )
    return (
        f'<TestRun xmlns="{rerun_flaky.NS["t"]}"><Results>{rows}</Results>'
        f'<TestDefinitions>{definitions}</TestDefinitions><ResultSummary outcome="{summary}">{infos}</ResultSummary></TestRun>'
    )


class FakeDotnet:
    """Answers `dotnet build` and then one (exit code, TRX files) pair for each `dotnet test`."""

    def __init__(
        self, *tests: tuple[int, list[str]], build: int = 0, output: str = ""
    ) -> None:
        self.tests = list(tests)
        self.build = build
        self.output = output
        self.commands: list[list[str]] = []

    def __call__(self, command: list[str]) -> tuple[int, str]:
        self.commands.append(command)
        if command[1] == "build":
            return self.build, ""
        code, files = self.tests.pop(0)
        directory = pathlib.Path(command[command.index("--results-directory") + 1])
        directory.mkdir(parents=True)
        for number, text in enumerate(files):
            (directory / f"{number}.trx").write_text(text, encoding="utf-8")
        return code, self.output


@pytest.fixture(autouse=True)
def scratch_under_tmp_path(
    tmp_path: pathlib.Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    monkeypatch.setattr(rerun_flaky.tempfile, "tempdir", str(tmp_path))


def run(fake: FakeDotnet, *argv: str) -> int:
    return rerun_flaky.main(["S.slnx", *argv], run=fake)


PASS_A = ("Ns.A", "Ns.A.One", "Passed")
FAIL_A = ("Ns.A", "Ns.A.One", "Failed")


def test_a_green_run_exits_0_without_rerunning_and_leaves_no_scratch(
    tmp_path: pathlib.Path,
) -> None:
    fake = FakeDotnet((0, [trx(PASS_A)]))
    assert run(fake) == 0
    assert [c[1] for c in fake.commands] == ["build", "test"]
    assert list(tmp_path.glob("hw-rerun-*")) == []


def test_a_failure_that_passes_alone_is_a_flake_and_exits_0(
    capsys: pytest.CaptureFixture[str],
) -> None:
    fake = FakeDotnet(
        (1, [trx(FAIL_A, ("Ns.B", "Ns.B.Two", "Passed"))]), (0, [trx(PASS_A)])
    )
    assert run(fake) == 0
    assert "FLAKE  Ns.A.One" in capsys.readouterr().out
    rerun = fake.commands[2]
    assert rerun[rerun.index("--filter") + 1] == "FullyQualifiedName~Ns.A."
    assert "--no-build" in rerun


def test_a_failure_that_reproduces_exits_1_and_keeps_the_results(
    tmp_path: pathlib.Path, capsys: pytest.CaptureFixture[str]
) -> None:
    fake = FakeDotnet((1, [trx(FAIL_A)]), (1, [trx(FAIL_A)]))
    assert run(fake) == 1
    assert "REAL   Ns.A.One  (failed again alone)" in capsys.readouterr().out
    assert len(list(tmp_path.glob("hw-rerun-*/first/*.trx"))) == 1


def test_each_failed_class_is_rerun_once_and_judged_on_its_own(
    capsys: pytest.CaptureFixture[str],
) -> None:
    other = ("Ns.B+Nested", 'Ns.B+Nested.Two(s: "x(1)")', "Failed")
    fake = FakeDotnet(
        (1, [trx(FAIL_A, ("Ns.A", "Ns.A.Also", "Failed")), trx(other)]),
        (0, [trx(PASS_A, ("Ns.A", "Ns.A.Also", "Passed"))]),
        (1, [trx(other)]),
    )
    assert run(fake) == 1
    out = capsys.readouterr().out
    assert "rerun_flaky: 1 real, 2 load flake(s), 0 unexplained problem(s)" in out
    assert [c[c.index("--filter") + 1] for c in fake.commands[2:]] == [
        "FullyQualifiedName~Ns.A.",
        "FullyQualifiedName~Ns.B+Nested.",
    ]


@pytest.mark.parametrize(
    "rerun",
    [
        (0, []),  # the filter matched nothing
        (0, [trx(("Ns.A", "Ns.A.One", "NotExecuted"))]),  # skipped
        (
            1,
            [trx(PASS_A, ("Ns.A", "Ns.A.Other", "Failed"))],
        ),  # another test of the class fails alone
        (1, [trx(PASS_A)]),  # the run fails although the test passed
    ],
)
def test_a_rerun_that_does_not_show_a_clean_pass_is_not_a_flake(
    rerun: tuple[int, list[str]],
) -> None:
    assert run(FakeDotnet((1, [trx(FAIL_A)]), rerun)) == 1


@pytest.mark.parametrize(
    "first",
    [
        (1, []),  # nothing recorded at all
        (1, [trx(PASS_A, summary="Failed")]),
        (
            1,
            [
                trx(
                    run_info="The active test run was aborted. Reason: Test host process crashed"
                )
            ],
        ),
        (1, ["not xml"]),
    ],
)
def test_a_failed_run_that_names_no_test_has_no_verdict(
    first: tuple[int, list[str]],
) -> None:
    assert run(FakeDotnet(first)) == 2


def test_an_abort_beside_a_flake_has_no_verdict() -> None:
    fake = FakeDotnet(
        (1, [trx(FAIL_A), trx(run_info="Test host process crashed")]),
        (0, [trx(PASS_A)]),
    )
    assert run(fake) == 2


def test_an_abort_seen_only_in_the_console_has_no_verdict() -> None:
    assert run(FakeDotnet((0, [trx(PASS_A)]), output="Test Run Aborted.\n")) == 2


def test_a_build_failure_has_no_verdict_and_runs_no_test() -> None:
    fake = FakeDotnet(build=1)
    assert run(fake) == 2
    assert len(fake.commands) == 1


def test_configuration_reaches_every_step_and_the_first_filter_only_the_first_run() -> (
    None
):
    fake = FakeDotnet((1, [trx(FAIL_A)]), (0, [trx(PASS_A)]))
    assert run(fake, "-c", "Release", "--filter", "Category=x") == 0
    assert all(c[c.index("-c") + 1] == "Release" for c in fake.commands)
    assert "Category=x" in fake.commands[1]
    assert "Category=x" not in fake.commands[2]


def test_the_rerun_targets_the_project_above_the_assembly(
    tmp_path: pathlib.Path,
) -> None:
    project = tmp_path / "P" / "P.csproj"
    project.parent.mkdir()
    project.touch()
    assert rerun_flaky.project_of(
        str(project.parent / "bin" / "Debug" / "P.dll"), "S.slnx"
    ) == str(project)


def test_the_class_filter_escapes_filter_operators() -> None:
    assert rerun_flaky.class_filter("Ns.A(x)") == "FullyQualifiedName~Ns.A\\(x\\)."
