#!/usr/bin/env python3
"""Verify sharded CI test results cover the complete expected test suite."""
import json
from pathlib import Path
import sys
import xml.etree.ElementTree as ET

MANIFEST = Path(__file__).with_name("ci-test-shards.json")
EXPECTED_TOTAL = 1326
NAMESPACES = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}


class VerificationError(Exception):
    pass


def require(condition, message):
    if not condition:
        raise VerificationError(message)


def read_trx(path):
    try:
        root = ET.parse(path).getroot()
    except (ET.ParseError, OSError) as error:
        raise VerificationError("TRX_UNREADABLE") from error
    counters = root.find("t:ResultSummary/t:Counters", NAMESPACES)
    require(counters is not None, "TRX_COUNTERS_MISSING")
    definitions = {}
    for unit in root.findall("t:TestDefinitions/t:UnitTest", NAMESPACES):
        method = unit.find("t:TestMethod", NAMESPACES)
        if method is not None:
            definitions[unit.attrib.get("id")] = (
                method.attrib.get("className"), method.attrib.get("name"))
    results = root.findall("t:Results/t:UnitTestResult", NAMESPACES)
    return counters.attrib, definitions, results


def verify(directory, manifest, expected_total=EXPECTED_TOTAL):
    shards = manifest["shards"]
    require(manifest["total"] == expected_total, "MANIFEST_TOTAL_MISMATCH")
    require(sum(entry["expected"] for entry in shards.values()) == expected_total,
            "MANIFEST_EXPECTED_MISMATCH")
    artifact_dirs = {path.name for path in directory.iterdir()
                     if path.is_dir() and path.name.startswith("unit-test-results-")}
    wanted_dirs = {f"unit-test-results-{name}" for name in shards}
    require(artifact_dirs == wanted_dirs,
            f"SHARD_ARTIFACTS_MISMATCH: missing={sorted(wanted_dirs - artifact_dirs)} "
            f"unexpected={sorted(artifact_dirs - wanted_dirs)}")
    executed_total = 0
    passed_total = 0
    for name, entry in shards.items():
        classes = set(entry["classes"])
        methods = set(entry.get("methods", []))
        trx_files = sorted((directory / f"unit-test-results-{name}").glob("*.trx"))
        require(len(trx_files) == 1, f"SHARD_TRX_COUNT_MISMATCH: {name}={len(trx_files)}")
        counters, definitions, results = read_trx(trx_files[0])
        values = {}
        for key in ("total", "executed", "passed", "failed", "error", "timeout", "aborted", "notExecuted"):
            raw = counters.get(key, "")
            require(raw.isdigit(), f"TRX_COUNTER_INVALID: {name}.{key}")
            values[key] = int(raw)
        require(len(results) == values["executed"], f"TRX_RESULT_COUNT_MISMATCH: {name}")
        require(all(result.attrib.get("outcome") == "Passed" for result in results),
                f"SHARD_NON_PASSING_RESULT: {name}")
        def selected(result):
            definition = definitions.get(result.attrib.get("testId"))
            if definition is None:
                return False
            class_name, method_name = definition
            return class_name in classes or f"{class_name}.{method_name}" in methods

        require(all(selected(result) for result in results),
                f"SHARD_TEST_OUTSIDE_CLASSES: {name}")
        require(values["total"] == entry["expected"] and values["executed"] == entry["expected"] and
                values["passed"] == entry["expected"] and values["failed"] == 0 and
                values["error"] == 0 and values["timeout"] == 0 and values["aborted"] == 0 and
                values["notExecuted"] == 0,
                f"SHARD_COUNT_MISMATCH: {name} expected={entry['expected']} total={values['total']} "
                f"executed={values['executed']} passed={values['passed']} failed={values['failed']} "
                f"notExecuted={values['notExecuted']}")
        print(f"Shard {name}: {values['passed']} tests passed (expected {entry['expected']}).", flush=True)
        executed_total += values["executed"]
        passed_total += values["passed"]
    require(executed_total == expected_total and passed_total == expected_total,
            f"TOTAL_TEST_COUNT_MISMATCH: expected={expected_total} executed={executed_total} passed={passed_total}")
    print(f"CI test coverage verified: {passed_total} tests passed across {len(shards)} shards.", flush=True)


def main(argv):
    directory = Path(argv[1]) if len(argv) > 1 else Path("test-results")
    manifest_path = Path(argv[2]) if len(argv) > 2 else MANIFEST
    try:
        manifest = json.loads(manifest_path.read_text())
        verify(directory, manifest)
        return 0
    except VerificationError as error:
        print(str(error), file=sys.stderr)
        return 1
    except (OSError, ValueError, KeyError, TypeError):
        print("CI_TEST_RESULTS_INPUT_INVALID", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main(sys.argv))
