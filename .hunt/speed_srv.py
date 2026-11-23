import time
import urllib.request

UA = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120 Safari/537.36"


def report(label, moved, dt):
    if dt <= 0:
        print("%s zero-time" % label, flush=True)
        return
    print("%s ok bytes=%d sec=%.2f MBps=%.2f Mbps=%.2f"
          % (label, moved, dt, moved / 1048576.0 / dt, moved * 8 / 1e6 / dt),
          flush=True)


def get(url, label, timeout=45):
    t0 = time.time()
    try:
        req = urllib.request.Request(url)
        req.add_header("User-Agent", UA)
        req.add_header("Accept", "*/*")
        total = 0
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            while True:
                chunk = resp.read(65536)
                if not chunk:
                    break
                total += len(chunk)
        report(label, total, time.time() - t0)
    except Exception as e:
        print("%s ERR %.2fs %s: %s" % (label, time.time() - t0, type(e).__name__, e),
              flush=True)


def post(url, label, size, timeout=45):
    t0 = time.time()
    try:
        req = urllib.request.Request(url, data=b"x" * size, method="POST")
        req.add_header("User-Agent", UA)
        req.add_header("Content-Type", "application/octet-stream")
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            resp.read()
        report(label, size, time.time() - t0)
    except Exception as e:
        print("%s ERR %.2fs %s: %s" % (label, time.time() - t0, type(e).__name__, e),
              flush=True)


get("https://speed.cloudflare.com/__down?bytes=10000000", "cf_down10MB")
post("https://speed.cloudflare.com/__up", "cf_up5MB", 5 * 1024 * 1024)
get("https://speed.hetzner.de/10MB.bin", "hetzner_down10MB")
