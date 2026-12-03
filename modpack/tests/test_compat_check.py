"""Behavior regressions for the game metadata compatibility gate."""
import contextlib
import importlib.util
import io
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch


SPEC = importlib.util.spec_from_file_location(
    "compat_check", Path(__file__).resolve().parents[1] / "tools" / "compat_check.py")
compat = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(compat)


class CompatibilityGateTests(unittest.TestCase):
    TYPE = "Game.NativeTarget"
    METHOD = {"params": ["int"], "names": ["count"], "returns": "void", "static": False}

    def gate(self, methods):
        with tempfile.TemporaryDirectory(prefix="ifz-compat-regression-") as directory:
            root = Path(directory)
            (root / "Ifz.dll").touch()
            baseline = root / "baseline.json"
            baseline.write_text(json.dumps({
                "game_version": "fixture",
                "members": {self.TYPE + "::Run": {"kind": "method", "owner": self.TYPE,
                    "overloads": [self.METHOD]}}, "field_shapes": {}}), encoding="utf-8")
            api = {self.TYPE: {"base": "", "fields": {}, "props": {}, "methods": methods}}
            output = io.StringIO()
            with patch.multiple(compat, BASELINE=baseline, CONFIGS=[],
                    REQUIRED_NATIVE_MEMBERS=[], EXTRA_MEMBERS=[], FIELD_SHAPES=[]), \
                    patch.object(compat, "load_api", return_value=api), \
                    patch.object(compat, "all_type_names", return_value={self.TYPE}), \
                    patch.object(compat, "game_version", return_value="fixture"), \
                    patch.object(compat, "source_literals", return_value={}), \
                    patch.object(compat, "find_type_literals", return_value=({}, set(), set())), \
                    contextlib.redirect_stdout(output):
                status = compat.main(["--managed", str(root)])
            return status, output.getvalue()

    def test_baseline_member_is_checked_after_its_source_literals_move(self):
        status, output = self.gate({"Run": [self.METHOD]})
        self.assertEqual(status, 0, output)
        self.assertIn("COMPAT: PASS", output)

    def test_removed_native_member_still_fails_after_source_literals_move(self):
        status, output = self.gate({})
        self.assertEqual(status, 1, output)
        self.assertIn("now: MISSING", output)

    def test_changed_native_signature_still_fails_after_source_literals_move(self):
        changed = dict(self.METHOD, params=["string"])
        status, output = self.gate({"Run": [changed]})
        self.assertEqual(status, 1, output)
        self.assertIn("now: (string count) -> void", output)


if __name__ == "__main__":
    unittest.main()
