# Performance audit and collision broadphase baseline — 2026-12-21

## Scope and evidence

- Audited master commit: `6d46c9e51fb9659207044116de223b1ddd69777d`.
- Audited code: `DynamicShipCollisionSystem`, `StaticBoxCollisionSystem`, `ShipStructureComponent`, `KinematicMovementSystem`, `EntityManager`, `ShipActuatorAllocator`, server tick/replication loop, and relevant tests.
- Current master CI: .NET build/test succeeded; **468/468 tests passed** (13 seconds in the recorded CI job).
- PR #169 code/test commit `d1ded0fcef727331233dfcb2a4c001d772b1931f`: **469/469 tests passed**, 0 skipped (GitHub Actions run 50863990937).
- PR #169 Release workflow run 50863990836: all four publish jobs passed — Game/Server × linux-x64/win-x64. The GitHub Release creation step was skipped as expected for a pull request; packages were built and uploaded as CI artifacts.
- Subsequent PR commits only updated documentation; no source or test files changed after the validated code/test commit.
- No wall-clock benchmark or GPU/Vulkan runtime profile was executed in this audit. CI test duration is not a simulation-performance benchmark.

## Findings

### P0 — dynamic broadphase checked every possible body pair

The old dynamic collision code gathered the active physics bodies and traversed every pair in both the swept/CCD discovery pass and the discrete-contact pass. The bodies were sorted by position, but the nested loops did not use that order to stop scanning distant bodies. This gives quadratic pair enumeration even when the sector is sparse and no collision occurs.

The existing whole-ship collision proxy was already a single cached conservative hull envelope. `ShipStructureComponent.TryGetCollisionProxy` rebuilds it only when `GeometryRevision` changes. Therefore the main observed problem was not one collision test per ship block; it was the body-pair broadphase.

### P1 — duplicate narrowphase work

A pair with a discrete manifold could be evaluated once during initial contact discovery and again during the later discrete pass, although neither body had moved. The previous regression test recorded two narrowphase tests for a single face-to-face ship collision.

### P1 — allocations and secondary hot paths

The collision step creates transient lists, body/collider arrays, contact candidate collections, and hash sets. Some LINQ operations remain in contact selection and actuator processing. In particular, `ShipActuatorAllocator.Allocate` orders the actuator set, materializes arrays and sets, and scans/removes stale runtime IDs during the fixed-step path. These are candidates for the next measured optimization pass, not yet proven frame-time bottlenecks.

### P2 — bounded static collision and entity queries

The test arena's static collision system linearly visits its obstacle list for each ship/contact iteration. The current arena is small and fixed, so a spatial index is not the first optimization target. `EntityManager.Query` scans all entities and checks component dictionaries; this is acceptable as a simple ECS baseline, but will need profiling as entity counts grow. Network interest management is currently sector-level rather than spatial within a sector.

## Change prepared in this branch

Branch: `perf/dynamic-collision-broadphase`.

1. Sort swept bounds by minimum X and stop a pair scan once the next interval starts beyond the current interval's maximum X (sweep-and-prune).
2. Repeat the sweep using current end-of-step bounds for discrete contacts.
3. Cache initial discrete manifolds and reuse them when neither body was changed by CCD; recompute contacts only for pairs involving a body whose transform was changed by CCD.
4. Sort swept contacts with `List.Sort` rather than a LINQ ordering pipeline.
5. Add `LastBroadphaseCandidateCheckCount` and a regression test with 96 widely separated dynamic bodies.
6. Change the single ship/ship manifold test to expect one narrowphase evaluation rather than two.

The broadphase is still worst-case quadratic when many bodies have overlapping X intervals. It is an incremental sweep-and-prune baseline, not a full spatial hash/tree and not a claim of constant-time collision detection.

## Validation criteria

