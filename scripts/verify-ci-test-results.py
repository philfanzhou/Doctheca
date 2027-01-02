#!/usr/bin/env python3
"""Verify sharded CI test reports against the build-time discovered inventory and provenance."""
import argparse
from collections import Counter
import hashlib
import json
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET

MANIFEST = Path(__file__).with_name("ci-test-shards.json")
TEST_NAMESPACE = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"
NAMESPACES = {"t": TEST_NAMESPACE}
PROVENANCE_NAME = "shard-provenance.json"
INVENTORY_KIND = "doctheca-test-inventory"
PROVENANCE_KIND = "doctheca-shard-provenance"
EVIDENCE_KIND = "doctheca-dedicated-evidence"
SCHEMA = 1
SHA_PATTERN = re.compile(r"^[0-9a-f]{40}$")
DIGEST_PATTERN = re.compile(r"^[0-9a-f]{64}$")
RUN_PATTERN = re.compile(r"^[0-9]+$")
SHARD_PATTERN = re.compile(r"^[a-z0-9-]+$")
CLASS_PATTERN = re.compile(r"^Doctheca\.Tests(?:\.[A-Za-z0-9_]+)+$")
METHOD_PATTERN = re.compile(r"^[A-Za-z0-9_]+$")
EVIDENCE_NAME_PATTERN = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_.-]*\.json$")
WHITESPACE = re.compile(r"\s+")
COUNTERS = ("total", "executed", "passed", "failed", "notExecuted")
KNOWN_ZERO_COUNTERS = {
    "error", "timeout", "aborted", "inconclusive", "passedButRunAborted", "notRunnable",
    "disconnected", "warning", "completed", "inProgress", "pending",
}


class VerificationError(Exception):
    pass


def require(condition, message):
    if not condition:
        raise VerificationError(message)


def normalize(name):
    return WHITESPACE.sub(" ", name).strip()


