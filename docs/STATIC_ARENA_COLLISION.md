# Static arena collision

## Scope

Collision response is authoritative and server-side. The first fixed collision world is the debug arena in the home development sector. Geometry is shared in `GameShared.Debugging.DebugArenaGeometry`; only primitives with `IsObstacle = true` become colliders. Distance gates and grid lines remain visual markers.

`StaticBoxCollisionSystem` is registered only for `GalaxyRegistry.HomeSectorId`. Other sector runtimes keep their standard ECS system list. New ships in the home development sector spawn at Y=2 m so the starter hull and its lower/offset modules begin above the debug arena floor (top surface Y=-0.55 m).

## Collision representation

Every ship uses one cached collision proxy instead of one collider per block:

- `ShipStructureComponent.TryGetCollisionProxy` builds a conservative local-space AABB around all connected, surviving spatial block shapes.
- The proxy is cached against `BlockStructure.GeometryRevision`; it is rebuilt only after the structure's geometry or block health changes.
- Static and dynamic ship collision systems use this single box for overlap tests and continuous collision detection.
- The ship's actual mass, center of mass and inertia tensor still come from `BlockStructure.Stats`, not from the proxy.

This changes ship collision complexity from block-pair work to one convex shape pair per candidate ship/body pair. A ship with hundreds of blocks therefore contributes one collision shape to the ship-level solver. Generic dynamic entities can still provide their own collider sets.

The proxy is deliberately conservative. It encloses gaps and concave areas between distant hull sections, so an obstacle or another ship may be detected before it reaches visible block geometry. This trades exact per-block contact fidelity for predictable bounded collision work. A future damage/armor stage can add more precise localized geometry without bringing block-pair rigid-body solving back into the fixed-step path.

Arena obstacles remain box-shaped convex hulls. SAT and conservative advancement still use convex geometry for the single ship proxy against each obstacle.

The collision system resolves one earliest contact at a time for each ship. This keeps impulse application deterministic and gives the remaining fixed-step time back to the solver after each contact.

## Simulation order

The system is executed after `ShipControlSystem` and `KinematicMovementSystem`.

1. The entity's integrated translation and rotation are rolled back to the beginning of the fixed step.
2. The whole-ship proxy is tested for exact convex overlap before attempting further movement.
3. A swept OBB envelope, expanded by the maximum vertex travel caused by rotation, rejects distant obstacles.
4. Conservative advancement sweeps the proxy through simultaneous linear translation and world-space rotation.
5. The earliest proxy/obstacle time of impact is selected.
6. The entity is moved to the collision pose, a rigid-body impulse is applied, and the remaining fraction of the step is simulated with the updated linear and angular velocities.
7. A final bounded penetration-correction pass removes residual overlap.

Rotational CCD is continuous for the constant angular-velocity segment between contacts. When maximum vertex travel from rotation is at most 1 mm, the solver uses the linear-only fast path because the omitted arc is below the 2 mm static collision skin. Above that threshold, it uses conservative advancement with a bounded iteration count and reports a conservative early contact if the budget is exhausted. This favors preventing tunnelling over allowing a fast rotating proxy to pass through an obstacle.

## Contact response

The contact normal points from the obstacle toward the ship. The effective mass at the contact includes:

- inverse ship mass;
- the contact arm from center of mass;
- the ship structure inertia tensor.

A normal impulse applies restitution (0.18). A bounded Coulomb-style tangential impulse applies friction (0.28). The same impulse updates linear and angular velocity, allowing off-center collisions to rotate the ship.

The contact point is formed from support features on the whole-ship proxy and the obstacle. Physical mass properties continue to use the actual structure's center of mass and inertia tensor.

## Impact damage

Damage is calculated as one aggregate value for the whole ship from normal closing speed at the contact point:

`E = 0.5 * m * vClosing^2`

The initial debug tuning uses a minimum closing speed of 2 m/s, 1 damage point per 1,500 J, and a maximum of 50 damage points per impact.

The collision pass records closing speed, impact energy, aggregate damage, contact point, normal and contact velocity. It does **not** apply this damage to individual blocks yet. Distributing damage across armor, hull blocks, adaptive voxel fragments or internal modules is intentionally deferred to a separate damage system.

## Current limitations

This is a bounded first version, not a complete rigid-body physics engine:

- The whole-ship AABB proxy can report contact in empty/concave spaces between ship sections.
- Aggregate damage is calculated but not yet applied to the ship's blocks.
- The debug arena still uses static obstacles; it only exists in the home development sector.
- Adaptive voxel leaves are not individual collision primitives.
- Physics velocity is not yet a separately replicated client telemetry channel.

## Tests

`StaticArenaCollisionTests` covers:

- swept SAT against a 0.25 m obstacle at high displacement;
- overlap normal and minimum translation depth for OBB primitives;
- convex wedge overlap rejection and real swept wedge impacts at the convex collision helper level;
- movement away from a touching wall;
- collision-system isolation to the home sector;
- rotational sweep detection when endpoint poses are clear, and rejection of an obstacle outside the angular path;
- rotation parallel to a separating plane and the sub-millimetre rotational fast path;
- an off-center main engine still advances the ship while its thrust creates angular velocity;
- the home-sector spawn starts clear of the debug arena floor;
- server ECS integration: the whole-ship proxy prevents crossing the runway end wall, rebounds, and calculates aggregate damage without changing block health.
