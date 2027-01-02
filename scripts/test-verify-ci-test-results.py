#!/usr/bin/env python3
"""Counterexample acceptance tests for the CI test-result verifier and discovery inventory."""
import copy
import hashlib
import importlib.util
import io
import json
from contextlib import redirect_stdout
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET

SCRIPTS = Path(__file__).resolve().parent


def load_script(name):
    spec = importlib.util.spec_from_file_location(name.replace("-", "_").replace(".py", ""),
                                                  SCRIPTS / name)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


verify = load_script("verify-ci-test-results.py")
artifacts = load_script("ci-test-artifacts.py")

XML_NS = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"
COMMIT = "0123456789abcdef0123456789abcdef01234567"
OLD_COMMIT = "fedcba9876543210fedcba9876543210fedcba98"
RUN_ID = "53276610001"
OLD_RUN_ID = "53276600000"
RUN_ATTEMPT = "1"
OLD_RUN_ATTEMPT = "2"
ASSEMBLY = "b" * 64
OTHER_ASSEMBLY = "c" * 64

ALPHA_A = "Doctheca.Tests.Alpha.ExpectedA"
ALPHA_B = "Doctheca.Tests.Alpha.ExpectedB"
BETA_THEORY = "Doctheca.Tests.Beta.Theory"
BETA_METHOD_ONLY = "Doctheca.Tests.Beta.MethodOnly"

DEFAULT_METHODS = {
    ALPHA_A: [ALPHA_A],
    ALPHA_B: [ALPHA_B],
    BETA_THEORY: [f"{BETA_THEORY}(a: 1)", f"{BETA_THEORY}(a: 2)"],
    BETA_METHOD_ONLY: [BETA_METHOD_ONLY],
}

DEFAULT_MANIFEST = {
    "shards": {
        "one": {"classes": ["Doctheca.Tests.Alpha"]},
        "two": {"methods": [BETA_THEORY, BETA_METHOD_ONLY]},
    }
}

DEFAULT_ROWS = {
    "one": [
        ("id-a", ALPHA_A, ALPHA_A, "Passed"),
        ("id-b", ALPHA_B, ALPHA_B, "Passed"),
    ],
    "two": [
        ("id-t1", BETA_THEORY, f"{BETA_THEORY}(a: 1)", "Passed"),
        ("id-t2", BETA_THEORY, f"{BETA_THEORY}(a: 2)", "Passed"),
        ("id-m", BETA_METHOD_ONLY, f"{BETA_METHOD_ONLY}(x: 1)", "Passed"),
        ("id-m", BETA_METHOD_ONLY, f"{BETA_METHOD_ONLY}(x: 2)", "Passed"),
    ],
}


def build_trx(rows, counters_override=None, summary_outcome="Completed", omit_counters=False):
    ET.register_namespace("", XML_NS)
    root = ET.Element(f"{{{XML_NS}}}TestRun")
    definitions = {}
    for test_id, qualified, test_name, outcome in rows:
        if test_id in definitions:
            assert definitions[test_id] == qualified, (test_id, definitions[test_id], qualified)
        definitions[test_id] = qualified
    definitions_el = ET.SubElement(root, f"{{{XML_NS}}}TestDefinitions")
    for test_id, qualified in definitions.items():
        class_name, _, method_name = qualified.rpartition(".")
        unit = ET.SubElement(definitions_el, f"{{{XML_NS}}}UnitTest",
                             {"name": qualified, "id": test_id})
        ET.SubElement(unit, f"{{{XML_NS}}}TestMethod",
                      {"className": class_name, "name": method_name})
    results_el = ET.SubElement(root, f"{{{XML_NS}}}Results")
    for test_id, qualified, test_name, outcome in rows:
        ET.SubElement(results_el, f"{{{XML_NS}}}UnitTestResult",
                      {"testId": test_id, "testName": test_name, "outcome": outcome})
    passed = sum(1 for row in rows if row[3] == "Passed")
    failed = sum(1 for row in rows if row[3] == "Failed")
    skipped = sum(1 for row in rows if row[3] in ("NotExecuted", "Skipped"))
    counters = {
        "total": len(rows),
        "executed": len(rows) - skipped,
        "passed": passed,
        "failed": failed,
        "notExecuted": skipped,
        "error": 0,
        "timeout": 0,
        "aborted": 0,
    }
    if counters_override:
        counters.update(counters_override)
    summary = ET.SubElement(root, f"{{{XML_NS}}}ResultSummary", {"outcome": summary_outcome})
    if not omit_counters:
        ET.SubElement(summary, f"{{{XML_NS}}}Counters",
                      {key: str(value) for key, value in counters.items()})
    return ET.tostring(root, encoding="utf-8", xml_declaration=True)


