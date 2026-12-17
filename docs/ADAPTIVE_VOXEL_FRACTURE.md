# Adaptive voxel fracture

Adaptive voxel fracture is a foundational part of Starforge's ship geometry model. It is not a visual-only damage effect and it does not create one ECS entity per voxel.

## Current implementation

`Engine.Structures.AdaptiveVoxelBlock` stores a block as a lazily expanded octree:

- A new block is one leaf node, regardless of its physical dimensions.
- A split creates eight equal 3D octants. In a side/top view this appears as four quadrants; the full volume has eight children.
- A damage event carries a normalized local hit point and incoming damage.
- Material hardness reduces effective damage.
- If an impact would push a node's remaining integrity past its fracture threshold, only that node is split. This means repeated small hits can eventually fracture a region too. The same impact follows the child containing the hit point and may split it again.
- At the deepest permitted level, damage reduces that leaf's integrity. A leaf whose integrity reaches zero is removed from the surviving geometry.
- Manual builder subdivision uses the same tree and splits only the leaf selected by a normalized point.
- Splitting distributes current and maximum integrity evenly across children. It therefore conserves integrity, volume, and mass until material is actually destroyed.
- Remaining mass and center of mass are calculated from surviving material, so asymmetric damage shifts the block's physical center.
- A per-block node budget and maximum depth prevent unbounded subdivision.

## Material model

`VoxelMaterial` currently contains:

- `Density`: mass per world-volume unit.
- `Hardness`: divisor applied to incoming damage.
- `IntegrityPerUnitVolume`: maximum integrity per world-volume unit.
- `FractureThreshold`: fraction of maximum integrity that defines the reserve; subdivision starts when an impact would push the current leaf below that reserve.

The threshold is a tuning parameter, not a universal material constant. Weapon energy, impact area, projectile type, and armor angle will be incorporated by the combat/impact layer before it calls this geometry primitive.

## Performance constraints

- No voxel tree is allocated until a block is split.
- Only the impacted branch is expanded by a point impact.
- Leaves and internal nodes are plain data objects, not ECS entities.
- Every block has a hard node budget; the default is 65,535 allocated nodes and the maximum depth is 8.
- Default subdivision stops at one-world-unit fragments: a 4×4×4 block naturally gets two subdivision levels (4→2→1). Callers may explicitly opt into finer fragments.
- Rendering, collision, persistence, and networking should consume leaf snapshots or compact tree deltas, not traverse the tree every frame without a reason.

## Integration roadmap

1. **Geometry kernel (current stage):** lazy octree, localized damage, manual split, material properties, integrity/volume/mass accounting, limits, and unit tests.
2. **Ship structure integration:** store adaptive geometry per placed block, preserve existing unit-cell ships, and make structure mass/center of mass account for surviving voxel volume.
3. **Impact pipeline:** map world-space ray/projectile contacts to normalized block-local coordinates; add impact radius/area and weapon/material response.
4. **Builder integration:** select a block region and subdivide it deliberately; add merge/coalesce and repair operations.
5. **Rendering and collision:** generate/batch surfaces from surviving leaves, remove internal faces, and build collision data from changed regions only.
6. **Networking and persistence:** server-authoritative damage commands and compact deterministic fracture deltas; version blueprint serialization.
7. **Debris and gameplay:** detach connected fragments, apply momentum, salvage, heat, and secondary damage.

## Deliberate non-goals for this first stage

- No client-side authoritative damage.
- No per-voxel ECS entities.
- No probabilistic client-side destruction. The initial core is deterministic so server and clients can reproduce the same result; probabilistic material failure, if needed, must use a server-issued deterministic seed.
- No rendering or collision mesh generation yet.
- No automatic merge of adjacent leaves yet; coalescing must preserve material, integrity, and damage history.
