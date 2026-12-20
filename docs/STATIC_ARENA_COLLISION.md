# Static arena collision

## Scope

The collision response is authoritative and server-side. The first fixed collision world is the debug arena in the home development sector. The geometry is shared in GameShared.Debugging.DebugArenaGeometry; only primitives with IsObstacle = true become colliders. Distance gates and grid lines remain visual markers.

StaticBoxCollisionSystem is registered only for GalaxyRegistry.HomeSectorId. Other sector runtimes keep their standard ECS system list. New ships in the home development sector spawn at Y=2 m so the starter hull and its lower/offset modules begin above the debug arena floor (top surface Y=-0.55 m), rather than requiring multi-block depenetration on their first tick.

## Collision representation

The ship collision body is the set of connected, surviving spatial block instances, not one large whole-ship OBB:

- Every spatial block is transformed from ship-local to world coordinates.
- The block's prototype convex hull and exact instance dimensions/orientation define its narrowphase shape.
- An OBB envelope is used only to reject distant pairs cheaply.
- Disconnected blocks and blocks with zero health are excluded from the active ship body.

Static arena obstacles are box-shaped convex hulls. SAT uses both hulls' face normals and cross products of edge directions. This prevents a wedge, corner wedge or beveled block from colliding through the empty space inside its OBB envelope.

The collision system resolves one earliest contact at a time for each ship. This keeps impulse application deterministic and gives the remaining fixed-step time back to the solver after each contact.

## Simulation order

The system is executed after ShipControlSystem and KinematicMovementSystem.

1. The entity's integrated translation and rotation are rolled back to the beginning of the fixed step.
2. Exact convex overlap is resolved before attempting further movement.
3. A swept OBB envelope, expanded by the maximum vertex travel caused by rotation, rejects distant pairs.
4. Conservative advancement sweeps each candidate convex block through simultaneous linear translation and world-space rotation. Each iteration recomputes the convex SAT separation gap and bounds the normal projection of each vertex using its exact normal velocity and a sinusoidal angular-acceleration envelope. A rotation parallel to a separating plane therefore does not consume the iteration budget when its gap is constant.
5. The earliest block/obstacle time of impact is selected.
6. The entity is moved to the collision pose, a rigid-body impulse is applied, and the remaining fraction of the step is simulated with the updated linear and angular velocities.
7. A final bounded penetration-correction pass removes residual overlap.

Rotational CCD is continuous for the constant angular-velocity segment between contacts. When maximum vertex travel from rotation is at most 1 mm, the solver uses the established linear-only fast path because the omitted arc is below the 2 mm static collision skin. Above that threshold, it uses conservative advancement with a bounded iteration count and reports a conservative early contact if the budget is exhausted; this favors preventing tunnelling over allowing a fast rotating block to pass through an obstacle. A contact tolerance bounds the early-contact distance.

## Contact response

The contact normal points from the obstacle toward the ship. The effective mass at the contact includes:

- inverse ship mass;
- the contact arm from center of mass;
- the structure inertia tensor.

A normal impulse applies restitution (0.18). A bounded Coulomb-style tangential impulse applies friction (0.28). The same impulse updates linear and angular velocity, allowing off-center collisions to rotate the ship.

The contact point is formed from the center of the actual support features (face, edge or vertex) on both convex hulls. This avoids applying an artificial torque at one arbitrary support vertex for a broad face contact. The physical center of mass is taken from BlockStructure.Stats.

## Impact damage

Damage is based on normal closing speed at the contact point:

`E = 0.5 * m * vClosing^2`

The initial debug tuning uses a minimum closing speed of 2 m/s, 1 damage point per 1,500 J, and a maximum of 50 damage points per impact.

Damage is applied directly to the spatial block that produced the collision contact, at its actual support surface. It no longer guesses the target by searching the entire ship for the leading block.

- Legacy blocks continue through the existing adaptive voxel damage path.
- Freeform OBB blocks lose instance health; destroying one also applies the existing disconnected-section cleanup.

A small adaptive voxel fragment can be removed while the legacy integer HP summary remains unchanged. That summary rounds up for compatibility; tests verify the actual removed voxel volume instead.

StaticBoxCollisionSystem exposes last-contact diagnostics and the most recent successful damage event for automated tests and future developer UI: contact point/normal/velocity, closing speed, impact energy, damage amount, target instance ID and DamageOutcome. Repeated contacts against a voxel already removed during the same fixed step do not erase the previous successful damage result.

## Current limitations

This is a bounded first version, not a complete rigid-body physics engine:

- The debug arena still uses static obstacles; dynamic ship-vs-ship or ship-vs-moving-object impulses are not implemented.
- The fixed debug static arena only exists in the home development sector.
- Adaptive voxel leaves removed by damage are not yet individual collision primitives; the parent block's convex hull remains the collision shape until the dedicated voxel collision/fracture stage.
- Physics velocity is not yet a separately replicated client telemetry channel.

## Tests

StaticArenaCollisionTests covers:

- swept SAT against a 0.25 m obstacle at high displacement;
- overlap normal and minimum translation depth for OBB primitives;
- convex wedge overlap rejection when an obstacle lies in the empty part of its OBB;
- convex swept collision: false-positive rejection in an empty wedge corner and a real high-speed wedge impact;
- movement away from a touching wall;
- collision-system isolation to the home sector;
- rotational sweep detects a mid-arc impact even when the start and end poses are clear, and rejects an obstacle outside the angular path;
- rotation parallel to a separating plane does not consume the CCD iteration budget or block forward motion;
- sub-millimetre rotational travel uses the linear-only fast path;
- an off-center main engine still advances the ship while its thrust creates angular velocity;
- the home-sector spawn starts clear of the debug arena floor;
- server ECS integration: the ship cannot cross the runway end wall, the contact point rebounds, and localized voxel material is removed.
