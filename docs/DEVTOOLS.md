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

The geometry is rendered by the client, while physical obstacles are also registered by the server in Home Sector through `StaticBoxCollisionSystem`. Only primitives marked `IsObstacle` receive collision bodies; distance gates and grid markings remain visual guides. F3 controls visibility, not server physics activation. F4 shows client-measured/interpolated movement telemetry, not a full authoritative physics trace.

## Developer console

Press `F2` in the game client to open or close the in-game Developer Console. While it is open, the cursor is released and gameplay input is captured by the UI.

Developer commands are authorized by the server using the authenticated permanent `PlayerId`. To grant access, add one or more PlayerIds to `STARFORGE_DEVELOPER_PLAYER_IDS` before starting the server:

Linux/macOS:

```bash
export STARFORGE_DEVELOPER_PLAYER_IDS="00000000-0000-0000-0000-000000000000"
./tools/starforge.sh server
```

Windows PowerShell:

```powershell
$env:STARFORGE_DEVELOPER_PLAYER_IDS = "00000000-0000-0000-0000-000000000000"
./tools/starforge.ps1 server
```

The list accepts comma-, semicolon-, or whitespace-separated GUIDs. An empty value disables developer access. Malformed GUIDs stop server startup rather than silently granting or guessing access.

Read-only diagnostic commands:

| Command | Result |
|---|---|
| `help` | Lists registered commands |
| `status` | Shows the authenticated PlayerId, mode, sector, controlled entity and server connection/sector counts |
| `arena` | Reports Home Sector availability and test-arena obstacle/primitive counts |
| `spawnship` | Creates a temporary collision-test ship in front of the current ship; it moves toward the player ship |
| `arena_reset` | Removes temporary developer-spawned entities from Home Sector |

The client sends a `developerCommand` request and receives a normal `commandResult` with the matching request ID. The server independently checks the PlayerId and applies a dedicated rate limit. Editing a local client or sending a forged role field cannot grant access.


The commands `spawnship` and `arena_reset` modify the world and are restricted to Home Sector. `spawnship` creates a temporary ship ahead of the current ship and sends it toward the player ship, so the two can be used to exercise authoritative collision handling. `arena_reset` removes only entities created by developer spawn commands. These temporary ships replicate to nearby clients but are excluded from persistent sector snapshots. Teleport and general-purpose entity spawning remain unimplemented.
