# HostControl

Central web interface for the docker workloads on a group of Linux hosts: **docker compose projects** and
**[dockerweb](https://github.com/cpfaffinger/dockerweb) stages**. One hub, one small agent per host.

- Overview of all hosts and units (state, health, systemd unit, last backup)
- Start, stop, restart; container logs; dockerweb backups (save, restore, delete) as tracked jobs
- Sign-in with **passkeys only**; several passkeys per user
- **Roles**: admin (everything incl. users and servers), operator (start/stop, backups), viewer (read only)
- **New devices**: a signed-in user creates a 10-minute device code under *Konto*, enters it on the new device and
  registers a passkey there; admins hand out 24-hour invitation codes for new users or lost devices. Browsers can also
  sign in with a phone's passkey via QR code (cross-device), after which the device can add its own passkey.
- Audit log of every action
- Hosts are added in a guided flow with a one-line install command that contains a single-use token; optionally the
  hub creates the agent's DNS record at Cloudflare
- Responsive UI (phone layout with a bottom tab bar), light and dark

- Agents update themselves on the hub's order, automatically after every hub update

Planned: log collection, settings (`.env`) editing, creating new stages.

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
  deleted, and stop/restart/restore need the unit name as confirmation. A stage counts as `dev` only when its `.env`
  says so (`DOCKERWEB_PROFILE=dev`, or `STAGE=DEV` without a profile); everything else is `prd`, like in dockerweb.
- Start, stop and restart go through the unit's systemd service. Where systemd and the containers disagree (containers
  stopped or started by hand), the agent runs the service's `docker compose up -d` / `down` itself.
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
docker compose exec hub hostcontrol admin invite <your-name>   # admin; prints a one-time code (--role operator|viewer)
```

Put a TLS reverse proxy in front (`deploy/nginx/hub.conf.example`), open `https://<hub>/Enroll`, enter the code and
register a passkey. Back up `data/postgres` (or `pg_dump`) **and** `data/hub` (Data Protection keys).

## Adding a host

1. In the hub: *Server → Server hinzufügen* (or `hostcontrol admin server-add web1 https://web1-agent.example.com`).
2. A DNS name for the agent that reaches the host's reverse proxy (e.g. `web1-agent.example.com`). With
   `HOSTCONTROL_DNS_*` set, the hub creates it as a proxied Cloudflare CNAME; otherwise create it by hand.
3. Run the shown command as root on the host:

   ```sh
   curl -fsSL https://hub.example.com/install/agent.sh | HOSTCONTROL_ENROLL_TOKEN=<token> bash -s -- --hub https://hub.example.com
   ```

   The token is passed in the environment, which other users cannot read in `ps` (`--token` works too).

   It installs `/usr/local/bin/hostcontrol-agent`, registers the host (config and key in `/etc/hostcontrol-agent`),
   starts `hostcontrol-agent.service` and writes an nginx vhost for the agent URL (`sites-available`, or `conf.d`
   for nginx.org packages) that only accepts Cloudflare addresses. Options:
   - `--tls-cert PATH --tls-key PATH`: certificate for the vhost. Default: a Cloudflare origin certificate
     `/etc/ssl/cloudflare/<zone>/<zone>.crt|.key` of any parent domain of the agent name.
   - `--allow-from any`: the agent name is not proxied by Cloudflare and the hub connects directly.
   - `--no-nginx`: proxy `https://<agent url>` to `127.0.0.1:33041` yourself. Without a running nginx (Apache or
     Caddy on 443) the script writes no vhost either and says so.

   nginx and the certificate options are checked before the token is used. Should the vhost still fail afterwards,
   the agent is registered and running: fix the cause and run the command again **without** the token.
4. *Verbindung prüfen* in the hub.

Running the script without a token on a registered host updates the program, the systemd unit and the vhost and
keeps the registration. With a new token it registers the host again (new key).

The agent manages compose projects with `docker compose` (Compose v2 plugin), just like the `dockerweb@` and
`docker-compose@` systemd units do.

## Agent updates

The hub image carries the agent programs, so a hub update is also the agent release. The hub compares the SHA-256 of
the program each agent runs with the one it ships. Where they differ it sends a signed order with the expected hash;
the agent downloads the program from the hub, installs it only if the hash matches and it starts on that machine,
and exits so that systemd starts the new one. This happens about a minute after the hub has started and then every
`HOSTCONTROL_AGENT_UPDATE_INTERVAL_MINUTES` (30). An agent that has unit jobs running is skipped until they are done; a
build that failed to install on a host is not ordered again automatically.

- `HOSTCONTROL_AGENT_AUTO_UPDATE=false`: the hub only shows the state (*Server → Build*).
- By hand: *Server → Jetzt aktualisieren*, or `docker compose exec hub hostcontrol admin update <server>|--all`.
- Agents older than this feature (API 1) need the install command once more (no token needed).
- **Production servers** (marked in the hub, see below) get automatic updates last: only
  `HOSTCONTROL_AGENT_PRODUCTION_UPDATE_DELAY_MINUTES` (60) after the hub with the new build started, and not at all
  while the update of that build has failed on another server. They show "kommt für Produktion automatisch ab …".
  *Jetzt aktualisieren* works at any time.

