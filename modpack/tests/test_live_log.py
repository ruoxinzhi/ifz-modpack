#!/usr/bin/env python3
# -*- coding: utf-8 -*-
import importlib.util
import json
import os
import re
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
TOOL = ROOT / "modpack" / "tools" / "check_live_log.py"
SOURCE = ROOT / "modpack" / "src" / "ModPack.cs"
MANIFEST_PATH = ROOT / "modpack" / "manifest.json"
DLL = ROOT / "modpack" / "bin" / "IFZ.ModPack.dll"
SOURCE_TEXT = SOURCE.read_text(encoding="utf-8")
VERSION_MATCH = re.search(r'public const string Version = "([^"]+)"', SOURCE_TEXT)
CURRENT_VERSION = VERSION_MATCH.group(1) if VERSION_MATCH else ""
MANIFEST = json.loads(MANIFEST_PATH.read_text(encoding="utf-8"))
SPEC = importlib.util.spec_from_file_location("check_live_log", str(TOOL))
live_log = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(live_log)
BUILDER_SPEC = importlib.util.spec_from_file_location(
    "build_manifest", str(ROOT / "modpack" / "tools" / "build_manifest.py"))
build_manifest = importlib.util.module_from_spec(BUILDER_SPEC)
BUILDER_SPEC.loader.exec_module(build_manifest)


class LiveLogVersionTests(unittest.TestCase):
    def test_expected_version_matches_the_mod_version_source(self):
        source = SOURCE.read_text(encoding="utf-8")
        match = re.search(r'public const string Version = "([^"]+)"', source)
        self.assertIsNotNone(match)
        self.assertEqual(live_log.SOURCE_VERSION, match.group(1))

    def test_current_version_bootstrap_is_not_reported_as_outdated(self):
        self.assertTrue(CURRENT_VERSION)
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "IFZ.ModPack.log"
            path.write_text(
                "12:00:00 [INFO ] bootstrap: IFZ.ModPack " + CURRENT_VERSION + "\n"
                "12:00:01 [INFO ] npc ai layer armed\n",
                encoding="utf-8",
            )
            result = subprocess.run(
                [sys.executable, str(TOOL), "--log", str(path), "--role", "solo"],
                capture_output=True,
                env=dict(os.environ, PYTHONIOENCODING="utf-8"),
            )
            output = (result.stdout + result.stderr).decode("utf-8", "replace")
            self.assertEqual(result.returncode, 0, output)

    def test_handshake_stall_is_not_reported_as_joined(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "IFZ.ModPack.log"
            path.write_text(
                "bootstrap: IFZ.ModPack " + CURRENT_VERSION + "\n"
                "npc ai layer armed\n"
                "lobby search completed\n"
                "joining Steam 76561198000000000\n"
                "net drop | role=guest phase=Handshaking reason=handshake stalled active=false\n",
                encoding="utf-8",
            )
            result = subprocess.run(
                [sys.executable, str(TOOL), "--log", str(path), "--role", "guest"],
                capture_output=True,
                env=dict(os.environ, PYTHONIOENCODING="utf-8"),
            )
            output = (result.stdout + result.stderr).decode("utf-8", "replace")
            self.assertNotEqual(result.returncode, 0, output)
            self.assertNotIn("加入房间的链路通了", output)

    def test_active_direct_join_does_not_require_room_search(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "IFZ.ModPack.log"
            path.write_text(
                "bootstrap: IFZ.ModPack " + CURRENT_VERSION + "\n"
                "npc ai layer armed\n"
                "joining relay ABC123\n"
                "net active | role=Client seat=p1\n",
                encoding="utf-8",
            )
            result = subprocess.run(
                [sys.executable, str(TOOL), "--log", str(path), "--role", "guest"],
                capture_output=True,
                env=dict(os.environ, PYTHONIOENCODING="utf-8"),
            )
            output = (result.stdout + result.stderr).decode("utf-8", "replace")
            self.assertEqual(result.returncode, 0, output)
            self.assertIn("客机已进入有效联机会话", output)
            self.assertNotIn("[X]", output)


class DeliveryManifestTests(unittest.TestCase):
    def test_manifest_version_comes_from_the_plugin_source(self):
        self.assertEqual(build_manifest.version(), CURRENT_VERSION)
        self.assertEqual(MANIFEST["version"], CURRENT_VERSION)

    def test_manifest_hash_matches_the_compiled_candidate(self):
        self.assertEqual(MANIFEST["artifacts"]["plugin_dll"]["sha256"],
                         build_manifest.sha(DLL))

    def test_manifest_records_the_game_build_verified_by_this_audit(self):
        self.assertEqual(MANIFEST["target_game"]["verified_build"],
                         build_manifest.verified_build())


if __name__ == "__main__":
    unittest.main()
