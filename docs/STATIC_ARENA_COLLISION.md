# Static arena collision

## Scope

The first collision pass is an authoritative server-side system for the fixed debug arena. The geometry is shared in GameShared.Debugging.DebugArenaGeometry; only primitives with IsObstacle = true become colliders. Distance gates and grid lines remain visual markers.

StaticBoxCollisionSystem is registered only for GalaxyRegistry.HomeSectorId. Other sector runtimes keep their standard ECS system list.

## Collision representation

The ship currently uses one conservative oriented bounding box (OBB):

- Center: entity transform position.
- Orientation: entity transform rotation.
- Half extents: component-wise maximum of the absolute BlockStructure.Stats.BoundsMin and BoundsMax.

The obstacles use the center, half-extents and orientation from the shared arena primitives.

This ship OBB is intentionally conservative. It prevents tunnelling and gives a stable first contact surface, but it can contact early around concave or asymmetrical ships where the bounding volume contains empty space. Impact damage therefore does not assume the OBB contact point is occupied by a block: it finds the real block surface that leads toward the obstacle and applies damage there.

## Simulation order

The system is executed after ShipControlSystem and KinematicMovementSystem.

1. The entity's integrated translation is rolled back to the start of the fixed step.
2. Existing penetration is resolved before attempting further movement.
3. Continuous SAT sweeps the OBB along the remaining linear displacement against each static obstacle.
4. The earliest time of impact is selected.
5. The entity is moved to contact, a collision impulse is applied, and the remaining fraction of the step is simulated.
6. A final bounded penetration-correction pass removes small residual overlaps.

The swept test is continuous for linear translation. The ship orientation is treated as constant during one sweep.

## Contact response

The contact normal points from the obstacle toward the ship. The effective mass at the contact includes:

- inverse ship mass;
- the contact arm from center of mass;
- the structure inertia tensor.

A normal impulse applies restitution (0.18). A bounded Coulomb-style tangential impulse applies friction (0.28). The same impulse updates linear and angular velocity, allowing off-center collisions to rotate the ship.

The contact calculation uses the physical center of mass from BlockStructure.Stats, not the entity origin.

## Impact damage

Damage is based on normal closing speed at the contact point:

`E = 0.5 * m * vClosing^2`

The initial debug tuning uses a minimum closing speed of 2 m/s, 1 damage point per 1,500 J, and a maximum of 50 damage points per impact.

The selected target is the actual spatial block whose support surface leads toward the obstacle and is nearest to the contact point in the tangential plane.

- Legacy blocks continue through the existing adaptive voxel damage path.
- Freeform OBB blocks lose instance health; destroying one also applies the existing disconnected-section cleanup.

A small adaptive voxel fragment can be removed while the legacy integer HP summary remains unchanged. That summary rounds up for compatibility; tests verify the actual removed voxel volume instead.

StaticBoxCollisionSystem exposes last-impact diagnostics for automated tests and future developer UI: closing speed, impact energy, damage amount, target instance ID and DamageOutcome.

## Current limitations

This is a bounded first version, not a complete rigid-body physics engine:

- Ship collision uses a conservative whole-ship OBB, not exact per-block collision.
- Rotational sweep within a fixed step is not implemented.
- Dynamic ship-vs-ship or ship-vs-moving-object impulses are not implemented.
- Gravity, falling and ground support are not implemented.
- The debug static arena only exists in the home development sector.
- Physics velocity is not yet a separately replicated client telemetry channel.

## Tests

StaticArenaCollisionTests covers:

- swept SAT against a 0.25 m obstacle at high displacement;
- overlap normal and minimum translation depth;
- movement away from a touching obstacle;
- collision-system isolation to the home sector;
- server ECS integration: the ship cannot cross the runway end wall, the contact point rebounds, and localized voxel material is removed.

Latest Release CI on PR #121: 351/351 tests passed, zero skipped.