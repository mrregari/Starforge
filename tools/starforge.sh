#!/usr/bin/env bash
set -Eeuo pipefail

ROOT="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"
SOLUTION="AbyssalStarForge.slnx"

usage() {
  cat <<'HELP'
Starforge developer commands

  ./tools/starforge.sh doctor             Check SDK, projects and content
  ./tools/starforge.sh restore            Restore NuGet packages
  ./tools/starforge.sh build [Debug|Release]
  ./tools/starforge.sh test [Debug|Release]
  ./tools/starforge.sh client [args...]   Run the Vulkan client
  ./tools/starforge.sh server [args...]   Run the authoritative server
  ./tools/starforge.sh run                Alias for client
  ./tools/starforge.sh publish [RID]      Self-contained client publish
  ./tools/starforge.sh clean              Remove build outputs

Examples:
  ./tools/starforge.sh build Release
  ./tools/starforge.sh test Release
  ./tools/starforge.sh publish linux-x64

The published client contains the .NET runtime and game content.
A Vulkan-capable graphics driver is still required on the target PC.
HELP
}

need_dotnet() {
  if ! command -v dotnet >/dev/null 2>&1; then
    echo "ERROR: .NET SDK not found. Install SDK 10.0.4xx to build from source." >&2
    echo "For a PC without .NET, download the self-contained Starforge client artifact instead." >&2
    exit 2
  fi
  if ! dotnet --list-sdks | grep -Eq '^10\.'; then
    echo "ERROR: .NET 10 SDK is required (global.json pins 10.0.404)." >&2
    echo "Install .NET SDK 10.0.4xx or use the self-contained demo build." >&2
    exit 2
  fi
}

configuration="${2:-Release}"
command="${1:-help}"

case "$command" in
  help|-h|--help)
    usage
    ;;
  doctor)
    echo "Starforge root: $ROOT"
    echo
    if command -v dotnet >/dev/null 2>&1; then
      dotnet --info
      if ! dotnet --list-sdks | grep -Eq '^10\.'; then
        echo "WARNING: .NET 10 SDK is missing; source builds are unavailable."
      fi
    else
      echo "WARNING: dotnet is not installed."
    fi
    test -d Data/Prototypes && echo "OK: Data/Prototypes" || { echo "ERROR: Data/Prototypes missing"; exit 1; }
    test -d Mods && echo "OK: Mods" || echo "INFO: no Mods directory"
    echo "Client graphics: Vulkan 1.3-capable driver required."
    ;;
  restore)
    need_dotnet
    dotnet restore "$SOLUTION"
    ;;
  build)
    need_dotnet
    dotnet build "$SOLUTION" -c "$configuration"
    ;;
  test)
    need_dotnet
    test_results="$(mktemp -d)"
    trap 'rm -rf "$test_results"' EXIT
    set +e
    dotnet test "$SOLUTION" -c "$configuration" \
      --logger "trx;LogFileName=starforge-tests.trx" \
      --results-directory "$test_results" > "$test_results/test-output.log" 2>&1
    test_status=$?
    if [[ "$test_status" -ne 0 ]]; then
      cat "$test_results/test-output.log"
    fi
    python3 tools/report-test-groups.py --trx "$test_results/starforge-tests.trx"
    report_status=$?
    if [[ "$test_status" -ne 0 ]]; then exit "$test_status"; fi
    exit "$report_status"
    ;;
  client|run)
    need_dotnet
    shift
    dotnet run --project src/Client/Client.csproj -c Debug -- "$@"
    ;;
  server)
    need_dotnet
    shift
    dotnet run --project src/Server/Server.csproj -c Debug -- "$@"
    ;;
  publish)
    need_dotnet
    rid="${2:-}"
    if [[ -z "$rid" ]]; then
      case "$(uname -s)-$(uname -m)" in
        Linux-x86_64) rid="linux-x64" ;;
        Linux-aarch64|Linux-arm64) rid="linux-arm64" ;;
        Darwin-x86_64) rid="osx-x64" ;;
        Darwin-arm64) rid="osx-arm64" ;;
        *) echo "Pass an explicit RID, e.g. win-x64 or linux-x64." >&2; exit 2 ;;
      esac
    fi
    output="artifacts/Starforge-Client-$rid"
    mkdir -p artifacts
    dotnet publish src/Client/Client.csproj -c Release -r "$rid" --self-contained true -p:PublishReadyToRun=false -o "$output"
    echo
    echo "Published to: $output"
    echo "Copy the entire folder to the target PC and launch Starforge.Client (or Starforge.Client.exe)."
    ;;
  clean)
    need_dotnet
    dotnet clean "$SOLUTION"
    find . -type d \( -name bin -o -name obj \) -prune -exec rm -rf {} +
    rm -rf artifacts
    ;;
  *)
    echo "Unknown command: $command" >&2
    usage
    exit 2
    ;;
esac
