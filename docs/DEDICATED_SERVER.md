# Развёртывание dedicated Server

Это руководство для закрытых тестов Starforge 0.1 на Linux или Windows x64. Серверное приложение не рендерит графику и не требует Vulkan или установленного .NET Runtime: release-пакет self-contained. Клиенту и серверу нужна одна и та же версия игры и одинаковый контент `Data/` и `Mods/`.

> **Статус:** ранняя альфа, рассчитанная на небольшую тестовую группу (2–8 игроков). Успешная сборка и интеграционные тесты не заменяют публичный нагрузочный тест и проверку конкретной сети/хоста.

## 1. Получить и распаковать пакет

В GitHub Actions открой успешный workflow **Release builds** для нужного commit и скачай artifact:

- `Starforge-Server-linux-x64` — Linux x64;
- `Starforge-Server-win-x64` — Windows x64.

Распакуй весь ZIP в отдельный каталог. Не отделяй исполняемый файл от соседних файлов и каталогов `Data/` и `Mods/`: сервер загружает прототипы и моды относительно своей рабочей директории. Устанавливать .NET Runtime не нужно.

На Linux запусти из каталога пакета:

```bash
./Server
```

На Windows запусти `Server.exe` из PowerShell или Проводника. Для штатного завершения foreground-процесса нажми Ctrl+C.

По умолчанию сервер слушает **TCP 7777** на всех сетевых интерфейсах. Этот порт сейчас фиксирован в серверном запуске; переменной `STARFORGE_PORT` нет. Игровому трафику нужен TCP, отдельный UDP-порт не требуется.

## 2. Выбрать режим доверия и доступа

У Starforge два взаимоисключающих режима доверия к серверу. Пароль аккаунта игрока требуется в обоих режимах и не заменяет пароль доступа к серверу.

### Закрытый сервер для LAN или небольшой группы

Подходит для тестирования без публичного DNS и CA-сертификата. Задай на сервере уникальный общий секрет длиной 10–128 символов в `STARFORGE_SERVER_ACCESS_PASSWORD`. Игроки вводят тот же секрет в поле **«Пароль доступа к серверу»** в лаунчере; имя и пароль игрового аккаунта вводятся отдельно.

Linux, временно для текущей сессии терминала:

```bash
read -rsp "Пароль доступа Starforge: " STARFORGE_SERVER_ACCESS_PASSWORD
printf '\n'
export STARFORGE_SERVER_ACCESS_PASSWORD
./Server
```

Не используй пример из VS Code или репозитория в качестве настоящего секрета. Передавай общий пароль участникам отдельным доверенным каналом. Не записывай его в Git, аргументы командной строки или публичные логи.

В этом режиме сервер использует OPAQUE для взаимной проверки общего пароля и AES-256-GCM для последующего игрового трафика. Self-signed TLS остаётся транспортным шифрованием, но не используется клиентом как идентичность публичного сервера. Сам пароль в открытом виде на диск не сохраняется; сервер создаёт OPAQUE setup в каталоге данных.

### Публичный сервер с доверенным TLS

Для публичного сервера **не задавай** `STARFORGE_SERVER_ACCESS_PASSWORD`. Клиенты проверяют обычную цепочку доверия CA и имя хоста. Self-signed сертификат в этом режиме отклоняется.

Для автоматического сертификата Let's Encrypt нужны публичное DNS-имя, входящий TCP 80 и исходящий HTTPS TCP 443. A-запись должна вести на сервер; если публикуешь AAAA, IPv6 также должен быть доступен. Настрой:

```bash
export STARFORGE_ACME_DOMAIN="game.example.com"
export STARFORGE_ACME_EMAIL="admin@example.com"
./Server
```

Клиенты должны подключаться по тому же DNS-имени, которое указано в сертификате. Не подключайся по IP, когда сертификат выпущен на DNS-имя.

Если TCP/80 уже занят Nginx/Caddy, настрой HTTP-доступ к каталогу challenge и укажи webroot:

```bash
export STARFORGE_ACME_WEBROOT="/var/www/starforge-acme"
```

Пример location для Nginx и подробности ACME: [ACME_TLS.md](ACME_TLS.md). Переменная `STARFORGE_ACME_STAGING=true` включает тестовый сертификат; он не доверяется обычными клиентами и не подходит для production.

## 3. Сеть и firewall

| Назначение | Протокол/порт | Когда открывать |
|---|---:|---|
| Игровые подключения | TCP 7777 | Всегда для сетевых клиентов |
| Let's Encrypt HTTP-01 | TCP 80 (входящий) | Только при автоматическом публичном ACME; нужен также при использовании webroot |
| ACME CA | TCP 443 (исходящий HTTPS) | Для выдачи и продления публичного сертификата |

