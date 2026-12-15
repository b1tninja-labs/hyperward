"""Runs `dotnet test`, then reruns each failed test class alone to tell real failures from load flakes.

    python scripts\\rerun_flaky.py                              the whole solution
    python scripts\\rerun_flaky.py --filter FullyQualifiedName~Guest   first run filtered; reruns are per class
    python scripts\\rerun_flaky.py path\\to\\Some.Tests.csproj -c Release

A failure is a load flake only if its class, run alone, succeeds and the same test ran there and passed.
Everything else counts as real.

Exit code 0: nothing failed, or every failure was a load flake.
Exit code 1: at least one failure is real (it reproduced, or the rerun did not show it passing).
Exit code 2: no verdict: the build failed, a test run was aborted, or a run failed without naming a test.
"""

from __future__ import annotations

import argparse
import io
import pathlib
import shutil
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
from collections.abc import Callable
from dataclasses import dataclass, field

ROOT = pathlib.Path(__file__).resolve().parent.parent
NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
ABORT_MARKERS = (
    "test run was aborted",
    "test run aborted",
    "test host process crashed",
)
EXIT_OK, EXIT_REAL, EXIT_NO_VERDICT = 0, 1, 2

# Runs a command and returns its exit code and its combined output.
Runner = Callable[[list[str]], tuple[int, str]]


@dataclass
class Results:
    """What the TRX files of one `dotnet test` run say. Keys of `failed` are (test assembly path, class name)."""

    failed: dict[tuple[str, str], set[str]] = field(default_factory=dict)
    passed: set[str] = field(default_factory=set)
    problems: list[str] = field(default_factory=list)


def aborted(text: str) -> bool:
    lowered = text.lower()
    return any(marker in lowered for marker in ABORT_MARKERS)


def read_results(directory: pathlib.Path) -> Results:
    results = Results()
    for trx in sorted(directory.glob("*.trx")):
        try:
            root = ET.parse(trx).getroot()
        except ET.ParseError as error:
            results.problems.append(f"{trx.name} is not readable: {error}")
            continue
        classes: dict[str, tuple[str, str]] = {}
        for test in root.iterfind("t:TestDefinitions/t:UnitTest", NS):
            method = test.find("t:TestMethod", NS)
            if method is not None:
                classes[test.get("id", "")] = (
                    method.get("codeBase", ""),
                    method.get("className", "").split(",")[0],
                )
        failures = 0
        for result in root.iterfind("t:Results/t:UnitTestResult", NS):
            name, outcome = result.get("testName", ""), result.get("outcome", "")
            if outcome == "Passed":
                results.passed.add(name)
            elif outcome != "NotExecuted":
                failures += 1
                key = classes.get(result.get("testId", ""))
                if key is None or not key[1]:
                    results.problems.append(
                        f"{trx.name}: failed test {name} has no class"
                    )
                else:
                    results.failed.setdefault(key, set()).add(name)
        summary = root.find("t:ResultSummary", NS)
        texts = [
            t.text or ""
            for t in root.iterfind("t:ResultSummary/t:RunInfos/t:RunInfo/t:Text", NS)
        ]
        if any(aborted(text) for text in texts):
            results.problems.append(
                f"{trx.name}: the test run was aborted, so some tests may not have run"
            )
        elif (
            summary is not None and summary.get("outcome") == "Failed" and not failures
        ):
            results.problems.append(
                f"{trx.name}: the run failed but records no failed test"
            )
    return results


def project_of(assembly: str, fallback: str) -> str:
    """The .csproj above a test assembly, so a rerun starts only that test host."""
    for directory in pathlib.Path(assembly).parents:
        projects = sorted(directory.glob("*.csproj"))
        if len(projects) == 1:
            return str(projects[0])
    return fallback


def class_filter(class_name: str) -> str:
    escaped = "".join("\\" + c if c in "\\()&|=!~" else c for c in class_name)
    # The trailing dot keeps FooTests from also selecting FooTestsExtra or a nested class.
    return f"FullyQualifiedName~{escaped}."


