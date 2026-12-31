"""Build release archives using committed files and verified Windows wheels."""
import argparse
import hashlib
import re
import subprocess
from pathlib import Path, PurePosixPath
from zipfile import ZIP_DEFLATED, ZipFile

ROOT = Path(__file__).resolve().parents[1]
SERVER = """main.py config.py llm.py persona.py memory.py store.py trigger.py context.py
state_engine.py app_search.py appclassifier.py app_motions.py voice_interactions.py
voice_control.py voice_io.py idle_llm.py asr.py voice_gateway.py app_motions.json
state_actions.json .env.example requirements.txt""".split()
PLAYER_FILES = {"MateEngineX.exe", "UnityPlayer.dll", "UnityCrashHandler64.exe"}
PLAYER_DIRS = {"MateEngineX_Data", "MonoBleedingEdge", "D3D12"}
BLOCKED = {".env", "voice_io.json", "voice_control.json", "voice_aliases.json",
           "voice_interactions.json", "personas", "models", "logs", "voice_pack",
           "data", ".git", "__pycache__", ".venv", "usersettings"}
PRIVATE_EXT = {".wav", ".mp3", ".flac", ".ogg", ".m4a", ".db", ".sqlite", ".sqlite3",
               ".ckpt", ".pth", ".onnx", ".safetensors", ".pt", ".gguf", ".vrm",
               ".pem", ".pfx", ".key", ".log", ".pdb", ".bak", ".pyc", ".me"}


def sha(path):
    with path.open("rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def check_name(name):
    path = PurePosixPath(name)
    if (not name or path.is_absolute() or "\\" in name or ":" in name or
            any(part in {"", ".", ".."} or part.endswith((" ", ".")) or
                part.lower() in BLOCKED or
                (part.lower().startswith(".env.") and part != ".env.example")
                for part in name.split("/")) or path.suffix.lower() in PRIVATE_EXT):
        raise ValueError(f"Unsafe release entry: {name}")


def wheel_files(directory):
    lock = (ROOT / "ci/windows-py312.lock").read_text(encoding="utf8")
    expected = set(re.findall(r"--hash=sha256:([0-9a-f]{64})", lock))
    files = sorted(directory.glob("*.whl"))
    if not files or len(files) != len(expected) or {sha(p) for p in files} != expected:
        raise ValueError("The wheel directory does not match ci/windows-py312.lock")
    return files


def player_files(directory):
    if not (directory / "MateEngineX.exe").is_file() or not (
            directory / "MateEngineX_Data/Managed/Assembly-CSharp.dll").is_file():
        raise ValueError("Expected a Windows Unity build with MateEngineX.exe")
    for file in sorted(directory.rglob("*")):
        if file.is_symlink() or file.is_junction():
            raise ValueError(f"Unexpected link: {file}")
        rel = file.relative_to(directory)
        if not file.is_file() or (rel.parts[0] not in PLAYER_DIRS and rel.as_posix() not in PLAYER_FILES):
            continue
        if file.suffix.lower() in {".pdb", ".log"}:
            continue
        check_name(rel.as_posix())
        yield file, "App/" + rel.as_posix()


def verify(path):
    with ZipFile(path) as archive:
        names = set()
        for entry in archive.infolist():
            if entry.is_dir():
                continue
            check_name(entry.filename)
            key = entry.filename.casefold()
            if key in names or (entry.external_attr >> 16) & 0o170000 == 0o120000:
                raise ValueError(f"Unexpected entry: {key}")
            names.add(key)
        damaged = archive.testzip()
        if damaged:
            raise ValueError(f"Bad CRC: {damaged}")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--wheels", required=True, type=Path)
    parser.add_argument("--out", type=Path, default=Path("dist"))
    parser.add_argument("--player", type=Path, help="Optional reviewed Unity player directory")
    args = parser.parse_args()
    out = args.out.resolve()
    out.mkdir(parents=True, exist_ok=True)
    commit = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
    stem = f"Yuanxiao-{commit[:12]}"
    source = out / f"{stem}-source.zip"
    subprocess.run(["git", "archive", "--format=zip", "--output", str(source), commit],
                   cwd=ROOT, check=True)
    verify(source)
    wheels = wheel_files(args.wheels)
    files = [source]
    with ZipFile(source) as snapshot:
        for bundle in (["services", "desktop"] if args.player else ["services"]):
            dest = out / f"{stem}-windows-x64-{bundle}.zip"
            with ZipFile(dest, "w", ZIP_DEFLATED, compresslevel=6) as archive:
                for name in SERVER:
                    path = "CompanionServer/" + name
                    archive.writestr(path, snapshot.read(path))
                for name in ["LICENSE.md", "NOTICE.txt", "packaging/SECURITY.md",
                             "ci/windows-py312.lock", "ci/install.cmd", "ci/start.cmd",
                             "ci/WINDOWS.md"]:
                    archive.writestr(PurePosixPath(name).name, snapshot.read(name))
                for wheel in wheels:
                    archive.write(wheel, "wheels/" + wheel.name)
                archive.writestr("COMMIT.txt", commit + "\n")
                if bundle == "desktop":
                    for file, name in player_files(args.player):
                        archive.write(file, name)
                    for name in snapshot.namelist():
                        if name.startswith("Thirt Party Licenses/") and not name.endswith("/"):
                            archive.writestr(name, snapshot.read(name))
            verify(dest)
            files.append(dest)
    manifest = "".join(f"{sha(p)}  {p.name}\n" for p in files)
    (out / "SHA256SUMS.txt").write_text(manifest, encoding="ascii")
    print(manifest)


if __name__ == "__main__":
    main()