Пример для UFW на Linux:

```bash
sudo ufw allow 7777/tcp
# Для публичного ACME:
sudo ufw allow 80/tcp
```

Также открой те же входящие порты в firewall/security group облачного провайдера и настрой NAT/port forwarding на адрес хоста. Не открывай TCP 80, если ACME не используется и он не нужен другому веб-сервису.

Параметр `STARFORGE_BIND_ADDRESS` ограничивает адрес локального listener. По умолчанию используется `0.0.0.0` (все IPv4-интерфейсы). Для локальной проверки можно задать `127.0.0.1`; для LAN оставь значение по умолчанию или укажи адрес интерфейса сервера. Это не заменяет firewall.

## 4. Каталог данных и сохранения

Укажи постоянный каталог через `STARFORGE_DATA_DIR`. По умолчанию используется:

- Linux: `~/.local/share/Starforge/Server`;
- Windows: `%LOCALAPPDATA%\\Starforge\\Server`;
- macOS: пользовательский `LocalApplicationData/Starforge/Server` (dedicated-пакет сейчас публикуется для Linux/Windows x64).

Для systemd ниже используется `/var/lib/starforge/data`. Внутри каталога создаются:

- `sectors/` — зашифрованные snapshots секторов;
- `builders/` — приватные сохранения верфей игроков;
- `players/` — реестр ключей устройств и учётных записей;
- `keys/world-save.key` и `keys/builder-save.key` — независимые ключи AES-256-GCM;
- `security/` — серверная TLS identity, цепочка CA, ACME identity и OPAQUE setup при соответствующих режимах.

**Резервируй весь каталог данных целиком**, а не только `sectors/` и `builders/`. Останови сервер штатно перед резервным копированием. Для восстановления нужны соответствующие ключи, TLS identity и файлы данных. Если зашифрованные сохранения существуют, но ключ отсутствует, сервер намеренно прекращает запуск и не создаёт новый ключ поверх старых файлов. Не удаляй и не заменяй каталоги `keys/` и `security/` при обновлении.

Расположение реестра ключей устройств можно отдельно переопределить через `STARFORGE_PLAYER_REGISTRY_PATH`; реестр аккаунтов остаётся в `players/accounts.json` внутри `STARFORGE_DATA_DIR`.

## 5. Пример запуска через systemd (Linux)

Создай отдельного пользователя и каталоги:

```bash
sudo useradd --system --home-dir /var/lib/starforge --shell /usr/sbin/nologin starforge
sudo mkdir -p /opt/starforge /var/lib/starforge/data
sudo chown -R starforge:starforge /opt/starforge /var/lib/starforge
```

Распакуй пакет в `/opt/starforge`, затем выставь владельца каталога:

```bash
sudo chown -R starforge:starforge /opt/starforge
```

Создай каталог конфигурации и файл `/etc/starforge/server.env`. Для закрытого LAN-сервера:

```bash
sudo install -d -m 0755 /etc/starforge
sudo nano /etc/starforge/server.env
```

Содержимое для закрытого LAN-сервера:

```ini
STARFORGE_DATA_DIR=/var/lib/starforge/data
STARFORGE_BIND_ADDRESS=0.0.0.0
STARFORGE_SERVER_ACCESS_PASSWORD="ЗАМЕНИ_НА_УНИКАЛЬНЫЙ_СЕКРЕТ_10_128_СИМВОЛОВ"
```

Защити файл с секретом от чтения посторонними:

```bash
sudo chown root:root /etc/starforge/server.env
sudo chmod 600 /etc/starforge/server.env
```

Для публичного TLS вместо строки `STARFORGE_SERVER_ACCESS_PASSWORD` укажи `STARFORGE_ACME_DOMAIN` и `STARFORGE_ACME_EMAIL`. Выбирай один режим доверия: публичный CA или закрытый доступ по общему паролю. В unit ниже служба работает без root-прав, поэтому для ACME используй существующий Nginx/Caddy с `STARFORGE_ACME_WEBROOT` (либо отдельно и осознанно настрой право привязки TCP/80). Каталог webroot должен быть доступен Starforge на запись, а HTTP-серверу — на чтение.

Создай `/etc/systemd/system/starforge.service`:

```ini
[Unit]
Description=Starforge Dedicated Server
Wants=network-online.target
After=network-online.target

[Service]
Type=simple
User=starforge
Group=starforge
WorkingDirectory=/opt/starforge
EnvironmentFile=/etc/starforge/server.env
ExecStart=/opt/starforge/Server
Restart=on-failure
RestartSec=5
KillSignal=SIGINT
TimeoutStopSec=120

[Install]
WantedBy=multi-user.target
```

