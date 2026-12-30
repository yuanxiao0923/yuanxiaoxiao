r"""按名字找 Windows 程序并启动（不要求用户填安装路径）。

数据来源（全部是系统自带的公开入口，只读）：
1. `Get-StartApps`：开始菜单里能搜到的应用（含 UWP 与桌面程序）
2. 开始菜单目录里的 .lnk 快捷方式
3. 注册表 `App Paths`（部分程序只在这里登记）
4. 用户及公共桌面上指向本机程序的无参数快捷方式

匹配：归一化后按「完全相同 > 前缀 > 包含 > 相似度」打分，返回最佳结果与候选列表。
启动：exe 直接起；.lnk 交给 shell 打开；UWP/商店应用走 `explorer shell:AppsFolder\<AppID>`。
所有要启动的目标都来自系统列表，不接受用户文本拼路径、不传命令行参数。
"""
from __future__ import annotations

import difflib
import hashlib
import re
from functools import lru_cache
from pathlib import Path
import json
import logging
import os
import subprocess
import threading
import time
from typing import Any

log = logging.getLogger("companion.appsearch")

CREATE_NO_WINDOW = 0x08000000
CACHE_TTL = 600.0

_lock = threading.Lock()
_entries: list[dict[str, Any]] = []
_built_at = 0.0
_last_error = ""
_refreshing = False

_PUNCT = " \t\r\n，。！？、,.!?;；:：\"'“”‘’（）()【】[]《》<>~～-_"

# 常见同义/俗称 -> 可能出现在应用名里的词（ASR 常把昵称说得更口语）
_ALIASES = {
    "微信": ["wechat", "weixin"],
    "扣扣": ["qq"],
    "腾讯qq": ["qq"],
    "网易云": ["网易云音乐", "cloudmusic"],
    "音乐": ["音乐", "music", "player"],
    "计算器": ["calculator", "calc"],
    "记事本": ["notepad", "记事"],
    "画图": ["paint", "mspaint", "画图"],
    "任务管理器": ["taskmgr", "任务管理器"],
    "资源管理器": ["explorer", "文件资源管理器"],
    "浏览器": ["edge", "chrome", "firefox", "浏览器"],
    "终端": ["terminal", "cmd", "powershell", "终端"],
}


@lru_cache(maxsize=2048)
def _norm(s: str) -> str:
    return "".join(ch for ch in (s or "").lower() if ch not in _PUNCT)


@lru_cache(maxsize=2048)
def _pinyin(s: str) -> str:
    """无声调拼音，用来容忍同音错字（技术本 / 记事本）。"""
    try:
        from pypinyin import lazy_pinyin
        return "".join(lazy_pinyin(_norm(s)))
    except Exception:
        return ""


def _py_ratio(a: str, b: str) -> float:
    if not a or not b:
        return 0.0
    return difflib.SequenceMatcher(None, a, b).ratio()


# ---------------- 收集 ----------------

def _run_ps(command: str, timeout: float = 10.0) -> str:
    try:
        proc = subprocess.run(
            ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
             "[Console]::OutputEncoding=[Text.Encoding]::UTF8; " + command],
            capture_output=True, timeout=timeout,
            creationflags=CREATE_NO_WINDOW,
        )
        return (proc.stdout or b"").decode("utf-8", "replace")
    except Exception as e:
        log.warning("powershell failed: %s", type(e).__name__)
        return ""


def _is_real_exe(value: str) -> bool:
    """只有真正存在的绝对路径 exe 才按文件启动；`{GUID}\\notepad.exe` 这类是 shell AppID。"""
    try:
        return value.lower().endswith(".exe") and os.path.isabs(value) and os.path.isfile(value)
    except OSError:
        return False