- Preserve all collision, momentum, CCD, multi-contact, and networking regression tests.
- For 96 widely separated bodies, keep broadphase candidate checks below 10% of the all-pairs count and perform no narrowphase tests.
- [x] Run the full Release build/test workflow on the PR code/test commit: 469/469 tests passed; all four release publish jobs succeeded.
- Do not claim an FPS or millisecond improvement until a reproducible runtime benchmark has been run on a defined scenario/hardware configuration.

## Follow-up priorities

1. Capture repeatable server tick timings and collision counters for sparse, clustered, and dense scenes (e.g. 32/128/512/1024 dynamic bodies), including p50/p95/p99 rather than a single average.
2. Profile per-tick allocations; then reuse collision work buffers and cache sorted actuator definitions when a ship's geometry revision changes.
3. Add a static obstacle spatial index only when obstacle counts justify it.
4. Add within-sector spatial interest management and load tests before increasing the supported entity/player scale.
5. Revisit ECS pools/archetypes only if profiling shows component lookup/iteration dominates.

## Current conclusion

The main avoidable scaling problem found in code review is all-pairs dynamic broadphase enumeration. PR #169 replaces the sparse-scene all-pairs scan with sweep-and-prune and removes one redundant narrowphase pass for stable discrete contacts. Code/test CI and all four release package builds passed (469/469); runtime timing improvement remains unmeasured pending an in-game/server benchmark.


## Runtime tick telemetry prepared in PR #170

The server tick loop now measures the synchronous `TcpGameServer.Update` call for each fixed simulation step. A rolling window of 300 samples (nominally five seconds at 60 Hz) reports:

- p50, p95, p99 and maximum Update duration in milliseconds;
- number of samples exceeding the 16.67 ms 60 Hz tick budget;
- average managed bytes allocated on the server tick thread per Update;
- connected client count and active/loaded sector counts.

Sampling uses preallocated buffers and does not create per-tick arrays or LINQ pipelines. Sorting and console output happen once per completed window. Unit tests cover percentile selection, budget counting, allocation averages, partial-window behavior and reset between windows.

This is runtime observability, not an FPS benchmark. The measurement covers the synchronous server Update call on its tick thread; it does not include OS sleep, GPU/client rendering, or allocations on background networking tasks. Real results still need to be collected by launching the server with active players and inspecting its `[perf]` log lines.


## Collision counters added in PR #171

The existing tick profiler also averages dynamic collision counters across the same 300-step window, summed over active sector runtimes:

- dynamic body count;
- sweep-and-prune candidate checks (both swept and end-pose passes);
- overlapping broadphase pairs;
- convex narrowphase tests;
- resolved manifolds and swept contacts.

Each sector retains the exact `DynamicShipCollisionSystem` instance registered in its ECS runner. `TcpGameServer.Update` reads these counters immediately after that sector's existing system update and sums them. It does not query entities a second time or construct per-tick diagnostic collections. Inactive sectors contribute nothing; a server update with no connected clients records zero collision work.

The values shown in `physics_avg` are per-tick averages over the report window. They make it possible to distinguish high tick cost with few collision candidates from high cost caused by a dense contact scene.


## Actuator hot-path caching added in PR #173

The allocator's actuator order is stable until the ship structure's `GeometryRevision` changes. PR #173 now sorts the cached actuator array once during propulsion-cache rebuild (`Priority`, then `InstanceId`) and reuses a single read-only view. Stale per-actuator runtime states are pruned on that same rebuild, rather than using a per-tick LINQ scan and temporary `HashSet`/array.

The allocator now receives the already ordered array directly. Its two brake-force `Where().Sum()` passes are straightforward indexed loops. The force, torque, power-budget, response smoothing and angular-momentum equations are unchanged. Tests assert deterministic priority/ID order and reuse of the cached read-only view; PR CI passed 473/473 tests and all four release publish jobs.

This does not remove all allocator allocations: the per-tick command list and one command object per actuator remain. They should be measured in the `[perf]` logs before deciding whether a reusable command workspace is worthwhile. No FPS or millisecond improvement is claimed without runtime measurements.

