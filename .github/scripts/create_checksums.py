#!/usr/bin/env python3
"""Создаёт SHA256SUMS.txt для всех ZIP-архивов в каталоге релиза."""

from hashlib import sha256
from pathlib import Path
import sys


def digest_file(path: Path) -> str:
    digest = sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def main() -> None:
    directory = Path(sys.argv[1]).resolve()
    archives = sorted(directory.glob("*.zip"))
    if len(archives) != 4:
        raise SystemExit(f"Ожидалось 4 ZIP-архива, найдено: {len(archives)}")

    lines = [f"{digest_file(archive)}  {archive.name}" for archive in archives]
    (directory / "SHA256SUMS.txt").write_text("\n".join(lines) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
