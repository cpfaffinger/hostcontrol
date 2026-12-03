# HostControl

Central web interface for the docker workloads on a group of Linux hosts: **docker compose projects** and
**[dockerweb](https://github.com/cpfaffinger/dockerweb) stages**. One hub, one small agent per host.

- Overview of all hosts and units (state, health, systemd unit, last backup)
- Start, stop, restart; container logs; dockerweb backups (save, restore, delete) as tracked jobs
- Sign-in with **passkeys only**; new users and lost devices get a **one-time code**
- Audit log of every action
- Hosts are added with a one-line install command that contains a single-use token

Planned: log collection, settings (`.env`) editing, creating new stages, agent self-update.

## Architecture

```
browser ──HTTPS──> reverse proxy ──> hub (ASP.NET Core, PostgreSQL)  ── docker compose project
                                       │
                         signed HTTPS requests (hub → agent)
                                       ▼
host: reverse proxy ──> hostcontrol-agent (systemd, 127.0.0.1:33041)
                          ├─ docker / docker compose
                          ├─ systemctl dockerweb@<stage> / docker-compose@<project>
                          └─ docker exec web_<stage> dockerweb save|restore …
```

- The **hub** keeps users, passkeys, servers, audit log and its own signing key. It calls the agents; agents never
  call the hub except once during enrollment.
- The **agent** is a single self-contained binary (linux-x64, linux-arm64; no .NET needed on the host). It has no users
  and no UI, listens on 127.0.0.1 only and runs a fixed set of commands — never a shell.
- Every request is signed by the hub (ECDSA P-256 over method, path, body hash, timestamp, nonce and the target
  server id) and every response is signed by the agent with a key the hub pins at enrollment. This holds even when TLS
  is terminated by a proxy such as Cloudflare. Requests older than 60 s or with a reused nonce are rejected.
- The agent enforces its own rules: units are only those found on disk; for stages with profile `prd` backups cannot be
  deleted, and stop/restart/restore need the unit name as confirmation.
- Long actions run as jobs (the hub polls them), so proxies with short timeouts are no problem.

Units the agent finds:

| Kind | Where | systemd unit |
|---|---|---|
| dockerweb stage | `/home/dockerweb/<stage>/docker-compose.yml` (+ `.env`) | `dockerweb@<stage>` |
| compose project | `/etc/docker/compose/<project>/{docker-,}compose.y{a,}ml` | `docker-compose@<project>` |

## Running the hub

```sh
mkdir -p /etc/docker/compose/hostcontrol && cd /etc/docker/compose/hostcontrol
curl -fsSLO https://raw.githubusercontent.com/cpfaffinger/hostcontrol/main/deploy/docker-compose.yml
curl -fsSL https://raw.githubusercontent.com/cpfaffinger/hostcontrol/main/deploy/.env.example -o .env
chmod 600 .env   # set HOSTCONTROL_PUBLIC_URL, POSTGRES_PASSWORD (openssl rand -hex 24), agent URL template
install -d -m 700 -o 1654 -g 1654 data/hub   # hub runs as uid 1654 (app)
install -d -m 700 -o 70 -g 70 data/postgres   # postgres:alpine runs as uid 70
docker compose up -d
docker compose exec hub hostcontrol admin invite <your-name>   # prints a one-time code
```

Put a TLS reverse proxy in front (`deploy/nginx/hub.conf.example`), open `https://<hub>/Enroll`, enter the code and
register a passkey. Back up `data/postgres` (or `pg_dump`) **and** `data/hub` (Data Protection keys).

## Adding a host

1. Create a DNS name for the agent that reaches the host's reverse proxy (e.g. `web1-agent.example.com`).
2. In the hub: *Server → Server hinzufügen*, or `hostcontrol admin server-add web1 https://web1-agent.example.com`.
3. Run the shown command as root on the host:

   ```sh
   curl -fsSL https://hub.example.com/install/agent.sh | bash -s -- --hub https://hub.example.com --token <token>
   ```

   It installs `/usr/local/bin/hostcontrol-agent`, registers the host (config and key in `/etc/hostcontrol-agent`),
   starts `hostcontrol-agent.service` and writes an nginx vhost for the agent URL that only accepts Cloudflare
   addresses. Use `--tls-cert/--tls-key` for the certificate, or `--no-nginx` to proxy it yourself.
4. *Verbindung prüfen* in the hub.

Running the script again with a new token re-registers the host (new key) and updates the agent.

## Development

Requires the .NET 10 SDK (LTS).

```sh
dotnet test
docker build -t hostcontrol .
```

Local hub: start PostgreSQL, set `ConnectionStrings__Default` and `Hub__PublicUrl=http://localhost:8080`,
`Hub__DataPath=./data`, then `dotnet run --project src/HostControl.Hub`. Passkeys work on `localhost` without TLS.

The UI is German; code, comments and docs are English.

## License

MIT
