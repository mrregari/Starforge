# Private co-op through Porthole

Starforge can run a private co-op session through a TCP port-sharing tool such as Porthole. The game server still listens only on `127.0.0.1`; Porthole forwards the selected TCP port to approved friends.

This is not public matchmaking and does not implement Starforge Steam authentication. Porthole manages access to the shared port; Starforge receives an invited local-session handshake.

The local alpha lobby is limited server-side to **8 simultaneous players total**: the save owner plus up to 7 invited guests. Additional guest handshakes are rejected with a clear lobby-full message; the limit also counts guests whose handshake is still being completed.

Download [Porthole Standalone](https://porthole.sestudio.org/) for Linux, Windows or macOS. Everyone in the lobby must use the same edition: the Steam edition and Standalone edition cannot join one another's lobbies. The Porthole developer announced on December 17, 2026 that Standalone is the currently supported route after Steam networking relay access for the Steam edition was disabled on December 15.

## Host

1. Start Starforge and enter the nickname used for the local save.
2. Enable **Allow invited players through Porthole** in the start menu.
3. Continue the local save. The bundled Server starts on loopback and accepts invited guests for this session.
4. In Porthole, share **TCP port 7777** with the friends you intend to invite. Do not expose this port directly to the public internet.

The local server belongs to the host client process. Closing the host game stops that server and ends the session.

## Guest

1. Accept the host's port share in Porthole.
2. Find the local TCP port Porthole opened on your own computer. It may be different from the host's port.
3. Open Starforge, enter your nickname and that local port in **Join a friend through Porthole**, then connect.

Starforge connects to `127.0.0.1:<local-port>` on the guest machine. Do not enter the host's public IP or a Porthole relay address in this field.

## Security and limitations

- The host must explicitly enable invited players before starting the local save. Otherwise, guest handshakes are rejected.
- The Starforge server remains bound to loopback. Guest connections are accepted only from a loopback TCP peer, which is why the Porthole client-side port must be used.
- Share the Porthole port only with trusted friends. Porthole's sharing permissions are the access-control boundary for this temporary session; Starforge does not ask guests for a separate account or password.
- A guest receives a server-generated `PlayerId` bound to its normalized nickname for the lifetime of the host's local-server process. Rejoining with the same nickname (case-insensitive) reuses that ID, allowing the server to restore the guest's saved Builder room and ship ownership after a successful disconnect save. A second connection using the same nickname while the first is online is rejected.
- A nickname is **not authentication**: anyone who can access the shared Porthole port can claim that nickname and its temporary guest identity. Share the port only with trusted players. The nickname-to-ID map is in memory only and resets when the host server restarts; this is not Steam-backed identity or durable cross-session authentication.
- Both players must run compatible Starforge builds with matching network protocol and content.
- This path is not a public dedicated server, server browser, matchmaking service, or Steamworks integration. Public online play remains disabled until Steam ticket validation is implemented.
