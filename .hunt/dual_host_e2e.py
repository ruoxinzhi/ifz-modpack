"""跨两台服务器的中继分流验证。

模拟房主在 A、B 两台各预留 2 个座位，然后看：
  - 两台的 /api/relay 是否各自正确报告空位；
  - 客人占掉 A 的一个座位后，按「空位多的优先」应该排到 B；
  - 隧道里真能过数据；
  - 关掉 A 的房主，B 不受影响（主备不成立、两台是独立的）。
"""
import json
import socket
import sys
import time
import urllib.request

A = ("sg-sgp12.tryaltare.ai", 31531)
B = ("se3.nodaroo.fun", 26055)
ROOM = "DUAL23"   # 字符集去掉了 O/0/I/1，用它们换来的码会被服务端判成 bad room code
fails = []


def check(name, ok, detail=""):
    print(("PASS  " if ok else "FAIL  ") + name + ("" if ok else " | " + str(detail)))
    if not ok:
        fails.append(name)


def connect(server, role):
    host, port = server
    s = socket.create_connection((host, port), timeout=15)
    s.sendall(("CONNECT /relay?room=%s&role=%s HTTP/1.1\r\nHost: relay\r\n\r\n"
               % (ROOM, role)).encode())
    resp = b""
    while b"\r\n\r\n" not in resp:
        chunk = s.recv(1024)
        if not chunk:
            break
        resp += chunk
    return s, resp.split(b"\r\n")[0].decode()


def stats(server):
    host, port = server
    url = "http://%s:%d/api/relay?room=%s" % (host, port, ROOM)
    return json.loads(urllib.request.urlopen(url, timeout=15).read().decode())


try:
    a_hosts = []
    b_hosts = []
    for i in range(2):
        s, line = connect(A, "host")
        check("A host seat %d" % i, "200" in line, line)
        a_hosts.append(s)
    for i in range(2):
        s, line = connect(B, "host")
        check("B host seat %d" % i, "200" in line, line)
        b_hosts.append(s)

    sa, sb = stats(A), stats(B)
    check("A reports its own two seats", sa.get("free") == 2, sa)
    check("B reports its own two seats", sb.get("free") == 2, sb)
    check("both hosts advertise the same room code", sa.get("room") == sb.get("room") == ROOM,
          (sa.get("room"), sb.get("room")))

    guest_a, line = connect(A, "guest")
    check("a guest pairs on A", "200" in line, line)
    time.sleep(0.4)
    sa, sb = stats(A), stats(B)
    check("A is down to one free seat", sa.get("free") == 1, sa)
    check("B is untouched", sb.get("free") == 2, sb)
    check("the next guest is ranked to B", sb["free"] > sa["free"], (sa["free"], sb["free"]))

    payload = b"DUAL-HOST-0123456789"
    a_hosts[0].sendall(payload)
    a_hosts[0].settimeout(6)
    got = b""
    try:
        while len(got) < len(payload):
            chunk = guest_a.recv(len(payload) - len(got))
            if not chunk:
                break
            got += chunk
    except Exception as e:
        got = ("ERR " + str(e)).encode()
    check("bytes cross A's tunnel", got == payload, got)

    for s in a_hosts:
        try:
            s.close()
        except Exception:
            pass
    time.sleep(0.8)
    sa = stats(A)
    sb = stats(B)
    check("closing A's hosts clears A", sa.get("hosts") == 0, sa)
    check("B survives A going away", sb.get("hosts") == 2 and sb.get("free") == 2, sb)

    for s in b_hosts:
        try:
            s.close()
        except Exception:
            pass
finally:
    print("RESULT", "PASS" if not fails else "FAIL " + ", ".join(fails))
    sys.exit(0 if not fails else 1)
