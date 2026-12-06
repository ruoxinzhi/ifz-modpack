"""Real tool boundaries: isolated game trees and loopback HTTP only."""
import ctypes
import importlib.util
import json
import os
import socket
import subprocess
import sys
import tempfile
import threading
import unittest
from email.message import Message
from http.server import ThreadingHTTPServer
from pathlib import Path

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


class LogGateBoundaries(unittest.TestCase):
    def test_host_without_listener_must_return_failed_gate(self):
        version = load("audit_log", "modpack/tools/check_live_log.py").SOURCE_VERSION
        with tempfile.TemporaryDirectory(prefix="ifz-audit-log-") as temporary:
            path = Path(temporary) / "IFZ.ModPack.log"
            path.write_text("bootstrap: IFZ.ModPack " + version + "\nnpc ai layer armed\n", encoding="utf-8")
            result = subprocess.run([sys.executable, str(ROOT / "modpack/tools/check_live_log.py"),
                                     "--log", str(path), "--role", "host"], capture_output=True)
            self.assertNotEqual(result.returncode, 0, result.stdout.decode("utf-8", "replace"))


if __name__ == "__main__":
    unittest.main()
