# Starforge developer tools and demo builds

## Quick commands

Use the wrapper matching your operating system:

| Task | Linux/macOS | Windows PowerShell |
|---|---|---|
| Check environment | `./tools/starforge.sh doctor` | `./tools/starforge.ps1 doctor` |
| Restore | `./tools/starforge.sh restore` | `./tools/starforge.ps1 restore` |
| Release build | `./tools/starforge.sh build Release` | `./tools/starforge.ps1 build Release` |
| Tests | `./tools/starforge.sh test Release` | `./tools/starforge.ps1 test Release` |
| Client | `./tools/starforge.sh client` | `./tools/starforge.ps1 client` |
| Server | `./tools/starforge.sh server` | `./tools/starforge.ps1 server` |
| Clean | `./tools/starforge.sh clean` | `./tools/starforge.ps1 clean` |

The repository pins .NET SDK 10.0.404 in `global.json`. A 10.0.4xx SDK is required for source builds.

## Showing Starforge on a PC without .NET

Build a self-contained client:

- Windows x64: `./tools/starforge.sh publish win-x64` or `./tools/starforge.ps1 publish win-x64`
- Linux x64: `./tools/starforge.sh publish linux-x64`

Copy the **entire** `artifacts/Starforge-Client-<RID>` directory, not only the executable. The publish output includes the .NET runtime and copies `Data/Prototypes` and `Mods` beside the application.

A self-contained .NET publish does not bundle the operating system's Vulkan driver/loader. The target PC still needs a Vulkan-capable graphics driver (Vulkan 1.3 for the current renderer). This is not a requirement to install .NET.

GitHub Actions also creates Windows x64 and Linux x64 self-contained client artifacts. Open the successful workflow run and download the artifact named `Starforge-Client-win-x64` or `Starforge-Client-linux-x64`.

## Existing debug arena

The client already contains a dedicated test arena:

- `F3` toggles arena geometry.
- `F4` toggles debug telemetry.
- The arena contains a floor, perimeter walls, distance gates, a slalom, impact panels of different thicknesses, a ramp, and a speedometer.
- The speedometer has 12 segments and a 240 km/h display range.

These are client-side visualization/debug controls. They do not imply that every visible arena prop has a server-authoritative collision body.

## Next debug-console layer

A full SS14-style in-game command console and spawn command system is a separate gameplay feature. The current repository has no general command registry/permission pipeline, so this change deliberately does not add unsafe ad-hoc commands to the network protocol. The next step is a server-authoritative developer command registry with permission checks and commands such as `spawn`, `spawnship`, `arena_reset`, and `teleport`.
