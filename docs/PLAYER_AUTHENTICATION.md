# Player identity and authentication

## Local saved game

The main menu offers a separate **Continue local save** action. It starts the bundled dedicated server for the local save and connects to it over loopback only.

- No Starforge account, password, device profile or Steam sign-in is required for local play.
- The local server binds to 127.0.0.1. Its offline handshake is accepted only when the server was explicitly launched in local-offline mode and the TCP peer is loopback.
- The loopback handshake uses no TLS because it never leaves the local machine. The local-offline flag is rejected by ordinary server instances; it is not an online authentication method.
- Save data is stored under <LocalApplicationData>/Starforge/SinglePlayer. Server-side sector snapshots and the private Builder room continue to use the normal encrypted save stores and autosave paths.
- local-player-id is a stable internal owner key for this save slot. It keeps existing ships and Builder data attached to the local save across restarts. It is not a login credential, cannot be supplied by a remote client, and must not be used as an online identity. The first launch migrates the PlayerId from the previous local account registry; when multiple old accounts exist it uses the encrypted remembered session that last launched the local server. For installations predating Starforge accounts, it resolves the selected legacy device key through the previous ECDSA identity registry. If the owner cannot be resolved, startup stops rather than silently orphaning previous ships and Builder data. Legacy profile files and keys are read only for that one-time migration and are not part of the new architecture.

If local-player-id is missing, malformed or unreadable, the save must not silently switch to a new identity. Restore the file from the same save backup to avoid orphaning saved ownership data.

## Invited co-op through Porthole

The main menu also offers **Create lobby for friends** and **Join friend's lobby**. This is a deliberately narrow early co-op path, not public online matchmaking and not Steam authentication inside Starforge.

- The host starts the same local save server with an explicit co-op-lobby flag. The server still binds only to 127.0.0.1 and TCP 7777; it does not listen on LAN or public interfaces.
- The host creates a Porthole room, shares TCP port 7777, and approves only trusted friends. Porthole carries the remote connection back to the host's loopback listener. No router port-forwarding or firewall exception is required.
- A guest joins the host's Porthole room, approves the offered port, and enters the local endpoint shown by Porthole in Starforge. The default is 127.0.0.1:7777; use the remapped local port if Porthole assigned another one.
- Starforge accepts the guest-only handshake only while the host explicitly launched co-op mode. A solo local server and a normal production server reject it.
- Guest identities are derived from a private key inside the host's save slot and the guest nickname. This keeps the same guest's ship and Builder room associated with that name across reconnects to that host save. The key is never sent to guests.
- A nickname is not proof of identity. Anyone the host approves through Porthole can choose a nickname, so only approve people you trust. Two simultaneous guests cannot use the same nickname in one lobby.
- The Porthole tunnel is the access boundary. Do not separately expose port 7777 through router forwarding, a public proxy or a LAN listener.

This mode does not use Starforge Steamworks tickets, public player accounts or Steam identity mapping. Porthole's own transport and lobby approval are external to Starforge. Both players need a compatible Porthole edition and the same Starforge build/content.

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

The local offline server is a child process started by the client. It is configured with a stable save-slot owner ID and binds only to 127.0.0.1. The client refuses to use the offline transport for non-loopback addresses, and a normal server refuses LocalOffline handshake messages.

Local saves remain encrypted by the existing sector and Builder save stores. Back up the entire SinglePlayer directory, especially its keys, sectors, builders and local-player-id contents. Losing an encryption key or the local owner ID can make parts of the save unrecoverable.
