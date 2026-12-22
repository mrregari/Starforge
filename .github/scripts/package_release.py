#!/usr/bin/env python3
"""Упаковка self-contained сборки Starforge в переносимый ZIP-архив."""

from __future__ import annotations

import argparse
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile


def build_readme(kind: str, rid: str, include_server_guide: bool = False) -> str:
    if kind == "Game":
        launch = "Запустите Client.exe." if rid.startswith("win-") else "Запустите ./Client."
        return f"""Starforge {("Game" if kind == "Game" else "Client")} ({rid})

Запуск:
1. Распакуйте весь архив в отдельную папку.
2. {launch}

Клиент собран как self-contained приложение: устанавливать .NET Runtime не требуется.
Для запуска необходимы актуальный драйвер видеокарты и поддержка Vulkan.
Для одиночной игры нажмите «ОДИНОЧНАЯ ИГРА» в меню клиента: сервер находится в папке Server.
Каталоги Data и Mods входят в архив; сохраняйте их рядом с исполняемым файлом.
"""
    launch = "Запустите Server.exe." if rid.startswith("win-") else "Запустите ./Server."
    guide_note = (
        "Полная инструкция по развёртыванию находится в docs/DEDICATED_SERVER.md внутри архива."
        if include_server_guide
        else "Инструкция по развёртыванию: https://github.com/mrregari/Starforge/blob/master/docs/DEDICATED_SERVER.md"
    )
    return f"""Starforge Dedicated Server ({rid})

Запуск:
1. Распакуйте весь архив в отдельную папку.
2. {launch}
3. Сервер слушает TCP-порт 7777. Разрешите входящие подключения к нему в firewall.

Сервер собран как self-contained приложение: устанавливать .NET Runtime не требуется.
Каталоги Data и Mods входят в архив; сохраняйте их рядом с исполняемым файлом.

Полезные переменные окружения:
- STARFORGE_DATA_DIR — каталог сохранений, ключей и данных сервера.
- STARFORGE_SERVER_ACCESS_PASSWORD — включает закрытый доступ по паролю.
- STARFORGE_ACME_DOMAIN и STARFORGE_ACME_EMAIL — включают получение публичного TLS-сертификата.
- STARFORGE_ACME_STAGING=true — тестовый Let's Encrypt staging; такие сертификаты не доверяются обычными клиентами.
- STARFORGE_ACME_WEBROOT — webroot существующего HTTP-сервера для ACME HTTP-01.
- STARFORGE_DEVELOPER_PLAYER_IDS — список PlayerId для developer-команд.

Без STARFORGE_SERVER_ACCESS_PASSWORD клиентам потребуется доверенный TLS-сертификат (CA).
Для публичного сервера настройте публичный DNS и доступность TCP/80 для ACME HTTP-01.
{guide_note}
Дополнительные детали TLS: https://github.com/mrregari/Starforge/blob/master/docs/ACME_TLS.md
Не публикуйте сервер в интернете без предварительной настройки TLS и доступа.
Останавливайте сервер через Ctrl+C, чтобы корректно сохранить состояние.
"""


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--kind", choices=("Server", "Game"), required=True)
    parser.add_argument("--rid", required=True)
    parser.add_argument("--publish-dir", type=Path, required=True)
    parser.add_argument("--output-dir", type=Path, required=True)
    args = parser.parse_args()

    source = args.publish_dir.resolve()
    if not source.is_dir() or not any(source.iterdir()):
        raise SystemExit(f"Каталог публикации пуст или отсутствует: {source}")

    executable_kind = "Client" if args.kind == "Game" else args.kind
    executable = f"{executable_kind}.exe" if args.rid.startswith("win-") else executable_kind
    if not (source / executable).is_file():
        raise SystemExit(f"Не найден self-contained apphost: {source / executable}")

    if args.kind == "Game":
        server_executable = "Server.exe" if args.rid.startswith("win-") else "Server"
        if not (source / "Server" / server_executable).is_file():
            raise SystemExit("В Game-пакете отсутствует папка Server с исполняемым файлом.")

    package_name = f"Starforge-{args.kind}-{args.rid}"
    args.output_dir.mkdir(parents=True, exist_ok=True)
    archive_path = args.output_dir / f"{package_name}.zip"
    repository_root = Path(__file__).resolve().parents[2]
    server_guide = repository_root / "docs" / "DEDICATED_SERVER.md"
    include_server_guide = args.kind == "Server" and server_guide.is_file()

    with ZipFile(archive_path, "w", ZIP_DEFLATED) as archive:
        for path in sorted(source.rglob("*")):
            if path.is_file():
                archive.write(path, path.relative_to(source).as_posix())
        archive.writestr("README.txt", build_readme(args.kind, args.rid, include_server_guide))

        if include_server_guide:
            archive.write(server_guide, "docs/DEDICATED_SERVER.md")

    if archive_path.stat().st_size == 0:
        raise SystemExit("Создан пустой архив.")


if __name__ == "__main__":
    main()
