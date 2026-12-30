"""用当前运行的 GPT-SoVITS 预渲染固定台词，生成 voice_pack/。

key = md5(text|category)，与 voice_gateway._pack_path 完全一致。
生成后，没有 GPT-SoVITS 的机器也能用原音色播放这些固定台词。
"""
from __future__ import annotations

import hashlib
import json
import os
import sys
import time
from concurrent.futures import ThreadPoolExecutor, as_completed

import httpx

BASE = r"D:\Mate-Engine-main\CompanionServer"
PACK = r"D:\Mate-Engine-main\voice_pack"
GW = "http://127.0.0.1:8765/tts"
LOG = r"D:\Mate-Engine-main\voice_pack_build.log"


def key_of(text: str, category: str) -> str:
    return hashlib.md5(("|".join((text, category))).encode("utf-8")).hexdigest()


def collect() -> list[tuple[str, str]]:
    out: list[tuple[str, str]] = []
    vi = json.load(open(os.path.join(BASE, "voice_interactions.json"), encoding="utf-8"))
    for _name, part in vi.get("parts", {}).items():
        cat = str(part.get("category") or "tap")
        for line in part.get("lines", []):
            if isinstance(line, str) and line.strip():
                out.append((line.strip(), cat))
    for _name, group in vi.get("apps", {}).items():
        cat = str(group.get("category") or _name)
        for line in group.get("lines", []):
            if isinstance(line, str) and line.strip():
                out.append((line.strip(), cat))
    sa = json.load(open(os.path.join(BASE, "state_actions.json"), encoding="utf-8"))
    for _name, state in sa.get("states", {}).items():
        for act in state.get("actions", []):
            if act.get("type") != "voice":
                continue
            cat = str(act.get("category") or "idle")
            for line in act.get("lines", []):
                if isinstance(line, str) and line.strip():
                    out.append((line.strip(), cat))
    seen = set()
    uniq = []
    for text, cat in out:
        k = (text, cat)
        if k not in seen:
            seen.add(k)
            uniq.append((text, cat))
    return uniq


def synth(item: tuple[str, str]) -> tuple[str, int, str]:
    text, cat = item
    path = os.path.join(PACK, key_of(text, cat) + ".wav")
    if os.path.isfile(path) and os.path.getsize(path) > 2000:
        return text, 0, "skip"
    try:
        with httpx.Client(timeout=300) as c:
            r = c.post(GW, data={"text": text, "speaker": "lazuli_v1|" + cat})
        if r.status_code == 200 and r.content[:4] == b"RIFF":
            with open(path, "wb") as f:
                f.write(r.content)
            return text, len(r.content), "ok"
        return text, 0, "err%d" % r.status_code
    except Exception as e:
        return text, 0, type(e).__name__


def main() -> int:
    os.makedirs(PACK, exist_ok=True)
    items = collect()
    log = open(LOG, "w", encoding="utf-8")
    log.write("lines: %d\n" % len(items))
    log.flush()
    t0 = time.time()
    done = 0
    total_bytes = 0
    with ThreadPoolExecutor(max_workers=2) as ex:
        futs = [ex.submit(synth, it) for it in items]
        for fu in as_completed(futs):
            text, n, status = fu.result()
            done += 1
            total_bytes += n
            log.write("%3d/%d %s %d %s\n" % (done, len(items), status, n, text))
            log.flush()
    log.write("elapsed %.1fs, bytes %.1f MB\n" % (time.time() - t0, total_bytes / 1024 / 1024))
    log.close()
    print("done", len(items), "lines, %.1f MB" % (total_bytes / 1024 / 1024))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
