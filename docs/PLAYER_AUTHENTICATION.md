# Player identity and authentication

## Purpose

A TCP connection ID is ephemeral and is never an ownership identifier. Builder rooms, saved blueprints, ships and player progress must be keyed by a stable server-issued `PlayerId`.

The identity is a server-generated GUID bound to one ECDSA public key. A client cannot choose its own `PlayerId`, and sending a GUID or public key alone does not authenticate a player.

## Protocol decision

1. The client establishes TLS and validates the server certificate using the configured trust chain or an explicitly pinned SHA-256 certificate fingerprint. Plain TCP must not carry authentication messages.
2. The client sends its ECDSA P-256 SubjectPublicKeyInfo.
3. The server creates a cryptographically random 256-bit nonce and a random challenge ID with a 30-second lifetime.
4. The client signs a domain-separated payload with its private key: `Starforge.PlayerAuth.v1\n{challengeId:D}\n{nonceBytes}`.
5. The server verifies the signature, consumes the challenge exactly once, and only then registers the public key or returns its existing stable `PlayerId`.
6. The server maps the authenticated `PlayerId` to the connection. The transport's connection ID remains an internal routing key only.

The challenge is single-use, expires, and is consumed even when a submitted signature is invalid. The server limits each IP to 20 authentication attempts and five failed proofs per minute, and bounds the number of pending challenges. The public-key registry is atomically replaced on disk; Unix directory/file permissions are restricted to the current user. The client stores an unencrypted PKCS#8 private key in its per-user data directory (or `STARFORGE_PLAYER_KEY_PATH`); Unix permissions are restricted to the current user and Windows relies on the profile directory ACL. The private key belongs only on the client and must never be uploaded or logged. This protects against other ordinary local accounts, not malware or an attacker running as the same user.

## TLS deployment configuration

The server now requires TLS before it reads the JSON handshake. If no certificate is configured, it rejects incoming connections; there is no plaintext fallback.

Create a certificate whose Subject Alternative Name contains the exact DNS name or IP address clients use to connect. For example, with OpenSSL:

```bash
openssl req -x509 -newkey rsa:3072 -sha256 -days 365 -nodes \
  -keyout server.key -out server.crt -subj "/CN=game.example.net" \
  -addext "subjectAltName=DNS:game.example.net"
openssl pkcs12 -export -out server.pfx -inkey server.key -in server.crt
openssl x509 -in server.crt -outform DER | openssl dgst -sha256
```

Configure the server:
- `STARFORGE_TLS_CERT_PATH`: path to the PFX file.
- `STARFORGE_TLS_CERT_PASSWORD`: PFX password.

Configure every client:
- `STARFORGE_SERVER_CERT_SHA256`: the certificate SHA-256 digest as 64 hexadecimal characters (the digest only, without the `SHA256=` prefix).

The client accepts a self-signed certificate only when its digest exactly matches the configured pin, and still rejects a hostname mismatch. Distribute the pin to clients through a trusted channel separate from the game connection. Never obtain a first pin from the same untrusted network connection. Rotate certificates by distributing the new pin before changing the server certificate.

Keep the PFX, private key and password out of the repository and logs. Back up the certificate and pin securely; losing the private key requires an explicit certificate rotation.

## Current implementation boundary

The merged server/client networking layer implements:
- TLS 1.2/1.3 before any JSON protocol bytes; client-side SHA-256 certificate pinning with hostname validation; plaintext fallback is disabled.
- A protocol-v19 two-step handshake: client sends P-256 SubjectPublicKeyInfo, server issues a 256-bit one-time challenge, client signs the domain-separated challenge, and server returns the stable PlayerId only after verification.
- Client PKCS#8 key persistence via `PlayerKeyPairStore`; the private key is never sent over the network.
- A per-IP limit of five failed authentication proofs per minute and a global cap on pending challenges.
- The authenticated PlayerId is stored on the server-side ClientConnection; the temporary TCP client ID remains a routing identifier.

`PlayerIdentityRegistry` implements public-key validation, challenge expiry/consumption, SHA-256/P1363 signature verification, stable ID assignment, and atomic persistence/restart recovery.

This completes network authentication integration, but not the full account-security lifecycle: private-key recovery/rotation, multi-device identity linking and persistent ownership data remain future work.

## Required follow-up before production use

- Add automated TLS certificate-pin rejection and handshake timeout tests.
- Extend authentication integration coverage to replay/invalid-signature/expired-challenge cases and verify identity after a full server restart.
- Define private-key recovery/rotation and multi-device identity linking before production account rollout.
- Use the authenticated PlayerId for all future ownership checks. Never accept ownership IDs from client commands.
- Implement encrypted per-player Builder snapshots and enforce owner isolation on load/save/delete.

## Operational notes

The public-key registry is identity metadata, not a password database. Back it up with the world data and protect it from modification. Losing the registry means previously saved PlayerId ownership cannot be reliably mapped back to client keys. Key recovery/rotation and account recovery require a deliberate future policy; do not silently create a new identity when a known key is lost.
