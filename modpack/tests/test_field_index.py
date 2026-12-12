"""Field-index extraction against real temporary CLR metadata and source corpus."""
import contextlib
import importlib.util
import io
import json
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parents[2]
SOURCE = """using System;
using JutsuGamesConfig.Runtime;
namespace Gameplay {
 public class EconomyConfig : Config {
  public float Outer = 10f;
  public float Calculated = Math.Abs(-2f);
  public struct Workers {
   public int NestedOnly;
   private int Hidden;
   public float Outer;
  }
  public Workers workers;
  public Workers[] workerRows;
 }
}
"""


class NativeFieldIndex(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.assembly_temp = tempfile.TemporaryDirectory(prefix="ifz-field-assembly-")
        cls.native = Path(cls.assembly_temp.name) / "Game.dll"
        sdk = ROOT / "tools/dotnet-sdk"
        compiler = next((sdk / "sdk").glob("*/Roslyn/bincore/csc.dll"))
        source = Path(cls.assembly_temp.name) / "Economy.cs"
        source.write_text(SOURCE, encoding="utf-8")
        config = Path(cls.assembly_temp.name) / "Config.cs"
        config.write_text("namespace JutsuGamesConfig.Runtime { public class Config {} }", encoding="utf-8")
        reference = ROOT / "modpack/deps/ref472/build/.NETFramework/v4.7.2/mscorlib.dll"
        result = subprocess.run([str(sdk / "dotnet.exe"), str(compiler), "/noconfig", "/nostdlib+",
            "/target:library", "/r:" + str(reference), "/out:" + str(cls.native), str(source), str(config)],
            capture_output=True, text=True, encoding="utf-8", errors="replace")
        if result.returncode:
            cls.assembly_temp.cleanup()
            raise AssertionError(result.stdout + result.stderr)

    @classmethod
    def tearDownClass(cls):
        cls.assembly_temp.cleanup()

    def setUp(self):
        spec = importlib.util.spec_from_file_location("audit_extract_fields", ROOT / "modpack/tools/extract_fields.py")
        self.extractor = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(self.extractor)
        self.temp = tempfile.TemporaryDirectory(prefix="ifz-field-index-")
        self.root = Path(self.temp.name)
        self.corpus = self.root / "decompiled"
        source = self.corpus / "Game/Gameplay/EconomyConfig.cs"
        source.parent.mkdir(parents=True)
        source.write_text(SOURCE, encoding="utf-8")
        self.managed = self.root / "managed"
        self.managed.mkdir()
        (self.managed / "Game.dll").write_bytes(self.native.read_bytes())
        self.output = self.root / "fields.json"

    def tearDown(self):
        self.temp.cleanup()

    def generate(self):
        with mock.patch.multiple(self.extractor, DEC=self.corpus, OUT=self.output,
                                 MANAGED=self.managed, create=True), contextlib.redirect_stdout(io.StringIO()):
            self.extractor.main()
        return json.loads(self.output.read_text(encoding="utf-8"))

    def validate_collection_override(self, presets, entry, field):
        targets = self.root / "preset-targets"
        targets.mkdir()
        (targets / "UpdateFrameProvider.cs").write_text("MaxFrames", encoding="utf-8")
        (targets / "Movement.cs").write_text("void Repath()", encoding="utf-8")
        (targets / "SwarmSpawner.cs").write_text(
            "void OnHourChanged() void SpawnSwarm()", encoding="utf-8")
        target_lists = {name: [] for name, value in vars(presets).items()
                        if name.endswith("_TARGETS") and isinstance(value, (list, tuple))}
        override = ("gameplay", "Gameplay.EconomyConfig", field, "set", 1, "fixture")
        with mock.patch.multiple(presets, DEC=targets, PATCHES=[], FRAME_SKIPS=[],
                                 OVERRIDES=[override], **target_lists):
            return presets.validate({"Gameplay.EconomyConfig": entry})

    def test_only_the_actual_owner_fields_enter_the_config_index(self):
        fields = self.generate()["Gameplay.EconomyConfig"]["fields"]
        self.assertEqual([field["name"] for field in fields], ["Outer", "Calculated", "workers", "workerRows"])
        self.assertEqual(fields[0]["type"], "float")
        self.assertEqual(fields[0]["access"], "public")

    def test_corpus_without_a_current_assembly_cannot_replace_current_types(self):
        old = self.corpus / "OldGame/Gameplay/EconomyConfig.cs"
        old.parent.mkdir(parents=True)
        old.write_text("namespace Gameplay; public class EconomyConfig : Config {\n public int Obsolete;\n}", encoding="utf-8")
        entry = self.generate()["Gameplay.EconomyConfig"]
        self.assertEqual(entry["file"], "Game/Gameplay/EconomyConfig.cs")
        self.assertNotIn("Obsolete", [field["name"] for field in entry["fields"]])

    def test_corrupt_current_assembly_rejects_before_replacing_the_old_index(self):
        self.output.write_bytes(b"existing index preserved")
        (self.managed / "Game.dll").write_bytes(b"invalid managed assembly")
        with self.assertRaises((SystemExit, ValueError)):
            self.generate()
        self.assertEqual(self.output.read_bytes(), b"existing index preserved")

    def test_empty_corpus_cannot_erase_the_existing_index(self):
        self.output.write_bytes(b"existing index preserved")
        for source in self.corpus.rglob("*.cs"):
            source.unlink()
        with self.assertRaises(SystemExit):
            self.generate()
        self.assertEqual(self.output.read_bytes(), b"existing index preserved")

    def test_collection_members_remain_available_under_their_actual_owner(self):
        entry = self.generate()["Gameplay.EconomyConfig"]
        self.assertEqual(entry.get("collection_fields", {}).get("workerRows"),
                         ["NestedOnly", "Hidden", "Outer"])
        spec = importlib.util.spec_from_file_location("audit_field_presets", ROOT / "modpack/tools/build_presets.py")
        presets = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(presets)
        errors = self.validate_collection_override(presets, entry, "workerRows[].NestedOnly")
        self.assertFalse(any("workerRows[].NestedOnly" in error for error in errors), errors)

    def test_a_plain_nested_struct_cannot_be_validated_as_a_collection(self):
        entry = self.generate()["Gameplay.EconomyConfig"]
        spec = importlib.util.spec_from_file_location("audit_noncollection_presets", ROOT / "modpack/tools/build_presets.py")
        presets = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(presets)
        errors = self.validate_collection_override(presets, entry, "workers[].Outer")
        self.assertEqual(errors, ["missing collection element field: Gameplay.EconomyConfig.workers[].Outer"])


if __name__ == "__main__":
    unittest.main()