def _collect_start_apps() -> list[dict[str, Any]]:
    raw = _run_ps("Get-StartApps | Select-Object Name,AppID | ConvertTo-Json -Compress")
    if not raw.strip():
        return []
    try:
        data = json.loads(raw)
    except json.JSONDecodeError:
        log.warning("Get-StartApps 返回无法解析")
        return []
    if isinstance(data, dict):
        data = [data]
    out = []
    for item in data:
        if not isinstance(item, dict):
            continue
        name = str(item.get("Name") or "").strip()
        app_id = str(item.get("AppID") or "").strip()
        if not name or not app_id:
            continue
        if app_id.lower().startswith("http"):
            continue   # 网址快捷方式不当作程序
        out.append({"name": name, "kind": "exe" if _is_real_exe(app_id) else "appid", "target": app_id})
    return out


def _collect_start_menu_lnks() -> list[dict[str, Any]]:
    roots = [
        os.path.join(os.environ.get("ProgramData", r"C:\ProgramData"),
                     r"Microsoft\Windows\Start Menu\Programs"),
        os.path.join(os.environ.get("APPDATA", ""),
                     r"Microsoft\Windows\Start Menu\Programs"),
    ]
    out = []
    for root in roots:
        if not root or not os.path.isdir(root):
            continue
        for dirpath, _dirnames, filenames in os.walk(root):
            # 限制深度，避免异常目录导致遍历过久
            if dirpath.count(os.sep) - root.count(os.sep) > 5:
                continue
            for fn in filenames:
                if not fn.lower().endswith(".lnk"):
                    continue
                name = os.path.splitext(fn)[0]
                if name.strip():
                    out.append({"name": name, "kind": "lnk", "target": os.path.join(dirpath, fn)})
    return out


def _collect_desktop():
    # Read the shortcut metadata without executing the shortcut or its arguments.
    raw = _run_ps(r"""
    $shell = New-Object -ComObject WScript.Shell
    $dirs = @([Environment]::GetFolderPath('DesktopDirectory'), [Environment]::GetFolderPath('CommonDesktopDirectory'))
    $dirs | Where-Object { $_ -match '^[A-Za-z]:\\' } | ForEach-Object {
        Get-ChildItem -LiteralPath $_ -File -Filter '*.lnk' -ErrorAction SilentlyContinue
    } | ForEach-Object {
        $lnk = $shell.CreateShortcut($_.FullName)
        if (!$lnk.Arguments -and $lnk.TargetPath -match '^[A-Za-z]:\\.*\.exe$') {
            [pscustomobject]@{name=$_.BaseName;target=$lnk.TargetPath}
        }
    } | ConvertTo-Json -Compress
    """, timeout=4)
    try:
        rows = json.loads(raw)
    except ValueError:
        return []
    out = []
    for row in rows if isinstance(rows, list) else [rows]:
        if not isinstance(row, dict):
            continue
        exe = row.get("target", "")
        name = re.sub(r"\s*-\s*(?:快捷方式|Shortcut)$", "", row.get("name", ""), flags=re.I).strip()
        if not name or not _is_real_exe(exe):
            continue
        if _norm(name) in ("weixin", "wechat") and Path(exe).stem.lower() in ("weixin", "wechat"):
            name = "微信"
        out.append({"name": name, "kind": "exe", "target": exe})
    return out


