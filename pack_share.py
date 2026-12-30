"""构建 MateEngine 分享包（运行版）。

- 只复制运行需要的文件
- 剔除密钥/聊天记录/日志/个人音色/本机路径脚本
- 语音模型只保留 int8，去掉 fp32（省 894MB）
"""
from __future__ import annotations

import os
import shutil
import sys

SRC = r"D:\Mate-Engine-main"
STAGE = r"D:\MateEngineShare\stage"
PKG = os.path.join(STAGE, "MateEngine-Share")

APP_SKIP_DIRS = {
    "MateEngineX_BurstDebugInformation_DoNotShip",
    "undreamai-v1.2.5-llamacpp",
}
APP_SKIP_EXT = {".log", ".pdb"}

SERVER_FILES = [
    "main.py", "config.py", "llm.py", "persona.py", "memory.py", "store.py",
    "trigger.py", "context.py", "state_engine.py", "app_search.py",
    "appclassifier.py", "app_motions.py", "voice_interactions.py",
    "voice_control.py", "voice_io.py", "idle_llm.py", "asr.py",
    "voice_gateway.py",
    "app_motions.json", "voice_interactions.json", "voice_control.json",
    "voice_io.json", "state_actions.json",
    ".env.example", ".gitignore", "requirements.txt",
]
SERVER_DOCS = ["VOICE_CONTROL.md", "APP_MOTIONS.md", "VOICE_INTERACTIONS.md", "STATE_AWARENESS.md"]


def copytree(src, dst, skip_dirs=(), skip_ext=()):
    for root, dirs, files in os.walk(src):
        dirs[:] = [d for d in dirs if d not in skip_dirs]
        rel = os.path.relpath(root, src)
        target = os.path.join(dst, rel) if rel != "." else dst
        os.makedirs(target, exist_ok=True)
        for name in files:
            if os.path.splitext(name)[1].lower() in skip_ext:
                continue
            s = os.path.join(root, name)
            if os.path.islink(s):
                continue
            shutil.copy2(s, os.path.join(target, name))


def main() -> int:
    if os.path.isdir(STAGE):
        shutil.rmtree(STAGE, ignore_errors=True)
    os.makedirs(PKG, exist_ok=True)

    print("[1/6] 复制 App ...")
    copytree(os.path.join(SRC, "Builds", "Windows"), os.path.join(PKG, "App"),
             skip_dirs=APP_SKIP_DIRS, skip_ext=APP_SKIP_EXT)

    print("[2/6] 复制 CompanionServer ...")
    server = os.path.join(PKG, "CompanionServer")
    os.makedirs(server, exist_ok=True)
    for name in SERVER_FILES:
        s = os.path.join(SRC, "CompanionServer", name)
        if os.path.isfile(s):
            shutil.copy2(s, os.path.join(server, name))

    copytree(os.path.join(SRC, "CompanionServer", "personas"),
             os.path.join(server, "personas"))

    print("[3/6] 复制语音模型（只保留 int8） ...")
    models = os.path.join(server, "models")
    kws = "sherpa-onnx-kws-zipformer-wenetspeech-3.3M-2024-01-01"
    sv = "sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17"
    copytree(os.path.join(SRC, "CompanionServer", "models", kws), os.path.join(models, kws))
    copytree(os.path.join(SRC, "CompanionServer", "models", sv), os.path.join(models, sv),
             skip_dirs={"test_wavs"})
    big = os.path.join(models, sv, "model.onnx")
    if os.path.isfile(big):
        os.remove(big)
    shutil.copy2(os.path.join(SRC, "CompanionServer", "models", "silero_vad.onnx"),
                 os.path.join(models, "silero_vad.onnx"))

    print("[4/6] 复制文档与启动脚本 ...")
    docs = os.path.join(PKG, "docs")
    os.makedirs(docs, exist_ok=True)
    for name in SERVER_DOCS:
        s = os.path.join(SRC, "CompanionServer", name)
        if os.path.isfile(s):
            shutil.copy2(s, os.path.join(docs, name))
    for name in ("LICENSE.md", "NOTICE.txt"):
        s = os.path.join(SRC, name)
        if os.path.isfile(s):
            shutil.copy2(s, os.path.join(docs, name))

    pack = os.path.join(SRC, "packaging")
    for name in ("README.md", "SECURITY.md", "launcher.py", "install.bat",
                 "start.bat", "stop.bat", "requirements.txt"):
        shutil.copy2(os.path.join(pack, name), os.path.join(PKG, name))
    shutil.copytree(os.path.join(pack, "presets"), os.path.join(PKG, "presets"),
                    dirs_exist_ok=True)

    os.makedirs(os.path.join(PKG, "logs"), exist_ok=True)
    with open(os.path.join(PKG, "logs", ".gitkeep"), "w", encoding="utf-8") as f:
        f.write("")

    print("[4.5/6] 复制语音模块（预渲染台词 + 完整 TTS 运行环境） ...")
    src_pack = os.path.join(SRC, "voice_pack")
    dst_pack = os.path.join(PKG, "voice_pack")
    os.makedirs(dst_pack, exist_ok=True)
    for name in os.listdir(src_pack):
        if name.lower().endswith(".wav"):
            shutil.copy2(os.path.join(src_pack, name), os.path.join(dst_pack, name))

    tts_dst = os.path.join(PKG, "TTS")
    os.makedirs(tts_dst, exist_ok=True)
    pack_tts = os.path.join(SRC, "packaging", "tts")
    for name in ("start_tts.bat", "README.md"):
        shutil.copy2(os.path.join(pack_tts, name), os.path.join(tts_dst, name))
    src_tts = r"D:\MateEngineCompanion\TTS\app"
    shutil.copytree(
        src_tts, os.path.join(tts_dst, "app"), symlinks=True, dirs_exist_ok=True,
        ignore=shutil.ignore_patterns("__pycache__", "*.pyc", "*.pyo", ".git"),
    )

    print("[5/6] 清理不该出现的东西 ...")
    keep_logs = os.path.join(PKG, "logs")
    server_dir = os.path.join(PKG, "CompanionServer")
    for root, dirs, files in os.walk(server_dir):
        for d in list(dirs):
            if d in ("__pycache__", "data"):
                shutil.rmtree(os.path.join(root, d), ignore_errors=True)
                dirs.remove(d)
        for name in files:
            if name == ".env" or name.endswith(".pyc"):
                os.remove(os.path.join(root, name))
    os.makedirs(keep_logs, exist_ok=True)

    print("[6/6] 统计 ...")
    total = 0
    for root, _dirs, files in os.walk(PKG):
        for name in files:
            total += os.path.getsize(os.path.join(root, name))
    print("打包目录: %s" % PKG)
    print("未压缩大小: %.1f MB" % (total / 1024 / 1024))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
