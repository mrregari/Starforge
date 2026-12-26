# Player identity and authentication

## Purpose

A TCP connection ID is ephemeral and is never an ownership identifier. Builder rooms, saved blueprints, ships and player progress must be keyed by a stable server-issued `PlayerId`.

The identity is a server-generated GUID bound to one ECDSA public key. A client cannot choose its own `PlayerId`, and sending a GUID or public key alone does not authenticate a player.

## Protocol decision

1. The client establishes TLS. Public servers (server-access password disabled) must present a certificate trusted by the operating system and matching the requested hostname. Private servers can enable `STARFORGE_SERVER_ACCESS_PASSWORD`; the client and server then complete OPAQUE mutual authentication before account credentials are sent. They derive a session key and protect all following application traffic with an AES-256-GCM record stream. Plain TCP must not carry authentication messages.
2. The client sends its ECDSA P-256 SubjectPublicKeyInfo.
3. The server creates a cryptographically random 256-bit nonce and a random challenge ID with a 30-second lifetime.
4. The client signs a domain-separated payload with its private key: `Starforge.PlayerAuth.v1\n{challengeId:D}\n{nonceBytes}`.
5. The server verifies the signature, consumes the challenge exactly once, and only then registers the public key or returns its existing stable `PlayerId`.
6. The server maps the authenticated `PlayerId` to the connection. The transport's connection ID remains an internal routing key only.

The challenge is single-use, expires, and is consumed even when a submitted signature is invalid. The server limits each IP to 20 authentication attempts and five failed proofs per minute, and bounds the number of pending challenges. The public-key registry is atomically replaced on disk; Unix directory/file permissions are restricted to the current user.

The client supports multiple local profiles. Each profile has its own ECDSA P-256 PKCS#8 private key, stored under `LocalApplicationData/Starforge/profiles/<profile-guid>/player-key.pk8`; the profile manifest is `profiles/profiles.json`. Unix permissions are 0700 for directories and 0600 for files; Windows relies on the user profile ACL. The private key belongs only on the client and must never be uploaded or logged. The server sees only the public key and its proof of possession. Several different profiles on one device therefore register as separate PlayerIds and can connect simultaneously in separate client processes. The same profile remains limited to one concurrent connection.

On first migration, the previous single `player-key.pk8` (or path configured with `STARFORGE_PLAYER_KEY_PATH`) is moved into the primary profile without changing its key, preserving the existing PlayerId. A missing key for a known profile is treated as an error; the client does not silently create a replacement identity.

This protects against other ordinary local accounts, not malware or an attacker running as the same user. The current profile names are local labels, not server-side usernames. Cross-device profile linking, recovery and key rotation are not yet implemented. Never copy a profile manifest to another device without its private key backup; a public key or profile GUID alone cannot recover the identity.

## TLS deployment configuration

The server automatically creates a persistent self-signed TLS identity on first launch. The default identity file is under `<ServerData>/security/server-identity.bin`. TLS 1.2/1.3 is required; plaintext fallback is disabled. Existing PFX settings (`STARFORGE_TLS_CERT_PATH` and `STARFORGE_TLS_CERT_PASSWORD`) are migrated on first launch when present.

There are two client trust modes:

- Public server: leave `STARFORGE_SERVER_ACCESS_PASSWORD` unset. The client requires a CA-trusted TLS chain and hostname match. Configure ACME or another publicly trusted certificate. A self-signed certificate is rejected.
- Private server: set `STARFORGE_SERVER_ACCESS_PASSWORD` to a unique 10–128 character secret, and enter the same secret in the client launcher. OPAQUE authenticates both peers without transmitting the password. Both sides then derive an AES-GCM application transport key. In this mode the self-signed TLS certificate is only an encrypted carrier and is not used as the server identity.

The server's OPAQUE setup key is stored under `<ServerData>/security/server-access-opaque-setup.txt` with owner-only permissions; the access password and OPAQUE registration record are not persisted. Back up the setup file. Changing the access password takes effect after a server restart. The server's TLS private key and client player private keys must remain local, outside the repository.

## Current implementation boundary