def _collect_app_paths() -> list[dict[str, Any]]:
    out = []
    try:
        import winreg
    except ImportError:
        return out
    roots = [
        (winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths"),
        (winreg.HKEY_CURRENT_USER, r"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths"),
    ]
    for hive, path in roots:
        try:
            with winreg.OpenKey(hive, path) as key:
                count = winreg.QueryInfoKey(key)[0]
                for i in range(count):
                    try:
                        sub_name = winreg.EnumKey(key, i)
                        with winreg.OpenKey(key, sub_name) as sub:
                            exe, _ = winreg.QueryValueEx(sub, "")
                        exe = str(exe or "").strip('"')
                        if exe and os.path.isfile(exe):
                            out.append({
                                "name": os.path.splitext(sub_name)[0],
                                "kind": "exe", "target": exe,
                            })
                    except OSError:
                        continue
        except OSError:
            continue
    return out


def refresh(force: bool = False) -> int:
    """重建缓存，返回条目数。线程安全；失败保留旧缓存。"""
    global _entries, _built_at, _last_error, _refreshing
    with _lock:
        if _refreshing:
            return len(_entries)
        if not force and _entries and time.time() - _built_at < CACHE_TTL:
            return len(_entries)
        _refreshing = True
    try:
        entries: list[dict[str, Any]] = []
        seen: set[tuple[str, str]] = set()

        def add(items: list[dict[str, Any]]):
            for e in items:
                key = (_norm(e["name"]), e["target"].lower())
                if not key[0] or key in seen or _maintenance(e):
                    continue
                seen.add(key)
                e["_py"] = _pinyin(e["name"])
                entries.append(e)

        add(_collect_start_apps())
        add(_collect_start_menu_lnks())
        add(_collect_app_paths())
        add(_collect_desktop())

        with _lock:
            if entries:
                _entries = entries
                _built_at = time.time()
                _last_error = ""
                log.info("应用索引已更新：%d 条", len(entries))
            else:
                _last_error = "empty"
                log.warning("应用索引为空")
        return len(entries)
    except Exception as e:
        with _lock:
            _last_error = type(e).__name__
        log.warning("应用索引构建失败: %s", type(e).__name__)
        return len(_entries)
    finally:
        with _lock:
            _refreshing = False


# ---------------- 匹配 ----------------

def _score(query: str, entry: dict[str, Any]) -> float:
    q = _norm(query)
    name = _norm(entry["name"])
    if not q or not name:
        return 0.0
    if name == q:
        return 100.0
    if name == "赛尔号" and q in {"赛亚号", "塞亚号", "塞尔号", "赛儿号"}:
        return 90.0  # Only a suggestion until the user confirms.
    if name.startswith(q):
        if len(q) <= 2 and len(name) >= len(q) + 3:
            return 60.0
        return 85.0
    if q in name:
        # 太短的词命中了很长的名字（「文件」→「文件资源管理器」）先降级为"需要确认"
        if len(q) <= 2 and len(name) >= len(q) + 3:
            return 60.0
        return 75.0
    if name in q:
        return 65.0
    # 别名：说「微信」也能找到 WeChat
    for alias, targets in _ALIASES.items():
        if _norm(alias) == q and any(_norm(t) in name for t in targets):
            return 80.0
    ratio = difflib.SequenceMatcher(None, q, name).ratio()
    if ratio >= 0.55:
        return 40.0 + ratio * 20.0
    # 同音字容错：ASR 常把「记事本」听成「技术本」/「既是本」
    # 只接受长度接近、相似度较高的，避免把「打开文件」猜成某个短名字程序
    if abs(len(_norm(query)) - len(name)) <= 2:
        py_ratio = _py_ratio(_pinyin(query), entry.get("_py") or _pinyin(name))
        if py_ratio >= 0.85:
            return 45.0 + py_ratio * 15.0
    # 英文按词匹配（"visual studio code" vs "code"）
    if " " in entry["name"].lower() and any(_norm(w) == q for w in entry["name"].lower().split()):
        return 60.0
    return 0.0


_ALIAS_FILE = Path(os.environ.get("COMPANION_BASE_DIR") or Path(__file__).parent) / "voice_aliases.json"
_alias_lock = threading.Lock()
_MAINT = re.compile(r"卸载|反安装|移除程序|安装向导|修复工具|清理工具|unins(?:tall|\d+)|\b(?:setup|installer|uninstaller|uninstall|remove|repair)\b", re.I)


def _maintenance(entry):
    return bool(_MAINT.search(entry["name"]) or _MAINT.search(os.path.basename(entry.get("target", ""))))


def _key(entry):
    # A mapping is never a path to run. It must still match the Windows index.
    label = "\n".join((entry["kind"], _norm(entry["name"]), os.path.normcase(entry["target"])))
    return hashlib.sha256(label.encode("utf8")).hexdigest()


def _aliases():
    try:
        data = json.loads(_ALIAS_FILE.read_text(encoding="utf8"))
        return data if isinstance(data, dict) else {}
    except (OSError, ValueError):
        return {}


def learn(query, entry):
    q = _norm(query)
    if (not 2 <= len(q) <= 24 or q in _ALIASES or q == _norm(entry["name"])
            or entry not in _entries or _maintenance(entry) or entry.get("kind") != "exe"
            or _score(q, entry) < 50 or abs(len(q) - len(_norm(entry["name"]))) > 2
            or not re.fullmatch(r"[\u4e00-\u9fffa-z0-9]+", q)):
        return
    with _alias_lock:
        try:
            data = _aliases()
            data[q] = {"name": entry["name"], "id": _key(entry)}
            tmp = _ALIAS_FILE.with_suffix(".tmp")
            tmp.write_text(json.dumps(dict(list(data.items())[-128:]), ensure_ascii=False, indent=2), encoding="utf8")
            tmp.replace(_ALIAS_FILE)
        except OSError:
            log.warning("应用别名未能保存")


def search(query: str) -> dict[str, Any]:
    """返回 {ok, entry, candidates, error}。"""
    if not query or not query.strip():
        return {"ok": False, "error": "empty_query", "candidates": []}
    if _maintenance({"name": query}):
        return {"ok": False, "error": "maintenance", "candidates": []}
    if not _entries:
        refresh()
    if not _entries:
        return {"ok": False, "error": "search_unavailable", "candidates": []}

    if time.time() - _built_at >= CACHE_TTL and not _refreshing:
        threading.Thread(target=refresh, daemon=True).start()
    entries = [e for e in _entries if not _maintenance(e)]
    q = _norm(query)
    learned = _aliases().get(q)
    if isinstance(learned, dict) and not any(_norm(e["name"]) == q for e in entries):
        hits = [e for e in entries if e["kind"] == "exe" and _norm(e["name"]) == _norm(str(learned.get("name")))]
        if len(hits) == 1 and _key(hits[0]) == learned.get("id"):
            return {"ok": True, "entry": hits[0], "score": 100, "learned": True, "candidates": []}
    scored = []
    for e in entries:
        s = _score(query, e)
        if s > 0:
            scored.append((s, e))
    if not scored:
        # 完全不匹配时给几个"最像的"，但相似度太低就不硬凑。
        # 同时把条目本身返回，让上层可以走「确认后再打开」的流程。
        q = _norm(query)
        near = []
        for e in entries:
            ratio = difflib.SequenceMatcher(None, q, _norm(e["name"])).ratio()
            py = _py_ratio(_pinyin(query), e.get("_py") or _pinyin(e["name"]))
            best = max(ratio, py)
            if best >= 0.55:
                near.append((best, e))
        near.sort(key=lambda x: (-x[0], len(x[1]["name"])))
        near = _distinct(near)
        choices = [e for score, e in near[:3] if score == near[0][0]]
        return {"ok": False, "error": "app_not_found",
                "choices": choices if len(choices) > 1 else [],
                "candidates": [e["name"] for _r, e in near[:3]],
                "candidate_entries": [e for _r, e in near[:3]]}
    scored.sort(key=lambda x: (-x[0], len(x[1]["name"])))
    top = scored[0][0]
    targets = {}
    for score, candidate in scored:
        if score == top:
            targets.setdefault((_norm(candidate["name"]), candidate["kind"]), set()).add(os.path.normcase(candidate["target"]))
    if any(len(paths) > 1 for paths in targets.values()):
        return {"ok": False, "error": "conflict", "candidates": []}
    scored = _distinct(scored)
    best_score, best = scored[0]
    candidates = [e["name"] for _s, e in scored[1:4]]
    tied = any(s == best_score and _norm(e["name"]) != _norm(best["name"])
               for s, e in scored[1:])
    return {"ok": True, "entry": best, "score": best_score, "candidates": candidates,
            "ambiguous": tied, "choices": [e for s, e in scored if s == best_score][:3] if tied else []}


def _distinct(ranked):
    # Get-StartApps and the Start Menu often describe the same shortcut.
    seen = set()
    result = []
    for score, entry in ranked:
        name = _norm(entry["name"])
        if name not in seen:
            result.append((score, entry))
            seen.add(name)
    return result


# ---------------- 启动 ----------------

def _existing_window(target):
    """Reuse only a visible window whose owning executable is an exact path match."""
    if os.name != "nt":
        return False
    import ctypes as ct
    from ctypes import wintypes as wt
    user = ct.WinDLL("user32")
    kernel = ct.WinDLL("kernel32")
    kernel.OpenProcess.restype = wt.HANDLE
    kernel.OpenProcess.argtypes = [wt.DWORD, wt.BOOL, wt.DWORD]
    kernel.QueryFullProcessImageNameW.argtypes = [wt.HANDLE, wt.DWORD, wt.LPWSTR, ct.POINTER(wt.DWORD)]
    kernel.CloseHandle.argtypes = [wt.HANDLE]
    user.GetWindowThreadProcessId.argtypes = [wt.HWND, ct.POINTER(wt.DWORD)]
    user.GetWindowTextLengthW.argtypes = user.IsWindowVisible.argtypes = [wt.HWND]
    user.IsIconic.argtypes = user.SetForegroundWindow.argtypes = [wt.HWND]
    user.ShowWindowAsync.argtypes = [wt.HWND, ct.c_int]
    found = []
    @ct.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)
    def visit(hwnd, _):
        if not user.IsWindowVisible(hwnd) or not user.GetWindowTextLengthW(hwnd):
            return True
        pid = wt.DWORD()
        user.GetWindowThreadProcessId(hwnd, ct.byref(pid))
        handle = kernel.OpenProcess(0x1000, False, pid)
        if handle:
            try:
                path, size = ct.create_unicode_buffer(32768), wt.DWORD(32768)
                if (kernel.QueryFullProcessImageNameW(handle, 0, path, ct.byref(size))
                        and os.path.normcase(path.value) == os.path.normcase(target)):
                    found.append(hwnd)
                    return False
            finally:
                kernel.CloseHandle(handle)
        return True
    user.EnumWindows(visit, 0)
    if not found:
        return False
    if user.IsIconic(found[0]):
        user.ShowWindowAsync(found[0], 9)
    user.SetForegroundWindow(found[0])
    return True


