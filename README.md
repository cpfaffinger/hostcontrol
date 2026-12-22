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
chmod 600 .env   # set HOSTCONTROL_PUBLIC_URL and POSTGRES_PASSWORD (openssl rand -hex 24)
install -d -m 700 -o 1654 -g 1654 data/hub   # hub runs as uid 1654 (app)
install -d -m 700 -o 70 -g 70 data/postgres   # postgres:alpine runs as uid 70
docker compose up -d
docker compose exec hub hostcontrol admin invite <your-name>   # admin; prints a one-time code (--role operator|viewer)
```

Put a TLS reverse proxy in front (`deploy/nginx/hub.conf.example`), open `https://<hub>/Enroll`, enter the code and
register a passkey. Back up `data/postgres` (or `pg_dump`) **and** `data/hub` (Data Protection keys).

### Settings

The `.env` holds only what the hub needs before it can read its database: public URL (passkeys are bound to it),
port, database password, image tag and `TZ`. Everything else is set by an admin in the hub under **Einstellungen**
and applies at once: mail relay (host, port, encryption `starttls`/`ssl`/`none`/`auto`, login `auto`/`plain`/`login`/
`cram-md5`/none, user, password, sender, recipients) with a test mail, the lag warning, image and compose update
window and rules, agent updates and install defaults, monitor defaults and the Cloudflare DNS automation. They are
stored in the table `settings`; secrets (mail password, DNS token) encrypted with the Data Protection keys in
`data/hub`. Each change is in the audit log (`settings`, secrets by name only). At the first start with this page the
hub takes the values of the older `Hub__*` variables (or the defaults) over once; after that only the page counts.

## Adding a host

1. In the hub: *Server → Server hinzufügen* (or `hostcontrol admin server-add web1 https://web1-agent.example.com`).
2. A DNS name for the agent that reaches the host's reverse proxy (e.g. `web1-agent.example.com`). With
   the DNS settings filled in (*Einstellungen → DNS*), the hub creates it as a proxied Cloudflare CNAME; otherwise
   create it by hand.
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
30 minutes (*Einstellungen → Agents*). An agent that has unit jobs running is skipped until they are done; a
build that failed to install on a host is not ordered again automatically.

- Automatic agent updates off (*Einstellungen*): the hub only shows the state (*Server → Build*).
- By hand: *Server → Jetzt aktualisieren*, or `docker compose exec hub hostcontrol admin update <server>|--all`.
- Agents older than this feature (API 1) need the install command once more (no token needed).
- **Production servers** (marked in the hub, see below) get automatic updates last: only
  60 minutes (setting) after the hub with the new build started, and not at all
  while the update of that build has failed on another server. They show "kommt für Produktion automatisch ab …".
  *Jetzt aktualisieren* works at any time.

With this the hub decides which program runs as root on the hosts, so the hub's signing key (database plus
`data/hub`) deserves the same care as root access to them. A host that should not follow the hub gets
`"selfUpdate": false` in `/etc/hostcontrol-agent/agent.json` (restart the agent); it is then updated with the install
command only and shows up as "Update verschoben" in the hub.

## Image updates (dockerweb)

The hub knows which image every dockerweb stage runs (version and build time labels, registry digest) and asks the
registry which build its tag (`DOCKERWEB_TAG`, e.g. `ghcr.io/cpfaffinger/dockerweb:php85`) points at now: public
ghcr.io repositories, anonymously, at most every 10 minutes per tag. Stage page and server page show *aktuell* or
*Update verfügbar*, the overview of a server lists all stages.

- **Update** (*Jetzt aktualisieren* on the stage, *Alle aktualisieren* on the server, or
  `POST /api/v1/servers/{server}/units/dockerweb/{name}/image-update`): the agent pulls the tag, recreates the `web`
  container when the image changed (`docker compose up -d --no-deps`) and waits up to 180 s for it to be healthy.
  Otherwise it tags the old image back and recreates the container again (*zurückgerollt*). Stages that are not
  running are skipped. Production units (server marked as production, or profile `prd`) need the unit name (all at
  once on the server page: the server name) as confirmation.
- **Automatically** (default on) inside the update window (03:00-05:00, Europe/Vienna; *Einstellungen*): other servers first, one stage after the other per server. Production units take
  only an image that was applied successfully on a server not marked as production, and only once newer images
  have run there for the production delay (24 h): the delay counts from the first successful
  update there, not from the build, so new builds every few hours do not keep production waiting. Then production
  gets the newest image that has run there, even one applied there in the same night (dev servers go first). Not
  while its update has failed on another unit. Without a stage of the same tag on other servers the delay counts
  from the build. No update starts once the window has closed; the rest follows the next night. A stage's `.env` can say `DOCKERWEB_AUTOUPDATE=0` (never automatically) or
  `DOCKERWEB_UPDATE_MIN_AGE=48h` (its own waiting time), as for `dockerweb-update`. An image whose update failed on a
  stage is not tried there again automatically, also not after a restart of the hub (it reads the last failures from
  the history); a person can.
- **History**: every update (who or `auto`, from/to version and digest, result, detail) is kept per server, stage
  and container (table `image_updates`), shown on the stage and server pages and readable with
  `GET /api/v1/image-updates`; start and result are also in the audit log.
