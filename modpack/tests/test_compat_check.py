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


STRUCTURE = "Gameplay.Rebuilding.Structure"
BUILDING = "Gameplay.Buildings.Building"
CURRENT_DEMOLITION = "IsDemolishedOrRubble"
LEGACY_DEMOLITION = "IsDemolished"


def demolition_api(properties):
    structure = {"base": "", "fields": {}, "props": dict(properties), "methods": {}}
    for name, prop_type in properties.items():
        structure["methods"]["get_" + name] = [{"params": [], "names": [],
            "returns": prop_type, "static": False}]
    return {STRUCTURE: structure,
            BUILDING: {"base": STRUCTURE, "fields": {}, "props": {}, "methods": {}}}


def demolition_baseline(name):
    return {type_name + "::" + name: {"kind": "property", "owner": STRUCTURE,
            "type": "bool"} for type_name in (STRUCTURE, BUILDING)}


def run_gate(api, baseline_members, update=False, primaries=(), supported_builds=None):
    with tempfile.TemporaryDirectory(prefix="ifz-compat-regression-") as directory:
        root = Path(directory)
        (root / "Ifz.dll").touch()
        baseline = root / "baseline.json"
        if baseline_members is not None:
            baseline.write_text(json.dumps({"game_version": "fixture",
                "members": baseline_members, "field_shapes": {},
                "supported_builds": supported_builds or []}), encoding="utf-8")
        before = baseline.read_bytes() if baseline.exists() else None
        output = io.StringIO()
        with patch.multiple(compat, ROOT=root, BASELINE=baseline, CONFIGS=[],
                REQUIRED_NATIVE_MEMBERS=[], EXTRA_MEMBERS=[], FIELD_SHAPES=[]), \
                patch.object(compat, "load_api", return_value=api), \
                patch.object(compat, "all_type_names", return_value=set(api)), \
                patch.object(compat, "game_version", return_value="fixture"), \
                patch.object(compat, "source_literals", return_value={}), \
                patch.object(compat, "find_type_literals", return_value=(
                    {name: {"fixture.cs"} for name in primaries}, set(), set(primaries))), \
                contextlib.redirect_stdout(output):
            argv = ["--managed", str(root)] + (["--update-baseline"] if update else [])
            status = compat.main(argv)
        after = baseline.read_bytes() if baseline.exists() else None
        return status, output.getvalue(), before, after


class CompatibilityGateTests(unittest.TestCase):
    TYPE = "Game.NativeTarget"
    METHOD = {"params": ["int"], "names": ["count"], "returns": "void", "static": False}

    def gate(self, methods):
        api = demolition_api({LEGACY_DEMOLITION: "bool"})
        api[self.TYPE] = {"base": "", "fields": {}, "props": {}, "methods": methods}
        baseline = {self.TYPE + "::Run": {"kind": "method", "owner": self.TYPE,
                    "overloads": [self.METHOD]}}
        return run_gate(api, baseline)[:2]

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

    def test_any_complete_supported_build_profile_accepts_old_and_new_signatures(self):
        old_method = dict(self.METHOD)
        new_method = dict(self.METHOD, params=["int", "bool"], names=["count", "generated"])
        old = demolition_api({LEGACY_DEMOLITION: "bool"})
        old[self.TYPE] = {"base": "", "fields": {}, "props": {},
                          "methods": {"Run": [old_method]}}
        new = demolition_api({LEGACY_DEMOLITION: "bool"})
        new[self.TYPE] = {"base": "", "fields": {}, "props": {},
                          "methods": {"Run": [new_method]}}
        baseline = {self.TYPE + "::Run": {"kind": "method", "owner": self.TYPE,
                    "overloads": [new_method]}}
        supported = [{"game_version": "old", "field_shapes": {},
                      "members": {self.TYPE + "::Run": {"kind": "method", "owner": self.TYPE,
                                                          "overloads": [old_method]}}}]
        for api, version in ((new, "matched supported game profile: fixture"),
                             (old, "matched supported game profile: old")):
            with self.subTest(version=version):
                status, output, _, _ = run_gate(api, baseline,
                    supported_builds=supported)
                self.assertEqual(status, 0, output)
                self.assertIn(version, output)

    def test_unhandled_change_fails_every_supported_build_profile(self):
        old_method = dict(self.METHOD)
        new_method = dict(self.METHOD, params=["int", "bool"], names=["count", "generated"])
        broken = dict(self.METHOD, params=["string"], names=["count"])
        api = demolition_api({LEGACY_DEMOLITION: "bool"})
        api[self.TYPE] = {"base": "", "fields": {}, "props": {},
                          "methods": {"Run": [broken]}}
        baseline = {self.TYPE + "::Run": {"kind": "method", "owner": self.TYPE,
                    "overloads": [new_method]}}
        supported = [{"game_version": "old", "field_shapes": {},
                      "members": {self.TYPE + "::Run": {"kind": "method", "owner": self.TYPE,
                                                          "overloads": [old_method]}}}]
        status, output, _, _ = run_gate(api, baseline, supported_builds=supported)
        self.assertEqual(status, 1, output)
        self.assertIn("signature changed: " + self.TYPE + "::Run", output)

    def test_update_baseline_preserves_the_previous_supported_build_profile(self):
        old_method = dict(self.METHOD)
        new_method = dict(self.METHOD, params=["int", "bool"], names=["count", "generated"])
        api = demolition_api({LEGACY_DEMOLITION: "bool"})
        api[self.TYPE] = {"base": "", "fields": {}, "props": {},
                          "methods": {"Run": [new_method]}}
        old = {self.TYPE + "::Run": {"kind": "method", "owner": self.TYPE,
                                     "overloads": [old_method]}}
        status, output, _, after = run_gate(api, old, update=True)
        self.assertEqual(status, 0, output)
        saved = json.loads(after.decode("utf-8"))
        self.assertEqual(saved["members"][self.TYPE + "::Run"]["overloads"], [new_method])
        self.assertEqual(saved["supported_builds"][0]["members"][self.TYPE + "::Run"]["overloads"],
                         [old_method])


