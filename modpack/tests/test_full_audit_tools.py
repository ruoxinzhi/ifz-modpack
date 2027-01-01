"""Real tool boundaries: isolated game trees and loopback HTTP only."""
import ctypes
import hashlib
import importlib.util
import json
import os
import shutil
import socket
import subprocess
import sys
import tempfile
import threading
import unittest
import zipfile
from unittest import mock
from email.message import Message
from http.server import ThreadingHTTPServer
from pathlib import Path
from types import SimpleNamespace

ROOT = Path(__file__).resolve().parents[2]


def load(name, relative):
    spec = importlib.util.spec_from_file_location(name, ROOT / relative)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


class ReleaseInstallerFailures(unittest.TestCase):
    def setUp(self):
        self.fixture = load("release_fixture", "modpack/install/selftest_release.py")
        self.temp = tempfile.TemporaryDirectory(prefix="ifz-audit-release-")
        self.root = Path(self.temp.name)
        self.game = self.fixture.make_game(self.root)
        self.pkg = self.fixture.make_package(self.root)
        self.script = self.pkg / "install.ps1"
        self.data = self.game / self.fixture.DATA_NAME

    def tearDown(self):
        self.temp.cleanup()

    def invoke(self, *args):
        return self.fixture.ps(self.script, "-GamePath", str(self.game), *args)

    def test_missing_config_is_rejected_before_any_game_write(self):
        (self.pkg / "modpack.json").unlink()
        before = self.fixture.tree(self.game)
        code, output = self.invoke()
        self.assertNotEqual(code, 0, output)
        self.assertEqual(self.fixture.tree(self.game), before)

    def test_misaligned_boot_arrays_are_rejected_before_any_game_write(self):
        (self.data / "ScriptingAssemblies.json").write_text(
            json.dumps({"names": ["Ifz.dll"], "types": []}), encoding="utf-8")
        before = self.fixture.tree(self.game)
        code, output = self.invoke()
        self.assertNotEqual(code, 0, output)
        self.assertEqual(self.fixture.tree(self.game), before)

    def test_uninstall_dry_run_preserves_the_complete_installed_tree(self):
        code, output = self.invoke()
        self.assertEqual(code, 0, output)
        before = self.fixture.tree(self.game)
        code, output = self.invoke("-Uninstall", "-DryRun")
        self.assertEqual(code, 0, output)
        self.assertEqual(self.fixture.tree(self.game), before)

    def test_invalid_restore_backup_rejects_uninstall_without_mutation(self):
        code, output = self.invoke()
        self.assertEqual(code, 0, output)
        (self.data / "RuntimeInitializeOnLoads.json.ifz-backup").write_text(
            "{invalid", encoding="utf-8")
        before = self.fixture.tree(self.game)
        code, output = self.invoke("-Uninstall")
        self.assertNotEqual(code, 0, output)
        self.assertEqual(self.fixture.tree(self.game), before)

    def test_preexisting_mod_assembly_survives_install_reinstall_and_uninstall(self):
        old = self.data / "Managed" / "IFZ.ModPack.dll"
        old.write_bytes(b"previous independent mod installation")
        for args in [(), (), ("-Uninstall",)]:
            code, output = self.invoke(*args)
            self.assertEqual(code, 0, output)
        self.assertTrue(old.is_file())
        self.assertEqual(old.read_bytes(), b"previous independent mod installation")

    def test_reinstall_retains_preexisting_startup_registrations(self):
        for name in ("IFZ.ModPack.dll", "0Harmony.dll"):
            (self.data / "Managed" / name).write_bytes(b"previous installation")
        sa_path = self.data / "ScriptingAssemblies.json"
        sa = json.loads(sa_path.read_bytes())
        sa["names"].extend(["IFZ.ModPack.dll", "0Harmony.dll"])
        sa["types"].extend([16, 16])
        sa_path.write_text(json.dumps(sa), encoding="utf-8")
        init_path = self.data / "RuntimeInitializeOnLoads.json"
        init = json.loads(init_path.read_bytes())
        init["root"].append({"assemblyName": "IFZ.ModPack", "nameSpace": "IFZ.ModPack",
                            "className": "ModPackBootstrap", "methodName": "Init", "loadTypes": 0,
                            "isUnityClass": False})
        init_path.write_text(json.dumps(init), encoding="utf-8")
        before = [self.fixture.sha(path) for path in (sa_path, init_path)]
        for args in [(), (), ("-Uninstall",)]:
            code, output = self.invoke(*args)
            self.assertEqual(code, 0, output)
        self.assertEqual([self.fixture.sha(path) for path in (sa_path, init_path)], before)

    def test_uninstall_preserves_other_mods_registered_after_installation(self):
        code, output = self.invoke()
        self.assertEqual(code, 0, output)
        sa_path = self.data / "ScriptingAssemblies.json"
        sa = json.loads(sa_path.read_text(encoding="utf-8-sig"))
        sa["names"].append("ThirdParty.dll")
        sa["types"].append(16)
        sa_path.write_text(json.dumps(sa), encoding="utf-8")
        init_path = self.data / "RuntimeInitializeOnLoads.json"
        initializers = json.loads(init_path.read_text(encoding="utf-8-sig"))
        initializers["root"].append({"assemblyName": "ThirdParty", "methodName": "Init"})
        init_path.write_text(json.dumps(initializers), encoding="utf-8")
        code, output = self.invoke("-Uninstall")
        self.assertEqual(code, 0, output)
        self.assertIn("ThirdParty.dll", self.fixture.names(self.data))
        self.assertNotIn("IFZ.ModPack.dll", self.fixture.names(self.data))
        restored = json.loads(init_path.read_text(encoding="utf-8-sig"))["root"]
        self.assertTrue(any(entry.get("assemblyName") == "ThirdParty" for entry in restored))

    def test_second_install_cycle_uses_the_new_game_manifest_as_its_baseline(self):
        for args in [(), ("-Uninstall",)]:
            code, output = self.invoke(*args)
            self.assertEqual(code, 0, output)
        sa_path = self.data / "ScriptingAssemblies.json"
        sa = json.loads(sa_path.read_text(encoding="utf-8-sig"))
        sa["names"].append("NewNativeModule.dll")
        sa["types"].append(16)
        sa_path.write_text(json.dumps(sa), encoding="utf-8")
        before = sa_path.read_bytes()
        for args in [(), ("-Uninstall",)]:
            code, output = self.invoke(*args)
            self.assertEqual(code, 0, output)
        self.assertEqual(sa_path.read_bytes(), before)

    def test_literal_brackets_and_spaces_in_game_and_package_paths(self):
        special = self.root / "player [1] ! path"
        self.game = self.fixture.make_game(special)
        self.pkg = self.fixture.make_package(special)
        self.script = self.pkg / "install.ps1"
        self.data = self.game / self.fixture.DATA_NAME
        original = (self.data / "ScriptingAssemblies.json").read_bytes()
        for args in [(), ("-Uninstall",)]:
            code, output = self.invoke(*args)
            self.assertEqual(code, 0, output)
        self.assertEqual((self.data / "ScriptingAssemblies.json").read_bytes(), original)

    @unittest.skipUnless(os.name == "nt", "Windows installer sharing boundary")
    def test_late_locked_boot_write_rolls_back_earlier_install_changes(self):
        kernel = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel.CreateFileW.argtypes = [ctypes.c_wchar_p, ctypes.c_uint32, ctypes.c_uint32,
                                      ctypes.c_void_p, ctypes.c_uint32, ctypes.c_uint32, ctypes.c_void_p]
        kernel.CreateFileW.restype = ctypes.c_void_p
        kernel.CloseHandle.argtypes = [ctypes.c_void_p]
        handle = kernel.CreateFileW(str(self.data / "RuntimeInitializeOnLoads.json"),
                                    0x80000000, 1, None, 3, 0x80, None)
        self.assertNotEqual(handle, ctypes.c_void_p(-1).value)
        try:
            before = self.fixture.tree(self.game)
            code, output = self.invoke()
            self.assertNotEqual(code, 0, output)
            self.assertEqual(self.fixture.tree(self.game), before)
        finally:
            kernel.CloseHandle(handle)