The merged server/client networking layer implements:
- TLS 1.2/1.3 before any JSON protocol bytes. Public mode validates the system CA chain and hostname. Private mode performs OPAQUE mutual authentication then protects all application messages with AES-256-GCM records; plaintext fallback is disabled.
- A protocol-v27 two-step handshake: client sends P-256 SubjectPublicKeyInfo, server issues a 256-bit one-time challenge, client signs the domain-separated challenge, and server returns the stable PlayerId only after verification.
- Client PKCS#8 key persistence through `PlayerProfileStore` and `PlayerKeyPairStore`; each local profile has a distinct private key, and the private key is never sent over the network.
- A per-IP limit of five failed authentication proofs per minute and a global cap on pending challenges.
- The authenticated PlayerId is stored on the server-side ClientConnection; the temporary TCP client ID remains a routing identifier.

`PlayerIdentityRegistry` implements public-key validation, challenge expiry/consumption, SHA-256/P1363 signature verification, stable ID assignment, and atomic persistence/restart recovery.

This completes network authentication integration, but not the full account-security lifecycle: private-key recovery/rotation, multi-device identity linking and persistent ownership data remain future work.

## Required follow-up before production use

- Add public-mode CA rejection and private-mode OPAQUE/AES-GCM handshake integration tests, including wrong-password and tampering cases.
- Extend authentication integration coverage to replay/invalid-signature/expired-challenge cases and verify identity after a full server restart.
- Define private-key recovery/rotation, multi-device identity linking and server-side display names before production account rollout.
- Use the authenticated PlayerId for all future ownership checks. Never accept ownership IDs from client commands.
- Implement encrypted per-player Builder snapshots and enforce owner isolation on load/save/delete.

## Operational notes

The public-key registry is identity metadata, not a password database. Back it up with the world data and protect it from modification. Losing the registry means previously saved PlayerId ownership cannot be reliably mapped back to client keys. Key recovery/rotation and account recovery require a deliberate future policy; do not silently create a new identity when a known key is lost.


## Server account login and authorization (protocol v30)

Every client launch selects two distinct things:

- a **local device profile**, which holds an ECDSA P-256 private key and is never sent to the server;
- a **server account**, authenticated by a username and password.

The launcher sends the username/password to the child client through a one-time redirected standard-input pipe. Credentials are not placed in process arguments or environment variables. The child first performs public CA validation or, for private servers, OPAQUE mutual authentication and then protects the application stream with AES-GCM. Account credentials are never sent before this trust step and never travel over plaintext TCP.

New accounts require usernames of 3–24 ASCII letters/digits/period/dash/underscore and passwords of 4–128 characters. The server stores PBKDF2-HMAC-SHA256 verifiers with per-account random salts (600,000 iterations), never plaintext passwords. Authentication failures use a generic message, are rate-limited per source IP, and do not create a player session.

After account authentication, the server issues the existing one-time 256-bit ECDSA challenge. The client must prove possession of its device private key. The server links that public key to the account's stable PlayerId only after valid proof. Multiple devices can be linked to the same account by signing in with the account password and proving possession of each device key. One account still permits only one active game session at a time.

For existing installations, registering an account using a previously registered local device key preserves that key's existing PlayerId and therefore preserves Builder/ship ownership. The identity registry now supports several public keys referencing the same PlayerId. The account registry is stored separately at `players/accounts.json`; both registries must be backed up with world data.

This is password-based account login plus device-key possession, not a full commercial account service. Email recovery, password reset, MFA, account deletion, and administrative moderation tools are not yet implemented. Use a unique password for the server and keep the account registry backed up.


The graphical launcher has an optional masked server-access password field. Leave it empty for a public CA-trusted server. Enter the shared password for a private server; no console fingerprint is required.


Account registration is committed only after the client proves possession of its ECDSA device key. The server checks username availability before completing the challenge, so an unauthenticated public key cannot reserve a legacy PlayerId or block a valid account registration.


## Remembered local session

The launcher can remember the last successful server login on this device. On the next launch it restores the server address, account name, and passwords into the login screen; the player starts the connection with one click. For a previously used local game, that click starts the embedded server before reconnecting. The data is stored in an AES-256-GCM encrypted per-profile file. The encryption key is derived from the selected profile's existing ECDSA private key; the file uses owner-only Unix permissions and is stored alongside that profile. Credentials are never written as plaintext. This is a device-local credential convenience, not a long-lived server-issued session token: the client performs the normal TLS/OPAQUE and account/device authentication again on startup. Anyone who can read the entire local profile directory as the same OS user can also access the key and decrypt the remembered login, so device account security still matters. Unchecking the remember-session option removes the saved entry after the next successful login; the login screen also provides an explicit remove-saved-session action. Deleting a local profile removes its remembered login with the profile directory.
