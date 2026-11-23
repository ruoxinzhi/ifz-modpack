import socket
import time

HOST = "127.0.0.1"
PORT = 31531
ROOM = "TEST45"


def tunnel(role):
    s = socket.create_connection((HOST, PORT), timeout=10)
    s.sendall(("CONNECT /relay?room=%s&role=%s HTTP/1.1\r\nHost: relay\r\n\r\n"
               % (ROOM, role)).encode())
    resp = b""
    while b"\r\n\r\n" not in resp:
        c = s.recv(1024)
        if not c:
            break
        resp += c
    return s, resp.split(b"\r\n")[0].decode()


def rd(s, n, t=5):
    s.settimeout(t)
    b = b""
    while len(b) < n:
        c = s.recv(n - len(b))
        if not c:
            return b
        b += c
    return b


h0, s0 = tunnel("host")
h1, s1 = tunnel("host")
h2, s2 = tunnel("host")
h3, s3 = tunnel("host")
print("HOST0", s0)
print("HOST1", s1)
print("HOST2", s2)
print("HOST3", s3)

g1, gs1 = tunnel("guest")
g2, gs2 = tunnel("guest")
g3, gs3 = tunnel("guest")
g4, gs4 = tunnel("guest")
print("GUEST1", gs1)
print("GUEST2", gs2)
print("GUEST3", gs3)
print("GUEST4", gs4)

h0.sendall(b"H0TOG1")
h1.sendall(b"H1TOG2")
h2.sendall(b"H2TOG3")
print("H0_TO_G1", rd(g1, 6))
print("H1_TO_G2", rd(g2, 6))
print("H2_TO_G3", rd(g3, 6))
g1.sendall(b"G1TOH0")
print("G1_TO_H0", rd(h0, 6))

try:
    g2.settimeout(1.0)
    leak = g2.recv(16)
    print("LEAK", leak)
except socket.timeout:
    print("ISOLATED", "PASS")

h0.close()
time.sleep(0.4)
print("G1_AFTER_H0_CLOSE", rd(g1, 6, 3) or b"EOF")

for s in (h1, h2, h3, g1, g2, g3, g4):
    try:
        s.close()
    except Exception:
        pass
