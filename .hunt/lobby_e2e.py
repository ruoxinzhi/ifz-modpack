import json
import urllib.request

BASE = "http://127.0.0.1:31531"


def call(url, data=None, method=None):
    body = json.dumps(data).encode("utf-8") if data is not None else None
    req = urllib.request.Request(url, data=body,
                                 method=method or ("POST" if body else "GET"))
    req.add_header("Content-Type", "application/json")
    with urllib.request.urlopen(req, timeout=5) as resp:
        return json.loads(resp.read().decode("utf-8"))


reg = call(BASE + "/api/room", {
    "name": "steamtest", "port": 7777, "players": 1,
    "steam": "76561198000000000", "ip": "1.2.3.4",
})
print("REG", json.dumps(reg, ensure_ascii=False))

found = call(BASE + "/api/rooms?q=steamtest")
print("SEARCH", json.dumps(found, ensure_ascii=False))

roundtrip = False
for r in found.get("rooms", []):
    if r.get("code") == reg.get("code"):
        roundtrip = r.get("steam") == "76561198000000000"
print("STEAM_ROUNDTRIP", "PASS" if roundtrip else "FAIL")

bad = call(BASE + "/api/room", {
    "name": "bads", "port": 7777, "players": 1,
    "steam": "not-a-steam-id", "ip": "1.2.3.5",
})
badrow = [r for r in call(BASE + "/api/rooms?q=bads").get("rooms", [])
          if r.get("code") == bad.get("code")]
print("BAD_STEAM_DROPPED",
      "PASS" if badrow and badrow[0].get("steam") == "" else "FAIL")

print("DEL", json.dumps(call(
    BASE + "/api/room/" + reg["code"] + "?token=" + reg["token"],
    method="DELETE"), ensure_ascii=False))
print("DEL", json.dumps(call(
    BASE + "/api/room/" + bad["code"] + "?token=" + bad["token"],
    method="DELETE"), ensure_ascii=False))