class LobbyToolBoundaries(unittest.TestCase):
    def setUp(self):
        self.lobby = load("audit_lobby", "modpack/tools/lobby_server.py")
        self.temp = tempfile.TemporaryDirectory(prefix="ifz-audit-lobby-")
        self.lobby.DATA = str(Path(self.temp.name) / "rooms.json")
        self.lobby.TELEMETRY_DIR = str(Path(self.temp.name) / "telemetry")

    def tearDown(self):
        self.temp.cleanup()

    def test_direct_peer_cannot_spoof_registration_and_rate_limit_identity(self):
        handler = object.__new__(self.lobby.Handler)
        handler.client_address = ("203.0.113.24", 3333)
        handler.headers = Message()
        handler.headers["CF-Connecting-IP"] = "198.51.100.1"
        handler.headers["X-Forwarded-For"] = "198.51.100.2"
        self.assertEqual(handler._origin_ip({"ip": "198.51.100.3"}), "203.0.113.24")

    def test_loopback_tunnel_keeps_valid_forwarded_ipv4_and_ipv6(self):
        handler = object.__new__(self.lobby.Handler)
        handler.client_address = ("127.0.0.1", 3333)
        handler.headers = Message()
        handler.headers["CF-Connecting-IP"] = "2001:db8::10"
        self.assertEqual(handler._origin_ip({}), "2001:db8::10")

    def test_malformed_telemetry_is_rejected_before_poisoning_summary(self):
        self.lobby.TELEMETRY_PER_MIN = 100
        server = ThreadingHTTPServer(("127.0.0.1", 0), self.lobby.Handler)
        server.daemon_threads = True
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        import urllib.error
        import urllib.request
        try:
            for malformed in [{"env": ["bad"], "events": []},
                              {"env": {}, "events": [7]},
                              {"env": {"net": [1]}, "events": []},
                              {"env": {}, "events": [{"cat": "net", "ev": "drop", "f": [1]}]}]:
                malformed["session"] = "abcdef0123456789"
                request = urllib.request.Request(
                    "http://127.0.0.1:%d/api/telemetry" % server.server_port,
                    data=json.dumps(malformed).encode("utf-8"),
                    headers={"Content-Type": "application/json"})
                try:
                    with urllib.request.urlopen(request, timeout=3) as response:
                        status = response.status
                except urllib.error.HTTPError as response:
                    status = response.code
                self.assertEqual(status, 400, malformed)
            self.assertEqual(self.lobby._tel_summary(1)["events"], 0)
            self.assertFalse(list(Path(self.lobby.TELEMETRY_DIR).rglob("*.jsonl")))
        finally:
            server.shutdown()
            server.server_close()
            worker.join(3)

    def test_relay_half_close_does_not_truncate_a_reply_or_wait_forever(self):
        for reply in (True, False):
            host, sender = socket.socketpair()
            guest, receiver = socket.socketpair()
            with host, sender, guest, receiver:
                sender.settimeout(3)
                receiver.settimeout(3)
                left = self.lobby.RelayPeer(host, ("127.0.0.1", 1), "host", "ABC234")
                right = self.lobby.RelayPeer(guest, ("127.0.0.1", 2), "guest", "ABC234")
                self.lobby._relay_pair(left, right)
                pumps = [threading.Thread(target=self.lobby._relay_pump, args=pair, daemon=True)
                         for pair in [(left, right), (right, left)]]
                for pump in pumps:
                    pump.start()
                sender.shutdown(socket.SHUT_WR)
                self.assertEqual(receiver.recv(1), b"")
                if reply:
                    receiver.sendall(b"!")
                    receiver.shutdown(socket.SHUT_WR)
                    self.assertEqual(sender.recv(1), b"!")
                self.assertEqual(sender.recv(1), b"")
                for pump in pumps:
                    pump.join(2)
                    self.assertFalse(pump.is_alive())

    def test_two_simultaneous_guests_cannot_pair_the_same_host_tunnel(self):
        lobby = self.lobby
        host_socket, host_client = socket.socketpair()
        host = lobby.RelayPeer(host_socket, ("127.0.0.1", 0), "host", "ABC234")
        host.accepted = True
        lobby._relay_rooms["ABC234"] = {"hosts": [host], "pairs": [], "created": lobby._now()}
        entered, release = threading.Event(), threading.Event()
        original = lobby._relay_pair
        calls = []
        def delayed_pair(h, g):
            calls.append(g)
            if len(calls) == 1:
                entered.set()
                release.wait(3)
            original(h, g)
        lobby._relay_pair = delayed_pair
        server = ThreadingHTTPServer(("127.0.0.1", 0), lobby.Handler)
        server.daemon_threads = True
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        clients, results = [], []
        def guest():
            client = socket.create_connection(("127.0.0.1", server.server_port), timeout=4)
            clients.append(client)
            client.sendall(b"CONNECT /relay?room=ABC234&role=guest HTTP/1.1\r\nHost: localhost\r\n\r\n")
            response = b""
            while b"\r\n\r\n" not in response:
                response += client.recv(4096)
            results.append(int(response.split(b" ")[1]))
        first = threading.Thread(target=guest)
        second = threading.Thread(target=guest)
        try:
            first.start()
            self.assertTrue(entered.wait(3), "first guest reached actual pairing boundary")
            second.start()
            second.join(0.15)
            release.set()
            first.join(4)
            second.join(4)
            self.assertEqual(sorted(results), [200, 404])
            self.assertEqual(len(calls), 1)
        finally:
            release.set()
            for client in clients:
                client.close()
            host.close_quiet()
            host_client.close()
            server.shutdown()
            server.server_close()
            worker.join(3)

    def test_existing_malformed_archive_cannot_break_summary_or_session_listing(self):
        folder = Path(self.lobby.TELEMETRY_DIR) / self.lobby._tel_day()
        folder.mkdir(parents=True)
        payloads = [[], {"env": [1], "events": []}, {"env": {}, "events": [7]},
                    {"env": {"mod": "1.3.6"}, "events": [{"cat": "audit", "ev": "valid"}]}]
        (folder / "abcdef0123456789.jsonl").write_text(
            "\n".join(json.dumps(p) for p in payloads) + "\n", encoding="utf-8")
        self.assertEqual(self.lobby._tel_summary(1)["events"], 1)
        self.assertEqual(self.lobby._admin_sessions(self.lobby._tel_day())[0]["events"], 1)
        self.assertEqual(self.lobby._tel_session(self.lobby._tel_day(), "abcdef0123456789")["total"], 1)

    def test_relay_room_limit_is_enforced_before_accepting_another_tunnel(self):
        self.lobby.MAX_ROOMS = 1
        self.lobby._relay_rooms["ABC234"] = {"hosts": [None], "pairs": [], "created": self.lobby._now()}
        server = ThreadingHTTPServer(("127.0.0.1", 0), self.lobby.Handler)
        server.daemon_threads = True
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        client = socket.create_connection(("127.0.0.1", server.server_port), timeout=3)
        try:
            client.sendall(b"CONNECT /relay?room=DEF234&role=host HTTP/1.1\r\nHost: localhost\r\n\r\n")
            response = b""
            while b"\r\n\r\n" not in response:
                response += client.recv(4096)
            self.assertEqual(int(response.split(b" ")[1]), 503)
            self.assertEqual(len(self.lobby._relay_rooms), 1)
        finally:
            client.close()
            server.shutdown()
            server.server_close()
            worker.join(3)