class PurseRestoreCompatibilityGateTests(unittest.TestCase):
    MEMBERS = ["Gameplay.GameResources.MainResourcesContainer::" + name for name in (
        "LoadResourceExpirations", "GetFoodRationsExpirations", "GetMeatRationsExpirations",
        "GetCorpsesRationsExpirations", "AddResourceStat", "ResourcesProducedInLast24H",
        "ResourcesScavengedInLast24H", "ResourcesUsedInLast24H", "ResourcesProducedPreviousDay",
        "ResourcesScavengedPreviousDay", "ResourcesUsedPreviousDay")] + [
        "Controllers.StockroomsController::RemoveStockroom",
        "Controllers.StockroomsController::OnStockroomCapacityUpdate"]

    def test_missing_restore_dependencies_are_rejected_before_first_baseline(self):
        errors = compat.check_required_members({})
        for member in self.MEMBERS:
            self.assertIn("required native member missing: " + member, errors)

    def test_restore_signatures_are_snapshotted_without_source_literals(self):
        members = compat.snapshot({}, {})["members"]
        for member in self.MEMBERS:
            self.assertIn(member, members)
            self.assertIsNone(members[member])


class DemolitionCompatibilityGateTests(unittest.TestCase):
    def test_current_property_replaces_legacy_baseline_without_source_literals(self):
        status, output, _, _ = run_gate(demolition_api({CURRENT_DEMOLITION: "bool"}),
                                       demolition_baseline(LEGACY_DEMOLITION))
        self.assertEqual(status, 0, output)
        self.assertIn("COMPAT: PASS", output)

    def test_current_baseline_remains_checkable_against_legacy_game(self):
        status, output, _, _ = run_gate(demolition_api({LEGACY_DEMOLITION: "bool"}),
                                       demolition_baseline(CURRENT_DEMOLITION))
        self.assertEqual(status, 0, output)

    def test_both_properties_missing_fail_without_any_baseline(self):
        status, output, _, _ = run_gate(demolition_api({}), None)
        self.assertEqual(status, 1, output)
        self.assertIn("required native bool property", output)

    def test_each_structure_type_must_resolve_the_property(self):
        for missing_type in (STRUCTURE, BUILDING):
            with self.subTest(missing_type=missing_type):
                api = demolition_api({CURRENT_DEMOLITION: "bool"})
                if missing_type == STRUCTURE:
                    del api[STRUCTURE]
                else:
                    api[BUILDING]["base"] = "Game.Unrelated"
                status, output, _, _ = run_gate(api, None)
                self.assertEqual(status, 1, output)
                self.assertIn(missing_type, output)

    def test_present_current_property_must_be_readable_instance_bool(self):
        for shape in ("string", "field", "method", "write-only", "static", "indexed", "getter-type"):
            with self.subTest(shape=shape):
                api = demolition_api({CURRENT_DEMOLITION: "bool", LEGACY_DEMOLITION: "bool"})
                target = api[STRUCTURE]
                if shape == "string":
                    target["props"][CURRENT_DEMOLITION] = "string"
                elif shape == "field":
                    del target["props"][CURRENT_DEMOLITION]
                    target["fields"][CURRENT_DEMOLITION] = {"type": "bool", "static": False}
                elif shape == "method":
                    del target["props"][CURRENT_DEMOLITION]
                    target["methods"][CURRENT_DEMOLITION] = [{"params": [], "names": [],
                        "returns": "bool", "static": False}]
                elif shape == "write-only":
                    del target["methods"]["get_" + CURRENT_DEMOLITION]
                else:
                    getter = target["methods"]["get_" + CURRENT_DEMOLITION][0]
                    if shape == "static":
                        getter["static"] = True
                    elif shape == "indexed":
                        getter["params"], getter["names"] = ["int"], ["index"]
                    else:
                        getter["returns"] = "string"
                status, output, _, _ = run_gate(api, demolition_baseline(LEGACY_DEMOLITION))
                self.assertEqual(status, 1, output)
                self.assertIn(CURRENT_DEMOLITION, output)

    def test_invalid_legacy_fallback_fails_without_a_baseline(self):
        for shape in ("string", "field", "method"):
            with self.subTest(shape=shape):
                api = demolition_api({LEGACY_DEMOLITION: "string"} if shape == "string" else {})
                if shape == "field":
                    api[STRUCTURE]["fields"][LEGACY_DEMOLITION] = {"type": "bool", "static": False}
                elif shape == "method":
                    api[STRUCTURE]["methods"][LEGACY_DEMOLITION] = [{"params": [], "names": [],
                        "returns": "bool", "static": False}]
                status, output, _, _ = run_gate(api, None)
                self.assertEqual(status, 1, output)
                self.assertIn(LEGACY_DEMOLITION, output)

    def test_valid_current_property_takes_precedence_over_unused_legacy_shape(self):
        api = demolition_api({CURRENT_DEMOLITION: "bool", LEGACY_DEMOLITION: "string"})
        status, output, _, _ = run_gate(api, demolition_baseline(LEGACY_DEMOLITION))
        self.assertEqual(status, 0, output)

    def test_migrating_demolition_does_not_hide_other_api_changes(self):
        for change in ("removed", "signature", "same-name-unrelated-type"):
            with self.subTest(change=change):
                api = demolition_api({CURRENT_DEMOLITION: "bool"})
                baseline = demolition_baseline(LEGACY_DEMOLITION)
                method = {"params": ["int"], "names": ["count"], "returns": "void", "static": False}
                if change == "same-name-unrelated-type":
                    baseline["Game.Unrelated::IsDemolished"] = {"kind": "property",
                        "owner": "Game.Unrelated", "type": "bool"}
                    expected = "Game.Unrelated::IsDemolished"
                else:
                    baseline["Game.Unrelated::Run"] = {"kind": "method", "owner": "Game.Unrelated",
                        "overloads": [method]}
                    expected = "Game.Unrelated::Run"
                    if change == "signature":
                        api["Game.Unrelated"] = {"base": "", "fields": {}, "props": {},
                            "methods": {"Run": [dict(method, params=["string"])]}}
                status, output, _, _ = run_gate(api, baseline)
                self.assertEqual(status, 1, output)
                self.assertIn("signature changed: " + expected, output)

    def test_non_bool_baseline_record_does_not_receive_an_alias_exemption(self):
        baseline = demolition_baseline(LEGACY_DEMOLITION)
        baseline[STRUCTURE + "::" + LEGACY_DEMOLITION]["type"] = "string"
        status, output, _, _ = run_gate(demolition_api({CURRENT_DEMOLITION: "bool"}), baseline)
        self.assertEqual(status, 1, output)
        self.assertIn("signature changed: " + STRUCTURE + "::" + LEGACY_DEMOLITION, output)

    def test_updated_baseline_explicitly_tracks_both_names_without_source_literals(self):
        status, output, _, after = run_gate(demolition_api({CURRENT_DEMOLITION: "bool"}),
            demolition_baseline(LEGACY_DEMOLITION), update=True)
        self.assertEqual(status, 0, output)
        members = json.loads(after)["members"]
        for type_name in (STRUCTURE, BUILDING):
            self.assertEqual(members.get(type_name + "::IsDemolishedOrRubble"),
                {"kind": "property", "owner": STRUCTURE, "type": "bool"})
            self.assertIn(type_name + "::IsDemolished", members)
            self.assertIsNone(members[type_name + "::IsDemolished"])

    def test_invalid_alternative_does_not_replace_existing_baseline(self):
        status, output, before, after = run_gate(demolition_api({}),
            demolition_baseline(LEGACY_DEMOLITION), update=True)
        self.assertEqual(status, 1, output)
        self.assertEqual(after, before)

    def test_invalid_first_baseline_is_not_created(self):
        status, output, _, after = run_gate(demolition_api({}), None, update=True)
        self.assertEqual(status, 1, output)
        self.assertIsNone(after)

    def test_missing_primary_type_does_not_replace_existing_baseline(self):
        status, output, before, after = run_gate(demolition_api({CURRENT_DEMOLITION: "bool"}),
            demolition_baseline(LEGACY_DEMOLITION), update=True, primaries=("Game.Missing",))
        self.assertEqual(status, 1, output)
        self.assertEqual(after, before)


if __name__ == "__main__":
    unittest.main()