def make_inventory(methods=None, commit=COMMIT, run_id=RUN_ID, run_attempt=RUN_ATTEMPT,
                   assembly=ASSEMBLY):
    return {
        "schema": 1,
        "kind": "doctheca-test-inventory",
        "commitSha": commit,
        "runId": run_id,
        "runAttempt": run_attempt,
        "assemblySha256": assembly,
        "methods": copy.deepcopy(DEFAULT_METHODS if methods is None else methods),
    }


class World:
    """Synthetic sharded CI results bound to an inventory and per-shard provenance."""

    def __init__(self, root):
        self.root = Path(root)
        self.manifest = copy.deepcopy(DEFAULT_MANIFEST)
        self.methods = copy.deepcopy(DEFAULT_METHODS)
        self.inventory_overrides = {}
        self.rows = copy.deepcopy(DEFAULT_ROWS)
        self.raw_trx = {}
        self.trx_options = {}
        self.provenance_override = {}
        self.provenance_raw = {}
        self.no_provenance = set()
        self.evidence = {}
        self.write()

    @property
    def inventory(self):
        return make_inventory(self.methods, **self.inventory_overrides)

    def write(self):
        for child in self.root.iterdir():
            if child.is_dir():
                shutil.rmtree(child)
            else:
                child.unlink()
        inventory = self.inventory
        for shard, rows in self.rows.items():
            folder = self.root / f"unit-test-results-{shard}"
            folder.mkdir()
            trx_name = f"doctheca-ut-{shard}.trx"
            trx_path = folder / trx_name
            if shard in self.raw_trx:
                data = self.raw_trx[shard]
                if isinstance(data, str):
                    data = data.encode("utf-8")
                trx_path.write_bytes(data)
            else:
                options = self.trx_options.get(shard, {})
                trx_path.write_bytes(build_trx(rows, **options))
            if shard in self.no_provenance:
                continue
            if shard in self.provenance_raw:
                (folder / "shard-provenance.json").write_text(
                    self.provenance_raw[shard], encoding="utf-8")
                continue
            provenance = {
                "schema": 1,
                "kind": "doctheca-shard-provenance",
                "shard": shard,
                "commitSha": inventory["commitSha"],
                "runId": inventory["runId"],
                "runAttempt": inventory["runAttempt"],
                "assemblySha256": inventory["assemblySha256"],
                "trx": {"name": trx_name,
                        "sha256": hashlib.sha256(trx_path.read_bytes()).hexdigest()},
            }
            provenance.update(self.provenance_override.get(shard, {}))
            (folder / "shard-provenance.json").write_text(
                json.dumps(provenance, indent=2) + "\n", encoding="utf-8")
        for filename, content in self.evidence.items():
            path = self.root / filename
            if isinstance(content, str):
                path.write_text(content, encoding="utf-8")
            else:
                path.write_text(json.dumps(content, indent=2) + "\n", encoding="utf-8")

    def verify(self, expected_commit=COMMIT, expected_run_id=RUN_ID,
               expected_run_attempt=RUN_ATTEMPT):
        with redirect_stdout(io.StringIO()):
            return verify.verify(self.root, self.manifest, self.inventory,
                                 expected_commit, expected_run_id, expected_run_attempt)


class ResultVerificationTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.world = World(self.temporary.name)

    def assert_rejected(self, pattern, **kwargs):
        with self.assertRaises(verify.VerificationError) as context:
            self.world.verify(**kwargs)
        self.assertRegex(str(context.exception), pattern)

    def test_complete_correct_report_passes(self):
        summary = self.world.verify()
        self.assertEqual(summary["methods"], 4)
        self.assertEqual(summary["discoveredCases"], 5)
        self.assertEqual(summary["executed"], 6)
        self.assertEqual(summary["passed"], 6)
        self.assertEqual(summary["skipped"], 0)
        self.assertEqual(summary["methodOnlyTheoryCases"], 1)

    def test_empty_report_rejected(self):
        self.world.rows = {}
        self.world.write()
        self.assert_rejected("SHARD_ARTIFACTS_MISMATCH")

    def test_no_tests_executed_rejected(self):
        self.world.rows["one"] = []
        self.world.write()
        self.assert_rejected("TRX_NO_TESTS")

    def test_missing_single_test_rejected(self):
        self.world.rows["one"] = self.world.rows["one"][:1]
        self.world.write()
        self.assert_rejected("MISSING_TEST_METHOD: Doctheca.Tests.Alpha.ExpectedB")

    def test_missing_parameterized_case_rejected(self):
        self.world.rows["two"] = [row for row in self.world.rows["two"]
                                  if row[2] != f"{BETA_THEORY}(a: 2)"]
        self.world.write()
        self.assert_rejected("TEST_CASE_MISMATCH: Doctheca.Tests.Beta.Theory missing=1 unexpected=0")

    def test_duplicate_replacing_missing_method_rejected(self):
        # Expected A and B; report A twice and omit B with the same total count.
        self.world.rows["one"] = [
            ("id-a", ALPHA_A, ALPHA_A, "Passed"),
            ("id-b", ALPHA_A, ALPHA_A, "Passed"),
        ]
        self.world.write()
        self.assert_rejected("TEST_CASE_MISMATCH: Doctheca.Tests.Alpha.ExpectedA")

    def test_same_total_wrong_object_rejected(self):
        # Expected Theory(a:1) and Theory(a:2); report Theory(a:1) twice.
        self.world.rows["two"] = [
            ("id-t1", BETA_THEORY, f"{BETA_THEORY}(a: 1)", "Passed"),
            ("id-t2", BETA_THEORY, f"{BETA_THEORY}(a: 1)", "Passed"),
            ("id-m", BETA_METHOD_ONLY, f"{BETA_METHOD_ONLY}(x: 1)", "Passed"),
            ("id-m", BETA_METHOD_ONLY, f"{BETA_METHOD_ONLY}(x: 2)", "Passed"),
        ]
        self.world.write()
        self.assert_rejected("TEST_CASE_MISMATCH: Doctheca.Tests.Beta.Theory missing=1 unexpected=1")

    def test_extra_duplicate_case_rejected(self):
        self.world.rows["two"].append(
            ("id-t3", BETA_THEORY, f"{BETA_THEORY}(a: 2)", "Passed"))
        self.world.write()
        self.assert_rejected("TEST_CASE_MISMATCH: Doctheca.Tests.Beta.Theory")

    def test_wrong_or_undiscovered_test_rejected(self):
        # A method from another shard appears here.
        self.world.rows["two"].append(("id-extra", ALPHA_A, ALPHA_A, "Passed"))
        self.world.write()
        self.assert_rejected("RESULT_OUTSIDE_SHARD: Doctheca.Tests.Alpha.ExpectedA")
        # A method that discovery never found (for example a stale report).
        self.world.rows["two"].pop()
        self.world.rows["two"].append(
            ("id-extra", "Doctheca.Tests.Beta.UnexpectedTest",
             "Doctheca.Tests.Beta.UnexpectedTest", "Passed"))
        self.world.write()
        self.assert_rejected("UNDISCOVERED_TEST_METHOD: Doctheca.Tests.Beta.UnexpectedTest")

    def test_missing_or_unexpected_shard_rejected(self):
        del self.world.rows["two"]
        self.world.write()
        self.assert_rejected("SHARD_ARTIFACTS_MISMATCH")
        self.world.rows = copy.deepcopy(DEFAULT_ROWS)
        self.world.rows["three"] = [("id-z", ALPHA_A, ALPHA_A, "Passed")]
        self.world.write()
        self.assert_rejected("SHARD_ARTIFACTS_MISMATCH")

    def test_corrupt_report_rejected(self):
        self.world.raw_trx["one"] = "not xml at all"
        self.world.write()
        self.assert_rejected("TRX_UNREADABLE")
        self.world.raw_trx["one"] = '<TestRun xmlns="urn:wrong" />'
        self.world.write()
        self.assert_rejected("TRX_SCHEMA_INVALID")
        del self.world.raw_trx["one"]
        self.world.raw_trx["one"] = build_trx(
            DEFAULT_ROWS["one"], omit_counters=True)
        self.world.write()
        self.assert_rejected("TRX_COUNTERS_MISSING")

    def test_inconsistent_counters_rejected(self):
        self.world.trx_options["one"] = {"counters_override": {"passed": 1}}
        self.world.write()
        self.assert_rejected("TRX_COUNTER_MISMATCH")

    def test_failed_test_rejected(self):
        self.world.rows["one"][1] = ("id-b", ALPHA_B, ALPHA_B, "Failed")
        self.world.write()
        self.assert_rejected("NON_PASSING_RESULT")
        self.world.rows["one"] = copy.deepcopy(DEFAULT_ROWS["one"])
        self.world.trx_options["one"] = {"counters_override": {"failed": 1}}
        self.world.write()
        self.assert_rejected("TRX_FAILED_COUNT")

    def test_unexpected_skip_rejected(self):
        self.world.rows["one"][1] = ("id-b", ALPHA_B, ALPHA_B, "NotExecuted")
        self.world.write()
        self.assert_rejected("UNEXPECTED_SKIPPED_RESULT: Doctheca.Tests.Alpha.ExpectedB")

    def test_allowed_skip_requires_dedicated_passed_evidence(self):
        self.world.manifest["allowedSkips"] = {ALPHA_B: "dedicated-evidence.json"}
        self.world.rows["one"][1] = ("id-b", ALPHA_B, ALPHA_B, "NotExecuted")
        self.world.write()
        self.assert_rejected("DEDICATED_EVIDENCE_MISSING")
        evidence = {"schema": 1, "kind": "doctheca-dedicated-evidence",
                    "commitSha": COMMIT, "runId": RUN_ID, "runAttempt": RUN_ATTEMPT,
                    "passed": [ALPHA_A]}
        self.world.evidence["dedicated-evidence.json"] = evidence
        self.world.write()
        self.assert_rejected("ALLOWED_SKIP_WITHOUT_DEDICATED_EVIDENCE: Doctheca.Tests.Alpha.ExpectedB")
        evidence["commitSha"] = OLD_COMMIT
        self.world.write()
        self.assert_rejected("DEDICATED_EVIDENCE_PROVENANCE_MISMATCH")
        evidence["commitSha"] = COMMIT
        evidence["passed"] = [ALPHA_B]
        self.world.write()
        summary = self.world.verify()
        self.assertEqual(summary["skipped"], 1)
        self.assertEqual(summary["passed"], 5)

    def test_old_version_or_old_build_rejected(self):
        self.world.no_provenance.add("one")
        self.world.write()
        self.assert_rejected("PROVENANCE_MISSING: one")
        self.world.no_provenance.clear()
        self.world.provenance_override["one"] = {"commitSha": OLD_COMMIT}
        self.world.write()
        self.assert_rejected("PROVENANCE_COMMIT_MISMATCH: one")
        self.world.provenance_override["one"] = {"runId": OLD_RUN_ID}
        self.world.write()
        self.assert_rejected("PROVENANCE_RUN_MISMATCH: one")
        self.world.provenance_override["one"] = {"runAttempt": OLD_RUN_ATTEMPT}
        self.world.write()
        self.assert_rejected("PROVENANCE_RUN_ATTEMPT_MISMATCH: one")
        self.world.provenance_override["one"] = {"assemblySha256": OTHER_ASSEMBLY}
        self.world.write()
        self.assert_rejected("PROVENANCE_ASSEMBLY_MISMATCH: one")
        self.world.provenance_override["one"] = {
            "trx": {"name": "doctheca-ut-one.trx", "sha256": "0" * 64}}
        self.world.write()
        self.assert_rejected("PROVENANCE_TRX_HASH_MISMATCH: one")
        self.world.provenance_override.clear()
        self.world.write()
        # Stale inventory or inventory from another run cannot pose as the current one.
        self.world.inventory_overrides = {"commit": OLD_COMMIT}
        self.world.write()
        self.assert_rejected("INVENTORY_COMMIT_MISMATCH")
        self.world.inventory_overrides = {"run_id": OLD_RUN_ID}
        self.world.write()
        self.assert_rejected("INVENTORY_RUN_MISMATCH")

    def test_new_test_is_automatically_included_or_omission_rejected(self):
        new_method = "Doctheca.Tests.Alpha.NewTest"
        self.world.methods[new_method] = [new_method]
        self.world.rows["one"].append(("id-new", new_method, new_method, "Passed"))
        self.world.write()
        summary = self.world.verify()
        self.assertEqual(summary["methods"], 5)
        self.assertEqual(summary["executed"], 7)
        # The same inventory without the new result is rejected.
        self.world.rows["one"].pop()
        self.world.write()
        self.assert_rejected("MISSING_TEST_METHOD: Doctheca.Tests.Alpha.NewTest")

    def test_new_split_method_or_class_must_be_registered_in_manifest(self):
        new_split = "Doctheca.Tests.Beta.NewSplit"
        self.world.methods[new_split] = [new_split]
        self.world.write()
        self.assert_rejected("MANIFEST_MISSING_METHODS")
        del self.world.methods[new_split]
        new_class = "Doctheca.Tests.Gamma.Case"
        self.world.methods[new_class] = [new_class]
        self.world.write()
        self.assert_rejected("MANIFEST_MISSING_METHODS")

    def test_stale_or_duplicate_manifest_rejected(self):
        self.world.manifest["shards"]["two"]["methods"].append("Doctheca.Tests.Beta.Ghost")
        self.assert_rejected("MANIFEST_STALE_METHOD: Doctheca.Tests.Beta.Ghost")
        self.world.manifest = copy.deepcopy(DEFAULT_MANIFEST)
        self.world.manifest["shards"]["two"]["classes"] = ["Doctheca.Tests.Ghost"]
        self.assert_rejected("MANIFEST_STALE_CLASS: Doctheca.Tests.Ghost")
        self.world.manifest = copy.deepcopy(DEFAULT_MANIFEST)
        self.world.manifest["shards"]["two"] = {"classes": ["Doctheca.Tests.Alpha"]}
        self.assert_rejected("MANIFEST_DUPLICATE_CLASS: Doctheca.Tests.Alpha")

    def test_parameterized_tests_are_not_falsely_duplicated(self):
        # Expanded Theory cases, including xUnit-truncated identical display names, are legal.
        truncated = f'{BETA_THEORY}(value: "0123456789abcdefghij···")'
        self.world.methods[BETA_THEORY] = [truncated, truncated]
        self.world.rows["two"][0] = ("id-t1", BETA_THEORY, truncated, "Passed")
        self.world.rows["two"][1] = ("id-t2", BETA_THEORY, truncated, "Passed")
        self.world.write()
        summary = self.world.verify()
        self.assertEqual(summary["passed"], 6)
        # A method-only Theory may share a method-level testId across distinct case names.
        self.assertEqual(summary["methodOnlyTheoryCases"], 1)
        # The same full case name repeated inside a method-only Theory is rejected.
        self.world.rows["two"][3] = ("id-m", BETA_METHOD_ONLY,
                                     f"{BETA_METHOD_ONLY}(x: 1)", "Passed")
        self.world.write()
        self.assert_rejected("DUPLICATE_TEST_CASE: Doctheca.Tests.Beta.MethodOnly")

    def test_cli_accepts_valid_report_and_rejects_duplicate_substitution(self):
        manifest_path = self.world.root / "manifest.json"
        inventory_path = self.world.root / "inventory.json"
        manifest_path.write_text(json.dumps(self.world.manifest), encoding="utf-8")
        inventory_path.write_text(json.dumps(self.world.inventory), encoding="utf-8")
        argv = [sys.executable, str(SCRIPTS / "verify-ci-test-results.py"),
                str(self.world.root), "--manifest", str(manifest_path),
                "--inventory", str(inventory_path), "--expected-commit", COMMIT,
                "--expected-run-id", RUN_ID, "--expected-run-attempt", RUN_ATTEMPT]
        result = subprocess.run(argv, capture_output=True, text=True, check=False)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("CI test coverage verified", result.stdout)
        # Same total but A duplicated in place of B: the CLI must fail closed.
        self.world.rows["one"] = [
            ("id-a", ALPHA_A, ALPHA_A, "Passed"),
            ("id-b", ALPHA_A, ALPHA_A, "Passed"),
        ]
        self.world.write()
        manifest_path.write_text(json.dumps(self.world.manifest), encoding="utf-8")
        inventory_path.write_text(json.dumps(self.world.inventory), encoding="utf-8")
        result = subprocess.run(argv, capture_output=True, text=True, check=False)
        self.assertEqual(result.returncode, 1)
        self.assertIn("TEST_CASE_MISMATCH", result.stderr)
        self.assertNotIn("Traceback", result.stderr)


