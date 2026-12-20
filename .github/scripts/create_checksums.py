#!/usr/bin/env python3
"""Создаёт SHA256SUMS.txt для всех ZIP-архивов в каталоге релиза."""

from hashlib import sha256
from pathlib import Path
import sys


def main() -> None:
    directory = Path(sys.argv[1]).resolve()
    archives = sorted(directory.glob("*.zip"))
    if len(archives) != 4:
        raise SystemExit(f"Ожидалось 4 ZIP-архива, найдено: {len(archives)}")

    lines = []
    for archive in archives:
        digest = sha256(archive.read_bytes()).hexdigest()
        lines.append(f"{digest}  {archive.name}")

    (directory / "SHA256SUMS.txt").write_text("\n".join(lines) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