class LogGateBoundaries(unittest.TestCase):
    def test_host_without_listener_must_return_failed_gate(self):
        version = load("audit_log", "modpack/tools/check_live_log.py").SOURCE_VERSION
        with tempfile.TemporaryDirectory(prefix="ifz-audit-log-") as temporary:
            path = Path(temporary) / "IFZ.ModPack.log"
            path.write_text("bootstrap: IFZ.ModPack " + version + "\nnpc ai layer armed\n", encoding="utf-8")
            result = subprocess.run([sys.executable, str(ROOT / "modpack/tools/check_live_log.py"),
                                     "--log", str(path), "--role", "host"], capture_output=True)
            self.assertNotEqual(result.returncode, 0, result.stdout.decode("utf-8", "replace"))


class DeveloperInstallerBoundaries(unittest.TestCase):
    def setUp(self):
        self.installer = load("audit_installer", "modpack/install/install.py")
        self.temp = tempfile.TemporaryDirectory(prefix="ifz-audit-install-")
        self.game = Path(self.temp.name) / "game"
        self.p = self.installer.paths(self.game)
        self.p["mod_dir"].mkdir(parents=True)
        self.args = SimpleNamespace(game=self.game, bepinex=False, dry_run=False)

    def tearDown(self):
        self.temp.cleanup()

    def test_developer_uninstall_dry_run_never_deletes_files(self):
        owned = self.p["mod_dir"] / "installed.dll"
        owned.write_bytes(b"installed")
        self.installer.write_json(self.p["manifest"], {"actions": [
            {"dst": str(owned), "existed": False}]})
        self.args.dry_run = True
        self.installer.uninstall(self.args)
        self.assertTrue(owned.is_file(), "dry-run deleted the installed assembly")
        self.assertEqual(owned.read_bytes(), b"installed")
        self.assertTrue(self.p["manifest"].is_file())

    def test_bepinex_uninstall_preserves_user_settings_and_unrecorded_files(self):
        self.args.bepinex = True
        self.p["plugins"].mkdir(parents=True)
        owned = self.p["plugins"] / "IFZ.ModPack.dll"
        owned.write_bytes(b"installed")
        custom = self.p["plugins"] / "user-note.txt"
        custom.write_bytes(b"personal")
        config = self.p["mod_dir"] / "modpack.json"
        config.write_bytes(b"custom settings")
        self.installer.write_json(self.p["plugins_manifest"], {"actions": [
            {"dst": str(owned), "existed": False}]})
        self.installer.uninstall_bepinex(self.args)
        self.assertFalse(owned.exists())
        self.assertFalse(self.p["plugins_manifest"].exists())
        self.assertTrue(custom.is_file(), "uninstall deleted an unrecorded user file")
        self.assertTrue(config.is_file(), "uninstall deleted player settings")
        self.assertEqual(custom.read_bytes(), b"personal")
        self.assertEqual(config.read_bytes(), b"custom settings")

    def test_relocated_manifest_cannot_delete_the_previous_game_tree(self):
        outside = Path(self.temp.name) / "previous-game" / "IFZ.ModPack.dll"
        outside.parent.mkdir()
        outside.write_bytes(b"other game copy")
        self.installer.write_json(self.p["manifest"], {"actions": [
            {"dst": str(outside), "existed": False}]})
        with self.assertRaises(SystemExit):
            self.installer.uninstall(self.args)
        self.assertEqual(outside.read_bytes(), b"other game copy")
        self.assertTrue(self.p["manifest"].exists())

    def test_bepinex_accepts_the_standard_core_directory(self):
        framework = self.game / "BepInEx" / "core" / "BepInEx.dll"
        framework.parent.mkdir(parents=True)
        framework.write_bytes(b"framework fixture")
        self.p["doorstop"][0].write_bytes(b"doorstop fixture")
        self.installer.require_bepinex(self.p)

    def test_bepinex_reinstall_preserves_the_original_plugin_and_selected_profile(self):
        self.args.force = False
        self.args.profile = "hardcore"
        self.args.sync_config = False
        self.args.bepinex = True
        self.p["plugins"].mkdir(parents=True)
        original = self.p["plugins"] / "IFZ.ModPack.dll"
        original.write_bytes(b"previous independent plugin")
        core = self.p["bepinex_core"]
        core.parent.mkdir(parents=True, exist_ok=True)
        core.write_bytes(b"framework fixture")
        self.p["doorstop"][0].write_bytes(b"doorstop fixture")
        self.p["managed"].mkdir(parents=True)
        self.p["biomes"].mkdir(parents=True)
        self.p["scripting"].write_text('{"names":[],"types":[]}', encoding="utf-8")
        self.p["init"].write_text('{"root":[]}', encoding="utf-8")
        # Only the external compiler boundary is replaced; copy, transaction, profile,
        # receipt and uninstall all run through the real installer.
        with mock.patch.object(self.installer, "build_bepinex_adapter", return_value=b"MZ adapter fixture", create=True):
            self.installer.install(self.args)
            self.args.force = True
            self.installer.install(self.args)
        self.assertTrue((self.p["plugins"] / "IFZ.ModPack.BepInEx.dll").is_file())
        config = self.installer.read_json(self.p["mod_dir"] / "modpack.json")
        self.assertEqual(config, self.installer.read_json(self.installer.PROFILE_FILES["hardcore"]))
        self.installer.uninstall_bepinex(self.args)
        self.assertEqual(original.read_bytes(), b"previous independent plugin")
        self.assertFalse((self.p["plugins"] / "IFZ.ModPack.BepInEx.dll").exists())

    def test_bepinex_compiler_failure_leaves_game_unchanged(self):
        self.args.force = False
        self.args.profile = "complete"
        self.args.sync_config = False
        self.args.bepinex = True
        core = self.p["bepinex_core"]
        core.parent.mkdir(parents=True, exist_ok=True)
        core.write_bytes(b"framework fixture")
        self.p["doorstop"][0].write_bytes(b"doorstop fixture")
        self.p["managed"].mkdir(parents=True)
        self.p["biomes"].mkdir(parents=True)
        self.p["scripting"].write_text('{"names":[],"types":[]}', encoding="utf-8")
        self.p["init"].write_text('{"root":[]}', encoding="utf-8")
        def files():
            return {str(path.relative_to(self.game)): path.read_bytes()
                    for path in self.game.rglob("*") if path.is_file()}
        before = files()
        with mock.patch.object(self.installer, "build_bepinex_adapter", side_effect=SystemExit("compiler failed"), create=True):
            with self.assertRaises(SystemExit):
                self.installer.install(self.args)
        self.assertEqual(files(), before)