- **Warning mail**: when a stage's automatic update has been due by the rules above for 30 hours (so at least one
  window passed; *Einstellungen → Warnung bei Rückstand*) and has not happened – production held back,
  an update rolled back, an agent unreachable at night, a rule that never lets production follow – the hub mails
  the recipients of the mail settings (else the monitor's default recipients) an HTML overview: server and stage,
  running and newest image with build times, due since, the reason the hub knows (its hold text, a failed update, the last history entry)
  and a link to the stage. Again after 24 hours while stages still lag, at once when
  another one starts lagging, and once when they are current again. A stage whose state is unknown for now (agent or
  registry does not answer) counts as neither. Not checked inside the update window. What was
  mailed is kept in `/data/image-lag-alerts.json`, so a restart does not mail again; each mail is in the audit log
  (`image-lag-mail`). The mail goes through the hub's own relay (*Einstellungen → E-Mail-Versand*, not the hosts'
  sendmail); *Testmail senden* there, or `docker compose exec hub hostcontrol admin mail-test [address]`, sends an
  example of the warning.
- **Takeover**: until now `dockerweb-update` ran on the hosts themselves, nightly from `docker-housekeeping` (or
  `dockerweb-update.timer`). With automatic updates on, the hub switches that off on every host where the agent finds
  it: in `/etc/docker-housekeeping.conf` the `DOCKERWEB_ENABLED` lines are commented out (`#hostcontrol-off#`) and
  `DOCKERWEB_ENABLED="false"  #hostcontrol#` is added; an enabled timer is disabled. The rest of docker-housekeeping
  (compose projects, cleanup, mail) keeps running. The server page can switch it back on (exactly what was changed);
  A setting leaves the hosts alone.

## Compose updates

The compose projects in `/etc/docker/compose` are updated by the hub as well (before: the compose phase of
`docker-housekeeping`, which restarted every project with a new image and never rolled back).

- **Update** (*Aktualisieren* on the project page, *Alle aktualisieren* on the server, or
  `POST /api/v1/servers/{server}/units/compose/{name}/compose-update`): the agent pulls the project's images
  (`docker compose pull --ignore-buildable`), builds services with a `build:` section with fresh base images
  (`docker compose build --pull`, without BuildKit attestations, so an unchanged build keeps its image), and compares
  what each container runs with what its reference points at now. Only when something changed it runs
  `docker compose up -d --remove-orphans` (what `docker-compose@<project>` does; only changed containers are
  recreated) and waits up to 300 s until the containers run and are healthy (finished one-shot containers count as
  fine). Otherwise it points the references back at the old images and brings the project up again (*zurückgerollt*).
  A partly stopped project only gets its running services recreated; a stopped one is skipped. On a production
  server the project name is the confirmation.
- **Check only** (*Nur prüfen*, `?check=true`): pull and build, recreate nothing; result *neues Image bereit* (`pending`).
- **Automatically** (default on) once a night in the image update window, on each
  server after its stages, one project after the other, the hub's own project last. `HOSTCONTROL_AUTOUPDATE=0` in a
  project's `.env` leaves it out. Images whose update was rolled back are not applied again automatically
  (*zurückgehalten*; kept in `/data/compose-failed-images.json`).
- **History**: per run (result, services that changed with image ids or versions, pull and build errors) in the same
  table as the image updates (`kind` compose), on the project and server pages and via `GET /api/v1/image-updates?kind=compose`.
  The entry is written when the job starts, so the hub follows the job again after it restarted itself.
- **Takeover**: the hub sets `COMPOSE_ENABLED="false"  #hostcontrol#` in `/etc/docker-housekeeping.conf` (the old line
  stays, commented with `#hostcontrol-off#`); the server page can switch it back on.
  A setting leaves the hosts alone.

## Monitoring

Each agent watches the units of its own host – also while the hub is unreachable. How a unit is checked is set on
the unit's page (*Überwachung*: containers, URLs or off, automatic restart) or with
`GET/PUT /api/v1/servers/{server}/units/{kind}/{name}/monitor`; what applies to all units of a server (on/off,
interval, restart limit, mail) is on the server's page or `GET/PUT /api/v1/servers/{server}/monitor`.

- Every 5 minutes (configurable) each unit is checked: with one or more URLs (local addresses that must all answer
  2xx, redirects followed, certificate not checked; e.g. web and ingest of one compose project) or, without any, by its containers (all running, none `unhealthy`; `starting`
  counts as fine). A unit is down after 3 failed attempts 15 s apart.
- A down unit is restarted through its systemd service (`dockerweb@…` / `docker-compose@…`), at most 3 times in
  6 hours; then restarts are suspended until it is healthy again, however long that takes. When docker itself does not
  answer, the units watched by their containers are reported but not restarted. Units whose systemd service is not active were
  stopped on purpose and are left alone; nothing is restarted while a job of the unit or an agent update runs, and
  the first round starts 2 minutes after the agent (containers come up after a reboot).
- Mails go out only on changes (down, restarted – healthy again or not –, restart failed, suspended, recovered),
  through the host's own `sendmail`. Default recipients and sender for new servers: *Einstellungen → Überwachung*
  (`{host}` = host name).
- Events appear on the unit's and the server's page and in the audit log (user `monitor`); the overview marks units
  the monitor finds down.
- Older monitoring cron scripts (an ini file of URL checks with `systemctl restart dockerweb@…|docker-compose@…`
  commands, run from root's crontab) are replaced on onboarding: the hub copies their checks to the units, switches
  the monitor on and only then comments the cron line out (`#hostcontrol-off#`), audit user `auto`. It leaves the
  script running when an entry restarts something that is not a unit of the host (move such services to
  `docker-compose@`) and says so on the server's page, where an admin can take it over anyway;
  a setting turns the automatic takeover off.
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
