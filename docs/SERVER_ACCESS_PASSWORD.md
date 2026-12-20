# Пароль доступа к серверу

Starforge supports two mutually exclusive trust modes.

## Public server: access password disabled

Do not set \`STARFORGE_SERVER_ACCESS_PASSWORD\`.

Clients require a TLS certificate whose chain is trusted by the operating system and whose hostname matches the address entered in the launcher. Configure ACME or install a certificate from a trusted CA. A self-signed certificate is rejected; there is no first-connect prompt and no automatic trust-on-first-use.

## Private server: access password enabled

Set \`STARFORGE_SERVER_ACCESS_PASSWORD\` on the server to a unique secret of 10–128 characters. Keep it out of Git, logs, launcher arguments and process command lines. The launcher asks players for the same shared access password. The account username/password is a separate credential and remains required.

The server creates a persistent OPAQUE server key at:

\`\`\`text
<ServerData>/security/server-access-opaque-setup.txt
\`\`\`

On Linux/macOS, the file is restricted to owner read/write (0600), and its directory to owner access (0700). The server creates the OPAQUE registration record in memory on startup; the plaintext access password is not persisted. Changing the environment password takes effect on the next server restart. Back up the OPAQUE setup file with the server identity and world data.

The client and server run OPAQUE before sending any account credentials. After mutual authentication, both sides derive a transport key and use AES-256-GCM records for all following JSON traffic. The outer TLS connection still encrypts traffic, but its self-signed certificate is not used as the server identity in this mode.

A wrong access password fails before the account login or device-key challenge. Authentication attempts remain subject to the server's per-IP rate limit.

## Local development

The VS Code **Starforge: Server (Local)** profile sets a fixed development-only access password:

\`\`\`text
starforge-local-debug-access-2026
\`\`\`

Enter the same value in the launcher's server-access password field when using the local multiplayer compound profile. This value is public by design and must never be reused for a real server.

For a separate private local server:

\`\`\`bash
export STARFORGE_SERVER_ACCESS_PASSWORD='replace-with-a-long-local-secret'
dotnet run --project src/Server
\`\`\`

In the launcher, enter the same password in **Пароль доступа к серверу**. Leave the field empty only when connecting to a public server with a CA-trusted certificate.

## Security notes

- Do not reuse the account password as the server-access password.
- Share the private-server password through a separate trusted channel.
- Anyone who knows the shared access password can authenticate as a server endpoint for that private server; rotate it if it is disclosed.
- This is a shared-secret gate, not per-player authorization. The account login and ECDSA device proof still identify each player.
- The OPAQUE .NET binding includes native assets for supported x64/ARM64 targets. Review its dependency and update policy before a production release.
