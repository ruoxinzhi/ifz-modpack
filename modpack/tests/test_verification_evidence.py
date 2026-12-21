"""Manifest/report binding tests; all artifacts are synthetic temporary files."""
import importlib.util
import json
import os
import tempfile
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parents[2]


def load(name, relative):
    spec = importlib.util.spec_from_file_location(name, ROOT / relative)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


class VerificationEvidence(unittest.TestCase):
    def setUp(self):
        self.builder = load("audit_bound_manifest", "modpack/tools/build_manifest.py")
        self.temp = tempfile.TemporaryDirectory(prefix="ifz-evidence-binding-")
        self.root = Path(self.temp.name)
        self.mod = self.root / "modpack"
        for directory in ("src", "bin", "install", "tests"):
            (self.mod / directory).mkdir(parents=True)
        self.info = self.mod / "src/ModPack.cs"
        self.info.write_text('public const string Version = "1.3.6";', encoding="utf-8")
        self.feature = self.mod / "src/Feature.cs"
        self.feature.write_text("feature behavior A", encoding="utf-8")
        self.dll = self.mod / "bin/IFZ.ModPack.dll"
        self.dll.write_bytes(b"candidate assembly A")
        self.harness = self.mod / "tests/bin/Release/net8.0/IFZ.ModPack.Tests.dll"
        self.harness.parent.mkdir(parents=True)
        self.harness.write_bytes(b"tested harness A")
        self.game_stamp = self.root / "binaries/managed/GAME_VERSION.txt"
        self.game_stamp.parent.mkdir(parents=True)
        self.game_stamp.write_text("0.26.11.21 10 BETA", encoding="utf-8")
        self.regpath = self.mod / "tests/regression-report.json"
        self.selfpath = self.mod / "install/selftest-report.json"
        self.regreport = {"checks": [{"name": "C# runtime harness fixture", "passed": True}],
                          "passed": 1, "total": 1, "all_passed": True}
        self.selfreport = {"passed": 1, "total": 1, "all_passed": True}

    def tearDown(self):
        self.temp.cleanup()

    def save_reports(self):
        self.regpath.write_text(json.dumps(self.regreport), encoding="utf-8")
        self.selfpath.write_text(json.dumps(self.selfreport), encoding="utf-8")

    def bind_reports(self):
        self.regreport.update(candidate=self.builder.candidate_snapshot(self.root, include_harness=True),
                              inputs_stable=True)
        self.selfreport.update(candidate=self.builder.candidate_snapshot(self.root), inputs_stable=True)
        self.save_reports()

    def generate(self):
        with mock.patch.multiple(self.builder, ROOT=self.root, MOD=self.mod,
                                 IDX=self.root / "index", VERSION_SOURCE=self.info,
                                 GAME_VERSION_SOURCE=self.game_stamp):
            self.builder.main()
        return json.loads((self.mod / "manifest.json").read_text(encoding="utf-8"))

    def test_unbound_legacy_success_is_historical_not_current_acceptance(self):
        self.save_reports()
        before = (self.regpath.read_bytes(), self.selfpath.read_bytes())
        verification = self.generate()["verification"]
        self.assertIsNot(verification["regression_gate"]["all_passed"], True)
        self.assertIsNot(verification["csharp_runtime_harness"]["passed"], True)
        self.assertIsNot(verification["installer_selftest"]["all_passed"], True)
        self.assertEqual((self.regpath.read_bytes(), self.selfpath.read_bytes()), before)

    def test_corrupt_report_cannot_prevent_current_artifact_inventory(self):
        self.save_reports()
        self.regpath.write_text("{interrupted report", encoding="utf-8")
        verification = self.generate()["verification"]
        self.assertIsNot(verification["regression_gate"]["all_passed"], True)
        self.assertIsNot(verification["csharp_runtime_harness"]["passed"], True)

    def test_dll_presence_alone_cannot_claim_verified_compilation(self):
        self.bind_reports()
        verification = self.generate()["verification"]
        self.assertFalse(verification["compiled"])

    def test_unbound_preset_report_cannot_claim_current_validation(self):
        self.save_reports()
        index = self.root / "index"
        index.mkdir()
        (index / "preset-validation.json").write_text(json.dumps(
            {"override_rules": 7, "patch_rules": 2, "validation_errors": []}), encoding="utf-8")
        self.assertIsNone(self.generate()["verification"]["preset_rules_validated"])

    def test_matching_bound_reports_preserve_verified_results(self):
        self.bind_reports()
        verification = self.generate()["verification"]
        self.assertTrue(verification["regression_gate"]["all_passed"])
        self.assertTrue(verification["csharp_runtime_harness"]["passed"])
        self.assertTrue(verification["installer_selftest"]["all_passed"])
        self.assertEqual(verification["regression_gate"]["passed"], 1)

    def test_bound_executed_compile_and_preset_checks_prove_their_own_results(self):
        index = self.root / "index"
        index.mkdir()
        (index / "preset-validation.json").write_text(json.dumps(
            {"override_rules": 7, "patch_rules": 2, "validation_errors": []}), encoding="utf-8")
        self.regreport["checks"] += [{"name": "net472 plugin compile", "passed": True},
                                     {"name": "preset generator", "passed": True}]
        self.regreport.update(passed=3, total=3)
        self.bind_reports()
        verification = self.generate()["verification"]
        self.assertTrue(verification["compiled"])
        self.assertEqual(verification["preset_rules_validated"], 9)
        self.assertEqual(verification["preset_validation_errors"], [])
        self.assertTrue(verification["regression_gate"]["all_passed"])

    def test_preset_report_replacement_invalidates_its_validation_claim(self):
        index = self.root / "index"
        index.mkdir()
        report = index / "preset-validation.json"
        report.write_text('{"override_rules":7,"patch_rules":2,"validation_errors":[]}', encoding="utf-8")
        self.regreport["checks"].append({"name": "preset generator", "passed": True})
        self.regreport.update(passed=2, total=2)
        self.bind_reports()
        report.write_text('{"override_rules":99,"patch_rules":1,"validation_errors":[]}', encoding="utf-8")
        verification = self.generate()["verification"]
        self.assertIsNone(verification["preset_rules_validated"])
        self.assertFalse(verification["regression_gate"]["all_passed"])

    def test_source_change_with_identical_size_and_timestamp_invalidates_results(self):
        self.bind_reports()
        timestamp = self.feature.stat()
        self.feature.write_text("feature behavior B", encoding="utf-8")
        os.utime(self.feature, ns=(timestamp.st_atime_ns, timestamp.st_mtime_ns))
        verification = self.generate()["verification"]
        self.assertFalse(verification["regression_gate"]["all_passed"])
        self.assertFalse(verification["csharp_runtime_harness"]["passed"])
        self.assertFalse(verification["installer_selftest"]["all_passed"])
        self.assertEqual(verification["regression_gate"]["historical"]["passed"], 1)

    def test_dll_change_invalidates_results_even_with_unchanged_sources(self):
        self.bind_reports()
        self.dll.write_bytes(b"candidate assembly B")
        verification = self.generate()["verification"]
        self.assertFalse(verification["regression_gate"]["all_passed"])
        self.assertFalse(verification["csharp_runtime_harness"]["passed"])
        self.assertFalse(verification["installer_selftest"]["all_passed"])

    def test_configuration_asset_reference_and_fixture_changes_invalidate_results(self):
        for relative in ("modpack/config/modpack.json", "modpack/assets/menu.png",
                         "binaries/managed/Ifz.dll", "modpack/tests/fixtures/native/Example.cs",
                         "binaries/managed-0.26.12.2_14_BETA/Ifz.dll",
                         "binaries/managed-0.26.12.2_14_BETA/GAME_VERSION.txt"):
            with self.subTest(path=relative):
                path = self.root / relative
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(b"before")
                self.bind_reports()
                path.write_bytes(b"after")
                self.assertFalse(self.generate()["verification"]["regression_gate"]["all_passed"])

    def test_player_guide_consumed_by_regression_is_bound_to_its_result(self):
        guide = self.root / "README.md"
        guide.write_text("current player guide", encoding="utf-8")
        self.bind_reports()
        self.assertTrue(self.generate()["verification"]["regression_gate"]["all_passed"])
        guide.unlink()
        self.assertFalse(self.generate()["verification"]["regression_gate"]["all_passed"])

    def test_added_or_removed_source_files_invalidate_results(self):
        self.bind_reports()
        addition = self.mod / "src/NewFeature.cs"
        addition.write_bytes(b"new behavior")
        self.assertFalse(self.generate()["verification"]["regression_gate"]["all_passed"])
        self.bind_reports()
        addition.unlink()
        self.assertFalse(self.generate()["verification"]["regression_gate"]["all_passed"])

    def test_harness_replacement_invalidates_runtime_but_not_installer_evidence(self):
        self.bind_reports()
        self.harness.write_bytes(b"tested harness B")
        verification = self.generate()["verification"]
        self.assertFalse(verification["csharp_runtime_harness"]["passed"])
        self.assertFalse(verification["regression_gate"]["all_passed"])
        self.assertTrue(verification["installer_selftest"]["all_passed"])

    def test_unstable_run_cannot_be_approved_even_when_end_snapshot_matches(self):
        self.bind_reports()
        self.regreport["inputs_stable"] = False
        self.save_reports()
        verification = self.generate()["verification"]
        self.assertFalse(verification["csharp_runtime_harness"]["passed"])
        self.assertFalse(verification["regression_gate"]["all_passed"])

    def test_inconsistent_counters_cannot_approve_current_candidate(self):
        self.bind_reports()
        self.regreport["checks"][0]["passed"] = False
        self.save_reports()
        self.assertFalse(self.generate()["verification"]["regression_gate"]["all_passed"])

    def test_generated_inventory_and_documentation_do_not_change_tested_inputs(self):
        self.bind_reports()
        (self.mod / "data").mkdir()
        (self.mod / "data/manifest.json").write_text('{"built_at":"later"}', encoding="utf-8")
        (self.root / "docs").mkdir()
        (self.root / "docs/REVIEW.md").write_text("new review notes", encoding="utf-8")
        self.assertTrue(self.generate()["verification"]["regression_gate"]["all_passed"])

    def test_report_producer_records_the_actual_candidate_and_checks_stability(self):
        runner = load("audit_report_producer", "modpack/tests/run_regression.py")
        before = self.builder.candidate_snapshot(self.root, include_harness=True)
        results = [{"name": "C# runtime harness fixture", "passed": True}]
        with mock.patch.multiple(runner, ROOT=self.root, REPORT=self.regpath):
            report = runner.finish_report(results, "fixture output", "fixture UI",
                before["sources"], before["plugin_sha256"], before["harness_sha256"])
        self.assertTrue(report["all_passed"])
        self.assertTrue(report["inputs_stable"])
        self.assertEqual(report["candidate"], before)
        self.assertEqual(report["passed"], 2)
        self.assertEqual(json.loads(self.regpath.read_text(encoding="utf-8")), report)

    def test_report_producer_rejects_sources_changed_after_harness_execution(self):
        runner = load("audit_changed_report_producer", "modpack/tests/run_regression.py")
        before = self.builder.candidate_snapshot(self.root, include_harness=True)
        self.feature.write_bytes(b"new untested behavior")
        with mock.patch.multiple(runner, ROOT=self.root, REPORT=self.regpath):
            report = runner.finish_report([{"name": "C# runtime harness fixture", "passed": True}],
                "fixture output", "fixture UI", before["sources"],
                before["plugin_sha256"], before["harness_sha256"])
        self.assertFalse(report["all_passed"])
        self.assertFalse(report["inputs_stable"])
        self.assertEqual(report["passed"], 1)
        self.assertEqual(report["total"], 2)

    def test_report_producer_rejects_replaced_tested_dll(self):
        runner = load("audit_changed_dll_report_producer", "modpack/tests/run_regression.py")
        before = self.builder.candidate_snapshot(self.root, include_harness=True)
        self.dll.write_bytes(b"new untested DLL")
        with mock.patch.multiple(runner, ROOT=self.root, REPORT=self.regpath):
            report = runner.finish_report([{"name": "C# runtime harness fixture", "passed": True}],
                "fixture output", "fixture UI", before["sources"],
                before["plugin_sha256"], before["harness_sha256"])
        self.assertFalse(report["all_passed"])
        self.assertFalse(report["inputs_stable"])


if __name__ == "__main__":
    unittest.main()