def run_command(command: list[str]) -> tuple[int, str]:
    lines = []
    with subprocess.Popen(
        command,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        errors="replace",
    ) as process:
        assert process.stdout is not None
        for line in process.stdout:
            sys.stdout.write(line)
            lines.append(line)
    return process.returncode, "".join(lines)


def dotnet_test(
    run: Runner, target: str, options: list[str], directory: pathlib.Path
) -> tuple[int, Results]:
    code, output = run(
        [
            "dotnet",
            "test",
            target,
            "--no-build",
            "--logger",
            "trx",
            "--results-directory",
            str(directory),
            *options,
        ]
    )
    results = read_results(directory)
    if aborted(output) and not any("aborted" in p for p in results.problems):
        results.problems.append("the console output says the test run was aborted")
    if code != 0 and not results.failed and not results.problems:
        results.problems.append(
            f"dotnet test exited {code} but recorded no failed test"
        )
    return code, results


def check(
    run: Runner,
    target: str,
    configuration: list[str],
    test_filter: str | None,
    scratch: pathlib.Path,
) -> int:
    code, _ = run(["dotnet", "build", target, *configuration])
    if code != 0:
        print(f"rerun_flaky: NO VERDICT, the build failed (exit {code})")
        return EXIT_NO_VERDICT

    first_options = [
        *configuration,
        *(["--filter", test_filter] if test_filter else []),
    ]
    _, first = dotnet_test(run, target, first_options, scratch / "first")
    real: list[str] = []
    flakes: list[str] = []
    for number, (key, names) in enumerate(sorted(first.failed.items())):
        assembly, class_name = key
        print(f"\nrerun_flaky: rerunning {class_name} alone")
        options = [*configuration, "--filter", class_filter(class_name)]
        code, again = dotnet_test(
            run, project_of(assembly, target), options, scratch / f"rerun-{number}"
        )
        failed_again = again.failed.get(key, set())
        for name in sorted(names | failed_again):
            if name in failed_again:
                real.append(f"{name}  (failed again alone)")
            elif name not in again.passed:
                real.append(f"{name}  (did not run or did not pass alone)")
            elif code != 0 or again.problems:
                real.append(
                    f"{name}  (passed, but its class run alone still failed, exit {code})"
                )
            else:
                flakes.append(name)

    print()
    for name in real:
        print(f"REAL   {name}")
    for name in flakes:
        print(f"FLAKE  {name}  (passed alone)")
    for problem in first.problems:
        print(f"NOTE   {problem}")
    print(
        f"rerun_flaky: {len(real)} real, {len(flakes)} load flake(s), {len(first.problems)} unexplained problem(s)"
    )
    if real:
        return EXIT_REAL
    return EXIT_NO_VERDICT if first.problems else EXIT_OK


def main(argv: list[str] | None = None, run: Runner = run_command) -> int:
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter
    )
    parser.add_argument(
        "target",
        nargs="?",
        default=str(ROOT / "hyperward.slnx"),
        help="solution or test project",
    )
    parser.add_argument(
        "-c", "--configuration", help="passed to dotnet build and dotnet test"
    )
    parser.add_argument("--filter", help="dotnet test filter for the first run")
    args = parser.parse_args(argv)
    configuration = ["-c", args.configuration] if args.configuration else []

    # The TRX files go to the temp directory, never into the tree; they are kept when something went wrong.
    scratch = pathlib.Path(tempfile.mkdtemp(prefix="hw-rerun-"))
    status = EXIT_NO_VERDICT
    try:
        status = check(run, args.target, configuration, args.filter, scratch)
    finally:
        if status == EXIT_OK:
            shutil.rmtree(scratch, ignore_errors=True)
        else:
            print(f"rerun_flaky: results kept in {scratch}")
    return status


if __name__ == "__main__":
    if isinstance(sys.stdout, io.TextIOWrapper):
        sys.stdout.reconfigure(errors="replace")
    sys.exit(main())
