#!/usr/bin/env python3
"""Runs the reproductions of reported defects, listed in cases.json, with any build of dosai.

    cases.py list                                     the cases and the reports they come from
    cases.py fetch                                    download what they read, and build it where needed
    cases.py check --dosai PATH                       run them and compare each report with what must hold
    cases.py compare --base PATH --head PATH --out DIR   list the rows two builds report differently

--group package or --group project, and --case ID, narrow each command. The files go below the directory
that DOSAI_CORPUS_DIR names, by default ~/sandbox/dosai-corpus. README.md describes the format.
"""

import argparse
import collections
import fnmatch
import json
import operator
import os
import pathlib
import re
import subprocess
import sys
import tempfile
import time
import urllib.request
import zipfile

MANIFEST = pathlib.Path(__file__).with_name("cases.json")
COMPARISONS = {"==": operator.eq, ">=": operator.ge, "<=": operator.le}
LISTED_ROWS = 200

# What tells the rows of a report apart. Ids such as dfn1 come from a counter and are left out.
SOURCE_PLACE = ("Path", "LineNumber", "ColumnNumber")
ROW_KEYS = {
    "Methods": ("Path", "Namespace", "ClassName", "Name", "Parameters.*.TypeFullName"),
    "MethodCalls": (*SOURCE_PLACE, "CalledMethod", "EvidenceKind"),
    "ApiEndpoints": ("FilePath", "HttpMethod", "Path", "ClassName", "MethodName", "AuthorizationRequired"),
    "EntryPoints": ("Kind", "MethodId", "Path"),
    "PackageReachability": ("Purl", "Reachable", "Confidence"),
    "Slices": ("Source.Path", "Source.LineNumber", "Source.ColumnNumber", "Source.Symbol", "Sink.Path",
               "Sink.LineNumber", "Sink.ColumnNumber", "Sink.Symbol", "SinkCategory", "Severity"),
    "Operations": ("Location.Path", "Location.LineNumber", "Location.ColumnNumber", "Algorithm", "Symbol"),
    "Findings": ("RuleId", "Location.Path", "Location.LineNumber", "Location.ColumnNumber", "Severity"),
}


class CaseError(Exception):
    """A case that cannot be fetched or run, which is a failure and never a skip."""


def corpus_root():
    """Follows the same rule as setup.sh and CorpusLocation."""
    configured = os.environ.get("DOSAI_CORPUS_DIR", "").strip()
    root = pathlib.Path(configured or "~/sandbox/dosai-corpus").expanduser()
    if not root.is_absolute():
        raise CaseError(f"DOSAI_CORPUS_DIR must be an absolute path, not '{configured}'.")
    return root


def load_cases(arguments):
    cases = json.loads(MANIFEST.read_text(encoding="utf-8"))
    unknown = set(arguments.case or []) - {case["id"] for case in cases}
    if unknown:
        raise CaseError(f"no such case: {', '.join(sorted(unknown))}")
    return [case for case in cases
            if arguments.group in (None, case["group"]) and (not arguments.case or case["id"] in arguments.case)]


