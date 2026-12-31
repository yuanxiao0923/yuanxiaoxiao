"""Verify release integrity and boot the offline service bundle without personal data."""
import hashlib
from pathlib import Path
import subprocess
import sys
import tempfile
from zipfile import ZipFile

from pack import verify

out = Path(sys.argv[1]).resolve()
paths = []
for row in (out / "SHA256SUMS.txt").read_text(encoding="ascii").splitlines():
    digest, filename = row.split("  ", 1)
    if Path(filename).name != filename:
        raise ValueError(filename)
    path = out / filename
    with path.open("rb") as f:
        if hashlib.file_digest(f, "sha256").hexdigest() != digest:
            raise ValueError(f"Checksum mismatch: {filename}")
    verify(path)
    paths.append(path)
if set(paths) != set(out.glob("*.zip")) or not any(p.name.endswith("-source.zip") for p in paths):
    raise ValueError("Unexpected release files")
services, = [p for p in paths if p.name.endswith("-services.zip")]
with tempfile.TemporaryDirectory(prefix="yx-") as tmp:
    root = Path(tmp)
    with ZipFile(services) as archive:
        archive.extractall(root)
    subprocess.run(["cmd.exe", "/d", "/c", "install.cmd"], cwd=root, check=True)
    subprocess.run([root / ".venv/Scripts/python.exe", "-B", "-c", """
import asyncio, httpx, main, voice_gateway
async def check():
    for app in (main.app, voice_gateway.app):
        async with httpx.AsyncClient(transport=httpx.ASGITransport(app=app),
                                     base_url='http://test',trust_env=False) as c:
            r=await c.get('/health')
            assert r.status_code==200 and r.json()['status']=='ok', r.text
asyncio.run(check())
"""], cwd=root/"CompanionServer", check=True)
print("Verified archive hashes, offline install and both ASGI health endpoints.")
