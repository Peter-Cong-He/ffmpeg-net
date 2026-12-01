#!/usr/bin/env python3
"""Download a file over HTTPS with redirect following (uses Python's OpenSSL stack).

Schannel on this machine is broken (SEC_E_NO_CREDENTIALS), so curl/.NET fail while
Python (OpenSSL + certifi) works. Used only to fetch prebuilt FFmpeg shared builds.
"""
import os
import sys
import urllib.request

def main() -> int:
    if len(sys.argv) != 3:
        print("usage: download_ffmpeg.py <url> <outfile>", file=sys.stderr)
        return 2
    url, out = sys.argv[1], sys.argv[2]
    os.makedirs(os.path.dirname(os.path.abspath(out)), exist_ok=True)
    req = urllib.request.Request(url, headers={"User-Agent": "dsh-agent/1.0"})
    tmp = out + ".part"
    with urllib.request.urlopen(req, timeout=60) as r, open(tmp, "wb") as f:
        total = int(r.headers.get("Content-Length") or 0)
        done = 0
        last = -1
        while True:
            chunk = r.read(1 << 20)
            if not chunk:
                break
            f.write(chunk)
            done += len(chunk)
            pct = int(done * 100 / total) if total else 0
            if pct // 5 != last // 5:
                print(f"{pct}% {done/1048576:.1f}MB / {total/1048576:.1f}MB", flush=True)
                last = pct
    os.replace(tmp, out)
    print(f"DONE {out} {os.path.getsize(out)} bytes")
    return 0

if __name__ == "__main__":
    raise SystemExit(main())
