#!/usr/bin/env python3
"""Failure-path tests for the CI wrapper's external Docker/tool boundary."""
import importlib.util
import io
import json
from contextlib import redirect_stdout
from pathlib import Path
import signal
import stat
import subprocess
import sys
import tempfile
import threading
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("ci_environment", Path(__file__).with_name("ci-test-environment.py"))
ci = importlib.util.module_from_spec(spec)
spec.loader.exec_module(ci)
verify_spec = importlib.util.spec_from_file_location("verify_results", Path(__file__).with_name("verify-ci-test-results.py"))
verify_results = importlib.util.module_from_spec(verify_spec)
verify_spec.loader.exec_module(verify_results)


def split_qualified_name(qualified):
    class_name, separator, method_name = qualified.rpartition(".")
    if not separator or not class_name or not method_name:
        raise ValueError("SHARD_DISCOVERY_MISMATCH malformed=" + qualified)
    return class_name, method_name


def verify_discovery(lines, manifest):
    # A theory may expand only during execution. Check classes and split methods
    # here; exact execution counts stay verified in TRX.
    discovered = {}
    for line in lines:
        if not line.startswith("    ") or not line.strip():
            continue
        qualified = line.strip().split("(", 1)[0]
        class_name, method_name = split_qualified_name(qualified)
        discovered.setdefault(class_name, set()).add(method_name)
    actual = set(discovered)
    whole = set()
    split = {}
    owners = {}
    for shard, entry in manifest["shards"].items():
        for class_name in entry["classes"]:
            if class_name in whole or class_name in split:
                raise ValueError(f"SHARD_DISCOVERY_MISMATCH duplicate-class={class_name} "
                                 f"shards={shard}")
            whole.add(class_name)
        for value in entry.get("methods", []):
            class_name, method_name = split_qualified_name(value)
            key = (class_name, method_name)
            if key in owners:
                raise ValueError(f"SHARD_DISCOVERY_MISMATCH duplicate={class_name}.{method_name} "
                                 f"shards={sorted({owners[key], shard})}")
            owners[key] = shard
            split.setdefault(class_name, set()).add(method_name)
    overlap = whole & set(split)
    if overlap:
        raise ValueError(f"SHARD_DISCOVERY_MISMATCH whole-and-split={sorted(overlap)}")
    planned = whole | set(split)
    if not actual or actual != planned:
        raise ValueError(f"SHARD_DISCOVERY_MISMATCH missing={sorted(actual - planned)} "
                         f"stale={sorted(planned - actual)}")
    for class_name, assigned in split.items():
        found = discovered.get(class_name, set())
        if assigned != found:
            raise ValueError(f"SHARD_DISCOVERY_MISMATCH class={class_name} "
                             f"missing={sorted(found - assigned)} "
                             f"stale={sorted(assigned - found)}")


