#!/usr/bin/env python3
"""Fetch prebuilt FFmpeg shared builds from the FFmpeg-Builds releases.

Two modes:

  python tools/download_ffmpeg.py --resolve 9.1 [--tag latest] [--os win64]
      Print the browser_download_url of the matching asset. Exits 1 with the list of
      available versions when the requested one is absent (the "latest" release only
      keeps the two or three most recent lines, so hard-coding file names breaks).

  python tools/download_ffmpeg.py <url> <outfile>
      Download with redirect following and a progress line every ~5%.

Why Python at all: on some locked-down Windows machines the Schannel credential
store is broken (SEC_E_NO_CREDENTIALS), which makes curl.exe and .NET HttpClient
fail while Python's OpenSSL stack still works. Both modes are also callable from
CI, where either stack is fine.
"""
from __future__ import annotations

import http.client
import json
import os
import sys
import time
import urllib.request

API = "https://api.github.com/repos/FFmpeg-Builds/FFmpeg-Builds/releases/tags/{tag}"
USER_AGENT = {"User-Agent": "ffmpeg-net-fetch/1.0"}


def _get_json(url: str) -> dict:
    req = urllib.request.Request(url, headers=USER_AGENT)
    with urllib.request.urlopen(req, timeout=30) as response:
        return json.load(response)


def resolve(version: str, tag: str = "latest", os_name: str = "win64") -> str:
    """Return the download URL of `ffmpeg-<version>-latest-<os>-gpl-shared[-<version>].<ext>`."""
    release = _get_json(API.format(tag=tag))
    suffixes = (".zip", ".tar.xz")
    assets = [asset for asset in release.get("assets", []) if asset["name"].endswith(suffixes)]

    prefix = "ffmpeg-master-latest" if version == "master" else f"ffmpeg-n{version}-latest"
    for asset in assets:
        name = asset["name"]
        if not name.startswith(prefix):
            continue
        if os_name not in name or "gpl-shared" not in name:
            continue
        return asset["browser_download_url"]

    available = sorted(
        {
            name.split("-")[1]
            for name in (asset["name"] for asset in assets)
            if name.startswith("ffmpeg-") and "-latest-" in name
        }
    )
    print(
        f"error: no {os_name} gpl-shared asset for FFmpeg '{version}' in release '{tag}'.\n"
        f"available versions: {', '.join(available)}\n"
        f"release page: {release.get('html_url', '')}",
        file=sys.stderr,
    )
    raise SystemExit(1)


def download(url: str, out: str, attempts: int = 3) -> int:
    """Download with retries: GitHub redirects release assets to object storage and that hop
    occasionally resets the connection (WinError 10054), which must not fail a CI run."""
    os.makedirs(os.path.dirname(os.path.abspath(out)), exist_ok=True)

    last_error: Exception | None = None
    for attempt in range(1, attempts + 1):
        try:
            _download_once(url, out)
            return 0
        except (OSError, http.client.HTTPException) as error:
            last_error = error
            if attempt == attempts:
                break
            wait = 2 ** attempt
            print(f"download attempt {attempt}/{attempts} failed ({error}); retrying in {wait}s",
                  file=sys.stderr)
            time.sleep(wait)

    raise SystemExit(f"download failed after {attempts} attempts: {last_error}")


def _download_once(url: str, out: str) -> None:
    req = urllib.request.Request(url, headers=USER_AGENT)
    tmp = out + ".part"
    with urllib.request.urlopen(req, timeout=60) as response, open(tmp, "wb") as handle:
        total = int(response.headers.get("Content-Length") or 0)
        done = 0
        last = -1
        while True:
            chunk = response.read(1 << 20)
            if not chunk:
                break
            handle.write(chunk)
            done += len(chunk)
            pct = int(done * 100 / total) if total else 0
            if pct // 5 != last // 5:
                print(f"{pct:3d}% {done / 1048576:6.1f}MB / {total / 1048576:.1f}MB", flush=True)
                last = pct
    os.replace(tmp, out)
    print(f"DONE {out} {os.path.getsize(out)} bytes")


def main(argv: list[str]) -> int:
    if len(argv) >= 3 and argv[1] == "--resolve":
        version = argv[2]
        tag = "latest"
        os_name = "win64"
        rest = argv[3:]
        for index, value in enumerate(rest):
            if value == "--tag" and index + 1 < len(rest):
                tag = rest[index + 1]
            if value == "--os" and index + 1 < len(rest):
                os_name = rest[index + 1]
        print(resolve(version, tag, os_name))
        return 0

    if len(argv) != 3:
        print(__doc__, file=sys.stderr)
        return 2

    return download(argv[1], argv[2])


if __name__ == "__main__":
    raise SystemExit(main(sys.argv))