class BepInExBootstrapBoundary(unittest.TestCase):
    def test_installed_adapter_is_discoverable_and_invokes_bootstrap(self):
        installer = load("audit_bootstrap_installer", "modpack/install/install.py")
        fixtures = ROOT / "modpack/tests/fixtures/bepinex-loader"
        sdk = ROOT / "tools/dotnet-sdk"
        compiler = next((sdk / "sdk").glob("*/Roslyn/bincore/csc.dll"))
        refs = ROOT / "modpack/deps/ref472/build/.NETFramework/v4.7.2"
        with tempfile.TemporaryDirectory(prefix="ifz-audit-loader-") as temporary:
            root = Path(temporary)
            game = root / "player's [1] game"
            paths = installer.paths(game)
            paths["managed"].mkdir(parents=True)
            paths["biomes"].mkdir(parents=True)
            paths["bepinex_core"].parent.mkdir(parents=True)
            paths["doorstop"][0].write_bytes(b"doorstop fixture")
            paths["scripting"].write_text('{"names":[],"types":[]}', encoding="utf-8")
            paths["init"].write_text('{"root":[]}', encoding="utf-8")
            def compile_fixture(source, output, references=()):
                result = subprocess.run([str(sdk / "dotnet.exe"), str(compiler),
                    "/noconfig", "/nostdlib+", "/target:library", "/out:" + str(output),
                    "/r:" + str(refs / "mscorlib.dll"), "/r:" + str(refs / "System.dll")]
                    + ["/r:" + str(reference) for reference in references] + [str(fixtures / source)],
                    capture_output=True, text=True, encoding="utf-8", errors="replace")
                self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
            core = paths["managed"] / "UnityEngine.CoreModule.dll"
            compile_fixture("CoreModule.cs", core)
            compile_fixture("UnityEngine.cs", paths["managed"] / "UnityEngine.dll", [core])
            compile_fixture("BepInEx.cs", paths["bepinex_core"], [core])
            plugin = root / "IFZ.ModPack.dll"
            compile_fixture("ModPack.cs", plugin)
            args = SimpleNamespace(game=game, bepinex=True, dry_run=False, force=False,
                                   profile="complete", sync_config=False)
            with mock.patch.object(installer, "DLLS", [plugin, installer.DLLS[1]]):
                installer.install(args)
                result = subprocess.run(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass",
                    "-File", str(fixtures / "Probe.ps1"), "-GamePath", str(game),
                    "-PluginPath", str(paths["plugins"])], capture_output=True, text=True,
                    encoding="utf-8", errors="replace")
                self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
                self.assertIn("BOOTSTRAP: PASS version=9.8.7 calls=1", result.stdout)
                self.assertEqual(installer.verify_bepinex(args), 0)
            self.assertEqual(installer.read_json(paths["scripting"]), {"names": [], "types": []})
            self.assertEqual(installer.read_json(paths["init"]), {"root": []})


