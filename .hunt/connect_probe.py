import socket
import sys

HOST = "sg-sgp12.tryaltare.ai"
PORT = 31531

s = socket.create_connection((HOST, PORT), timeout=15)
s.sendall(b"CONNECT relay HTTP/1.1\r\nHost: relay\r\n\r\n")
resp = b""
while b"\r\n\r\n" not in resp:
    chunk = s.recv(1024)
    if not chunk:
        break
    resp += chunk
first = resp.split(b"\r\n")[0].decode("ascii", "replace")
print("STATUS", first)
if "200" not in first:
    s.close()
    sys.exit(1)
s.sendall(b"HELLO1234567890")
echo = b""
while len(echo) < 16:
    chunk = s.recv(16 - len(echo))
    if not chunk:
        break
    echo += chunk
print("ECHO", echo)
print("RESULT", "PASS" if echo == b"HELLO1234567890" else "FAIL")
s.close()