## Simulation membership snapshots added after PR #173

The server connection set changes only when an authenticated client is activated or disconnected, and both operations already run under `_simulationLock`. `TcpGameServer` now rebuilds its connection array at those two boundaries and reuses the same array in every simulation tick instead of calling `_clients.Values.ToArray()` at 60 Hz.

Likewise, `SectorRuntimeManager` now rebuilds its active-runtime array only when a player attaches, detaches, or moves between sectors. `ActiveRuntimeCount` becomes an O(1) array-length read, while the simulation iterates a `ReadOnlySpan<SectorRuntime>` without a LINQ iterator. The active set and order are still drawn from the same concurrent runtime collection; only the refresh time changes. Sector runtime tests cover empty, single-active, moved, and fully inactive states.

This removes repeated connection-array copies and active-sector scans/iterator creation from the tick path. It does not establish a wall-clock or FPS gain; the next useful step remains collecting the server's real `[perf]` windows and checking the remaining actuator command-list allocations before attempting object reuse.

## Follow-up optimization pass — 2026-12-23

This section records the follow-up work after the 2026-12-21 baseline. It supersedes the older statements above about per-tick actuator command and collision-workspace allocations.

### Actuator command workspace (PR #190, merged)

- ShipStructureComponent now owns a reusable actuator command workspace for that ship.
- The per-tick command list and per-actuator command objects are reused; capacity grows only when required.
- Existing actuator ordering, power budgeting, brake limiting, response smoothing, and force/torque equations were preserved.
- A warmed-up 256-tick allocation regression test passed with a budget of at most 64 managed bytes.

### Dynamic collision workspace (PR #191, merged)

- Each DynamicShipCollisionSystem owns its scratch collections and object pools; they are not shared across sector runtimes.
- Broadphase/discrete-contact lists, pair dictionaries/sets, collision-body objects, contact-constraint objects, and local/world collider arrays are reused after warm-up.
- Dynamic collider collection no longer materializes a LINQ projection and array every tick.
- EntityManager.Query<TFirst,TSecond>(List<Entity>) provides a reusable-list path without a yield iterator.
- A 96-body sparse-scene test passed after 32 warm-up ticks and 128 measured ticks with a <=64-byte managed-allocation budget.

### Convex manifold and CCD workspace (PR #192, open)

- ConvexBlockCollision.Workspace reuses SAT axes, edge-direction buffers, projected face polygons, clipping buffers, and selected vertex indices.
- The new span-based manifold API writes contact points into caller-owned memory and returns normal, penetration, and point count. The old array-returning API remains for compatibility.
- Dynamic contacts store up to four manifold points inline; per-contact Vector3[] allocations are removed from the dynamic solver.
- Dynamic pair CCD, single-body rotational CCD, and static-arena overlap/sweep paths reuse one workspace owned by their sector-local system instance.
- Static and dynamic collision systems now use the buffered ECS query path. Static query buffers are cleared after each step so they do not retain entity references between ticks.
- Allocation regression coverage includes repeated face-face manifolds, persistent two-ship contact, rotational pair CCD, single-body rotational CCD, sparse broadphase, and static-arena entity gathering.

### CI evidence and limits

- PR #192 head 96bea4822c615e3e849f72c69ff6bb89f74fa4a1: .NET build succeeded with 0 warnings and 0 errors; 508/508 tests passed, 30/30 logical groups passed.
- Demo Client Linux and Windows publish jobs passed.
- Release Game/Server publish jobs passed for linux-x64 and win-x64.
- PR #190 and #191 are merged. PR #192 remains open; its changes are not part of master yet.
- These tests demonstrate reduced managed allocations in warmed-up scenarios. They do not establish an FPS, p50/p95/p99 tick-time, or throughput improvement. Those still require runtime [perf] samples from reproducible sparse, clustered, and dense scenarios.