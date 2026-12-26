#!/usr/bin/env python3
"""Упаковка self-contained сборки Starforge в переносимый ZIP-архив."""

from __future__ import annotations

import argparse
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile


def build_readme(kind: str, rid: str) -> str:
    if kind == "Game":
        launch = "Запустите Client.exe." if rid.startswith("win-") else "Запустите ./Client."
        return f"""Starforge Game ({rid})

Запуск:
1. Распакуйте весь архив в отдельную папку.
2. {launch}
3. Введите ник пилота (2–24 символа) и выберите локальное сохранение или кооперативное лобби.

Клиент и локальный сервер собраны как self-contained приложения: устанавливать .NET Runtime не требуется.
Для запуска необходимы актуальный драйвер видеокарты и поддержка Vulkan.
Локальная игра не требует аккаунта или пароля. Сохранение хранится на этом устройстве.
Для совместной игры хост выбирает «СОЗДАТЬ ЛОББИ ДЛЯ ДРУЗЕЙ», затем в Porthole создаёт комнату и предлагает друзьям TCP-порт 7777.
Друг запускает Porthole, присоединяется к комнате, одобряет порт и в Starforge выбирает «ПОДКЛЮЧИТЬСЯ К ЛОББИ ДРУГА». Обычно локальный адрес Porthole — 127.0.0.1:7777.
Оба игрока должны использовать совместимые версии Porthole и одинаковую сборку/контент Starforge. Одобряй в Porthole только доверенных друзей: игровой ник сам по себе не является авторизацией.
Porthole туннелирует соединение к loopback-порту; TCP 7777 не нужно открывать в роутере или публичном firewall.
Это экспериментальное приглашённое лобби, а не публичный онлайн Starforge. Публичные подключения и Steamworks ticket validation ещё не реализованы.
Сервер находится в папке Server и запускается клиентом автоматически. Не перемещайте эту папку отдельно.
Каталоги Data и Mods входят в архив; сохраняйте их рядом с исполняемым файлом и папкой Server.
"""
    return f"""Starforge Server ({rid})

Назначение:
Этот исполняемый файл входит в Game-пакет и запускается клиентом как локальный сервер сохранения или приглашённого кооперативного лобби.
Прямой запуск без локального режима завершится с сообщением о том, что публичный удалённый режим пока отключён.
Не открывайте TCP-порт 7777 в интернет. Для приглашённого кооператива используйте Porthole, который туннелирует loopback-порт только к одобренным участникам комнаты.

- Одиночная игра: запустите Client, введите ник и продолжите локальное сохранение.
- Кооператив: выберите «Создать лобби для друзей», затем предложите через Porthole TCP 7777.
- Гости присоединяются к комнате Porthole, одобряют порт и в Starforge подключаются к локальному endpoint 127.0.0.1:7777.
- Ник — только отображаемое имя. Доступом управляет Porthole; одобряйте только знакомых игроков.

Публичные серверы Starforge и Steamworks ticket validation ещё не реализованы.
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
        archive.writestr("README.txt", build_readme(args.kind, args.rid))

        if include_server_guide:
            archive.write(server_guide, "docs/DEDICATED_SERVER.md")

    if archive_path.stat().st_size == 0:
        raise SystemExit("Создан пустой архив.")


if __name__ == "__main__":
    main()
