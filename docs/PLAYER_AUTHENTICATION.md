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

The challenge is single-use, expires, and is consumed even when a submitted signature is invalid. The public-key registry is atomically replaced on disk; Unix directory/file permissions are restricted to the current user. The private key belongs only on the client and must never be uploaded or logged.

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

The current server/client networking layer implements:
- TLS 1.2/1.3 transport; client-side SHA-256 certificate pinning with hostname validation; plaintext fallback is disabled.

`PlayerIdentityRegistry` implements:
- ECDSA P-256 public-key validation;
- challenge generation, expiry and one-time consumption;
- signature verification using SHA-256 and fixed-width IEEE P1363 signatures;
- stable server-generated PlayerId assignment;
- atomic registry persistence and restart recovery.

**This is a security foundation, not yet live network authentication.** The current TCP handshake still accepts unauthenticated connections. Do not enable persistent Builder ownership or describe the server as authenticated until TLS, client key storage, handshake integration, rate limiting and end-to-end integration tests are merged.

## Required follow-up before production use

- Wrap the accepted TCP stream in `SslStream` before reading any protocol bytes. Require TLS 1.2 or newer and validate certificates on both sides according to deployment policy.
- Add a client key store with restrictive OS permissions. Never use an unverified self-signed certificate or silent trust-on-first-use; a pinned fingerprint must be supplied out of band.
- Integrate challenge exchange before creating any player entity or exposing world snapshots.
- Add bounded connection/registration rate limits and bounded message sizes.
- Add integration tests for TLS trust rejection, valid registration, reconnect identity, replay, invalid proof, timeout and server restart.
- Attach the authenticated PlayerId to ClientConnection and use it for all ownership checks. Never accept ownership IDs from client commands.
- Only then implement encrypted per-player Builder snapshots and enforce owner isolation on load/save/delete.

## Operational notes

The public-key registry is identity metadata, not a password database. Back it up with the world data and protect it from modification. Losing the registry means previously saved PlayerId ownership cannot be reliably mapped back to client keys. Key recovery/rotation and account recovery require a deliberate future policy; do not silently create a new identity when a known key is lost.
