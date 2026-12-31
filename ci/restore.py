"""Import exact dependencies from a local, licensed copy without overwriting edits."""
import argparse
import hashlib
from pathlib import Path
import shutil
import sys

ROOT = Path(__file__).resolve().parents[1]


def digest(path, unity):
    with path.open('rb') as stream:
        if not unity:
            return hashlib.file_digest(stream, 'sha256').hexdigest()
        h = hashlib.sha1(b'blob %d\0' % path.stat().st_size)
        for data in iter(lambda: stream.read(1048576), b''):
            h.update(data)
        return h.hexdigest()


def restore(kind, source, check):
    unity = kind == 'unity'
    target = ROOT if unity else ROOT / 'CompanionServer/models'
    manifest = ROOT / 'ci' / ('unity-dependencies.txt' if unity else 'voice-models.txt')
    issues, ready = [], []
    rows = manifest.read_text(encoding='utf8').splitlines()
    for row in rows:
        expected, name = row.split('  ', 1)
        if (':' in name or '\\' in name or any(p in ('', '.', '..') for p in name.split('/'))
                or (unity and not name.startswith('Assets/'))):
            raise ValueError(name)
        dst = target / name
        if not dst.resolve().is_relative_to(ROOT):
            raise ValueError(name)
        src = dst if dst.exists() or not source else source / name
        if source and src != dst and not src.resolve().is_relative_to(source):
            raise ValueError(name)
        if not src.is_file():
            issues.append('missing: ' + name)
        elif digest(src, unity) != expected:
            issues.append('different: ' + name)
        elif src != dst:
            ready.append((src, dst))
    if issues:
        print(*issues[:20], sep='\n')
        sys.exit(f'{len(issues)} missing or different files. Nothing imported.')
    if not check:
        for src, dst in ready:
            dst.parent.mkdir(parents=True, exist_ok=True)
            with src.open('rb') as reader, dst.open('xb') as writer:
                shutil.copyfileobj(reader, writer)
    print(f'Verified {len(rows)} files. Imported {0 if check else len(ready)}.')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('kind', choices=['unity', 'voice'])
    parser.add_argument('--source', type=lambda path: Path(path).resolve())
    parser.add_argument('--check', action='store_true', help='Verify only, without copying')
    args = parser.parse_args()
    restore(args.kind, args.source, args.check)