With this the hub decides which program runs as root on the hosts, so the hub's signing key (database plus
`data/hub`) deserves the same care as root access to them. A host that should not follow the hub gets
`"selfUpdate": false` in `/etc/hostcontrol-agent/agent.json` (restart the agent); it is then updated with the install
command only and shows up as "Update verschoben" in the hub.

## Monitoring

Each agent watches the units of its own host – also while the hub is unreachable – and replaces the old
`pulseservice` cron script (*Server → Überwachung*, or `GET/PUT /api/v1/servers/{server}/monitor`).

- Every 5 minutes (configurable) each unit is checked: with one or more URLs (local addresses that must all answer
  2xx, redirects followed, certificate not checked; e.g. web and ingest of one compose project) or, without any, by its containers (all running, none `unhealthy`; `starting`
  counts as fine). A unit is down after 3 failed attempts 15 s apart.
- A down unit is restarted through its systemd service (`dockerweb@…` / `docker-compose@…`), at most 3 times in
  6 hours; then restarts are suspended until it is healthy again. Units whose systemd service is not active were
  stopped on purpose and are left alone; nothing is restarted while a job of the unit or an agent update runs, and
  the first round starts 2 minutes after the agent (containers come up after a reboot).
- Mails go out only on changes (down, restarted – healthy again or not –, restart failed, suspended, recovered),
  through the host's `sendmail` like pulseservice did. Defaults for new servers: `HOSTCONTROL_MONITOR_MAIL_TO`,
  `HOSTCONTROL_MONITOR_MAIL_FROM` (`{host}` = host name).
- Events appear on the page and in the audit log (user `monitor`); the overview marks units the monitor finds down.
- Taking over pulseservice: the hub does it by itself for every server whose agent reports an active pulseservice
  cron (within a minute after onboarding): it copies the checks into the monitor, switches the monitor on and only
  then comments the cron line out (`#hostcontrol-off#`), audit user `auto`. It leaves pulseservice running when an
  entry restarts something that is not a unit of the host (move such services to `docker-compose@`) and says so
  once an hour in the audit log; `HOSTCONTROL_MONITOR_TAKE_OVER_PULSESERVICE=false` turns it off. By hand: the page shows its checks from `/etc/pulseservice.conf` that belong to units of the
  host (several entries for the same unit become one check with all their URLs). *Prüfungen übernehmen* copies them and switches the monitor on, *pulseservice-Cron abschalten* comments
  its line in root's crontab out (marked `#hostcontrol-off#`, can be switched on again).
- Settings live on the host in `/etc/hostcontrol-agent/monitor.json`, events in `monitor-events.json`.

## Production servers

An admin marks a server as production (*Server → Als Produktion markieren*, or when adding it). Then all its units
follow the production rules that dockerweb stages with profile `prd` have on every server: stop, restart and
restore need the unit name as confirmation, backups are not deleted, API tokens need the extra scope
`production:control` for any action on them, and agent updates reach the server after the others (see above).

## API

Everything the web UI reads and does is also available as a REST API under `/api/v1`, for scripts and AI agents.

- **Tokens**: each user creates personal access tokens under *API* (`/Tokens`) in the web UI, never through the API
  itself. A token (`hct_…`) is shown once and stored only as a hash; it can expire (30/90/365 days or never) and be
  revoked at any time, by its owner or an admin.
- **Permissions**: a token has scopes (`servers:read`, `units:read`, `logs:read`, `audit:read`, `units:control`,
  `backups:write`, `backups:restore`, `servers:write`, `users:read`, `users:write`, `production:control`), chosen as
  *read*, *read/write* (everything except production) or one by one, and can be limited to certain servers. Actions
  on production units need `production:control` in addition; it is only given on purpose. At every request the scopes are cut down to what the owner's
  current role allows, so demoting a user also demotes their tokens.
- **Documentation**: `/api/v1/openapi.json` (OpenAPI 3.1, every operation with its required scope),
  `/api/v1/guide.md` (concepts, workflows, confirmation rules, errors) and `/llms.txt`. An agent needs only the
  hub's URL and a token.
- **Safety**: the API accepts only tokens, never the session cookie. The agent's production rules apply unchanged
  (confirmation for stop/restart/restore, no backup deletion). Every change appears in the audit log as
  `user [token name]`. Rate limit: 600 requests per minute per client address.

```bash
curl -H "Authorization: Bearer $HC_TOKEN" https://hostcontrol.example.com/api/v1/me
curl -H "Authorization: Bearer $HC_TOKEN" https://hostcontrol.example.com/api/v1/units
```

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