def launch(entry: dict[str, Any]) -> dict[str, Any]:
    """启动匹配到的程序。返回 {ok, error, detail}。"""
    kind = entry.get("kind")
    if _maintenance(entry):
        return {"ok": False, "error": "maintenance"}
    target = str(entry.get("target") or "")
    try:
        if kind == "exe":
            if not os.path.isfile(target):
                return {"ok": False, "error": "exe_missing", "detail": target}
            if _existing_window(target):
                return {"ok": True, "existing": True, "detail": target}
            subprocess.Popen(
                [target], cwd=os.path.dirname(target) or None,
                stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                creationflags=CREATE_NO_WINDOW, close_fds=True, shell=False,
            )
            return {"ok": True, "detail": target}
        if kind == "lnk":
            if not os.path.isfile(target):
                return {"ok": False, "error": "lnk_missing", "detail": target}
            os.startfile(target)  # 交给 shell 打开快捷方式（目标来自系统列表）
            return {"ok": True, "detail": target}
        if kind == "appid":
            subprocess.Popen(
                ["explorer.exe", "shell:AppsFolder\\" + target],
                stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                creationflags=CREATE_NO_WINDOW, close_fds=True, shell=False,
            )
            return {"ok": True, "detail": target}
        return {"ok": False, "error": "unsupported_kind", "detail": str(kind)}
    except Exception as e:
        log.warning("启动失败 %s: %s", entry.get("name"), type(e).__name__)
        return {"ok": False, "error": "launch_failed", "detail": type(e).__name__}


def names(limit: int = 40) -> list[str]:
    """给语音识别做偏置用的应用名（最多 limit 个）。"""
    if not _entries:
        refresh()
    out: list[str] = []
    for e in sorted(_entries, key=lambda x: len(x["name"])):
        n = e["name"]
        if n not in out:
            out.append(n)
        if len(out) >= limit:
            break
    return out


def status() -> dict[str, Any]:
    return {
        "count": len(_entries),
        "updated_seconds_ago": round(time.time() - _built_at, 1) if _built_at else -1,
        "last_error": _last_error,
        "sample": names(8),
    }
