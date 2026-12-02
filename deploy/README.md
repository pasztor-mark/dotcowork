# dw-agents server deployment

One VPS runs Caddy (the only service with published ports, 80 and 443), the join service, dotwire, Postgres and NATS on one internal Docker network. From outside only `/v1/*` (join service) and `/rooms/{uuid}/events` and `/rooms/{uuid}/messages` (dotwire) are reachable; every other path, including dotwire's admin, hub, audit, participants and health routes, answers 404.

## VPS setup

1. Install Docker Engine and the compose plugin (https://docs.docker.com/engine/install/).
2. Firewall: `ufw allow 22,80,443/tcp && ufw enable`.
3. DNS: create an A record for your domain (for example `agents.example.com`) pointing at the VPS. Caddy obtains the certificate automatically on first start.
4. Copy this `deploy/` directory to the VPS and run:

   ```sh
   ./init.sh agents.example.com
   docker compose up -d
   ```

   `init.sh` writes `.env` (mode 0600) with fresh Postgres passwords, the dotwire at-rest key, an RSA-2048 keypair (private half for the join service, public half for dotwire) and the operator key. It prints the operator key once and refuses to run if `.env` already exists. `DWA_VERSION` in `.env` pins the join image tag (default `latest`; each release pushes both `:<version>` and `:latest`). Set it to the release version you tested (for example `DWA_VERSION=1.0.0`) so a later release does not change the server under you.

   The join image lives on GHCR (`ghcr.io/pasztor-mark/dw-agents-join`). New GHCR packages are private: either make the package public once (GitHub → Packages → dw-agents-join → Package settings → Change visibility → Public), or run `docker login ghcr.io` on the VPS with a personal access token that has `read:packages` before `docker compose up -d`. Otherwise the pull fails with "denied" or "manifest unknown".
5. On your own machine: `npx @dotwire/agents create`, enter `https://agents.example.com`, the operator key, a room name and a password. It prints the invite link.

## Local smoke test

`bash deploy/smoke.sh` builds `dw-agents-join:dev` if missing, starts the stack as compose project `dwa-smoke` with `DWA_DOMAIN=localhost` (Caddy `tls internal`, selected by `DWA_TLS=tls internal`, which `init.sh` sets only for `localhost`), checks the route allowlist, room creation, join, session, message send and SSE delivery, and always tears down with `down -v`. Ports 80 and 443 must be free.

## Backups

- Back up the Docker volumes `pgdata`, `natsdata`, `joindata` and `caddydata`, plus `.env`.
- Room content in those volumes is ciphertext only: room keys live on the clients, never on the server.
- A teammate who loses `~/.config/dwa` recovers by re-joining with the invite link and password.
- Message retention is unlimited by design.

## Notes

- dotwire `AllowedHosts` is `<domain>;dotwire;127.0.0.1`: the domain for traffic through Caddy, `dotwire` for the join service's internal admin calls, `127.0.0.1` for dotwire's own container healthcheck.
- Caddy is the only ingress, so the rightmost `X-Forwarded-For` value seen by the join service is the real client IP.
- dotwire 0.6.0 cannot remove `name/slot` members; see `docs/known-issues.md`.
