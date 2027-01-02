#!/usr/bin/env python3
"""Build the independent CI test inventory and bind each shard report to its source build."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys

ROOT = Path(__file__).resolve().parent.parent
SOLUTION = "src/Doctheca.sln"
CONFIGURATION = "Release"
ASSEMBLY = "src/Tests/Doctheca.Tests/bin/Release/net10.0/Doctheca.Tests.dll"
NAMESPACE = "Doctheca.Tests"
INVENTORY_KIND = "doctheca-test-inventory"
PROVENANCE_KIND = "doctheca-shard-provenance"
PROVENANCE_NAME = "shard-provenance.json"
SCHEMA = 1
SHA_PATTERN = re.compile(r"^[0-9a-f]{40}$")
DIGEST_PATTERN = re.compile(r"^[0-9a-f]{64}$")
RUN_PATTERN = re.compile(r"^[0-9]+$")
SHARD_PATTERN = re.compile(r"^[a-z0-9-]+$")
CLASS_PATTERN = re.compile(r"^Doctheca\.Tests(?:\.[A-Za-z0-9_]+)+$")
METHOD_PATTERN = re.compile(r"^[A-Za-z0-9_]+$")
WHITESPACE = re.compile(r"\s+")


class ArtifactError(Exception):
    pass


def require(condition, message):
    if not condition:
        raise ArtifactError(message)


def normalize(name):
    return WHITESPACE.sub(" ", name).strip()


def sha256_file(path):
    digest = hashlib.sha256()
    with Path(path).open("rb") as handle:
        for chunk in iter(lambda: handle.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def parse_discovery_output(text):
    """Parse dotnet test --list-tests output into method -> sorted display names.

    A display name can contain an embedded newline (xUnit data rows), which
    dotnet emits as a continuation line without indentation. Headers before the
    first indented test line and blank lines are ignored.
    """
    entries = []
    for raw in text.replace("\r\n", "\n").replace("\r", "\n").split("\n"):
        stripped = raw.strip()
        if raw.startswith("    ") and stripped.startswith(NAMESPACE + "."):
            entries.append(stripped)
        elif entries and stripped:
            entries[-1] = entries[-1] + " " + stripped
    require(entries, "INVENTORY_DISCOVERY_EMPTY")
    methods = {}
    for entry in entries:
        name = normalize(entry)
        base = name.split("(", 1)[0]
        class_name, separator, method_name = base.rpartition(".")
        require(separator and CLASS_PATTERN.fullmatch(class_name)
                and METHOD_PATTERN.fullmatch(method_name), "INVENTORY_DISCOVERY_INVALID_NAME")
        require(name == base or name.startswith(base + "("), "INVENTORY_DISCOVERY_INVALID_NAME")
        methods.setdefault(f"{class_name}.{method_name}", []).append(name)
    for qualified, names in methods.items():
        bare = [name for name in names if name == qualified]
        expanded = [name for name in names if name != qualified]
        require(not (bare and (expanded or len(bare) != 1)),
                "INVENTORY_DISCOVERY_AMBIGUOUS_METHOD")
        methods[qualified] = sorted(names)
    return dict(sorted(methods.items()))


def discover_methods():
    result = subprocess.run(
        ["dotnet", "test", SOLUTION, "--configuration", CONFIGURATION, "--no-build", "--list-tests"],
        cwd=ROOT, capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=180)
    require(result.returncode == 0, "INVENTORY_DISCOVERY_FAILED")
    return parse_discovery_output(result.stdout)


def git_output(args):
    result = subprocess.run(["git", "-C", str(ROOT), *args],
                            capture_output=True, text=True, encoding="utf-8", errors="replace",
                            timeout=30)
    require(result.returncode == 0, "PROVENANCE_GIT_UNAVAILABLE")
    return result.stdout.strip()


def source_identity(commit=None, run_id=None, run_attempt=None):
    commit_sha = commit or os.environ.get("GITHUB_SHA", "")
    run = run_id or os.environ.get("GITHUB_RUN_ID", "")
    attempt = run_attempt or os.environ.get("GITHUB_RUN_ATTEMPT", "")
    require(SHA_PATTERN.fullmatch(commit_sha), "PROVENANCE_COMMIT_INVALID")
    require(RUN_PATTERN.fullmatch(run), "PROVENANCE_RUN_ID_INVALID")
    require(RUN_PATTERN.fullmatch(attempt), "PROVENANCE_RUN_ATTEMPT_INVALID")
    require(git_output(["rev-parse", "HEAD"]) == commit_sha, "PROVENANCE_COMMIT_MISMATCH")
    require(git_output(["status", "--porcelain", "--untracked-files=no"]) == "",
            "PROVENANCE_SOURCE_DIRTY")
    assembly = ROOT / ASSEMBLY
    require(assembly.is_file(), "PROVENANCE_ASSEMBLY_MISSING")
    return {"commitSha": commit_sha, "runId": run, "runAttempt": attempt,
            "assemblySha256": sha256_file(assembly)}


def write_inventory(output, methods=None, identity=None):
    methods = methods if methods is not None else discover_methods()
    identity = identity if identity is not None else source_identity()
    require(bool(methods), "INVENTORY_EMPTY")
    data = {
        "schema": SCHEMA,
        "kind": INVENTORY_KIND,
        **identity,
        "methods": {name: sorted(names) for name, names in sorted(methods.items())},
    }
    Path(output).write_text(json.dumps(data, indent=2, ensure_ascii=False) + "\n",
                            encoding="utf-8")
    return data


def record_shard(shard, results_directory, identity=None):
    require(SHARD_PATTERN.fullmatch(shard), "PROVENANCE_SHARD_INVALID")
    directory = Path(results_directory)
    require(directory.is_dir(), "PROVENANCE_RESULTS_MISSING")
    trx_files = sorted(directory.glob("*.trx"))
    require(len(trx_files) == 1, "PROVENANCE_TRX_COUNT_MISMATCH")
    trx = trx_files[0]
    require(trx.name == f"doctheca-ut-{shard}.trx", "PROVENANCE_TRX_NAME_MISMATCH")
    identity = identity if identity is not None else source_identity()
    data = {
        "schema": SCHEMA,
        "kind": PROVENANCE_KIND,
        "shard": shard,
        **identity,
        "trx": {"name": trx.name, "sha256": sha256_file(trx)},
    }
    (directory / PROVENANCE_NAME).write_text(
        json.dumps(data, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    return data


def main(argv):
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    inventory = commands.add_parser("inventory", help="write the discovered test inventory")
    inventory.add_argument("--output", default="ci-test-inventory.json")
    inventory.add_argument("--commit")
    inventory.add_argument("--run-id")
    inventory.add_argument("--run-attempt")
    record = commands.add_parser("record-shard", help="bind one shard TRX to its source build")
    record.add_argument("--shard", required=True)
    record.add_argument("--results-dir", default="reports")
    record.add_argument("--commit")
    record.add_argument("--run-id")
    record.add_argument("--run-attempt")
    args = parser.parse_args(argv)
    try:
        identity = source_identity(args.commit, args.run_id, args.run_attempt)
        if args.command == "inventory":
            write_inventory(args.output, identity=identity)
            print(f"CI test inventory written: {args.output}", flush=True)
        else:
            record_shard(args.shard, args.results_dir, identity=identity)
            print(f"Shard provenance written: {args.results_dir}/{PROVENANCE_NAME}", flush=True)
        return 0
    except ArtifactError as error:
        print(str(error), file=sys.stderr)
        return 1
    except (OSError, ValueError, subprocess.SubprocessError):
        print("CI_TEST_ARTIFACT_INPUT_INVALID", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
