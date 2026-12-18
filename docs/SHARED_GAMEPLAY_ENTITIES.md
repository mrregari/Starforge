# Shared gameplay entities

This stage introduces a shared authoritative ECS gameplay space for all connected TCP clients.

## Implemented

- The server owns one `EntityManager` and one `EntitySystemRunner` for the lifetime of the server.
- Every connected player spawns one `ship_scout` entity in that shared manager.
- Each connection stores the ID of its controlled ship. The initial entity snapshot includes that ID so the client does not guess which ship belongs to it.
- Player input is collected from each connection and applied to that player's ship on the server simulation thread.
- The shared ECS systems advance exactly once per server tick, not once per connected client.
- Entity snapshots include all currently active gameplay entities. Transform deltas are independently revisioned and sent to every connected client at 20 Hz.
- Disconnecting a player removes that player's ship from the shared manager; other clients receive the removal through their next entity delta.
- Gameplay clients follow their own controlled entity and display other ships as lightweight proxy boxes.

## Deliberate limitations

This is the first shared multiplayer layer, not a complete shared sector simulation.

- The block-grid model for each player's ship is still allocated per session. Other players' ships are currently visible as transform-only proxy boxes; their full block geometry is not replicated.
- Builder rooms remain private and are not inserted into the shared ECS world.
- Shared damage, construction permissions, collision between ships, player names, factions, sector streaming, persistence, and interest management are not part of this stage.
- Spawn positions currently use a simple per-connection spacing rule. A sector spawn allocator will replace it later.
- The protocol version is now 8 because the entity snapshot carries the controlled entity ID.

## Verification checklist

Run two clients against one server:

1. Both clients connect and switch from Builder to Gameplay.
2. Each client sees its own full block ship and a proxy for the other player's ship.
3. Move one ship. The other client sees that proxy move.
4. Switch one client to Builder. Its private builder room must not appear in the other client's gameplay view.
5. Disconnect one client. Its proxy must disappear from the remaining client's view.
6. Reconnect and verify a new controlled entity ID is assigned.
