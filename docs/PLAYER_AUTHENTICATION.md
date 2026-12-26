# Player identity and authentication

## Local saved game

The main menu offers a separate **Continue local save** action. It starts the bundled dedicated server for the local save and connects to it over loopback only.

- No Starforge account, password, device profile or Steam sign-in is required for local play.
- The local server binds to 127.0.0.1. Its host handshake is accepted only in local-offline mode. An optional guest handshake is accepted only when the host explicitly enables invited players and the TCP peer is loopback.
- The guest path is intended for a port-sharing tunnel such as Porthole: the host shares TCP 7777, and the guest connects to the loopback port created by Porthole on their own machine. Starforge does not open a public listener or accept a guest handshake on a normal server.
- The loopback handshakes use no Starforge TLS or Steam authentication. Porthole controls who may reach the shared port; this is a private tunneled co-op session, not Steam-verified Starforge online identity. See [Porthole co-op](PORTHOLE_COOP.md).
- Save data is stored under <LocalApplicationData>/Starforge/SinglePlayer. Server-side sector snapshots and the private Builder room continue to use the normal encrypted save stores and autosave paths.
- local-player-id is a stable internal owner key for this save slot. It keeps existing ships and Builder data attached to the local save across restarts. It is not a login credential, cannot be supplied by a remote client, and must not be used as an online identity. The first launch migrates the PlayerId from the previous local account registry; when multiple old accounts exist it uses the encrypted remembered session that last launched the local server. For installations predating Starforge accounts, it resolves the selected legacy device key through the previous ECDSA identity registry. If the owner cannot be resolved, startup stops rather than silently orphaning previous ships and Builder data. Legacy profile files and keys are read only for that one-time migration and are not part of the new architecture.

If local-player-id is missing, malformed or unreadable, the save must not silently switch to a new identity. Restore the file from the same save backup to avoid orphaning saved ownership data.

## Online authentication: Steam only

Online play is intentionally unavailable from the launcher until Steamworks authentication is implemented. Starforge will not add another username/password account system.

The intended online flow is:

1. The client obtains a Steam authentication ticket from the signed-in Steam client.
2. The game server validates that ticket with Steam's authentication service before creating a player session.
3. The server maps the verified Steam identity to its own persistent PlayerId; a client-supplied GUID is never trusted.
4. On the first online publication of a local save, the player must choose a nickname. The nickname is a display name only; it is not a password or proof of identity.
5. Publishing a local save must explicitly migrate its local owner reference to the verified Steam-backed PlayerId, preserving ships, Builder data and progress.

The Steam ticket validation, persistent Steam identity mapping, nickname management and local-save ownership migration are planned work, not implemented functionality. The launcher reports this boundary rather than pretending that a nickname authenticates an online player.

## Legacy network authentication

The previous password-account and ECDSA device-key handshake remains in the codebase only for existing integration tests. Test fixtures must explicitly enable `allowLegacyAccountAuthentication` and provide the legacy registries. The production `Server.Program` does neither: it does not create account/device registries and rejects the legacy handshake. The main client launcher also disables remote command-line startup. This code is not an available product login path and will be removed or replaced when Steam ticket validation lands.

## Local save security boundary

The local offline server is a child process started by the host client. It is configured with a stable save-slot owner ID and binds only to 127.0.0.1. The host can optionally enable guest handshakes; invited clients still connect only through a loopback endpoint supplied by a tunnel such as Porthole. Each guest receives a server-generated PlayerId deterministically derived from the host save owner's ID and the guest's normalized nickname. This lets reconnects reuse the same owner ID even after the host server restarts, so saved Builder rooms and ships can be restored. The nickname is not authentication: anyone with access to the shared port can claim the same nickname and guest identity. Changing the nickname creates a different identity. This is not Steam-backed identity. A normal server refuses both local-only handshake modes.

Local saves remain encrypted by the existing sector and Builder save stores. Back up the entire SinglePlayer directory, especially its keys, sectors, builders and local-player-id contents. Losing an encryption key or the local owner ID can make parts of the save unrecoverable.