Активируй сервис и проверь журнал:

```bash
sudo systemctl daemon-reload
sudo systemctl enable --now starforge
sudo systemctl status starforge
sudo journalctl -u starforge -f
```

Для штатного сохранения останови через `sudo systemctl stop starforge`. В unit задан SIGINT, который сервер обрабатывает как штатный Ctrl+C и после этого сохраняет состояние. Увеличь `TimeoutStopSec`, если серверу нужно больше времени для завершения сохранений.

## 6. Подключение игроков

1. Игрок запускает клиент той же версии, что и сервер.
2. В лаунчере вводит IP/домен сервера и TCP-порт 7777 (если поле порта показано).
3. Игрок регистрирует отдельный аккаунт или входит в существующий: имя аккаунта и его пароль индивидуальны.
4. Для закрытого сервера вводит общий пароль доступа в соответствующее поле. Для публичного сервера с CA-сертификатом это поле оставляет пустым.
5. Если сервер использует Let's Encrypt, в поле адреса нужно вводить имя из `STARFORGE_ACME_DOMAIN`, а не IP-адрес.

При несовпадении версии протокола или SHA-256 игрового контента handshake отклоняется. Обновляй клиент и сервер согласованно, включая их каталоги `Data/` и `Mods/`.

## 7. Обновление версии

1. Останови сервер через Ctrl+C или systemd.
2. Сделай резервную копию всего `STARFORGE_DATA_DIR`.
3. Распакуй новый пакет в отдельный временный каталог и проверь, что внутри есть исполняемый файл, `Data/` и `Mods/`.
4. Замени файлы приложения и контента, сохранив каталог данных вне каталога установки.
5. Запусти сервер и проверь журнал на ошибки загрузки контента/снимков.
6. Раздай игрокам клиент из соответствующего Game-пакета той же сборки.

Не запускай две копии одного сервера с одним каталогом данных одновременно.

## 8. Диагностика

| Симптом | Что проверить |
|---|---|
| Клиент не может подключиться | TCP 7777, адрес bind, firewall хоста и облака, NAT и правильный IP/домен |
| Ошибка сертификата / self-signed | Для публичного режима настрой ACME/CA и подключайся по имени сертификата; для закрытого режима задай общий пароль на сервере и клиенте |
| ACME не выдаёт сертификат | DNS A/AAAA, входящий TCP 80, исходящий TCP 443; если порт 80 занят — `STARFORGE_ACME_WEBROOT` |
| Несовпадение версии/контента | Используй согласованные клиентский и серверный пакеты одной сборки; сравни `Data/` и `Mods/` |
| Сохранения не загружаются | Проверь доступ к `STARFORGE_DATA_DIR`; не удаляй ключи и не создавай новый каталог поверх старых данных |
| Сервис не останавливается | Смотри `journalctl -u starforge`; увеличь `TimeoutStopSec`, если штатное сохранение требует больше времени |

## 9. Дополнительные параметры

| Переменная | Назначение |
|---|---|
| `STARFORGE_DATA_DIR` | Постоянный каталог данных, ключей и сохранений |
| `STARFORGE_BIND_ADDRESS` | Локальный адрес TCP listener; по умолчанию все IPv4-интерфейсы |
| `STARFORGE_PLAYER_REGISTRY_PATH` | Необязательный отдельный путь к реестру ECDSA-идентичностей |
| `STARFORGE_SERVER_ACCESS_PASSWORD` | Закрытый режим через OPAQUE, 10–128 символов |
| `STARFORGE_ACME_DOMAIN` / `STARFORGE_ACME_EMAIL` | Включают публичный TLS через ACME HTTP-01 |
| `STARFORGE_ACME_STAGING` | Тестовый Let's Encrypt staging; не подходит для обычных клиентов |
| `STARFORGE_ACME_WEBROOT` | Каталог challenge для существующего HTTP-сервера |
| `STARFORGE_DEVELOPER_PLAYER_IDS` | Необязательный список разрешённых PlayerId, разделённых запятыми, точками с запятой или пробелами; developer-команды отключены, если список пуст |

Для смены секрета, ротации и восстановления ключей см. [KEY_MANAGEMENT.md](KEY_MANAGEMENT.md), [SERVER_ACCESS_PASSWORD.md](SERVER_ACCESS_PASSWORD.md) и [ACME_TLS.md](ACME_TLS.md).
