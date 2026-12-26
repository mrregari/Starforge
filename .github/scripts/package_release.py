#!/usr/bin/env python3
"""Упаковка self-contained сборки Starforge в переносимый ZIP-архив."""

from __future__ import annotations

import argparse
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile


def build_readme(kind: str, rid: str, include_server_guide: bool = False) -> str:
    if kind == "Game":
        launch = "Запустите Client.exe." if rid.startswith("win-") else "Запустите ./Client."
        return f"""Starforge Game ({rid})

Запуск:
1. Распакуйте весь архив в отдельную папку.
2. {launch}
3. Введите ник пилота (2–24 символа) и нажмите «ПРОДОЛЖИТЬ ЛОКАЛЬНОЕ СОХРАНЕНИЕ».

Клиент и локальный сервер собраны как self-contained приложения: устанавливать .NET Runtime не требуется.
Для запуска необходимы актуальный драйвер видеокарты и поддержка Vulkan.
Локальная игра не требует аккаунта, пароля или подключения к Steam. Сохранение хранится на этом устройстве.
Сервер находится в папке Server и запускается клиентом автоматически. Не перемещайте эту папку отдельно.
Удалённые серверы пока отключены. Сетевая авторизация будет доступна только после интеграции Steamworks.
Каталоги Data и Mods входят в архив; сохраняйте их рядом с исполняемым файлом и папкой Server.
"""
    launch = "Запустите Server.exe." if rid.startswith("win-") else "Запустите ./Server."
    guide_note = (
        "Полная инструкция по развёртыванию находится в docs/DEDICATED_SERVER.md внутри архива."
        if include_server_guide
        else "Инструкция по развёртыванию: https://github.com/mrregari/Starforge/blob/master/docs/DEDICATED_SERVER.md"
    )
    return f"""Starforge Server ({rid})

Назначение:
Этот исполняемый файл входит в Game-пакет и запускается клиентом как локальный сервер одиночного сохранения.
Прямой запуск без локального режима завершится с сообщением о том, что удалённый режим пока отключён.
Не открывайте TCP-порт 7777 в интернет и не задавайте парольные переменные окружения.

Локальная игра:
- Запустите Game-пакет через Client.
- Выберите ник и продолжите локальное сохранение.
- Клиент автоматически запустит этот сервер на loopback (127.0.0.1).
- Вход, аккаунт, пароль и Steam для локальной игры не требуются.

Удалённая игра будет доступна только после интеграции Steamworks ticket validation. Ник является только отображаемым именем и не заменяет Steam-аутентификацию.
Сервер собран как self-contained приложение: устанавливать .NET Runtime не требуется.
Каталоги Data и Mods должны находиться в корне Game-пакета, рядом с папкой Server.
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