class EnvironmentFailures(unittest.TestCase):
    def test_discovery_rejects_unassigned_and_stale_classes(self):
        manifest = {"shards": {"only": {"classes": ["Suite.First"]}}}
        discovery = ["    Suite.First.Case(input: 1.5)"]
        verify_discovery(discovery, manifest)
        for lines in ([], discovery + ["    Suite.Second.Test"], ["    Suite.Second.Test"]):
            with self.subTest(lines=lines), self.assertRaisesRegex(ValueError, "SHARD_DISCOVERY_MISMATCH"):
                verify_discovery(lines, manifest)

    def test_discovery_checks_split_class_methods(self):
        manifest = {"shards": {
            "one": {"classes": [], "methods": ["Suite.First.Case"]},
            "two": {"classes": [], "methods": ["Suite.First.Other"]},
        }}
        lines = ["    Suite.First.Case(input: 1.5)", "    Suite.First.Other"]
        verify_discovery(lines, manifest)
        duplicate = {"shards": {
            "one": {"classes": [], "methods": ["Suite.First.Case", "Suite.First.Other"]},
            "two": {"classes": [], "methods": ["Suite.First.Other"]},
        }}
        stale = {"shards": {
            "one": {"classes": [], "methods": ["Suite.First.Case", "Suite.First.Missing"]},
            "two": {"classes": [], "methods": ["Suite.First.Other"]},
        }}
        for broken_manifest, broken_lines in (
            (manifest, lines[:1]), (stale, lines), (duplicate, lines),
        ):
            with self.subTest(manifest=broken_manifest, lines=broken_lines), \
                 self.assertRaisesRegex(ValueError, "SHARD_DISCOVERY_MISMATCH"):
                verify_discovery(broken_lines, broken_manifest)

    def test_discovery_supports_mixed_class_and_method_shards(self):
        manifest = {"shards": {
            "one": {"classes": ["Suite.Whole"], "methods": ["Suite.First.Case", "Other.Second"]},
            "two": {"classes": [], "methods": ["Suite.First.Other"]},
        }}
        lines = ["    Suite.Whole.Test", "    Suite.First.Case(input: 1.5)",
                 "    Suite.First.Other", "    Other.Second"]
        verify_discovery(lines, manifest)
        overlap = {"shards": {
            "one": {"classes": ["Suite.Whole", "Suite.First"], "methods": ["Suite.First.Case"]},
            "two": {"classes": [], "methods": ["Suite.First.Other"]},
        }}
        with self.subTest(manifest=overlap), \
             self.assertRaisesRegex(ValueError, "SHARD_DISCOVERY_MISMATCH"):
            verify_discovery(lines, overlap)

    def inspect(self, data):
        return patch.object(ci.subprocess, "run", return_value=subprocess.CompletedProcess([], 0, json.dumps([data])))

    def test_wrong_digest_and_platform_cannot_be_used(self):
        for data in [{"Os": "linux", "Architecture": "amd64", "RepoDigests": ["example@sha256:wrong"]},
                     {"Os": "linux", "Architecture": "arm64", "RepoDigests": []}]:
            with self.inspect(data), self.assertRaises(ci.SetupError):
                ci.image_identity()

    def test_absent_image_requires_preparation(self):
        with patch.object(ci.subprocess, "run", return_value=subprocess.CompletedProcess([], 1, "")):
            self.assertIsNone(ci.image_identity())

    def test_changed_package_is_observable(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            project = root / "src/Tests/Doctheca.Tests/Doctheca.Tests.csproj"
            project.parent.mkdir(parents=True)
            project.write_text('<Project><PackageReference Include="Microsoft.Playwright" Version="0.0.0" /></Project>')
            with patch.object(ci, "ROOT", root), patch.object(ci.platform, "system", return_value="Linux"), \
                 patch.object(ci.platform, "machine", return_value="x86_64"), \
                 patch.object(Path, "stat", return_value=type("Socket", (), {"st_mode": stat.S_IFSOCK})()), \
                 patch.dict(ci.os.environ, {"DOCKER_HOST": "unix:///var/run/docker.sock"}), \
                 self.assertRaisesRegex(ci.SetupError, "CI_TEST_PLAYWRIGHT_VERSION_MISMATCH"):
                ci.toolchain()

    def test_registry_failure_is_failure_with_phase_timing(self):
        with tempfile.TemporaryDirectory() as temporary:
            report = Path(temporary) / "reports/environment.json"
            with patch.object(ci, "REPORT", report), patch.object(ci, "toolchain", return_value={}), \
                 patch.object(ci, "image_identity", return_value=None), \
                 patch.object(ci, "pull_image", return_value=23), \
                 patch("sys.argv", ["helper", "prepare"]):
                self.assertEqual(ci.main(), 1)
            phase = json.loads(report.read_text())["phases"][0]
            self.assertEqual(phase["error"], "CI_TEST_IMAGE_PULL_FAILED")
            self.assertEqual(phase["exitCode"], 1)
            self.assertGreaterEqual(phase["seconds"], 0)

    def test_nonzero_and_cancellation_remove_only_the_owned_container(self):
        for cancel in (False, True):
            with self.subTest(cancel=cancel), tempfile.TemporaryDirectory() as temporary:
                directory = Path(temporary)
                state = {"dotnet": "/tools/dotnet/dotnet", "dotnetRoot": "/tools/dotnet", "nodeRoot": "/tools/node", "packages": "/cache/packages",
                         "node": "/tools/node/bin/node"}
                calls = []

                class Process:
                    def poll(self): return None
                    def wait(self):
                        if cancel: signal.raise_signal(signal.SIGTERM)
                        return 37

                original_stat = Path.stat
                def socket_stat(path, *args, **kwargs):
                    if str(path) == "/var/run/docker.sock":
                        return type("Socket", (), {"st_gid": 123})()
                    return original_stat(path, *args, **kwargs)

                with patch.object(ci.subprocess, "Popen", return_value=Process()) as popen, \
                     patch.object(ci.subprocess, "run", side_effect=lambda args, **_: calls.append(args)), \
                     patch.object(Path, "stat", socket_stat):
                    if cancel:
                        with self.assertRaises(SystemExit) as error:
                            ci.container(state, directory, "test")
                        self.assertEqual(error.exception.code, 143)
                    else:
                        self.assertEqual(ci.container(state, directory, "test"), 37)
                args = popen.call_args.args[0]
                name = args[args.index("--name") + 1]
                self.assertTrue(name.startswith("doctheca-test-"))
                self.assertEqual(calls[-1], ci.DOCKER + ["rm", "--force", name])
                if cancel:
                    self.assertEqual(calls[0], ci.DOCKER + ["stop", "--time", "10", name])
                self.assertNotIn("--privileged", args)
                self.assertNotIn("--env-file", args)

    def test_shard_manifest_covers_the_suite_once(self):
        manifest = json.loads(ci.SHARD_MANIFEST.read_text())
        self.assertEqual(manifest["total"], 1326)
        full_classes = set()
        split_classes = {}
        split_owners = {}
        expected = 0
        for name, entry in manifest["shards"].items():
            self.assertRegex(name, "^[a-z0-9-]+$")
            self.assertGreaterEqual(
                len(entry["classes"]) + len(entry.get("methods") or []), 1)
            for cls in entry["classes"]:
                self.assertTrue(cls.startswith("Doctheca.Tests."), cls)
                self.assertNotIn(cls, full_classes)
                self.assertNotIn(cls, split_classes)
                full_classes.add(cls)
            filter_terms = [f"FullyQualifiedName~{cls}." for cls in entry["classes"]]
            methods = entry.get("methods")
            if methods is not None:
                self.assertGreater(len(methods), 0)
                for value in methods:
                    cls, separator, method = value.rpartition(".")
                    self.assertEqual(separator, ".")
                    self.assertTrue(cls.startswith("Doctheca.Tests."), cls)
                    self.assertRegex(method, "^[A-Za-z0-9_]+$")
                    self.assertNotIn(cls, entry["classes"])
                    self.assertNotIn(cls, full_classes)
                    key = (cls, method)
                    self.assertNotIn(key, split_owners)
                    split_owners[key] = name
                    split_classes.setdefault(cls, set()).add(method)
                    filter_terms.append(f"FullyQualifiedName~{value}")
            self.assertEqual(ci.shard_filter(entry).split("|"), filter_terms)
            expected += entry["expected"]
        self.assertEqual(expected, 1326)
        self.assertFalse(full_classes & set(split_classes))

    def test_test_phase_passes_selection_to_container(self):
        manifest = json.loads(ci.SHARD_MANIFEST.read_text())
        cases = [
            (["helper", "test", "--shard", "shard-1"],
             ci.shard_filter(manifest["shards"]["shard-1"]), "doctheca-ut-shard-1.trx"),
            (["helper", "test", "--shard", "service-c-1"],
             ci.shard_filter(manifest["shards"]["service-c-1"]), "doctheca-ut-service-c-1.trx"),
            (["helper", "test", "--filter", "FullyQualifiedName~Doctheca.Tests.ConstantsTests."],
             "FullyQualifiedName~Doctheca.Tests.ConstantsTests.", "doctheca-ut.trx"),
            (["helper", "test"], None, "doctheca-ut.trx"),
        ]
        for argv, expected_filter, expected_trx in cases:
            with self.subTest(argv=argv), tempfile.TemporaryDirectory() as temporary:
                report = Path(temporary) / "reports/environment.json"
                with patch.object(ci, "REPORT", report), patch.object(ci, "toolchain", return_value={}), \
                     patch.object(ci, "image_identity", return_value="sha256:image"), \
                     patch.object(ci, "container", return_value=0) as container, \
                     patch("sys.argv", argv):
                    self.assertEqual(ci.main(), 0)
                container.assert_called_once()
                self.assertEqual(container.call_args.args[2], "test")
                self.assertEqual(container.call_args.kwargs["test_filter"], expected_filter)
                self.assertEqual(container.call_args.kwargs["trx_name"], expected_trx)

    def test_print_filter_exposes_shard_selection_for_host_runs(self):
        manifest = json.loads(ci.SHARD_MANIFEST.read_text())
        for shard in ("shard-1", "service-c-1", "service-c-3", "shard-6"):
            output = io.StringIO()
            argv = ["helper", "test", "--shard", shard, "--print-filter"]
            with self.subTest(shard=shard), patch("sys.argv", argv), redirect_stdout(output), \
                 patch.object(ci, "toolchain") as toolchain:
                self.assertEqual(ci.main(), 0)
            self.assertEqual(output.getvalue().strip(), ci.shard_filter(manifest["shards"][shard]))
            toolchain.assert_not_called()

    def test_print_filter_requires_a_known_shard(self):
        for argv, expected_error in [
            (["helper", "test", "--print-filter"], "CI_TEST_SHARD_REQUIRED"),
            (["helper", "test", "--shard", "missing", "--print-filter"], "CI_TEST_SHARD_UNKNOWN"),
        ]:
            stderr = io.StringIO()
            with self.subTest(argv=argv), patch("sys.argv", argv), \
                 patch("sys.stderr", stderr), patch.object(ci, "toolchain") as toolchain:
                self.assertEqual(ci.main(), 1)
            self.assertEqual(stderr.getvalue().strip(), expected_error)
            toolchain.assert_not_called()

    def test_invalid_selection_is_rejected(self):
        cases = [
            (["helper", "test", "--filter", "FullyQualifiedName~X;Y"], "CI_TEST_FILTER_INVALID"),
            (["helper", "test", "--shard", "missing"], "CI_TEST_SHARD_UNKNOWN"),
            (["helper", "prepare", "--shard", "shard-1"], "CI_TEST_FILTER_REQUIRES_TEST"),
        ]
        with tempfile.TemporaryDirectory() as temporary:
            report = Path(temporary) / "reports/environment.json"
            for argv, expected_error in cases:
                with self.subTest(argv=argv), patch.object(ci, "REPORT", report), \
                     patch.object(ci, "toolchain", return_value={}), \
                     patch.object(ci, "image_identity", return_value="sha256:image"), \
                     patch.object(ci, "container") as container, patch("sys.argv", argv):
                    self.assertEqual(ci.main(), 1)
                container.assert_not_called()
                phase = json.loads(report.read_text())["phases"][-1]
                self.assertEqual(phase["error"], expected_error)

    def test_shard_filter_combines_classes_and_qualified_methods(self):
        self.assertEqual(
            ci.shard_filter({"classes": ["Suite.One"],
                             "methods": ["Suite.Two.Case", "Suite.Two.Other"]}),
            "FullyQualifiedName~Suite.One.|FullyQualifiedName~Suite.Two.Case"
            "|FullyQualifiedName~Suite.Two.Other")
        self.assertEqual(
            ci.shard_filter({"classes": [], "methods": ["Suite.Two.Case"]}),
            "FullyQualifiedName~Suite.Two.Case")
        for entry in (
            {"classes": [], "methods": []},
            {"classes": []},
            {"classes": [], "methods": ["Case"]},
            {"classes": ["Suite.One"], "methods": ["Suite.One.Case"]},
            {"classes": ["Suite.One", "Suite.One"]},
            {"classes": ["Suite.One"], "methods": ["Suite.Two.Case", "Suite.Two.Case"]},
            {"classes": ["Suite.One"], "methods": ["Suite.Two.Bad-Name"]},
            {"classes": ["Suite.One"], "methods": ["Suite..Case"]},
            {"classes": "Suite.One"},
        ):
            with self.subTest(entry=entry), self.assertRaises(ci.SetupError):
                ci.shard_filter(entry)

    def test_result_verification_requires_exact_counts(self):
        def trx(cls, passed=True):
            outcome = "Passed" if passed else "Failed"
            passed_count = 1 if passed else 0
            failed_count = 0 if passed else 1
            return f"""<?xml version="1.0" encoding="utf-8"?>
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <TestDefinitions>
    <UnitTest name="{cls}.Passes" id="t1"><TestMethod className="{cls}" name="Passes" /></UnitTest>
  </TestDefinitions>
  <Results>
    <UnitTestResult testId="t1" testName="{cls}.Passes" outcome="{outcome}" />
  </Results>
  <ResultSummary>
    <Counters total="1" executed="1" passed="{passed_count}" failed="{failed_count}" error="0"
              timeout="0" aborted="0" notExecuted="0" />
  </ResultSummary>
</TestRun>"""
        manifest = {"total": 2, "shards": {
            "one": {"expected": 1, "classes": ["Doctheca.Tests.One"]},
            "two": {"expected": 1, "classes": ["Doctheca.Tests.Two"]},
        }}
        with tempfile.TemporaryDirectory() as temporary:
            directory = Path(temporary)
            for shard, cls in (("one", "Doctheca.Tests.One"), ("two", "Doctheca.Tests.Two")):
                folder = directory / f"unit-test-results-{shard}"
                folder.mkdir()
                (folder / "result.trx").write_text(trx(cls), encoding="utf-8")
            verify_results.verify(directory, manifest, expected_total=2)
            (directory / "unit-test-results-two" / "result.trx").write_text(
                trx("Doctheca.Tests.Two", passed=False), encoding="utf-8")
            with self.assertRaises(verify_results.VerificationError):
                verify_results.verify(directory, manifest, expected_total=2)
            (directory / "unit-test-results-two" / "result.trx").unlink()
            with self.assertRaises(verify_results.VerificationError):
                verify_results.verify(directory, manifest, expected_total=2)

    def test_result_verification_enforces_method_selection(self):
        def trx(cls, method):
            return f"""<?xml version="1.0" encoding="utf-8"?>
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <TestDefinitions>
    <UnitTest name="{cls}.{method}" id="t1"><TestMethod className="{cls}" name="{method}" /></UnitTest>
  </TestDefinitions>
  <Results>
    <UnitTestResult testId="t1" testName="{cls}.{method}" outcome="Passed" />
  </Results>
  <ResultSummary>
    <Counters total="1" executed="1" passed="1" failed="0" error="0"
              timeout="0" aborted="0" notExecuted="0" />
  </ResultSummary>
</TestRun>"""
        manifest = {"total": 1, "shards": {
            "one": {"expected": 1, "classes": ["Doctheca.Tests.Two"],
                    "methods": ["Doctheca.Tests.One.Expected"]},
        }}
        with tempfile.TemporaryDirectory() as temporary:
            directory = Path(temporary)
            folder = directory / "unit-test-results-one"
            folder.mkdir()
            result_path = folder / "result.trx"
            for cls, method in (("Doctheca.Tests.One", "Expected"),
                                ("Doctheca.Tests.Two", "Any")):
                result_path.write_text(trx(cls, method), encoding="utf-8")
                verify_results.verify(directory, manifest, expected_total=1)
            for cls, method in (("Doctheca.Tests.One", "Other"),
                                ("Doctheca.Tests.Three", "Any")):
                result_path.write_text(trx(cls, method), encoding="utf-8")
                with self.subTest(cls=cls, method=method), \
                     self.assertRaises(verify_results.VerificationError):
                    verify_results.verify(directory, manifest, expected_total=1)


def linux_cancellation_probe():
    process = subprocess.Popen([sys.executable, str(Path(__file__).with_name("ci-test-environment.py")), "cancel-probe"],
                               stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    ready = threading.Event()
    owned = []
    def read():
        for line in process.stdout:
            print(line.rstrip(), flush=True)
            if line.startswith("CI wrapper container: "):
                owned.append(line.strip().split(": ", 1)[1])
            if line.strip() == "CI cancellation probe ready":
                ready.set()
    reader = threading.Thread(target=read, daemon=True)
    reader.start()
    try:
        if not ready.wait(60):
            raise AssertionError("CI_TEST_CANCELLATION_PROBE_NOT_READY")
        process.send_signal(signal.SIGTERM)
        if process.wait(timeout=30) != 143:
            raise AssertionError("CI_TEST_CANCELLATION_STATUS_LOST")
        reader.join(timeout=5)
        if len(owned) != 1 or not owned[0].startswith("doctheca-test-"):
            raise AssertionError("CI_TEST_CANCELLATION_OWNER_UNKNOWN")
        exists = subprocess.run(ci.DOCKER + ["container", "ls", "--all", "--filter", "name=^/" + owned[0] + "$", "--format", "{{.Names}}"], capture_output=True, text=True, timeout=20)
        if exists.returncode != 0 or exists.stdout.strip():
            raise AssertionError("CI_TEST_CANCELLED_CONTAINER_RETAINED")
        print("CI cancellation probe passed: wrapper returned 143 and its exact container is absent.")
    finally:
        if process.poll() is None:
            process.terminate()
            process.wait(timeout=30)


if __name__ == "__main__":
    if "--check-discovery" in sys.argv:
        sys.argv.remove("--check-discovery")
        discovery = subprocess.run(
            ["dotnet", "test", "src/Doctheca.sln", "-c", "Release", "--no-build", "--list-tests"],
            cwd=ci.ROOT, check=True, text=True, capture_output=True, timeout=120)
        verify_discovery(discovery.stdout.splitlines(), json.loads(ci.SHARD_MANIFEST.read_text()))
    linux = "--linux" in sys.argv
    if linux: sys.argv.remove("--linux")
    result = unittest.main(exit=False)
    if not result.result.wasSuccessful(): sys.exit(1)
    if linux: linux_cancellation_probe()