def run(command, cwd=None):
    completed = subprocess.run(command, cwd=cwd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    if completed.returncode != 0:
        raise CaseError(f"{' '.join(map(str, command))} ended with {completed.returncode}\n{completed.stdout[-2000:]}")
    return completed.stdout.strip()


# Fetching

def fetch_package(package, target):
    """Unpacks the files of a NuGet package that `files` names; `flat` leaves out their directories."""
    url = f"https://www.nuget.org/api/v2/package/{package['id']}/{package['version']}"
    with tempfile.TemporaryFile() as download:
        with urllib.request.urlopen(url, timeout=120) as response:
            download.write(response.read())
        with zipfile.ZipFile(download) as archive:
            names = [name for name in archive.namelist() if fnmatch.fnmatch(name, package["files"])]
            if not names:
                raise CaseError(f"{url} has no file {package['files']}")
            for name in names:
                if package.get("flat"):
                    (target / pathlib.PurePosixPath(name).name).write_bytes(archive.read(name))
                else:
                    archive.extract(name, target)


def fetch_repository(source, target):
    """Gets one commit without its history. An existing checkout is used only when it is at that commit."""
    commit = source["commit"]
    if (target / ".git").exists():
        head = run(["git", "rev-parse", "HEAD"], target)
        if head != commit:
            raise CaseError(f"{target} is at {head} and not at {commit}; move it away to fetch the case again")
        return
    target.mkdir(parents=True, exist_ok=True)
    run(["git", "init", "--quiet"], target)
    run(["git", "remote", "add", "origin", source["repository"]], target)
    partial = []
    if "paths" in source:
        run(["git", "sparse-checkout", "set", *source["paths"]], target)
        partial = ["--filter=blob:none"]
    run(["git", "fetch", "--quiet", "--depth", "1", *partial, "origin", commit], target)
    run(["git", "checkout", "--quiet", "FETCH_HEAD"], target)


def fetch(case, root):
    target = root / case["directory"]
    source = case["source"]
    if "repository" in source:
        fetch_repository(source, target)
    marker = root / ".cases" / case["id"]
    wanted = json.dumps([source, case.get("prepare")], sort_keys=True)
    if marker.exists() and marker.read_text(encoding="utf-8") == wanted and target.exists():
        return
    if "packages" in source:
        target.mkdir(parents=True, exist_ok=True)
        for package in source["packages"]:
            fetch_package(package, target)
    marker.parent.mkdir(exist_ok=True)
    # Not run from the checkout, whose global.json can ask for an SDK that is not installed.
    for command in case.get("prepare", []):
        run([part.replace("{directory}", str(target)) for part in command], marker.parent)
    marker.write_text(wanted, encoding="utf-8")


# Checking

def analyze(dosai, case, scan, root, output):
    """Runs dosai; gives its report, or raises when it stopped or wrote none."""
    path = root / case["directory"] / scan.get("path", "")
    if not path.exists():
        raise CaseError(f"{path} is not there; run `cases.py fetch --case {case['id']}`")
    command = [str(dosai), scan["command"], "--path", str(path), "--o", str(output), *scan.get("arguments", [])]
    try:
        completed = subprocess.run(command, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True,
                                   errors="replace", timeout=scan.get("timeout", 1800))
    except subprocess.TimeoutExpired as expired:
        raise CaseError(f"{scan['command']} took more than {expired.timeout:.0f} s") from None
    if completed.returncode != 0 or not output.exists():
        raise CaseError(f"{scan['command']} ended with {completed.returncode} and "
                        f"{'a' if output.exists() else 'no'} report\n{completed.stdout[:800]}")
    with output.open(encoding="utf-8-sig") as report:
        return add_nodes(json.load(report))


def add_nodes(report):
    """Puts the source and the sink of a slice in the place of their ids."""
    nodes = {node["Id"]: node for node in report.get("Nodes") or [] if "Id" in node}
    for row in report.get("Slices") or []:
        row["Source"] = nodes.get(row.get("SourceId"), {})
        row["Sink"] = nodes.get(row.get("SinkId"), {})
    return report


def values_at(row, path):
    """The values at a path such as Sink.Symbol or Parameters.*.TypeFullName."""
    values = [row]
    for name in path.split("."):
        if name == "*":
            values = [item for value in values if isinstance(value, list) for item in value]
        else:
            values = [value[name] for value in values if isinstance(value, dict) and value.get(name) is not None]
    return values


def rows_of(report, section):
    return [row for rows in values_at(report, section) for row in rows]


def matches(row, where):
    if isinstance(row, str):
        return re.search(where, row) is not None
    return all(any(re.search(pattern, str(value)) for value in values_at(row, path))
               for path, pattern in where.items())


def failures_of(report, expectations):
    for expected in expectations:
        section, where = expected["rows"], expected.get("where", {})
        found = sum(1 for row in rows_of(report, section) if matches(row, where))
        comparison, number = expected["count"].split()
        if not COMPARISONS[comparison](found, int(number)):
            yield f"{section} {json.dumps(where)}: {found} rows, expected {expected['count']}: {expected['why']}"


def check(cases, arguments, root):
    failed = 0
    for case in cases:
        for scan in case["runs"]:
            started = time.monotonic()
            with tempfile.TemporaryDirectory() as directory:
                try:
                    report = analyze(arguments.dosai, case, scan, root, pathlib.Path(directory) / "report.json")
                    failures = list(failures_of(report, scan["expect"]))
                except CaseError as error:
                    failures = [str(error)]
            seconds = time.monotonic() - started
            print(f"{'FAIL' if failures else 'ok  '} {case['id']} {scan['command']} {scan.get('path', '')} "
                  f"({seconds:.0f} s)", flush=True)
            for failure in failures:
                print(f"       {failure}")
            failed += bool(failures)
    print(f"{failed} run(s) failed." if failed else "Every report holds what it must.")
    return 1 if failed else 0


# Comparing

def signature(row, keys):
    return " | ".join(",".join(str(value) for value in values_at(row, key)) for key in keys)


def compare_reports(base, head):
    """The rows only one of two reports has, by section."""
    differences = {}
    for section, keys in ROW_KEYS.items():
        before, after = (collections.Counter(signature(row, keys) for row in rows_of(report, section))
                         for report in (base, head))
        gone, new = before - after, after - before
        if gone or new:
            differences[section] = {
                "before": before.total(), "after": after.total(), "gone": gone.total(), "new": new.total(),
                "goneRows": sorted(gone.elements()), "newRows": sorted(new.elements())}
    return differences


def write_comparison(name, differences, summary):
    for section, found in differences.items():
        summary.write(f"\n## {name}: {section}\n\n{found['before']} rows before and {found['after']} after, "
                      f"{found['gone']} gone and {found['new']} new.\n")
        for label in ("gone", "new"):
            rows = found[f"{label}Rows"]
            if rows:
                listed = "\n".join(rows[:LISTED_ROWS])
                more = f"\n... and {len(rows) - LISTED_ROWS} more" if len(rows) > LISTED_ROWS else ""
                summary.write(f"\nRows that are {label}:\n\n```text\n{listed}{more}\n```\n")


def compare(cases, arguments, root):
    out = pathlib.Path(arguments.out)
    out.mkdir(parents=True, exist_ok=True)
    failed = 0
    with (out / "summary.md").open("w", encoding="utf-8") as summary:
        summary.write("# What changed in the reports\n")
        for case in cases:
            for index, scan in enumerate(case["runs"]):
                name = f"{case['id']}-{index}-{scan['command']}"
                reports = {}
                with tempfile.TemporaryDirectory() as directory:
                    for label, dosai in (("base", arguments.base), ("head", arguments.head)):
                        try:
                            output = pathlib.Path(directory) / f"{label}.json"
                            reports[label] = analyze(dosai, case, scan, root, output)
                        except CaseError as error:
                            summary.write(f"\n## {name}\n\nThe {label} build gave no report: {error}\n")
                            failed += label == "head"
                differences = compare_reports(reports["base"], reports["head"]) if len(reports) == 2 else {}
                (out / f"{name}.json").write_text(json.dumps(differences, indent=1), encoding="utf-8")
                write_comparison(name, differences, summary)
                changes = ", ".join(f"{section} -{found['gone']} +{found['new']}"
                                    for section, found in differences.items())
                print(f"{name}: {changes or ('no difference' if len(reports) == 2 else 'not compared')}", flush=True)
    print(f"The rows are in {out}.")
    return 1 if failed else 0


def list_cases(cases, ids_only):
    if ids_only:
        print(json.dumps([case["id"] for case in cases]))
        return 0
    for case in cases:
        print(f"{case['id']} ({case['group']}): {' '.join(case['reports'])}")
    return 0


def fetch_all(cases, root):
    failed = 0
    for case in cases:
        try:
            fetch(case, root)
            print(f"ok   {case['id']}", flush=True)
        except (CaseError, OSError, zipfile.BadZipFile) as error:
            print(f"FAIL {case['id']}: {error}", flush=True)
            failed += 1
    return 1 if failed else 0


def parse_arguments():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="action", required=True)
    for name in ("list", "fetch", "check", "compare"):
        command = commands.add_parser(name)
        command.add_argument("--group", choices=("package", "project"))
        command.add_argument("--case", action="append")
        if name == "list":
            command.add_argument("--ids", action="store_true", help="only the ids, as a JSON array")
        if name == "check":
            command.add_argument("--dosai", required=True, type=pathlib.Path)
        if name == "compare":
            command.add_argument("--base", required=True, type=pathlib.Path)
            command.add_argument("--head", required=True, type=pathlib.Path)
            command.add_argument("--out", required=True)
    return parser.parse_args()


def main():
    arguments = parse_arguments()
    try:
        cases, root = load_cases(arguments), corpus_root()
        if arguments.action == "list":
            return list_cases(cases, arguments.ids)
        if arguments.action == "fetch":
            return fetch_all(cases, root)
        return check(cases, arguments, root) if arguments.action == "check" else compare(cases, arguments, root)
    except CaseError as error:
        print(error, file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
