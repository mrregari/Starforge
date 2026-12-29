#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
SERVER_PATH="$SCRIPT_DIR/Server"

if [[ ! -x "$SERVER_PATH" ]]; then
    echo "Starforge Server executable was not found beside run-host.sh." >&2
    exit 2
fi

if [[ -n "${STARFORGE_SERVER_ACCESS_PASSWORD:-}" ]]; then
    echo "STARFORGE_SERVER_ACCESS_PASSWORD is no longer supported. Remove it before starting the offline host." >&2
    exit 2
fi

if [[ -z "${HOME:-}" ]]; then
    echo "HOME is not set; cannot choose a persistent Starforge data directory." >&2
    exit 2
fi

DEFAULT_DATA_ROOT="${XDG_DATA_HOME:-$HOME/.local/share}/Starforge/StandaloneHost"
DATA_ROOT="${STARFORGE_DATA_DIR:-$DEFAULT_DATA_ROOT}"
mkdir -p "$DATA_ROOT"
chmod 700 "$DATA_ROOT" 2>/dev/null || true

PLAYER_ID_FILE="$DATA_ROOT/local-player-id"
if [[ ! -s "$PLAYER_ID_FILE" ]]; then
    if [[ ! -r /proc/sys/kernel/random/uuid ]]; then
        echo "Cannot generate a stable local PlayerId on this system." >&2
        exit 2
    fi

    PLAYER_ID="$(tr -d '\r\n' < /proc/sys/kernel/random/uuid)"
    (umask 077; printf '%s\n' "$PLAYER_ID" > "$PLAYER_ID_FILE")
fi

PLAYER_ID="$(tr -d '\r\n' < "$PLAYER_ID_FILE")"
if [[ ! "$PLAYER_ID" =~ ^[[:xdigit:]]{8}-[[:xdigit:]]{4}-[[:xdigit:]]{4}-[[:xdigit:]]{4}-[[:xdigit:]]{12}$ ]]; then
    echo "The saved local-player-id is invalid. The file was not replaced to avoid changing save ownership." >&2
    exit 2
fi

PORT="${STARFORGE_PORT:-7777}"
if [[ ! "$PORT" =~ ^[0-9]+$ ]] || (( PORT < 1 || PORT > 65535 )); then
    echo "STARFORGE_PORT must be a TCP port from 1 to 65535." >&2
    exit 2
fi

# This package is intentionally loopback-only. Porthole, not Starforge, shares the port.
export STARFORGE_LOCAL_OFFLINE=1
export STARFORGE_LOCAL_GUESTS=1
export STARFORGE_BIND_ADDRESS=127.0.0.1
export STARFORGE_PORT="$PORT"
export STARFORGE_LOCAL_PLAYER_ID="$PLAYER_ID"
export STARFORGE_DATA_DIR="$DATA_ROOT"

echo "Starforge private offline host is starting on 127.0.0.1:$PORT."
echo "Persistent data: $DATA_ROOT"
echo "Share TCP $PORT only through Porthole with trusted guests. Do not expose it directly to the internet."
echo "Stop the server with Ctrl+C."

exec "$SERVER_PATH"