class ReleasePackagingBoundaries(unittest.TestCase):
    def setUp(self):
        self.builder = load("audit_release_builder", "modpack/tools/build_release.py")
        self.temp = tempfile.TemporaryDirectory(prefix="ifz-audit-package-")
        self.root = Path(self.temp.name)

    def tearDown(self):
        self.temp.cleanup()

    def test_worker_must_cover_exactly_the_verified_game_branches(self):
        version = self.builder.version()
        config = json.loads((ROOT / "cloudflare-lobby/wrangler.jsonc").read_text(encoding="utf-8"))
        self.assertEqual(set(self.builder.verify_worker_compatibility(version)["GAME_BUILD"].split(",")),
                         {"0.26.12.15 3 BETA", "0.26.12.2 14 BETA"})
        for builds in ("0.26.12.15 3 BETA", "0.26.12.2 14 BETA",
                       config["vars"]["GAME_BUILD"] + ",unknown"):
            config["vars"]["GAME_BUILD"] = builds
            with self.subTest(builds=builds), mock.patch.object(self.builder.json, "loads", return_value=config), \
                    self.assertRaises(SystemExit):
                self.builder.verify_worker_compatibility(version)

    def test_package_publishes_checksums_for_exact_zip_and_contained_plugin(self):
        version = self.builder.version()
        (self.root / "docs").mkdir()
        (self.root / "docs" / ("RELEASE-" + version + ".md")).write_text("notes", encoding="utf-8")
        with mock.patch.multiple(self.builder, ROOT=self.root, DIST=self.root / "dist"), \
                mock.patch.object(self.builder, "assembly_refs", return_value=["mscorlib", "0Harmony"]), \
                mock.patch.object(self.builder, "verify_tested_candidate"), \
                mock.patch.object(self.builder, "verify_worker_compatibility"), \
                mock.patch.object(self.builder, "verify_binary_version"), \
                mock.patch.object(sys, "argv", ["build_release.py", "--skip-build"]):
            self.assertEqual(self.builder.main(), 0)
        archive = self.root / "dist" / ("IFZ.ModPack-v" + version + ".zip")
        sums = archive.with_name("SHA256SUMS-v" + version + ".txt")
        with zipfile.ZipFile(archive) as package:
            self.assertEqual(sums.read_text(encoding="ascii").splitlines(), [
                hashlib.sha256(archive.read_bytes()).hexdigest() + "  " + archive.name,
                hashlib.sha256(package.read("IFZ.ModPack.dll")).hexdigest() + "  IFZ.ModPack.dll",
            ])

    def test_unreadable_assembly_references_cannot_approve_a_package(self):
        with self.assertRaises(SystemExit):
            self.builder.verify_dependencies(self.root / "missing.dll", ["IFZ.ModPack.dll"])

    def test_skip_build_rejects_an_unbound_or_uninspectable_stale_dll(self):
        fixture = load("stale_package_release_fixture", "modpack/install/selftest_release.py")
        package = fixture.make_package(self.root)
        version = self.builder.version()
        (self.root / "docs").mkdir()
        (self.root / ("docs/RELEASE-" + version + ".md")).write_text("release fixture", encoding="utf-8")
        dist = self.root / "dist"
        with mock.patch.multiple(self.builder, ROOT=self.root, DIST=dist, RELEASE_SRC=package,
                                 BIN=package / "IFZ.ModPack.dll", HARMONY=package / "0Harmony.dll",
                                 CFG=package / "modpack.json"), \
                mock.patch.object(self.builder, "assembly_refs", return_value=["mscorlib", "0Harmony"]), \
                mock.patch.object(self.builder, "verify_cloudflare_defaults", return_value=[]), \
                mock.patch.object(self.builder, "verify_tested_candidate", return_value={"candidate": True}, create=True), \
                mock.patch.object(sys, "argv", ["build_release.py", "--skip-build"]):
            with self.assertRaises(SystemExit):
                self.builder.main()
        self.assertFalse((dist / ("IFZ.ModPack-v" + version + ".zip")).exists())

    def test_skip_build_requires_a_fresh_successful_candidate_report(self):
        fixture = load("unverified_package_release_fixture", "modpack/install/selftest_release.py")
        package = fixture.make_package(self.root)
        version = self.builder.version()
        (self.root / "docs").mkdir()
        (self.root / ("docs/RELEASE-" + version + ".md")).write_text("release fixture", encoding="utf-8")
        dist = self.root / "dist"
        with mock.patch.multiple(self.builder, ROOT=self.root, DIST=dist, RELEASE_SRC=package,
                                 BIN=package / "IFZ.ModPack.dll", HARMONY=package / "0Harmony.dll",
                                 CFG=package / "modpack.json"), \
                mock.patch.object(self.builder, "assembly_refs", return_value=["mscorlib", "0Harmony"]), \
                mock.patch.object(self.builder, "verify_binary_version", return_value="1.3.7", create=True), \
                mock.patch.object(self.builder, "verify_cloudflare_defaults", return_value=[]), \
                mock.patch.object(sys, "argv", ["build_release.py", "--skip-build"]):
            with self.assertRaises(SystemExit):
                self.builder.main()
        self.assertFalse((dist / ("IFZ.ModPack-v" + version + ".zip")).exists())

    def test_reference_reader_accepts_literal_apostrophes_in_paths(self):
        folder = self.root / "player's [1] files"
        folder.mkdir()
        dll = folder / "0Harmony.dll"
        shutil.copy2(ROOT / "modpack/deps/harmony/lib/net472/0Harmony.dll", dll)
        references = self.builder.assembly_refs(dll)
        self.assertIsNotNone(references)
        self.assertIn("mscorlib", references)

    def test_failed_zip_creation_preserves_prior_delivery_and_unowned_stage(self):
        fixture = load("package_release_fixture", "modpack/install/selftest_release.py")
        package = fixture.make_package(self.root)
        version = self.builder.version()
        dist = self.root / "dist"
        dist.mkdir()
        archive = dist / ("IFZ.ModPack-v" + version + ".zip")
        archive.write_bytes(b"previous verified archive")
        bare = dist / "IFZ.ModPack.dll"
        bare.write_bytes(b"previous verified assembly")
        stage = dist / "stage"
        stage.mkdir()
        (stage / "keep.txt").write_bytes(b"another process owns this tree")
        docs = self.root / "docs"
        docs.mkdir()
        (docs / ("RELEASE-" + version + ".md")).write_text("release fixture", encoding="utf-8")
        with mock.patch.multiple(self.builder, ROOT=self.root, DIST=dist, RELEASE_SRC=package,
                                 BIN=package / "IFZ.ModPack.dll", HARMONY=package / "0Harmony.dll",
                                 CFG=package / "modpack.json"), \
                mock.patch.object(self.builder, "assembly_refs", return_value=["mscorlib", "0Harmony"]), \
                mock.patch.object(self.builder, "verify_binary_version", return_value="1.3.7", create=True), \
                mock.patch.object(self.builder, "verify_cloudflare_defaults", return_value=[]), \
                mock.patch.object(self.builder, "verify_tested_candidate", return_value={"candidate": True}, create=True), \
                mock.patch.object(sys, "argv", ["build_release.py", "--skip-build"]), \
                mock.patch.object(self.builder.zipfile, "ZipFile", side_effect=OSError("zip storage failed")):
            with self.assertRaises(OSError):
                self.builder.main()
        self.assertEqual(archive.read_bytes(), b"previous verified archive")
        self.assertEqual(bare.read_bytes(), b"previous verified assembly")
        self.assertTrue((stage / "keep.txt").is_file())
        self.assertEqual((stage / "keep.txt").read_bytes(), b"another process owns this tree")

    def test_failed_second_artifact_commit_restores_the_previous_pair(self):
        candidates = self.root / "candidates"
        candidates.mkdir()
        targets = []
        for name in ("release.zip", "IFZ.ModPack.dll"):
            candidate = candidates / name
            candidate.write_bytes(("new " + name).encode("ascii"))
            target = self.root / name
            target.write_bytes(("old " + name).encode("ascii"))
            targets.append((candidate, target))
        real_replace = os.replace
        def reject_bare(source, target):
            if Path(target) == targets[1][1]:
                raise OSError("destination DLL is locked")
            return real_replace(source, target)
        with mock.patch.object(self.builder.os, "replace", side_effect=reject_bare):
            with self.assertRaises(OSError):
                self.builder.commit_delivery(targets, candidates)
        self.assertEqual(targets[0][1].read_bytes(), b"old release.zip")
        self.assertEqual(targets[1][1].read_bytes(), b"old IFZ.ModPack.dll")

    def test_blocked_rollback_keeps_the_previous_archive_for_manual_recovery(self):
        candidates = self.root / "candidates"
        candidates.mkdir()
        archive = self.root / "release.zip"
        native = self.root / "native.zip"
        archive.write_bytes(b"previous verified archive")
        native.write_bytes(b"previous verified native")
        first = candidates / "release.zip"
        second = candidates / "native.zip"
        first.write_bytes(b"new archive")
        second.write_bytes(b"new native")
        backup = self.root / "backup"
        backup.mkdir()
        real_replace = os.replace
        archive_writes = []
        def block_second_and_restore(source, target):
            if Path(target) == native:
                raise OSError("native became locked")
            if Path(target) == archive:
                archive_writes.append(source)
                if len(archive_writes) > 1:
                    raise OSError("archive became locked during rollback")
            return real_replace(source, target)
        with mock.patch.object(self.builder.os, "replace", side_effect=block_second_and_restore):
            with self.assertRaises(RuntimeError):
                self.builder.commit_delivery([(first, archive), (second, native)], backup)
        recovery = list(backup.glob("previous-*"))
        self.assertEqual(len(recovery), 2, "both prior artifacts must remain recoverable")
        self.assertEqual((backup / "previous-0").read_bytes(), b"previous verified archive")
        self.assertEqual(native.read_bytes(), b"previous verified native")