def sha256_file(path):
    digest = hashlib.sha256()
    with Path(path).open("rb") as handle:
        for chunk in iter(lambda: handle.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def load_json(path, error):
    try:
        return json.loads(Path(path).read_text(encoding="utf-8"))
    except (OSError, ValueError):
        raise VerificationError(error)


def is_method_name(value):
    if not isinstance(value, str):
        return False
    class_name, separator, method_name = value.rpartition(".")
    return bool(separator and CLASS_PATTERN.fullmatch(class_name)
                and METHOD_PATTERN.fullmatch(method_name))


def validate_manifest(manifest):
    require(isinstance(manifest, dict), "MANIFEST_INVALID")
    require(set(manifest) <= {"shards", "allowedSkips"} and "shards" in manifest,
            "MANIFEST_INVALID")
    raw_shards = manifest["shards"]
    require(isinstance(raw_shards, dict) and raw_shards, "MANIFEST_INVALID")
    shards = {}
    whole_classes = set()
    split_methods = set()
    for name, entry in raw_shards.items():
        require(isinstance(name, str) and SHARD_PATTERN.fullmatch(name), "MANIFEST_INVALID")
        require(isinstance(entry, dict) and set(entry) <= {"classes", "methods"},
                "MANIFEST_INVALID")
        classes = entry.get("classes", [])
        methods = entry.get("methods", [])
        require(isinstance(classes, list) and isinstance(methods, list), "MANIFEST_INVALID")
        require(len(set(classes)) == len(classes) and len(set(methods)) == len(methods),
                "MANIFEST_INVALID")
        require(classes or methods, "MANIFEST_INVALID")
        for class_name in classes:
            require(isinstance(class_name, str) and CLASS_PATTERN.fullmatch(class_name),
                    "MANIFEST_INVALID")
            require(class_name not in whole_classes, f"MANIFEST_DUPLICATE_CLASS: {class_name}")
            whole_classes.add(class_name)
        for method in methods:
            require(is_method_name(method), "MANIFEST_INVALID")
            require(method.rpartition(".")[0] not in classes, "MANIFEST_INVALID")
            require(method not in split_methods, f"MANIFEST_DUPLICATE_METHOD: {method}")
            split_methods.add(method)
        shards[name] = {"classes": list(classes), "methods": list(methods)}
    require(not (whole_classes & {method.rpartition(".")[0] for method in split_methods}),
            "MANIFEST_CLASS_OVERLAP")
    allowed_skips = manifest.get("allowedSkips", {})
    require(isinstance(allowed_skips, dict), "MANIFEST_INVALID")
    for method, filename in allowed_skips.items():
        require(is_method_name(method), "MANIFEST_INVALID")
        require(isinstance(filename, str) and EVIDENCE_NAME_PATTERN.fullmatch(filename),
                "MANIFEST_INVALID")
    return shards, dict(allowed_skips)


def validate_inventory(inventory, expected_commit, expected_run_id, expected_run_attempt):
    require(isinstance(inventory, dict), "INVENTORY_INVALID")
    require(set(inventory) == {"schema", "kind", "commitSha", "runId", "runAttempt",
                               "assemblySha256", "methods"}, "INVENTORY_INVALID")
    require(inventory["schema"] == SCHEMA and inventory["kind"] == INVENTORY_KIND,
            "INVENTORY_INVALID")
    commit = inventory["commitSha"]
    run_id = inventory["runId"]
    run_attempt = inventory["runAttempt"]
    assembly = inventory["assemblySha256"]
    require(isinstance(commit, str) and SHA_PATTERN.fullmatch(commit), "INVENTORY_INVALID")
    require(isinstance(run_id, str) and RUN_PATTERN.fullmatch(run_id), "INVENTORY_INVALID")
    require(isinstance(run_attempt, str) and RUN_PATTERN.fullmatch(run_attempt),
            "INVENTORY_INVALID")
    require(isinstance(assembly, str) and DIGEST_PATTERN.fullmatch(assembly),
            "INVENTORY_INVALID")
    require(isinstance(expected_commit, str) and SHA_PATTERN.fullmatch(expected_commit),
            "EXPECTED_COMMIT_INVALID")
    require(commit == expected_commit, "INVENTORY_COMMIT_MISMATCH")
    if expected_run_id is not None:
        require(isinstance(expected_run_id, str) and RUN_PATTERN.fullmatch(expected_run_id),
                "EXPECTED_RUN_ID_INVALID")
        require(run_id == expected_run_id, "INVENTORY_RUN_MISMATCH")
    if expected_run_attempt is not None:
        require(isinstance(expected_run_attempt, str)
                and RUN_PATTERN.fullmatch(expected_run_attempt), "EXPECTED_RUN_ATTEMPT_INVALID")
        require(run_attempt == expected_run_attempt, "INVENTORY_RUN_ATTEMPT_MISMATCH")
    raw_methods = inventory["methods"]
    require(isinstance(raw_methods, dict) and raw_methods, "INVENTORY_INVALID")
    methods = {}
    for qualified, names in raw_methods.items():
        require(is_method_name(qualified), "INVENTORY_INVALID")
        require(isinstance(names, list) and names, "INVENTORY_INVALID")
        cleaned = []
        for name in names:
            require(isinstance(name, str) and name and name == normalize(name),
                    "INVENTORY_INVALID")
            require(name == qualified or name.startswith(qualified + "("),
                    "INVENTORY_INVALID")
            cleaned.append(name)
        bare = [name for name in cleaned if name == qualified]
        expanded = [name for name in cleaned if name != qualified]
        require(not (bare and (expanded or len(bare) != 1)), "INVENTORY_INVALID")
        methods[qualified] = sorted(cleaned)
    return methods


def build_ownership(shards, methods, allowed_skips):
    known_classes = {qualified.rpartition(".")[0] for qualified in methods}
    owner = {}
    for shard, entry in shards.items():
        for class_name in entry["classes"]:
            require(class_name in known_classes, f"MANIFEST_STALE_CLASS: {class_name}")
            for qualified in methods:
                if qualified.rpartition(".")[0] == class_name:
                    require(qualified not in owner, "MANIFEST_DUPLICATE_METHOD")
                    owner[qualified] = shard
        for qualified in entry["methods"]:
            require(qualified in methods, f"MANIFEST_STALE_METHOD: {qualified}")
            require(qualified not in owner, "MANIFEST_DUPLICATE_METHOD")
            owner[qualified] = shard
    missing = sorted(set(methods) - set(owner))
    require(not missing, f"MANIFEST_MISSING_METHODS: {len(missing)} "
                         f"first={missing[0] if missing else ''}")
    for shard in shards:
        require(any(value == shard for value in owner.values()), f"EMPTY_SHARD: {shard}")
    for qualified in allowed_skips:
        require(qualified in methods and qualified in owner,
                f"MANIFEST_STALE_SKIP: {qualified}")
    return owner


def read_trx(path):
    try:
        root = ET.parse(path).getroot()
    except (ET.ParseError, OSError):
        raise VerificationError("TRX_UNREADABLE")
    require(root.tag == f"{{{TEST_NAMESPACE}}}TestRun", "TRX_SCHEMA_INVALID")
    definitions = {}
    for unit in root.findall("t:TestDefinitions/t:UnitTest", NAMESPACES):
        test_id = unit.attrib.get("id")
        require(isinstance(test_id, str) and test_id and test_id not in definitions,
                "TRX_DEFINITION_INVALID")
        method_elements = unit.findall("t:TestMethod", NAMESPACES)
        require(len(method_elements) == 1, "TRX_DEFINITION_INVALID")
        class_name = method_elements[0].attrib.get("className")
        method_name = method_elements[0].attrib.get("name")
        require(isinstance(class_name, str) and CLASS_PATTERN.fullmatch(class_name)
                and isinstance(method_name, str) and METHOD_PATTERN.fullmatch(method_name),
                "TRX_DEFINITION_INVALID")
        definitions[test_id] = f"{class_name}.{method_name}"
    result_elements = root.findall("t:Results/t:UnitTestResult", NAMESPACES)
    require(result_elements, "TRX_NO_TESTS")
    rows = []
    referenced = set()
    for result in result_elements:
        test_id = result.attrib.get("testId")
        require(test_id in definitions, "TRX_RESULT_UNKNOWN_DEFINITION")
        test_name = result.attrib.get("testName")
        require(isinstance(test_name, str) and test_name.strip(), "TRX_RESULT_NAME_MISSING")
        normalized = normalize(test_name)
        qualified = definitions[test_id]
        require(normalized == qualified or normalized.startswith(qualified + "("),
                "TRX_RESULT_NAME_INVALID")
        outcome = result.attrib.get("outcome")
        require(outcome in ("Passed", "NotExecuted", "Skipped"), "NON_PASSING_RESULT")
        rows.append((qualified, normalized, outcome))
        referenced.add(test_id)
    require(referenced == set(definitions), "TRX_UNEXECUTED_DEFINITION")
    summaries = root.findall("t:ResultSummary", NAMESPACES)
    require(len(summaries) == 1, "TRX_SUMMARY_INVALID")
    require(summaries[0].attrib.get("outcome") in ("Completed", "Passed"),
            "TRX_RUN_NOT_COMPLETED")
    counter_elements = summaries[0].findall("t:Counters", NAMESPACES)
    require(len(counter_elements) == 1, "TRX_COUNTERS_MISSING")
    values = {}
    for key, raw in counter_elements[0].attrib.items():
        require(isinstance(raw, str) and raw.isdigit(), "TRX_COUNTER_INVALID")
        values[key] = int(raw)
    for key in COUNTERS:
        require(key in values, f"TRX_COUNTER_MISSING: {key}")
    for key, value in values.items():
        if key not in COUNTERS:
            label = key if key in KNOWN_ZERO_COUNTERS else "other"
            require(value == 0, f"TRX_COUNTER_NONZERO: {label}")
    passed = sum(1 for _, _, outcome in rows if outcome == "Passed")
    skipped = len(rows) - passed
    require(values["failed"] == 0, "TRX_FAILED_COUNT")
    require(values["total"] == len(rows) and values["passed"] == passed
            and values["notExecuted"] == skipped and values["executed"] == passed,
            "TRX_COUNTER_MISMATCH")
    return rows, passed, skipped


def validate_provenance(folder, shard, trx_path, inventory):
    path = folder / PROVENANCE_NAME
    require(path.is_file(), f"PROVENANCE_MISSING: {shard}")
    data = load_json(path, f"PROVENANCE_INVALID: {shard}")
    require(isinstance(data, dict) and set(data) == {
        "schema", "kind", "shard", "commitSha", "runId", "runAttempt",
        "assemblySha256", "trx"}, f"PROVENANCE_INVALID: {shard}")
    require(data["schema"] == SCHEMA and data["kind"] == PROVENANCE_KIND,
            f"PROVENANCE_INVALID: {shard}")
    require(data["shard"] == shard, f"PROVENANCE_SHARD_MISMATCH: {shard}")
    require(isinstance(data["commitSha"], str) and SHA_PATTERN.fullmatch(data["commitSha"])
            and isinstance(data["runId"], str) and RUN_PATTERN.fullmatch(data["runId"])
            and isinstance(data["runAttempt"], str)
            and RUN_PATTERN.fullmatch(data["runAttempt"])
            and isinstance(data["assemblySha256"], str)
            and DIGEST_PATTERN.fullmatch(data["assemblySha256"]),
            f"PROVENANCE_INVALID: {shard}")
    require(data["commitSha"] == inventory["commitSha"],
            f"PROVENANCE_COMMIT_MISMATCH: {shard}")
    require(data["runId"] == inventory["runId"], f"PROVENANCE_RUN_MISMATCH: {shard}")
    require(data["runAttempt"] == inventory["runAttempt"],
            f"PROVENANCE_RUN_ATTEMPT_MISMATCH: {shard}")
    require(data["assemblySha256"] == inventory["assemblySha256"],
            f"PROVENANCE_ASSEMBLY_MISMATCH: {shard}")
    trx = data["trx"]
    require(isinstance(trx, dict) and set(trx) == {"name", "sha256"}
            and isinstance(trx["name"], str) and isinstance(trx["sha256"], str)
            and DIGEST_PATTERN.fullmatch(trx["sha256"]),
            f"PROVENANCE_INVALID: {shard}")
    require(trx["name"] == trx_path.name, f"PROVENANCE_TRX_NAME_MISMATCH: {shard}")
    require(sha256_file(trx_path) == trx["sha256"],
            f"PROVENANCE_TRX_HASH_MISMATCH: {shard}")


def validate_evidence(directory, filename, inventory, methods):
    path = directory / filename
    require(path.is_file(), f"DEDICATED_EVIDENCE_MISSING: {filename}")
    data = load_json(path, f"DEDICATED_EVIDENCE_INVALID: {filename}")
    require(isinstance(data, dict) and set(data) == {
        "schema", "kind", "commitSha", "runId", "runAttempt", "passed"},
        f"DEDICATED_EVIDENCE_INVALID: {filename}")
    require(data["schema"] == SCHEMA and data["kind"] == EVIDENCE_KIND,
            f"DEDICATED_EVIDENCE_INVALID: {filename}")
    require(isinstance(data["commitSha"], str) and SHA_PATTERN.fullmatch(data["commitSha"])
            and isinstance(data["runId"], str) and RUN_PATTERN.fullmatch(data["runId"])
            and isinstance(data["runAttempt"], str)
            and RUN_PATTERN.fullmatch(data["runAttempt"]),
            f"DEDICATED_EVIDENCE_INVALID: {filename}")
    require(data["commitSha"] == inventory["commitSha"]
            and data["runId"] == inventory["runId"]
            and data["runAttempt"] == inventory["runAttempt"],
            f"DEDICATED_EVIDENCE_PROVENANCE_MISMATCH: {filename}")
    passed = data["passed"]
    require(isinstance(passed, list) and len(set(passed)) == len(passed)
            and all(is_method_name(method) and method in methods for method in passed),
            f"DEDICATED_EVIDENCE_INVALID: {filename}")
    return set(passed)


def verify(directory, manifest, inventory, expected_commit,
           expected_run_id=None, expected_run_attempt=None):
    shards, allowed_skips = validate_manifest(manifest)
    methods = validate_inventory(inventory, expected_commit,
                                 expected_run_id, expected_run_attempt)
    owner = build_ownership(shards, methods, allowed_skips)
    directory = Path(directory)
    require(directory.is_dir(), "RESULTS_DIRECTORY_MISSING")
    entries = {path.name for path in directory.iterdir()
               if path.name.startswith("unit-test-results-")}
    actual_dirs = {name for name in entries if (directory / name).is_dir()}
    wanted = {f"unit-test-results-{name}" for name in shards}
    require(actual_dirs == wanted and entries == actual_dirs,
            f"SHARD_ARTIFACTS_MISMATCH: missing={sorted(wanted - actual_dirs)} "
            f"unexpected={sorted(entries - wanted)}")
    executed = {}
    skipped_rows = []
    totals = {"results": 0, "passed": 0, "skipped": 0}
    for shard in sorted(shards):
        folder = directory / f"unit-test-results-{shard}"
        trx_files = sorted(folder.glob("*.trx"))
        require(len(trx_files) == 1, f"SHARD_TRX_COUNT_MISMATCH: {shard}")
        trx_path = trx_files[0]
        validate_provenance(folder, shard, trx_path, inventory)
        rows, passed, skipped = read_trx(trx_path)
        shard_methods = set()
        for qualified, name, outcome in rows:
            require(qualified in methods, f"UNDISCOVERED_TEST_METHOD: {qualified}")
            require(owner.get(qualified) == shard, f"RESULT_OUTSIDE_SHARD: {qualified}")
            executed.setdefault(qualified, []).append(name)
            shard_methods.add(qualified)
            if outcome != "Passed":
                skipped_rows.append((shard, qualified))
        print(f"Shard {shard}: results={len(rows)} passed={passed} "
              f"skipped={skipped} methods={len(shard_methods)}.", flush=True)
        totals["results"] += len(rows)
        totals["passed"] += passed
        totals["skipped"] += skipped
    method_only_cases = 0
    for qualified in sorted(methods):
        expected = methods[qualified]
        actual = executed.get(qualified, [])
        require(actual, f"MISSING_TEST_METHOD: {qualified}")
        expanded = any(name != qualified for name in expected)
        if expanded:
            expected_counts = Counter(expected)
            actual_counts = Counter(actual)
            require(actual_counts == expected_counts,
                    f"TEST_CASE_MISMATCH: {qualified} "
                    f"missing={sum((expected_counts - actual_counts).values())} "
                    f"unexpected={sum((actual_counts - expected_counts).values())}")
        elif actual == [qualified]:
            continue
        elif all(name.startswith(qualified + "(") for name in actual):
            require(len(set(actual)) == len(actual), f"DUPLICATE_TEST_CASE: {qualified}")
            method_only_cases += len(actual) - 1
        else:
            raise VerificationError(
                f"TEST_CASE_MISMATCH: {qualified} missing=1 unexpected={len(actual)}")
    if skipped_rows:
        evidence_cache = {}
        for _, qualified in skipped_rows:
            filename = allowed_skips.get(qualified)
            require(filename is not None, f"UNEXPECTED_SKIPPED_RESULT: {qualified}")
            if filename not in evidence_cache:
                evidence_cache[filename] = validate_evidence(directory, filename,
                                                             inventory, methods)
            require(qualified in evidence_cache[filename],
                    f"ALLOWED_SKIP_WITHOUT_DEDICATED_EVIDENCE: {qualified}")
    declared_cases = sum(len(names) for names in methods.values())
    print(f"CI test coverage verified: methods={len(methods)} "
          f"discoveredCases={declared_cases} executed={totals['results']} "
          f"passed={totals['passed']} skipped={totals['skipped']} "
          f"methodOnlyTheoryCases={method_only_cases} shards={len(shards)}.", flush=True)
    return {"methods": len(methods), "discoveredCases": declared_cases,
            "executed": totals["results"], "passed": totals["passed"],
            "skipped": totals["skipped"], "methodOnlyTheoryCases": method_only_cases}


def main(argv):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", nargs="?", default="test-results")
    parser.add_argument("--manifest", default=str(MANIFEST))
    parser.add_argument("--inventory", required=True)
    parser.add_argument("--expected-commit", required=True)
    parser.add_argument("--expected-run-id")
    parser.add_argument("--expected-run-attempt")
    args = parser.parse_args(argv)
    try:
        manifest = load_json(args.manifest, "MANIFEST_INVALID")
        inventory = load_json(args.inventory, "INVENTORY_INVALID")
        verify(args.directory, manifest, inventory, args.expected_commit,
               args.expected_run_id, args.expected_run_attempt)
        return 0
    except VerificationError as error:
        print(str(error), file=sys.stderr)
        return 1
    except (OSError, ValueError, KeyError, TypeError):
        print("CI_TEST_RESULTS_INPUT_INVALID", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
