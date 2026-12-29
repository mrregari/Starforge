# ECS component state policies

A component's policy is an explicit lifecycle contract, not an instruction to serialize its CLR fields automatically.

The flags are independent:

- `PrototypeData`: values originate in YAML/prototype configuration and provide initial component data.
- `RuntimeState`: the live simulation owns the current state; the component may be mutable or derived.
- `Replicated`: an explicit network message codec sends a projection of this component. Audience and update frequency remain defined by that message path.
- `Persisted`: an explicit versioned snapshot codec stores this component's durable state.

A component may combine prototype data and runtime state. Replicated or persisted state must also be runtime state. Every concrete production `IComponent` type must declare a policy.

## Current component matrix

| Component | Policy | Existing path / notes |
|---|---|---|
| `TransformComponent` | PrototypeData, RuntimeState, Replicated, Persisted | Sector entity transform snapshot/delta; sector snapshot codec |
| `PhysicsComponent` | PrototypeData, RuntimeState, Persisted | Sector snapshot codec; no direct network projection yet |
| `ShipControlComponent` | PrototypeData, RuntimeState, Persisted | Created from the base ship prototype; current control state is included by the sector snapshot codec; not separately replicated |
| `ShipStructureComponent` | RuntimeState, Replicated, Persisted | Remote ship snapshot/geometry delta; explicit block-structure snapshot codec |
| `ShipOwnershipComponent` | RuntimeState, Persisted | Ship ownership fields in sector snapshot |
| `AsteroidComponent` | RuntimeState, Persisted | Ore reserve and shell integrity in sector snapshot v14; v13 and older restore full shell integrity |
| `ShipCargoComponent` | RuntimeState, Replicated, Persisted | Owner-only cargo snapshot and sector snapshot codec |
| `StationStorageComponent` | PrototypeData, RuntimeState, Replicated, Persisted | Capacity originates in station prototypes; same-sector station storage snapshots and sector snapshot codec |
| `PersistentEntityIdComponent` | RuntimeState, Persisted | Sector snapshot v12; identity is not yet a network field |
| `SectorComponent` | RuntimeState | Reconstructed by sector registration; sector identity is carried by the enclosing snapshot |
| `DynamicColliderComponent` | PrototypeData, RuntimeState | Collision mass and shape are initialized from object prototypes and used by runtime physics |
| `ShipBlockComponent` | PrototypeData | Block prototype definition; not a world-entity save payload |
| `ShipActuatorComponent` | PrototypeData | Actuator prototype definition; per-instance runtime state is owned by ship structure |
| `DeveloperSpawnedEntityComponent` | RuntimeState | Temporary developer marker; entities carrying it are excluded from durable sector snapshots |

## Enforcement

- `ComponentStatePolicyContract.ValidateAssembly` verifies that every concrete production component has a valid declaration.
- Replication entry points require the corresponding component to carry the `Replicated` flag before projecting it into existing network DTOs.
- Sector snapshot capture consults `Persisted`; runtime-only and prototype-only components do not need a persistence codec.
- A component marked `Persisted` without an explicit allowlisted snapshot codec fails capture with `NotSupportedException`.
- Adding a persistence field still requires a deliberate snapshot DTO/binary codec version and migration. Adding a policy flag does not change the wire format or snapshot format.

This contract intentionally does not introduce arbitrary ECS component replication, reflection-based serialization, or automatic component discovery in network messages.
