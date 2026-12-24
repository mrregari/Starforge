# Portable ship blueprint, format v1

The portable blueprint is a template of a ship's block geometry. It is not a runtime save of a living ship.

The current implementation is exposed by `Engine.Structures.ShipBlueprintService`:

- `Capture(structure, name)` creates a document from a valid, connected structure.
- `Serialize(document)` produces UTF-8 JSON.
- `Deserialize(bytes)` parses and validates the document structure.
- `Validate(document, registry)` verifies compatibility with the current content/prototype registry.
- `Restore(document, registry)` creates a new `BlockStructure` and restores connected spatial blocks.

## Document layout

The v1 document contains:

| Field | Meaning |
|---|---|
| `formatVersion` | Required format version. V1 is `1`. |
| `name` | Human-readable blueprint name, 1–128 characters. |
| `createdAtUtc` | Creation timestamp in ISO 8601 form. |
| `gridSizeX/Y/Z` | Original grid dimensions, each 3–256. |
| `corePrototypeId` | Stable prototype ID for the core block. |
| `blocks` | All non-core block instances. |

Each entry in `blocks` stores a stable `prototypeId`, center coordinates, independent dimensions in meters, and a quaternion orientation in X/Y/Z/W order. Centers use the source structure's local coordinate frame, whose origin is the center of the original grid.

A shortened example:

```json
{
  "formatVersion": 1,
  "name": "Scout",
  "createdAtUtc": "2026-12-24T12:00:00+00:00",
  "gridSizeX": 7,
  "gridSizeY": 7,
  "gridSizeZ": 7,
  "corePrototypeId": "core",
  "blocks": [
    {
      "prototypeId": "hull",
      "centerX": 1.0,
      "centerY": 0.0,
      "centerZ": 0.0,
      "sizeX": 1.5,
      "sizeY": 1.0,
      "sizeZ": 1.0,
      "rotationX": 0.0,
      "rotationY": 0.0,
      "rotationZ": 0.149438,
      "rotationW": 0.988771
    }
  ]
}
```

The example is illustrative; the service validates every numeric value and the target prototype before import.

## Compatibility and validation

The document deliberately stores `PrototypeId`, not the runtime numeric `BlockId`. Numeric IDs can change when mods or content packages are added in a different order. Import resolves each prototype ID against the current `BlockRegistry`.

Import rejects unsupported format versions, invalid grid sizes, missing core prototypes, unknown/non-buildable block prototypes, unsupported dimensions, invalid quaternions, malformed JSON, overlapping blocks, disconnected geometry, and payloads larger than 4 MiB. The document may contain at most 4095 non-core blocks.

Restoration creates a new structure. It recalculates runtime block IDs and instance IDs, restores full prototype health, validates contact connectivity from the core, then commits the connected layout in batches of at most 256 blocks. The order of records in the JSON file does not need to be a construction order.

## Intentionally not stored in v1

V1 is a construction template, not a damage-state save. It does not preserve current health, adaptive voxel fracture trees, transient combat/runtime state, arbitrary runtime parameter sets, player ownership, or network instance IDs. Importing a blueprint creates a fresh undamaged structure.

V1 also reflects the shape data available in the base content model. Per-instance shape overrides and future material/paint metadata require a compatible format extension and version policy before they can be promised as preserved.


## Local file library

`ShipBlueprintFileStore` stores these JSON documents in a local directory:

- `SaveNewAsync(document)` creates a new file under a random GUID; `SaveAsync(id, document)` atomically replaces a known entry.
- `LoadAsync(id)` performs bounded reading and structural JSON validation. `LoadCompatibleAsync(id, registry)` also validates the current content prototypes and size rules.
- `ListAsync()` returns metadata for valid entries and keeps corrupt files visible as invalid entries with a safe diagnostic. `DeleteAsync(id)` deletes an entry by GUID.
- File names are generated from GUIDs with the `.sfblueprint` extension. The display name inside JSON is never used as a path or filename.
- One library is limited to 4096 files; each document remains limited to 4 MiB. Writes go through a temporary file and atomic rename. Temporary files are cleaned up after failure.
- On Linux/macOS, the library directory is restricted to owner-only access and files to owner read/write. Symlinks and reparse points are rejected rather than followed.

The current client Builder exposes a local blueprint panel:
- Save the current private ship under a new GUID file.
- Refresh the list, inspect compatibility status, preview a selected blueprint, or delete an entry.
- Preview reconstructs a separate temporary `BlockStructure` and substitutes it into the render list with a cyan tint. The active Builder ship is not modified while previewing.
- In offline/local Builder mode, Apply replaces the private ship only after the preview has been fully restored and validated. The gameplay ship clone is recreated with matching grid dimensions so the next publish can copy the structure.
- In networked Builder mode, the client uploads the portable document in bounded 64 KiB chunks (maximum 4 MiB) with SHA-256 integrity verification. The server independently deserializes, validates, restores and previews the structure, then returns a short-lived one-use confirmation token and the current Builder revision.
- Apply sends a separate commit request. The server rechecks the token, Builder mode and unchanged revision, replaces the private structure and persists it. If persistence fails, the server restores the previous Builder object and revision. After a successful save, the server sends a full WorldSnapshot including grid dimensions and core PrototypeId; the client rebuilds the matching grid before applying the snapshot.
- Uploads are limited to one per session and eight concurrent uploads server-wide. Chunks must be ordered and have canonical sizes; sessions clear staged data on timeout, cancellation, mode change or disconnect. A stale revision or invalid checksum is rejected without changing the existing Builder.

Rename/export controls, explicit directory selection and per-instance shape/material metadata remain separate work. The Vulkan UI and multi-client import flow still require a manual smoke test.

## Safe use

Treat blueprint files as untrusted input. Always call `Deserialize` and `Validate(document, registry)` before using a document, and use `Restore` rather than manually writing block state into a live ship. The service builds and validates the full contact graph before returning the restored structure.