class NetSetupBoundaries(unittest.TestCase):
    def setUp(self):
        self.setup = load("audit_net_setup", "modpack/tools/net_setup.py")
        self.temp = tempfile.TemporaryDirectory(prefix="ifz-audit-setup-")
        self.game = Path(self.temp.name)
        self.config = self.setup.config_path(self.game)
        self.config.parent.mkdir()
        self.config.write_bytes(b'{"Multiplayer":{"Enabled":false},"Gameplay":{"NightRaids":true}}')

    def tearDown(self):
        self.temp.cleanup()

    def test_bom_config_can_be_updated_without_losing_other_sections(self):
        self.config.write_bytes(b'\xef\xbb\xbf' + self.config.read_bytes())
        ok, message, _ = self.setup.apply(self.game, "host")
        self.assertTrue(ok, message)
        saved = json.loads(self.config.read_text(encoding="utf-8-sig"))
        self.assertTrue(saved["Multiplayer"]["Enabled"])
        self.assertEqual(saved["Gameplay"], {"NightRaids": True})

    def test_nonobject_config_is_rejected_without_exception_or_write(self):
        self.config.write_bytes(b'[]')
        ok, _, _ = self.setup.apply(self.game, "host")
        self.assertFalse(ok)
        self.assertEqual(self.config.read_bytes(), b'[]')

    def test_backup_failure_is_reported_and_preserves_config(self):
        before = self.config.read_bytes()
        with mock.patch.object(self.setup, "backup", side_effect=OSError("backup disk full")):
            ok, message, _ = self.setup.apply(self.game, "host")
        self.assertFalse(ok)
        self.assertIn("backup disk full", message)
        self.assertEqual(self.config.read_bytes(), before)

    def test_failed_atomic_replace_keeps_the_config_and_unrelated_tmp(self):
        before = self.config.read_bytes()
        unrelated = self.config.with_name(self.config.name + ".tmp")
        unrelated.write_bytes(b"another editor's pending write")
        with mock.patch.object(self.setup.os, "replace", side_effect=OSError("target is locked")):
            ok, message, _ = self.setup.apply(self.game, "host")
        self.assertFalse(ok)
        self.assertIn("target is locked", message)
        self.assertEqual(self.config.read_bytes(), before)
        self.assertEqual(unrelated.read_bytes(), b"another editor's pending write")
        self.assertEqual(list(self.config.parent.glob(".ifz-config-*")), [])

    def test_requested_launch_without_executable_returns_failure_exit(self):
        self.assertNotEqual(self.setup.main(["--game", str(self.game), "--role", "off", "--launch"]), 0)

    def test_rejected_process_start_is_reported_and_returns_failure_exit(self):
        (self.game / self.setup.EXE_NAME).write_bytes(b"fixture executable")
        with mock.patch.object(self.setup.subprocess, "Popen", side_effect=OSError("process start denied")):
            self.assertNotEqual(self.setup.main(["--game", str(self.game), "--role", "off", "--launch"]), 0)


@unittest.skipUnless(os.name == "nt", "Windows batch launcher")
class SetupLauncherBoundary(unittest.TestCase):
    def test_launcher_returns_the_real_wizard_failure_after_pause(self):
        with tempfile.TemporaryDirectory(prefix="ifz-setup-launcher-") as temporary:
            root = Path(temporary)
            launcher = root / "NET-SETUP.bat"
            shutil.copy2(ROOT / "NET-SETUP.bat", launcher)
            (root / "net_setup.py").write_text("import sys; sys.exit(7)", encoding="utf-8")
            result = subprocess.run([os.environ.get("COMSPEC", "cmd.exe"), "/d", "/c", str(launcher)],
                input=b"continue", capture_output=True, timeout=20)
            self.assertEqual(result.returncode, 7, (result.stdout + result.stderr).decode("utf-8", "replace"))


if __name__ == "__main__":
    unittest.main()