class DiscoveryAndProvenanceTests(unittest.TestCase):
    def test_parser_handles_headers_multiline_names_and_whitespace(self):
        text = (
            "Test run for /repo/Doctheca.Tests.dll (.NETCoreApp,Version=v10.0)\n"
            "The following Tests are available:\n"
            "    Doctheca.Tests.Parsing.HeadingLevelTests.Case(type: \"title\", subtype: \"heading-\n"
            "1\", expected: -2)\n"
            "    Doctheca.Tests.Parsing.HeadingLevelTests.Case(type: \"title\", subtype: \"heading-\u00a01\", expected: -2)\n"
            "    Doctheca.Tests.ConstantsTests.Default\n"
        )
        methods = artifacts.parse_discovery_output(text)
        self.assertEqual(sorted(methods), [
            "Doctheca.Tests.ConstantsTests.Default",
            "Doctheca.Tests.Parsing.HeadingLevelTests.Case",
        ])
        self.assertEqual(methods["Doctheca.Tests.ConstantsTests.Default"],
                         ["Doctheca.Tests.ConstantsTests.Default"])
        self.assertEqual(methods["Doctheca.Tests.Parsing.HeadingLevelTests.Case"], [
            'Doctheca.Tests.Parsing.HeadingLevelTests.Case(type: "title", subtype: "heading- 1", expected: -2)',
            'Doctheca.Tests.Parsing.HeadingLevelTests.Case(type: "title", subtype: "heading- 1", expected: -2)',
        ])
        for invalid in ("", "No tests matched.", "    NotDoctheca.Tests.Case\n"):
            with self.subTest(invalid=invalid), \
                 self.assertRaisesRegex(artifacts.ArtifactError, "INVENTORY_DISCOVERY_EMPTY"):
                artifacts.parse_discovery_output(invalid)
        with self.assertRaisesRegex(artifacts.ArtifactError,
                                    "INVENTORY_DISCOVERY_AMBIGUOUS_METHOD"):
            artifacts.parse_discovery_output(
                "    Doctheca.Tests.Alpha.Case\n"
                "    Doctheca.Tests.Alpha.Case(x: 1)\n")

    def test_inventory_and_shard_provenance_round_trip(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            identity = {"commitSha": COMMIT, "runId": RUN_ID, "runAttempt": RUN_ATTEMPT,
                        "assemblySha256": ASSEMBLY}
            inventory_path = root / "ci-test-inventory.json"
            artifacts.write_inventory(inventory_path, DEFAULT_METHODS, identity)
            inventory = json.loads(inventory_path.read_text(encoding="utf-8"))
            self.assertEqual(inventory["commitSha"], COMMIT)
            self.assertEqual(inventory["methods"], {
                name: sorted(names) for name, names in DEFAULT_METHODS.items()})
            reports = root / "reports"
            reports.mkdir()
            (reports / "doctheca-ut-one.trx").write_bytes(build_trx(DEFAULT_ROWS["one"]))
            provenance = artifacts.record_shard("one", reports, identity)
            stored = json.loads((reports / "shard-provenance.json").read_text(encoding="utf-8"))
            self.assertEqual(stored, provenance)
            self.assertEqual(stored["trx"]["name"], "doctheca-ut-one.trx")
            self.assertEqual(stored["trx"]["sha256"],
                             hashlib.sha256((reports / "doctheca-ut-one.trx").read_bytes()).hexdigest())
            (reports / "doctheca-ut-one.trx").rename(reports / "other.trx")
            with self.assertRaisesRegex(artifacts.ArtifactError,
                                        "PROVENANCE_TRX_NAME_MISMATCH"):
                artifacts.record_shard("one", reports, identity)


if __name__ == "__main__":
    unittest.main()
