# Adaptive voxel fracture

Adaptive voxel fracture is a foundational part of Starforge's ship geometry model. It is not a visual-only damage effect and it does not create one ECS entity per voxel.

## Current implementation

`Engine.Structures.AdaptiveVoxelBlock` stores a block as a lazily expanded adaptive subdivision tree:

- A new block is one leaf node, regardless of its physical dimensions.
- A split divides only axes whose world-space size exceeds the configured minimum fragment size. Depending on the shape, one split creates 2, 4, or 8 children. This supports non-uniform dimensions such as 1×2×7 without slicing the already-thin axis.
- A damage event carries a normalized local hit point and incoming damage.
- Material hardness reduces effective damage.
- If an impact would push a node's remaining integrity past its fracture threshold, only that node is split. This means repeated small hits can eventually fracture a region too. The same impact follows the child containing the hit point and may split it again.
- At the deepest permitted level, damage reduces that leaf's integrity. A leaf whose integrity reaches zero is removed from the surviving geometry.
- Manual builder subdivision uses the same tree and splits only the leaf selected by a normalized point.
- Splitting distributes current and maximum integrity evenly across children. It therefore conserves integrity, volume, and mass until material is actually destroyed.
- Remaining mass and center of mass are calculated from surviving material, so asymmetric damage shifts the block's physical center.
- A per-block subdivision reserve is shared by the entire descendant tree. Every successful split consumes one reserve point, so child fragments cannot each reset or multiply the original budget. Multiple blocks can also share a thread-safe `SubdivisionBudgetPool` to enforce a structure-wide reserve. A separate node-allocation cap and maximum depth provide hard safety limits.

## Material model

`VoxelMaterial` currently contains:

- `Density`: mass per world-volume unit.
- `Hardness`: divisor applied to incoming damage.
- `IntegrityPerUnitVolume`: maximum integrity per world-volume unit.
- `FractureThreshold`: fraction of maximum integrity that may be lost before subdivision begins. For example, 0.05 starts refinement when an impact would take a leaf below 95% of its maximum integrity. This is a material damage threshold, not the separate subdivision budget.

The threshold is a tuning parameter, not a universal material constant. Weapon energy, impact area, projectile type, and armor angle will be incorporated by the combat/impact layer before it calls this geometry primitive.

## Performance constraints

- No voxel tree is allocated until a block is split.
- Only the impacted branch is expanded by a point impact.
- Leaves and internal nodes are plain data objects, not ECS entities.
- Every block has a shared subdivision reserve (default 8,191 split operations), a hard node budget (65,535 allocated nodes), and a maximum depth of 8. The reserve is consumed by the tree as a whole, not independently by every child. Blocks belonging to the same structure may receive the same thread-safe `SubdivisionBudgetPool` to cap their combined refinement.
- Default subdivision targets one-world-unit fragments on each axis independently. Non-power-of-two dimensions are supported; callers can configure a different minimum fragment size and a separate maximum depth.
- Rendering, collision, persistence, and networking should consume leaf snapshots or compact tree deltas, not traverse the tree every frame without a reason.

## Integration roadmap

1. **Geometry kernel (current stage):** lazy adaptive subdivision tree, localized damage, manual split, arbitrary positive dimensions, per-axis minimum fragment size, shared subdivision reserve, hard node/depth limits, material properties, integrity/volume/mass accounting, and unit tests.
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
