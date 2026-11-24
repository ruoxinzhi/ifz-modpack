"""服务端座位与空位查询的端到端测试。

在一台机器的临时端口上跑，不动生产实例。
验证：4 个座位、第 5 条 host 被拒、客人按座位配对、空位数随配对变化、
座位满了第 5 个客人被拒、房主退出后房间消失。
"""
import json
import socket
import sys
import time
import urllib.request

HOST = "127.0.0.1"
PORT = int(sys.argv[1]) if len(sys.argv) > 1 else 31599
ROOM = "TEST99"
fails = []


def check(name, ok, detail=""):
    print(("PASS  " if ok else "FAIL  ") + name + ("" if ok else " | " + str(detail)))
    if not ok:
        fails.append(name)


def connect(role):
    s = socket.create_connection((HOST, PORT), timeout=10)
    s.sendall(("CONNECT /relay?room=%s&role=%s HTTP/1.1\r\nHost: relay\r\n\r\n"
               % (ROOM, role)).encode())
    resp = b""
    while b"\r\n\r\n" not in resp:
        chunk = s.recv(1024)
        if not chunk:
            break
        resp += chunk
    return s, resp.split(b"\r\n")[0].decode()


def stats():
    url = "http://%s:%d/api/relay?room=%s" % (HOST, PORT, ROOM)
    return json.loads(urllib.request.urlopen(url, timeout=5).read().decode())


hosts = []
for i in range(4):
    sock, line = connect("host")
    check("host seat %d accepted" % i, "200" in line, line)
    hosts.append(sock)

st = stats()
check("four seats are advertised", st.get("seats") == 4, st)
check("all four are free", st.get("free") == 4 and st.get("guests") == 0, st)

sock, line = connect("host")
check("a fifth host tunnel is refused", "409" in line, line)
sock.close()

guests = []
for i in range(2):
    sock, line = connect("guest")
    check("guest %d paired" % i, "200" in line, line)
    guests.append(sock)

time.sleep(0.4)
st = stats()
check("two seats now taken", st.get("free") == 2 and st.get("guests") == 2, st)

for i in range(2):
    sock, line = connect("guest")
    check("guest %d paired" % (i + 2), "200" in line, line)
    guests.append(sock)

time.sleep(0.4)
st = stats()
check("the room reports full", st.get("free") == 0 and st.get("guests") == 4, st)

sock, line = connect("guest")
check("a fifth guest is refused", "404" in line, line)
sock.close()

# 数据确实在这条配对上走
payload = b"HELLO-RELAY-0123456789"
hosts[0].sendall(payload)
got = b""
hosts[0].settimeout(5)
try:
    while len(got) < len(payload):
        chunk = guests[0].recv(len(payload) - len(got))
        if not chunk:
            break
        got += chunk
except Exception as e:
    got = ("ERR " + str(e)).encode()
check("bytes cross the paired tunnel", got == payload, got)

for s in guests + hosts:
    try:
        s.close()
    except Exception:
        pass

time.sleep(0.6)
st = stats()
check("closing the host clears the room", st.get("hosts") == 0, st)

print("RESULT", "PASS" if not fails else "FAIL " + ", ".join(fails))
sys.exit(0 if not fails else 1)
