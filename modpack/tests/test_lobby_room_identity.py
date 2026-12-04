import importlib.util
import json
import tempfile
import threading
import unittest
import urllib.error
import urllib.request
from http.server import ThreadingHTTPServer
from pathlib import Path


class LobbyRoomIdentity(unittest.TestCase):
    def setUp(self):
        spec = importlib.util.spec_from_file_location(
            "isolated_lobby", Path(__file__).resolve().parents[1] / "tools" / "lobby_server.py")
        self.lobby = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(self.lobby)
        self.temp = tempfile.TemporaryDirectory()
        self.lobby.DATA = str(Path(self.temp.name) / "rooms.json")
        self.server = ThreadingHTTPServer(("127.0.0.1", 0), self.lobby.Handler)
        self.worker = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.worker.start()
        self.url = "http://127.0.0.1:" + str(self.server.server_port)

    def tearDown(self):
        self.server.shutdown()
        self.server.server_close()
        self.worker.join()
        self.temp.cleanup()

    def request(self, path, payload=None):
        request = urllib.request.Request(self.url + path,
            data=None if payload is None else json.dumps(payload).encode("utf-8"),
            headers={"Content-Type": "application/json"})
        try:
            with urllib.request.urlopen(request, timeout=3) as response:
                return response.status, json.load(response)
        except urllib.error.HTTPError as response:
            return response.code, json.load(response)

    def test_registration_search_and_restart_preserve_both_identities(self):
        status, first = self.request("/api/room", {"name": "same host", "port": 7777,
            "world_id": "a" * 32, "room_id": "b" * 32, "relay": "ABC234"})
        self.assertEqual(status, 200)
        self.request("/api/room", {"name": "same host", "port": 7777,
            "world_id": "c" * 32, "room_id": "d" * 32, "relay": "DEF234"})
        self.lobby._rooms.clear()
        self.lobby._load()
        status, listing = self.request("/api/rooms")
        self.assertEqual(status, 200)
        pairs = {(r.get("world_id"), r.get("room_id")) for r in listing["rooms"]}
        self.assertEqual(pairs, {("a" * 32, "b" * 32), ("c" * 32, "d" * 32)})
        self.assertNotIn("token", json.dumps(listing))
        self.assertTrue(first["token"])

    def test_malformed_or_half_identity_is_rejected_without_registering(self):
        for world, room in [("a" * 33, "b" * 32), ([], "b" * 32), ("a" * 32, ""),
                            ("", "b" * 32), ("x" * 32, "b" * 32)]:
            status, _ = self.request("/api/room", {"name": "bad", "port": 7777,
                "world_id": world, "room_id": room})
            self.assertEqual(status, 400)
        self.assertEqual(self.lobby._rooms, {})

    def test_legacy_registration_without_identity_remains_available(self):
        status, _ = self.request("/api/room", {"name": "legacy", "port": 7778})
        self.assertEqual(status, 200)
        _, listing = self.request("/api/rooms")
        self.assertEqual(len(listing["rooms"]), 1)


if __name__ == "__main__":
    unittest.main()
